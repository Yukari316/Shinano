using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using PuppeteerSharp.BrowserData;
using Shinano.Framework.Plugins;

namespace Shinano.Host.Tools;

/// <summary>
/// 宿主浏览器服务：解析并下载 Chrome for Testing 到部署数据目录，按插件启动使用其持久用户目录的无头浏览器；
/// 另为宿主内部文档图表渲染提供轻量保活通道（独立临时目录、不做反爬探测、空闲自动关闭）。
/// 同一插件的会话串行；不同插件与宿主内部渲染通道互不阻塞。线程安全。
/// </summary>
public sealed class BrowserService : IAsyncDisposable
{
    /// <summary>浏览器数据所在目录名，位于部署数据目录下。</summary>
    public const string DIRECTORY_NAME = "browser";

    private const string CHROME_DIRECTORY      = "chrome";
    private const string PROFILES_DIRECTORY    = "profiles";
    private const string RENDER_TEMP_DIRECTORY = "render-temp";
    private const string RENDER_PROFILE_PREFIX = "shinano-doc-render-";
    private const string STABLE_URL            = "https://googlechromelabs.github.io/chrome-for-testing/last-known-good-versions.json";
    private const string MILESTONES_URL        = "https://googlechromelabs.github.io/chrome-for-testing/latest-versions-per-milestone.json";
    private const string STABLE_CHANNEL        = "Stable";
    private const int    LAUNCH_TIMEOUT_MS     = 60_000;
    private const int    KILL_WAIT_TIMEOUT_MS  = 3_000;

    private static readonly TimeSpan ResolveInterval        = TimeSpan.FromDays(1);
    private static readonly TimeSpan DefaultRenderIdleDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CloseTimeout           = TimeSpan.FromSeconds(10);

    private static readonly string[] BaseArguments =
    [
        "--disable-blink-features=AutomationControlled",
        "--lang=zh-CN",
        "--window-size=1920,1080"
    ];

    // 离网渲染浏览器：在网络层封死域名解析与所有真实连接（含环回 IP），仅经 CDP 拦截应答本地虚拟源。
    private static readonly string[] RenderArguments =
    [
        "--lang=zh-CN",
        "--window-size=1600,1200",
        "--disable-extensions",
        "--disable-background-networking",
        "--font-render-hinting=none",
        // PuppeteerSharp 以空格拼接 ProcessStartInfo.Arguments，含空格的值须用引号包裹以免被拆分为多参数。
        "--host-resolver-rules=\"MAP * ~NOTFOUND\"",
        "--proxy-server=http://127.0.0.1:0",
        "--proxy-bypass-list=<-loopback>"
    ];

    private readonly BrowserOptions                              _options;
    private readonly string                                      _dataDirectory;
    private readonly string                                      _root;
    private readonly HttpClient                                  _http;
    private readonly TimeProvider                                _time;
    private readonly TimeSpan                                    _renderIdleDelay;
    private readonly ILogger<BrowserService>                     _logger;
    private readonly SemaphoreSlim                               _install = new(1, 1);
    private readonly SemaphoreSlim                               _renderGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessions = new();
    private          string?                                     _executable;
    private          DateTimeOffset                              _resolvedAt;
    private          IBrowser?                                   _renderBrowser;
    private          string?                                     _renderProfileDirectory;
    private          CancellationTokenSource?                    _renderIdleCts;
    private          long                                        _renderIdleGeneration;
    private          int                                         _disposed;

    /// <summary>创建服务；不访问网络，第一次打开会话时才解析与下载浏览器。</summary>
    /// <param name="options">浏览器配置。</param>
    /// <param name="dataDirectory">部署数据目录。</param>
    /// <param name="time">时间来源。</param>
    /// <param name="logger">日志。</param>
    /// <param name="renderIdleDelay">宿主内部渲染浏览器的空闲保活时长；未指定时默认 2 分钟。</param>
    public BrowserService(
        BrowserOptions          options,
        string                  dataDirectory,
        TimeProvider            time,
        ILogger<BrowserService> logger,
        TimeSpan?               renderIdleDelay = null)
    {
        _options         = options;
        _dataDirectory   = dataDirectory;
        _root            = Path.Combine(dataDirectory, DIRECTORY_NAME);
        _http            = new HttpClient();
        _time            = time;
        _renderIdleDelay = renderIdleDelay is { Ticks: > 0 } delay ? delay : DefaultRenderIdleDelay;
        _logger          = logger;
    }

    /// <summary>当前宿主内部渲染浏览器是否处于连接状态（供测试与诊断观测）。</summary>
    internal bool IsRenderBrowserAlive => _renderBrowser is { IsClosed: false, IsConnected: true };

    /// <summary>插件的持久用户目录。</summary>
    public string ProfileDirectory(string pluginId) => Path.Combine(_root, PROFILES_DIRECTORY, pluginId);

    /// <summary>为插件启动浏览器并打开会话；同一插件的前一个会话释放之前等待。</summary>
    /// <exception cref="InvalidOperationException">浏览器无法解析、下载或启动。</exception>
    public async Task<IBrowserSession> OpenAsync(string pluginId, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate = _sessions.GetOrAdd(pluginId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            string executable = await ExecutableAsync(cancellationToken);
            string profile = ProfileDirectory(pluginId);
            Directory.CreateDirectory(profile);
            IBrowser browser;
            try
            {
                browser = await Puppeteer.LaunchAsync(LaunchOptions(executable, profile));
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "插件 {PluginId} 启动浏览器失败：{Executable}", pluginId, executable);
                throw new InvalidOperationException($"浏览器启动失败：{exception.Message}", exception);
            }

            BrowserSession session = await BrowserSession.StartAsync(browser, () => gate.Release(), _logger);
            _logger.LogInformation("插件 {PluginId} 已启动浏览器 {Version}", pluginId, session.Identity.UserAgent);
            return session;
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    /// <summary>等待插件当前的会话结束后删除其用户目录；目录不存在时不做任何事。</summary>
    public async Task ClearProfileAsync(string pluginId, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate = _sessions.GetOrAdd(pluginId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            string profile = ProfileDirectory(pluginId);
            if (!Directory.Exists(profile)) return;
            Directory.Delete(profile, recursive: true);
            _logger.LogInformation("已删除插件 {PluginId} 的浏览器用户目录", pluginId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 在宿主专用的轻量离网渲染浏览器中创建隔离的无痕上下文与临时页面执行回调，回调结束后立即销毁无痕上下文；
    /// 超时、取消或关闭失败时立即重启渲染进程，底层进程在空闲指定时长后自动关闭回收。
    /// </summary>
    internal async Task<T> RunRenderPageAsync<T>(Func<IPage, Task<T>> action, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _renderGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            CancelRenderIdleTimerLocked();

            (IBrowserContext renderContext, IPage page) = await OpenRenderPageLockedAsync(cancellationToken);
            void OnPopup(object? sender, PopupEventArgs args)
            {
                if (args.PopupPage is not null)
                    _ = ClosePageQuietlyAsync(args.PopupPage);
            }

            page.Popup += OnPopup;
            bool needsRestart = false;
            Task<T> actionTask = action(page);
            try
            {
                return await actionTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                needsRestart = true;
                ObserveAbandonedTask(actionTask);
                throw;
            }
            finally
            {
                page.Popup -= OnPopup;
                bool closed = await CloseRenderContextQuietlyAsync(page, renderContext);
                if (needsRestart || !closed)
                    await CloseRenderBrowserLockedAsync();
            }
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0 && _renderBrowser is { IsClosed: false, IsConnected: true })
                ScheduleRenderIdleShutdownLocked();
            _renderGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await _renderGate.WaitAsync();
        try
        {
            CancelRenderIdleTimerLocked();
            await CloseRenderBrowserLockedAsync();
        }
        finally
        {
            _renderGate.Release();
        }

        _renderGate.Dispose();
        _install.Dispose();
        _http.Dispose();
    }

    private async Task<(IBrowserContext Context, IPage Page)> OpenRenderPageLockedAsync(CancellationToken cancellationToken)
    {
        if (_renderBrowser is { IsClosed: false, IsConnected: true })
        {
            try
            {
                return await CreateIsolatedRenderPageAsync(_renderBrowser, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(exception, "复用宿主文档渲染浏览器创建页面失败，尝试重启渲染浏览器");
                await CloseRenderBrowserLockedAsync();
            }
        }
        else if (_renderBrowser is not null)
        {
            await CloseRenderBrowserLockedAsync();
        }

        string executable = await ExecutableAsync(cancellationToken);
        string renderTempRoot = Path.Combine(_root, RENDER_TEMP_DIRECTORY);
        Directory.CreateDirectory(renderTempRoot);
        CleanupStaleRenderProfiles(renderTempRoot);

        string tempProfile = Path.Combine(renderTempRoot, $"{RENDER_PROFILE_PREFIX}{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempProfile);
        try
        {
            IBrowser browser = await Puppeteer.LaunchAsync(RenderLaunchOptions(executable, tempProfile)).WaitAsync(cancellationToken);
            _renderBrowser          = browser;
            _renderProfileDirectory = tempProfile;
            _logger.LogInformation("已启动宿主文档渲染浏览器：{Executable}", executable);
            return await CreateIsolatedRenderPageAsync(browser, cancellationToken);
        }
        catch (Exception exception)
        {
            if (_renderBrowser is not null)
                await CloseRenderBrowserLockedAsync();
            else
                DeleteDirectoryQuietly(tempProfile);

            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw;

            _logger.LogWarning(exception, "启动宿主文档渲染浏览器失败：{Executable}", executable);
            throw new InvalidOperationException($"文档渲染浏览器启动失败：{exception.Message}", exception);
        }
    }

    private static async Task<(IBrowserContext Context, IPage Page)> CreateIsolatedRenderPageAsync(
        IBrowser          browser,
        CancellationToken cancellationToken)
    {
        IBrowserContext context = await browser.CreateBrowserContextAsync().WaitAsync(cancellationToken);
        try
        {
            IPage page = await context.NewPageAsync().WaitAsync(cancellationToken);
            return (context, page);
        }
        catch
        {
            try
            {
                await context.CloseAsync().WaitAsync(CloseTimeout);
            }
            catch
            {
                // 清理失败交由调用方重启浏览器处理。
            }

            throw;
        }
    }

    private void CancelRenderIdleTimerLocked()
    {
        _renderIdleGeneration++;
        if (_renderIdleCts is null) return;
        _renderIdleCts.Cancel();
        _renderIdleCts.Dispose();
        _renderIdleCts = null;
    }

    private void ScheduleRenderIdleShutdownLocked()
    {
        CancelRenderIdleTimerLocked();
        CancellationTokenSource cts = new();
        _renderIdleCts = cts;
        long generation = _renderIdleGeneration;
        _ = IdleShutdownAsync(generation, cts.Token);
    }

    private async Task IdleShutdownAsync(long generation, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_renderIdleDelay, _time, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await _renderGate.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _renderIdleGeneration != generation) return;
            if (_renderBrowser is null) return;
            await CloseRenderBrowserLockedAsync();
            _logger.LogInformation("宿主文档渲染浏览器空闲超过 {Seconds:0} 秒，已自动关闭", _renderIdleDelay.TotalSeconds);
        }
        finally
        {
            try
            {
                _renderGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // 服务已销毁时忽略。
            }
        }
    }

    private async Task CloseRenderBrowserLockedAsync()
    {
        IBrowser? browser = _renderBrowser;
        string? profile = _renderProfileDirectory;
        _renderBrowser          = null;
        _renderProfileDirectory = null;

        if (browser is not null)
        {
            try
            {
                await browser.CloseAsync().WaitAsync(CloseTimeout);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "关闭宿主文档渲染浏览器失败，结束其进程");
                try
                {
                    if (browser.Process is { } process)
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(KILL_WAIT_TIMEOUT_MS);
                    }
                }
                catch
                {
                    // 进程已退出时忽略。
                }
            }
            finally
            {
                try
                {
                    await browser.DisposeAsync();
                }
                catch
                {
                    // 忽略释放阶段的关闭异常。
                }
            }
        }

        if (!string.IsNullOrEmpty(profile))
            DeleteDirectoryQuietly(profile);
    }

    private async Task<bool> CloseRenderContextQuietlyAsync(IPage page, IBrowserContext context)
    {
        bool pageClosed = await ClosePageQuietlyAsync(page);
        bool contextClosed = true;
        try
        {
            await context.CloseAsync().WaitAsync(CloseTimeout);
        }
        catch (Exception exception)
        {
            contextClosed = false;
            _logger.LogDebug(exception, "关闭文档渲染无痕上下文失败，将重启渲染浏览器");
        }

        return pageClosed && contextClosed;
    }

    private async Task<bool> ClosePageQuietlyAsync(IPage page)
    {
        try
        {
            if (!page.IsClosed)
                await page.CloseAsync().WaitAsync(CloseTimeout);
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "关闭文档渲染临时页面失败");
            return false;
        }
    }

    private static void ObserveAbandonedTask(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void CleanupStaleRenderProfiles(string renderTempRoot)
    {
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(renderTempRoot, $"{RENDER_PROFILE_PREFIX}*"))
                DeleteDirectoryQuietly(dir);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "清扫残留文档渲染临时目录失败：{Root}", renderTempRoot);
        }
    }

    private void DeleteDirectoryQuietly(string directory)
    {
        const int MAX_ATTEMPTS = 3;
        for (int attempt = 1; attempt <= MAX_ATTEMPTS; attempt++)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (Exception exception) when (attempt < MAX_ATTEMPTS && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(attempt * 120);
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "清理文档渲染临时目录失败：{Directory}", directory);
                return;
            }
        }
    }

    // 必须给 IgnoredDefaultArgs 非空数组：赋空数组会丢掉全部默认参数（含无头与用户目录），只有非空数组才是逐项剔除。
    private static LaunchOptions LaunchOptions(string executable, string profile) =>
        new()
        {
            ExecutablePath     = executable,
            HeadlessMode       = HeadlessMode.True,
            UserDataDir        = profile,
            IgnoredDefaultArgs = ["--enable-automation"],
            Args               = OperatingSystem.IsLinux() ? [.. BaseArguments, "--no-sandbox"] : BaseArguments,
            DefaultViewport    = null,
            Timeout            = LAUNCH_TIMEOUT_MS
        };

    private static LaunchOptions RenderLaunchOptions(string executable, string tempProfile) =>
        new()
        {
            ExecutablePath     = executable,
            HeadlessMode       = HeadlessMode.True,
            UserDataDir        = tempProfile,
            IgnoredDefaultArgs = ["--enable-automation"],
            Args               = OperatingSystem.IsLinux() ? [.. RenderArguments, "--no-sandbox"] : RenderArguments,
            DefaultViewport    = null,
            Timeout            = LAUNCH_TIMEOUT_MS
        };

    private async Task<string> ExecutableAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_options.ExecutablePath))
        {
            string configured = Path.GetFullPath(_options.ExecutablePath, _dataDirectory);
            return File.Exists(configured)
                ? configured
                : throw new InvalidOperationException($"配置的浏览器路径不存在：{configured}");
        }

        await _install.WaitAsync(cancellationToken);
        try
        {
            bool fresh = _options.VersionMode != BrowserVersionMode.Latest || _time.GetUtcNow() - _resolvedAt < ResolveInterval;
            if (_executable is not null && fresh) return _executable;

            BrowserFetcher fetcher = Fetcher(SupportedBrowser.Chrome);
            string buildId = await ResolveBuildIdAsync(fetcher, cancellationToken);
            InstalledBrowser installed = fetcher.GetInstalledBrowsers().FirstOrDefault(item => item.BuildId == buildId)
                                         ?? await DownloadAsync(fetcher, buildId);
            RemoveOtherVersions(buildId);
            _executable = installed.GetExecutablePath();
            _resolvedAt = _time.GetUtcNow();
            return _executable;
        }
        finally
        {
            _install.Release();
        }
    }

    // 解析失败（如网络不通）时，已下载过的版本中有符合要求的就继续使用，避免外部服务短暂不可用导致浏览器不可用。
    private async Task<string> ResolveBuildIdAsync(BrowserFetcher fetcher, CancellationToken cancellationToken)
    {
        if (_options.VersionMode == BrowserVersionMode.Pinned) return Chrome.DefaultBuildId;

        try
        {
            return _options.VersionMode == BrowserVersionMode.Specific
                ? await MilestoneBuildAsync(_options.Version, cancellationToken)
                : await StableBuildAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or KeyNotFoundException or TaskCanceledException
                                          && !cancellationToken.IsCancellationRequested)
        {
            string? fallback = fetcher.GetInstalledBrowsers()
                                      .Select(item => item.BuildId)
                                      .Where(MatchesMode)
                                      .OrderByDescending(Version.Parse)
                                      .FirstOrDefault();
            if (fallback is null)
            {
                _logger.LogError(exception, "解析浏览器版本失败（{Mode}），本机也没有可用的已下载版本", _options.VersionMode);
                throw new InvalidOperationException($"无法解析浏览器版本：{exception.Message}", exception);
            }

            _logger.LogWarning(exception, "解析浏览器版本失败（{Mode}），继续使用已下载的 {BuildId}", _options.VersionMode, fallback);
            return fallback;
        }
    }

    private bool MatchesMode(string buildId) =>
        _options.VersionMode != BrowserVersionMode.Specific
        || buildId.StartsWith(_options.Version.ToString(CultureInfo.InvariantCulture) + ".", StringComparison.Ordinal);

    private async Task<string> StableBuildAsync(CancellationToken cancellationToken)
    {
        using JsonDocument document = JsonDocument.Parse(await _http.GetStringAsync(STABLE_URL, cancellationToken));
        return document.RootElement.GetProperty("channels").GetProperty(STABLE_CHANNEL).GetProperty("version").GetString()
               ?? throw new JsonException("稳定版版本号为空");
    }

    private async Task<string> MilestoneBuildAsync(int milestone, CancellationToken cancellationToken)
    {
        using JsonDocument document = JsonDocument.Parse(await _http.GetStringAsync(MILESTONES_URL, cancellationToken));
        string key = milestone.ToString(CultureInfo.InvariantCulture);
        return document.RootElement.GetProperty("milestones").TryGetProperty(key, out JsonElement entry)
            ? entry.GetProperty("version").GetString() ?? throw new JsonException($"主版本 {key} 的版本号为空")
            : throw new KeyNotFoundException($"Chrome for Testing 没有主版本 {key}");
    }

    private async Task<InstalledBrowser> DownloadAsync(BrowserFetcher fetcher, string buildId)
    {
        _logger.LogInformation("开始下载 Chrome for Testing {BuildId} 到 {Directory}", buildId, fetcher.CacheDir);
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            InstalledBrowser installed = await fetcher.DownloadAsync(buildId);
            _logger.LogInformation("已下载 Chrome for Testing {BuildId}，用时 {Seconds:0.0} 秒", buildId, stopwatch.Elapsed.TotalSeconds);
            return installed;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "下载 Chrome for Testing {BuildId} 失败", buildId);
            throw new InvalidOperationException($"浏览器下载失败：{exception.Message}", exception);
        }
    }

    // 下载 Chrome 时 PuppeteerSharp 会连带下载 chrome-headless-shell，两者的旧版本都删除。
    private void RemoveOtherVersions(string buildId)
    {
        foreach (SupportedBrowser kind in (SupportedBrowser[])[SupportedBrowser.Chrome, SupportedBrowser.ChromeHeadlessShell])
        {
            BrowserFetcher fetcher = Fetcher(kind);
            foreach (InstalledBrowser old in fetcher.GetInstalledBrowsers().Where(item => item.BuildId != buildId))
            {
                try
                {
                    fetcher.Uninstall(old.BuildId);
                    _logger.LogInformation("已删除旧版浏览器 {Browser} {BuildId}", kind, old.BuildId);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "删除旧版浏览器 {Browser} {BuildId} 失败", kind, old.BuildId);
                }
            }
        }
    }

    private BrowserFetcher Fetcher(SupportedBrowser browser) =>
        new(
            new BrowserFetcherOptions
            {
                Browser = browser,
                Path    = Path.Combine(_root, CHROME_DIRECTORY)
            });
}
