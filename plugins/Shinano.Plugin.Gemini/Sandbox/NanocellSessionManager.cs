using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Chat;
using Shinano.Plugin.Gemini.Persistence;

namespace Shinano.Plugin.Gemini.Sandbox;

/// <summary>
/// Gemini 沙箱运行时与按对话会话隔离的沙箱工作区管理器：
/// 惰性加载 <c>nanocell_ffi</c> 原生库与进程级 <c>NanocellRuntime</c>，按 <see cref="GeminiSessionKey" />
/// 惰性创建并复用独立沙箱工作区（随对话会话重置/超轮/超时同步销毁），统一施加并发上限、内存与 VFS 配额、
/// 网络策略实时热更新以及 PTC/受控外部工具回调路由。
/// </summary>
public sealed class NanocellSessionManager : IDisposable
{
    private readonly GeminiSandboxSettingsStore?            _settingsStore;
    private readonly GeminiStagedMediaTools                 _stagedTools;
    private readonly string?                                _dataDirectory;
    private readonly ILogger<NanocellSessionManager>        _logger;
    private readonly Lock                                   _runtimeLock = new();
    private readonly ConcurrentDictionary<GeminiSessionKey, ManagedSandboxSession> _sessions = new();
    private readonly ConcurrentDictionary<string, TurnSandboxBinding>              _turnBindings = new(StringComparer.Ordinal);

    private NanocellNative?              _native;
    private nint                         _runtimeHandle;
    private string?                      _loadFailureReason;
    private GeminiSandboxSettingsRecord  _overrideSettings;
    private bool                         _disposed;

    /// <summary>创建由面板配置存储驱动的沙箱会话管理器。</summary>
    public NanocellSessionManager(
        GeminiSandboxSettingsStore      settingsStore,
        GeminiStagedMediaTools          stagedTools,
        IPluginInitializationContext    context,
        ILogger<NanocellSessionManager> logger)
    {
        _settingsStore    = settingsStore;
        _stagedTools      = stagedTools;
        _dataDirectory    = context.DataDirectory;
        _logger           = logger;
        _overrideSettings = settingsStore.Current;
        settingsStore.SettingsChanged += OnSettingsChanged;
    }

    /// <summary>创建独立可测试的沙箱会话管理器（供单元测试直接加载真实 <c>nanocell_ffi</c> 验证）。</summary>
    internal NanocellSessionManager(
        GeminiSandboxSettingsRecord     settings,
        GeminiStagedMediaTools          stagedTools,
        ILogger<NanocellSessionManager> logger,
        string?                         dataDirectory = null)
    {
        _overrideSettings = settings;
        _stagedTools      = stagedTools;
        _dataDirectory    = dataDirectory;
        _logger           = logger;
    }

    /// <summary>当前生效的沙箱配置。</summary>
    public GeminiSandboxSettingsRecord CurrentSettings => _settingsStore?.Current ?? _overrideSettings;

    /// <summary>沙箱功能是否已开启且原生库可用（未加载时不强行初始化）。</summary>
    public bool IsEnabled => CurrentSettings.Enabled;

    /// <summary>当前活跃的沙箱会话数量。</summary>
    public int ActiveSessionCount => _sessions.Count;

    /// <summary>探测原生动态库与 L2 wasm 资产是否就绪（供面板状态展示）。</summary>
    public SandboxAvailabilityStatus ProbeAvailability()
    {
        GeminiSandboxSettingsRecord settings = CurrentSettings;
        string? libPath = NanocellNative.DiscoverLibraryPath(settings.NativeLibraryPath, _dataDirectory);
        string? wasmDir = NanocellNative.DiscoverWasmDir(settings.WasmAssetsPath, _dataDirectory);
        NanocellCapabilities? caps;
        lock (_runtimeLock)
            caps = _native?.Capabilities;

        return new SandboxAvailabilityStatus
        {
            Enabled            = settings.Enabled,
            NativeLibraryFound = libPath is not null,
            WasmAssetsFound    = wasmDir is not null,
            ActiveSessions     = _sessions.Count,
            LastError          = _loadFailureReason,
            NativeVersion      = caps is { CrateVersion.Length: > 0 } ? caps.CrateVersion : null,
            NativeTarget       = caps is { TargetTriple.Length: > 0 } ? caps.TargetTriple : null,
            NativeBuildProfile = caps is { BuildProfile.Length: > 0 } ? caps.BuildProfile : null,
            NativeGitSha       = caps?.GitSha
        };
    }

    /// <summary>为当前对话轮绑定会话键、可用工具投影与本轮附件，供沙箱内 PTC 调用与按需挂载 <c>/inbox/</c> 使用。</summary>
    public IDisposable BindTurn(
        string                                 turnId,
        GeminiSessionKey                       sessionKey,
        AgentToolInvocationContext             invocationContext,
        IReadOnlyList<RegisteredAgentTool>     activeTools,
        IReadOnlyList<GeminiIncomingAttachment> incomingAttachments)
    {
        TurnSandboxBinding binding = new()
        {
            SessionKey          = sessionKey,
            InvocationContext   = invocationContext,
            ActiveTools         = activeTools,
            IncomingAttachments = incomingAttachments
        };
        _turnBindings[turnId] = binding;
        return new TurnBindingScope(this, turnId);
    }

    /// <summary>查询某轮次绑定的上下文；无绑定时返回 null。</summary>
    internal TurnSandboxBinding? TryGetTurnBinding(string turnId) =>
        turnId.Length > 0 && _turnBindings.TryGetValue(turnId, out TurnSandboxBinding? binding) ? binding : null;

    /// <summary>获取或惰性创建指定对话会话对应的沙箱工作区，并同步最新 PTC 工具集与本轮入站附件。</summary>
    public ManagedSandboxSession GetOrCreateSession(
        GeminiSessionKey                        sessionKey,
        IReadOnlyList<RegisteredAgentTool>?     activeTools         = null,
        IReadOnlyList<GeminiIncomingAttachment>? incomingAttachments = null,
        AgentToolInvocationContext?             invocationContext   = null)
    {
        GeminiSandboxSettingsRecord settings = CurrentSettings;
        if (!settings.Enabled)
            throw new InvalidOperationException("沙箱功能已在管理面板中停用");

        ManagedSandboxSession managed;
        lock (_runtimeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureRuntimeInitializedLocked(settings);

            if (!_sessions.TryGetValue(sessionKey, out managed!))
            {
                int maxConcurrent = Math.Clamp(settings.MaxConcurrentSandboxes, 1, 32);
                if (_sessions.Count >= maxConcurrent)
                    throw new InvalidOperationException($"当前活跃沙箱数已达上限（{maxConcurrent}），请稍后再试");

                managed = CreateManagedSessionLocked(sessionKey, settings);
                _sessions[sessionKey] = managed;
            }
        }

        managed.SyncTurnContext(activeTools, incomingAttachments, invocationContext);
        return managed;
    }

    /// <summary>获取已存在的沙箱会话；尚未创建时返回 null。</summary>
    public ManagedSandboxSession? TryGetExistingSession(GeminiSessionKey sessionKey) =>
        _sessions.TryGetValue(sessionKey, out ManagedSandboxSession? session) ? session : null;

    /// <summary>销毁指定对话会话关联的沙箱工作区并释放全部 Rust 句柄与回调表项。</summary>
    public void DestroySession(GeminiSessionKey sessionKey)
    {
        if (!_sessions.TryRemove(sessionKey, out ManagedSandboxSession? session))
            return;

        session.Dispose();
        _logger.LogInformation("已销毁 Gemini 沙箱工作区：{SessionKey}", sessionKey);
    }

    /// <summary>销毁当前全部活跃沙箱会话（用于面板停用沙箱或插件停用时立即释放资源）。</summary>
    public void DestroyAllSessions()
    {
        foreach (GeminiSessionKey key in _sessions.Keys.ToArray())
            DestroySession(key);
    }

    /// <summary>根据当前配置构造传递给 Rust 的 <see cref="NanocellNetworkPolicy" />。</summary>
    public static NanocellNetworkPolicy BuildNetworkPolicy(GeminiSandboxSettingsRecord settings) =>
        new()
        {
            AllowNetwork         = settings.AllowNetwork,
            BlockPrivateNetworks = settings.BlockPrivateNetworks,
            DenyCidrs            = settings.GetDenyCidrs(),
            AllowCidrs           = settings.GetAllowCidrs(),
            DenyDomains          = settings.GetDenyDomains(),
            AllowDomains         = settings.GetAllowDomains(),
            ProxyUrl             = string.IsNullOrWhiteSpace(settings.ProxyUrl) ? null : settings.ProxyUrl.Trim()
        };

    /// <inheritdoc />
    public void Dispose()
    {
        ManagedSandboxSession[] toDispose;
        lock (_runtimeLock)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = [.. _sessions.Values];
            _sessions.Clear();
        }

        if (_settingsStore is not null)
            _settingsStore.SettingsChanged -= OnSettingsChanged;

        foreach (ManagedSandboxSession session in toDispose)
            session.Dispose();

        lock (_runtimeLock)
        {
            if (_native is not null && _runtimeHandle != 0)
            {
                _native.DestroyRuntime(_runtimeHandle);
                _runtimeHandle = 0;
            }

            _native?.Dispose();
            _native = null;
        }
    }

    private void OnSettingsChanged(GeminiSandboxSettingsRecord updated)
    {
        _overrideSettings = updated;
        if (!updated.Enabled)
        {
            DestroyAllSessions();
            return;
        }

        NanocellNetworkPolicy policy = BuildNetworkPolicy(updated);
        foreach (ManagedSandboxSession session in _sessions.Values)
        {
            try
            {
                session.UpdateNetworkPolicy(policy);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "热更新活跃沙箱网络策略失败：{SessionKey}", session.SessionKey);
            }
        }
    }

    private void EnsureRuntimeInitializedLocked(GeminiSandboxSettingsRecord settings)
    {
        if (_native is not null && _runtimeHandle != 0)
            return;

        string? libPath = NanocellNative.DiscoverLibraryPath(settings.NativeLibraryPath, _dataDirectory);
        if (libPath is null)
        {
            _loadFailureReason = $"未找到 {NanocellNative.PlatformLibraryFileName}，请将其放入宿主目录或通过面板配置动态库路径";
            throw new InvalidOperationException(_loadFailureReason);
        }

        string? wasmDir = NanocellNative.DiscoverWasmDir(settings.WasmAssetsPath, _dataDirectory);
        string? aotCacheDir = string.IsNullOrWhiteSpace(_dataDirectory)
            ? null
            : Path.Combine(_dataDirectory, "gemini-sandbox", "aot-cache");
        string? stagingRoot = string.IsNullOrWhiteSpace(_dataDirectory)
            ? null
            : Path.Combine(_dataDirectory, "gemini-sandbox", "staging");

        try
        {
            NanocellNative native = NanocellNative.Load(libPath);
            nint runtime = native.CreateRuntime(
                new NanocellRuntimeConfig
                {
                    WasmDir                 = wasmDir,
                    AotCache                = aotCacheDir is not null,
                    AotCacheDir             = aotCacheDir,
                    DefaultMemoryLimitBytes = (ulong)Math.Clamp(settings.MemoryLimitMb, 32, 2048) * 1024UL * 1024UL,
                    StagingRoot             = stagingRoot,
                    CleanStagingRootOnStart = stagingRoot is not null
                });
            _native            = native;
            _runtimeHandle     = runtime;
            _loadFailureReason = null;
            NanocellCapabilities caps = native.Capabilities;
            _logger.LogInformation(
                "已初始化 nanocell 纯 Rust 沙箱运行时：version={Version}，target={Target}，profile={Profile}，sha={GitSha}，lib={LibPath}，wasmDir={WasmDir}",
                caps.CrateVersion,
                caps.TargetTriple,
                caps.BuildProfile,
                caps.GitSha ?? "n/a",
                libPath,
                wasmDir ?? "（未配置，仅 L1 TS/JS/Py 可用）");
        }
        catch (Exception exception)
        {
            _loadFailureReason = exception.Message;
            throw;
        }
    }

    private ManagedSandboxSession CreateManagedSessionLocked(GeminiSessionKey key, GeminiSandboxSettingsRecord settings)
    {
        // SAFE: EnsureRuntimeInitializedLocked 已验证非空。
        NanocellNative native = _native!;
        nint runtime = _runtimeHandle;

        ulong memBytes = (ulong)Math.Clamp(settings.MemoryLimitMb, 32, 2048) * 1024UL * 1024UL;
        ulong vfsBytes = (ulong)Math.Clamp(settings.VfsQuotaMb, 16, 2048) * 1024UL * 1024UL;

        NanocellSessionConfig cfg = new()
        {
            SqliteFilename         = ":memory:",
            WorkDir                = "/work",
            MemoryLimitBytes       = memBytes,
            MaxOutputBytes         = 1024UL * 1024UL,
            MaxConcurrentPtc       = ManagedSandboxSession.MAX_CONCURRENT_PTC_CALLS,
            MaxPtcBinaryInputBytes = 0,
            Quota = new NanocellVfsQuota
            {
                MaxTotalSize = vfsBytes,
                MaxFileSize  = Math.Min(vfsBytes, 64UL * 1024UL * 1024UL),
                MaxNodes     = 4096
            },
            NetworkPolicy = BuildNetworkPolicy(settings)
        };

        nint sessionHandle = native.CreateSession(runtime, cfg);
        ManagedSandboxSession? managed = null;
        try
        {
            managed = new ManagedSandboxSession(key, native, runtime, sessionHandle, _stagedTools, _logger);
            managed.ReplaceStagedTools(_stagedTools.GetSpecs());
            _logger.LogInformation("已按需创建 Gemini 沙箱工作区：{SessionKey}", key);
            return managed;
        }
        catch
        {
            if (managed is not null)
                managed.Dispose();
            else
                native.DestroySession(sessionHandle);
            throw;
        }
    }

    private sealed class TurnBindingScope : IDisposable
    {
        private readonly NanocellSessionManager _owner;
        private readonly string                 _turnId;

        public TurnBindingScope(NanocellSessionManager owner, string turnId)
        {
            _owner  = owner;
            _turnId = turnId;
        }

        public void Dispose() => _owner._turnBindings.TryRemove(_turnId, out _);
    }
}

/// <summary>受管理的单个对话会话沙箱实例，封装 VFS、PTC 回调绑定、串行执行与释放安全。</summary>
public sealed class ManagedSandboxSession : IDisposable
{
    // 禁止沙箱内部递归调用沙箱自身，避免无限套娃与死锁。
    private static readonly HashSet<string> SelfSandboxTools = new(StringComparer.Ordinal)
    {
        GeminiSandboxTools.TOOL_SANDBOX_EXEC,
        GeminiSandboxTools.TOOL_SANDBOX_FILES
    };

    internal const int MAX_CONCURRENT_PTC_CALLS = 4;

    private const int CANCEL_POLL_INTERVAL_MS = 50;

    private readonly NanocellNative                 _native;
    private readonly nint                           _runtimeHandle;
    private readonly GeminiStagedMediaTools         _stagedTools;
    private readonly ILogger                        _logger;
    private readonly SemaphoreSlim                  _execLock       = new(1, 1);
    private readonly Lock                           _stateLock      = new();
    private readonly CancellationTokenSource        _sessionCts     = new();
    private          nint                           _sessionHandle;
    private          nint                           _dispatcherId;
    private          string?                        _mountedTurnId;
    private          CancellationToken              _activeExecToken = CancellationToken.None;
    private          IReadOnlyDictionary<string, RegisteredAgentTool> _ptcTools = new Dictionary<string, RegisteredAgentTool>(StringComparer.Ordinal);
    private          AgentToolInvocationContext?    _currentContext;
    private          int                            _disposeState;
    private          bool                           _disposed;

    internal ManagedSandboxSession(
        GeminiSessionKey       sessionKey,
        NanocellNative         native,
        nint                   runtimeHandle,
        nint                   sessionHandle,
        GeminiStagedMediaTools stagedTools,
        ILogger                logger)
    {
        SessionKey     = sessionKey;
        _native        = native;
        _runtimeHandle = runtimeHandle;
        _sessionHandle = sessionHandle;
        _stagedTools   = stagedTools;
        _logger        = logger;

        NanocellCallbackDispatcher dispatcher = new()
        {
            Native       = native,
            HandlePtc    = DispatchPtcSync,
            HandleStaged = DispatchStagedSync
        };
        _dispatcherId = NanocellNative.RegisterDispatcher(dispatcher);
        try
        {
            _native.BindCallbacks(_sessionHandle, _dispatcherId);
        }
        catch
        {
            NanocellNative.UnregisterDispatcher(_dispatcherId);
            _dispatcherId = 0;
            throw;
        }
    }

    /// <summary>所属对话会话唯一键。</summary>
    public GeminiSessionKey SessionKey { get; }

    internal void ReplaceStagedTools(IReadOnlyList<NanocellStagedToolSpec> specs)
    {
        lock (_stateLock)
        {
            if (_disposed || _sessionHandle == 0) return;
            _native.ReplaceStagedTools(_sessionHandle, specs);
        }
    }

    internal void UpdateNetworkPolicy(NanocellNetworkPolicy policy)
    {
        lock (_stateLock)
        {
            if (_disposed || _sessionHandle == 0) return;
            _native.SetNetworkPolicy(_sessionHandle, policy);
        }
    }

    internal void SyncTurnContext(
        IReadOnlyList<RegisteredAgentTool>?      activeTools,
        IReadOnlyList<GeminiIncomingAttachment>? incomingAttachments,
        AgentToolInvocationContext?              invocationContext)
    {
        lock (_stateLock)
        {
            if (_disposed || _sessionHandle == 0) return;

            if (invocationContext is not null)
                _currentContext = invocationContext;

            if (activeTools is not null)
            {
                Dictionary<string, RegisteredAgentTool> map = new(StringComparer.Ordinal);
                List<NanocellPtcToolSpec> specs = [];
                foreach (RegisteredAgentTool tool in activeTools)
                {
                    if (SelfSandboxTools.Contains(tool.Definition.Name))
                        continue;
                    if (map.TryAdd(tool.Definition.Name, tool))
                    {
                        specs.Add(
                            new NanocellPtcToolSpec
                            {
                                Name                = tool.Definition.Name,
                                Description         = tool.Definition.Description,
                                ParametersSchema    = tool.Definition.ParametersSchema,
                                ReturnsBinary       = false,
                                MaxBinaryInputBytes = 0
                            });
                    }
                }

                _ptcTools = map;
                _native.ReplacePtcTools(_sessionHandle, specs);
            }

            if (incomingAttachments is { Count: > 0 })
            {
                string? turnId = invocationContext?.TurnId;
                bool alreadyMountedThisTurn = !string.IsNullOrEmpty(turnId)
                                              && string.Equals(_mountedTurnId, turnId, StringComparison.Ordinal);
                if (!alreadyMountedThisTurn)
                {
                    bool allMounted = true;
                    foreach (GeminiIncomingAttachment attachment in incomingAttachments)
                    {
                        string vfsPath = $"/inbox/{attachment.FileName}";
                        try
                        {
                            _native.VfsWrite(_sessionHandle, vfsPath, attachment.RawBytes, recursive: true);
                        }
                        catch (Exception exception)
                        {
                            allMounted = false;
                            _logger.LogDebug(exception, "挂载入站附件到沙箱 {Path} 失败", vfsPath);
                        }
                    }

                    if (allMounted && !string.IsNullOrEmpty(turnId))
                        _mountedTurnId = turnId;
                }
            }
        }
    }

    /// <summary>生成当前已注册 PTC 与受控外部工具的声明存根（<c>ts</c> 或 <c>py</c>）。</summary>
    public string GenerateStubs(string lang)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _sessionHandle == 0, this);
            return _native.GenerateStubs(_sessionHandle, lang);
        }
    }

    /// <summary>在独立线程池线程中异步执行沙箱代码或 Bash 命令，并在取消或会话销毁时立刻触发 Rust 侧中断句柄。</summary>
    public async Task<NanocellExecResult> ExecAsync(
        NanocellExecRequest request,
        byte[]?             stdin,
        CancellationToken   cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCts.Token);

        await _execLock.WaitAsync(linkedCts.Token);
        try
        {
            nint sessionHandle;
            lock (_stateLock)
            {
                ObjectDisposedException.ThrowIf(_disposed || _sessionHandle == 0, this);
                sessionHandle    = _sessionHandle;
                _activeExecToken = linkedCts.Token;
            }

            nint abortHandle = _native.CreateAbortHandle(_runtimeHandle);
            try
            {
                using CancellationTokenRegistration reg = linkedCts.Token.Register(
                    () => _native.TriggerAbort(abortHandle));

                NanocellExecResult result = await Task.Run(
                    () => _native.Exec(_runtimeHandle, sessionHandle, request, stdin, abortHandle),
                    CancellationToken.None);
                if (result.NetworkBlockedCount > 0)
                {
                    _logger.LogWarning(
                        "沙箱出站网络请求被安全策略拦截：session={SessionKey}，count={Count}，targets={Targets}",
                        SessionKey,
                        result.NetworkBlockedCount,
                        string.Join(", ", result.NetworkBlockedTargets));
                }

                return result;
            }
            finally
            {
                lock (_stateLock)
                {
                    _activeExecToken = CancellationToken.None;
                }

                _native.DestroyAbortHandle(abortHandle);
            }
        }
        finally
        {
            _execLock.Release();
        }
    }

    /// <summary>向沙箱 VFS 写入文件。</summary>
    public void WriteFile(string path, ReadOnlySpan<byte> data, bool recursive = true)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _sessionHandle == 0, this);
            _native.VfsWrite(_sessionHandle, path, data, recursive);
        }
    }

    /// <summary>从沙箱 VFS 读取原始字节。</summary>
    public byte[] ReadFile(string path)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _sessionHandle == 0, this);
            return _native.VfsRead(_sessionHandle, path);
        }
    }

    /// <summary>从沙箱 VFS 指定偏移按字节上限分段读取。</summary>
    public byte[] ReadFileRange(string path, ulong offset, int maxLen)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _sessionHandle == 0, this);
            return _native.VfsReadRange(_sessionHandle, path, offset, maxLen);
        }
    }

    /// <summary>获取沙箱 VFS 元数据。</summary>
    public NanocellVfsStat Stat(string path)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _sessionHandle == 0, this);
            return _native.VfsStat(_sessionHandle, path);
        }
    }

    /// <summary>列出沙箱 VFS 目录。</summary>
    public NanocellVfsDirEntry[] ListDir(string path)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _sessionHandle == 0, this);
            return _native.VfsListDir(_sessionHandle, path);
        }
    }

    /// <summary>删除沙箱 VFS 路径。</summary>
    public void Remove(string path, bool recursive = false, bool force = false)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed || _sessionHandle == 0, this);
            _native.VfsRemove(_sessionHandle, path, recursive, force);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        // 立即注销回调表项、触发会话取消并调用 Rust 会话级 abort_all，使在途脚本与宿主回调快速中止。
        nint dispatcherId;
        nint activeSessionHandle;
        lock (_stateLock)
        {
            dispatcherId        = _dispatcherId;
            _dispatcherId       = 0;
            activeSessionHandle = _sessionHandle;
        }

        NanocellNative.UnregisterDispatcher(dispatcherId);
        try
        {
            _sessionCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放时忽略。
        }

        if (activeSessionHandle != 0)
            _native.AbortAll(activeSessionHandle);

        // 等待在途执行收到中断信号并退出后再销毁 Rust 会话句柄；不释放 SemaphoreSlim 以避免并发等待者抛 ObjectDisposedException。
        _execLock.Wait();
        try
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
                if (_sessionHandle != 0)
                {
                    _native.ClearCallbacks(_sessionHandle);
                    _native.DestroySession(_sessionHandle);
                    _sessionHandle = 0;
                }
            }
        }
        finally
        {
            _execLock.Release();
            _sessionCts.Dispose();
        }
    }

    private NanocellHostToolReply DispatchPtcSync(string metaJson, byte[]? binaryInput, nint nativeCancelToken)
    {
        if (Volatile.Read(ref _disposeState) != 0 || _native.IsCancelRequested(nativeCancelToken))
            return NanocellHostToolReply.FromError("沙箱会话已关闭或调用已取消");

        NanocellPtcCallbackMeta? meta = JsonSerializer.Deserialize<NanocellPtcCallbackMeta>(metaJson);
        if (meta is null || string.IsNullOrWhiteSpace(meta.Tool))
            return NanocellHostToolReply.FromError("PTC 调用缺少工具名称");

        RegisteredAgentTool? tool;
        AgentToolInvocationContext? context;
        CancellationToken activeExecToken;
        lock (_stateLock)
        {
            if (_disposed)
                return NanocellHostToolReply.FromError("沙箱会话已关闭");
            _ptcTools.TryGetValue(meta.Tool, out tool);
            context         = _currentContext;
            activeExecToken = _activeExecToken;
        }

        if (tool is null)
            return NanocellHostToolReply.FromError($"工具 {meta.Tool} 未在当前会话启用");
        if (context is null)
            return NanocellHostToolReply.FromError("缺少当前对话轮调用上下文");

        using CancellationTokenSource cts = activeExecToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(activeExecToken)
            : new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            AgentToolResult result = RunWithNativeCancel(
                nativeCancelToken,
                cts,
                ct => tool.Definition.ExecuteAsync(context, meta.Args, ct));
            if (result.IsError)
                return NanocellHostToolReply.FromError(result.Text);

            // 若工具返回单一二进制媒体且未附长文本，优先走原生二进制零拷贝通道。
            if (result.Media.Count == 1 && result.Text.Length == 0)
            {
                AgentToolMedia m = result.Media[0];
                return NanocellHostToolReply.FromBinary(m.MediaType, m.Data);
            }

            if (result.Images.Count == 1 && result.Text.Length == 0)
            {
                AgentToolImage img = result.Images[0];
                return NanocellHostToolReply.FromBinary(img.MediaType, img.Data);
            }

            // 尝试将 JSON 文本直接作为结构化 JSON 返回给脚本，方便 TS/Py 访问字段。
            string trimmed = result.Text.Trim();
            if ((trimmed.StartsWith('{') && trimmed.EndsWith('}')) || (trimmed.StartsWith('[') && trimmed.EndsWith(']')))
            {
                try
                {
                    using JsonDocument _ = JsonDocument.Parse(trimmed);
                    return NanocellHostToolReply.FromJson(trimmed);
                }
                catch (JsonException)
                {
                    // 非合法 JSON 时按纯文本返回。
                }
            }

            return NanocellHostToolReply.FromText(result.Text);
        }
        catch (OperationCanceledException)
        {
            return NanocellHostToolReply.FromError($"工具 {meta.Tool} 执行已取消或超时");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "沙箱 PTC 调用宿主工具 {Tool} 失败", meta.Tool);
            return NanocellHostToolReply.FromError($"调用工具 {meta.Tool} 失败：{exception.Message}");
        }
    }

    private NanocellHostToolReply DispatchStagedSync(string invocationJson, nint nativeCancelToken)
    {
        if (Volatile.Read(ref _disposeState) != 0 || _native.IsCancelRequested(nativeCancelToken))
            return NanocellHostToolReply.FromError("沙箱会话已关闭或调用已取消");

        NanocellStagedInvocation? inv = JsonSerializer.Deserialize<NanocellStagedInvocation>(invocationJson);
        if (inv is null || string.IsNullOrWhiteSpace(inv.Tool))
            return NanocellHostToolReply.FromError("受控外部工具调用负载无效");

        CancellationToken activeExecToken;
        lock (_stateLock)
        {
            if (_disposed)
                return NanocellHostToolReply.FromError("沙箱会话已关闭");
            activeExecToken = _activeExecToken;
        }

        ulong clampedMs = Math.Clamp(inv.TimeoutMs == 0 ? 120_000UL : inv.TimeoutMs, 5_000UL, 120_000UL);
        using CancellationTokenSource cts = activeExecToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(activeExecToken)
            : new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(clampedMs));
        return RunWithNativeCancel(
            nativeCancelToken,
            cts,
            ct => _stagedTools.ExecuteAsync(inv, ct));
    }

    private T RunWithNativeCancel<T>(
        nint                             nativeCancelToken,
        CancellationTokenSource          cts,
        Func<CancellationToken, Task<T>> work)
    {
        if (_native.IsCancelRequested(nativeCancelToken))
            cts.Cancel();

        // 在同步 C 回调退出前必须同步等待监听任务结束，确保 nativeCancelToken 指针绝不越界悬垂。
        using ManualResetEventSlim finished = new(initialState: false);
        Task watcher = nativeCancelToken == 0 || cts.IsCancellationRequested
            ? Task.CompletedTask
            : Task.Run(() =>
            {
                while (!finished.Wait(CANCEL_POLL_INTERVAL_MS))
                {
                    if (_native.IsCancelRequested(nativeCancelToken))
                    {
                        try
                        {
                            cts.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // 释放期间忽略。
                        }

                        break;
                    }
                }
            });

        try
        {
            return work(cts.Token).GetAwaiter().GetResult();
        }
        finally
        {
            finished.Set();
            watcher.GetAwaiter().GetResult();
        }
    }
}

/// <summary>当前对话轮次绑定到沙箱会话的上下文快照。</summary>
internal sealed class TurnSandboxBinding
{
    public required GeminiSessionKey                       SessionKey          { get; init; }
    public required AgentToolInvocationContext             InvocationContext   { get; init; }
    public required IReadOnlyList<RegisteredAgentTool>     ActiveTools         { get; init; }
    public required IReadOnlyList<GeminiIncomingAttachment> IncomingAttachments { get; init; }
}

/// <summary>供 Web 面板展示的沙箱运行环境就绪状态。</summary>
public sealed class SandboxAvailabilityStatus
{
    /// <summary>是否开启沙箱。</summary>
    public bool Enabled { get; init; }

    /// <summary>是否已发现 <c>nanocell_ffi</c> 原生动态库。</summary>
    public bool NativeLibraryFound { get; init; }

    /// <summary>是否已发现 L2 Bash <c>wasm/</c> 工具箱资产。</summary>
    public bool WasmAssetsFound { get; init; }

    /// <summary>当前活跃的沙箱会话数。</summary>
    public int ActiveSessions { get; init; }

    /// <summary>最近一次初始化失败原因（正常时为 null）。</summary>
    public string? LastError { get; init; }

    /// <summary>已加载原生库的 crate 版本号（尚未加载时为 null）。</summary>
    public string? NativeVersion { get; init; }

    /// <summary>已加载原生库的编译目标三元组（尚未加载时为 null）。</summary>
    public string? NativeTarget { get; init; }

    /// <summary>已加载原生库的构建配置（尚未加载时为 null）。</summary>
    public string? NativeBuildProfile { get; init; }

    /// <summary>已加载原生库的 Git 提交哈希（可选）。</summary>
    public string? NativeGitSha { get; init; }
}
