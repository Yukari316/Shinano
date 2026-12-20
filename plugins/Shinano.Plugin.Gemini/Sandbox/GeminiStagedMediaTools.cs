using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using Shinano.Framework.Plugins;

namespace Shinano.Plugin.Gemini.Sandbox;

/// <summary>
/// Gemini 受控外部重型工具桥接集合：通过 <c>nanocell</c> 的 <c>StagedToolRegistry</c> 安全机制，
/// 由 Rust 侧负责校验 VFS 权限、导出输入到随机临时目录并重写参数路径，本类只接受隔离暂存路径，
/// 严格以参数数组调用宿主 <c>ffprobe</c>、<c>ffmpeg</c>（强制 <c>-protocol_whitelist file</c>）与
/// 无头浏览器 <see cref="IPluginBrowser" />（拦截外部网络请求），绝不向沙箱暴露宿主真实路径或原始 CLI 注入面。
/// </summary>
public sealed partial class GeminiStagedMediaTools
{
    /// <summary>探测音视频/图片元数据的受控工具名。</summary>
    public const string TOOL_MEDIA_PROBE = "media_probe";

    /// <summary>转码/剪辑/帧序列合成 GIF 与视频的受控工具名。</summary>
    public const string TOOL_MEDIA_TRANSCODE = "media_transcode";

    /// <summary>将 SVG 或 HTML 渲染为单帧 PNG 或多帧序列的受控工具名。</summary>
    public const string TOOL_RENDER_SVG_OR_HTML = "render_svg_or_html";

    private const int  DEFAULT_PROCESS_TIMEOUT_SEC = 90;
    private const int  MAX_RENDER_FRAMES           = 120;
    private const int  MIN_RENDER_DIM              = 64;
    private const int  MAX_RENDER_DIM              = 2048;
    private const long MAX_RENDER_SOURCE_BYTES     = 2L * 1024 * 1024;
    private const int  MAX_PROBE_STDOUT_BYTES      = 2 * 1024 * 1024;
    private const int  MAX_TRANSCODE_STDOUT_BYTES  = 64 * 1024;
    private const int  MAX_PROCESS_STDERR_BYTES    = 32 * 1024;

    // 仅允许单一媒体容器与图像帧序列解复用器，禁止 hls/dash/concat/sdp/rtp/rtsp/pls 播放列表与外部协议引用。
    private const string ALLOWED_MEDIA_FORMATS =
        "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,flv,ogg,mp3,wav,flac,aac,amr,gif,image2,png_pipe,jpeg_pipe,webp_pipe,bmp_pipe,mjpeg,mpeg,mpegts,asf,aiff,au,caf,opus";

    private const string RENDER_STRICT_CSP =
        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; font-src data:; connect-src 'none'; frame-src 'none'; child-src 'none'; worker-src 'none'; object-src 'none'; base-uri 'none'";

    private readonly IPluginTools?                    _tools;
    private readonly IPluginBrowser?                  _browser;
    private readonly ILogger<GeminiStagedMediaTools>  _logger;

    /// <summary>创建受控外部重型工具集合。</summary>
    public GeminiStagedMediaTools(IPluginInitializationContext context, ILogger<GeminiStagedMediaTools> logger)
        : this(context.Tools, context.Browser, logger)
    {
    }

    /// <summary>创建可注入宿主能力的受控外部重型工具集合（供单元测试使用）。</summary>
    internal GeminiStagedMediaTools(
        IPluginTools?                   tools,
        IPluginBrowser?                 browser,
        ILogger<GeminiStagedMediaTools> logger)
    {
        _tools   = tools;
        _browser = browser;
        _logger  = logger;
    }

    /// <summary>返回向每个 <c>nanocell</c> 沙箱会话注册的全部受控外部工具规格。</summary>
    public IReadOnlyList<NanocellStagedToolSpec> GetSpecs() =>
        [
            BuildMediaProbeSpec(),
            BuildMediaTranscodeSpec(),
            BuildRenderSvgOrHtmlSpec()
        ];

    /// <summary>执行一次由 <c>nanocell</c> 暂存目录隔离后的外部重型工具调用。</summary>
    public async Task<NanocellHostToolReply> ExecuteAsync(NanocellStagedInvocation invocation, CancellationToken cancellationToken)
    {
        try
        {
            return invocation.Tool switch
            {
                TOOL_MEDIA_PROBE        => await ExecuteMediaProbeAsync(invocation, cancellationToken),
                TOOL_MEDIA_TRANSCODE    => await ExecuteMediaTranscodeAsync(invocation, cancellationToken),
                TOOL_RENDER_SVG_OR_HTML => await ExecuteRenderSvgOrHtmlAsync(invocation, cancellationToken),
                _                       => NanocellHostToolReply.FromError($"未知的受控外部工具：{invocation.Tool}")
            };
        }
        catch (OperationCanceledException)
        {
            return NanocellHostToolReply.FromError($"受控外部工具 {invocation.Tool} 执行被取消或超时");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "受控外部工具 {Tool} 执行失败", invocation.Tool);
            return NanocellHostToolReply.FromError($"受控外部工具 {invocation.Tool} 执行失败：{exception.Message}");
        }
    }

    private async Task<NanocellHostToolReply> ExecuteMediaProbeAsync(NanocellStagedInvocation inv, CancellationToken ct)
    {
        if (_tools is null)
            return NanocellHostToolReply.FromError("当前环境未提供 ffmpeg/ffprobe 能力");

        string inputPath = AgentToolArgReader.ReadString(inv.StagedArgs, "inputPath");
        if (!IsInsideStageRoot(inputPath, inv.StagingDir) || !File.Exists(inputPath))
            return NanocellHostToolReply.FromError("inputPath 缺失或未指向有效的暂存输入文件");

        string ffmpegDir = await _tools.FfmpegDirectoryAsync(ct);
        string ffprobeExe = ResolveExecutable(ffmpegDir, "ffprobe");
        string[] args =
        [
            "-nostdin",
            "-v", "error",
            "-protocol_whitelist", "file",
            "-format_whitelist", ALLOWED_MEDIA_FORMATS,
            "-print_format", "json",
            "-show_format",
            "-show_streams",
            inputPath
        ];

        (int exitCode, string stdout, string stderr) = await RunProcessAsync(
            ffprobeExe,
            args,
            inv.StagingDir,
            inv.TimeoutMs,
            MAX_PROBE_STDOUT_BYTES,
            ct);
        if (exitCode != 0)
            return NanocellHostToolReply.FromError($"ffprobe 退出码 {exitCode}：{TrimText(stderr)}");

        // 直接返回 ffprobe JSON 供沙箱脚本结构化读取。
        return NanocellHostToolReply.FromJson(string.IsNullOrWhiteSpace(stdout) ? "{}" : stdout);
    }

    private async Task<NanocellHostToolReply> ExecuteMediaTranscodeAsync(NanocellStagedInvocation inv, CancellationToken ct)
    {
        if (_tools is null)
            return NanocellHostToolReply.FromError("当前环境未提供 ffmpeg 能力");

        string inputPath = AgentToolArgReader.ReadString(inv.StagedArgs, "inputPath");
        string inputDir = AgentToolArgReader.ReadString(inv.StagedArgs, "inputDir");
        string outputPath = AgentToolArgReader.ReadString(inv.StagedArgs, "outputPath");

        if (!IsInsideStageRoot(outputPath, inv.StagingDir))
            return NanocellHostToolReply.FromError("outputPath 缺失或越出暂存目录");

        bool hasInputFile = inputPath.Length > 0;
        bool hasInputDir = inputDir.Length > 0;
        if (!hasInputFile && !hasInputDir)
            return NanocellHostToolReply.FromError("必须提供 inputPath 或 inputDir 之一");
        if (hasInputFile && (!IsInsideStageRoot(inputPath, inv.StagingDir) || !File.Exists(inputPath)))
            return NanocellHostToolReply.FromError("inputPath 未指向有效的暂存文件");
        if (hasInputDir && (!IsInsideStageRoot(inputDir, inv.StagingDir) || !Directory.Exists(inputDir)))
            return NanocellHostToolReply.FromError("inputDir 未指向有效的暂存目录");

        string? outParent = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outParent))
            Directory.CreateDirectory(outParent);

        string ffmpegDir = await _tools.FfmpegDirectoryAsync(ct);
        string ffmpegExe = ResolveExecutable(ffmpegDir, "ffmpeg");
        string outputExt = Path.GetExtension(outputPath).ToLowerInvariant();
        bool isGif = outputExt == ".gif";
        double? fps = AgentToolArgReader.TryReadDouble(inv.StagedArgs, "fps");
        int? width = AgentToolArgReader.TryReadInt(inv.StagedArgs, "width");
        int? height = AgentToolArgReader.TryReadInt(inv.StagedArgs, "height");
        double? startSec = AgentToolArgReader.TryReadDouble(inv.StagedArgs, "startSeconds");
        double? durationSec = AgentToolArgReader.TryReadDouble(inv.StagedArgs, "durationSeconds");
        bool audioOnly = AgentToolArgReader.ReadBool(inv.StagedArgs, "audioOnly", defaultValue: false);
        int? audioBitrateKbps = AgentToolArgReader.TryReadInt(inv.StagedArgs, "audioBitrateKbps");
        int? loop = AgentToolArgReader.TryReadInt(inv.StagedArgs, "loop");
        bool gifPalette = AgentToolArgReader.ReadBool(inv.StagedArgs, "gifPalette", defaultValue: true);

        List<string> args =
        [
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
            "-protocol_whitelist", "file",
            "-format_whitelist", ALLOWED_MEDIA_FORMATS,
            "-y"
        ];

        if (startSec is { } ss && ss > 0)
        {
            args.Add("-ss");
            args.Add(Math.Clamp(ss, 0, 86400).ToString("0.###", CultureInfo.InvariantCulture));
        }

        if (hasInputDir)
        {
            string pattern = AgentToolArgReader.ReadString(inv.StagedArgs, "framePattern");
            if (pattern.Length == 0)
                pattern = "frame_%03d.png";
            if (!SafeFramePatternRegex().IsMatch(pattern))
                return NanocellHostToolReply.FromError($"framePattern 包含非法字符：{pattern}");

            double inputFps = Math.Clamp(fps ?? (isGif ? 12.0 : 24.0), 1.0, 60.0);
            args.Add("-framerate");
            args.Add(inputFps.ToString("0.###", CultureInfo.InvariantCulture));
            args.Add("-i");
            args.Add(Path.Combine(inputDir, pattern));
        }
        else
        {
            args.Add("-i");
            args.Add(inputPath);
        }

        if (durationSec is { } dur && dur > 0)
        {
            args.Add("-t");
            args.Add(Math.Clamp(dur, 0.1, 300.0).ToString("0.###", CultureInfo.InvariantCulture));
        }

        if (audioOnly)
        {
            args.Add("-vn");
            if (audioBitrateKbps is { } kbps)
            {
                args.Add("-b:a");
                args.Add(string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(kbps, 32, 320)}k"));
            }
        }
        else if (isGif)
        {
            List<string> filterParts = [];
            if (fps is { } outFps)
                filterParts.Add(string.Create(CultureInfo.InvariantCulture, $"fps={Math.Clamp(outFps, 1.0, 30.0):0.###}"));
            if (width is > 0 || height is > 0)
            {
                int w = width is > 0 ? Math.Clamp(width.Value, 16, 2048) : -1;
                int h = height is > 0 ? Math.Clamp(height.Value, 16, 2048) : -1;
                filterParts.Add(string.Create(CultureInfo.InvariantCulture, $"scale={w}:{h}:flags=lanczos"));
            }

            if (gifPalette)
            {
                string baseChain = filterParts.Count > 0 ? string.Join(",", filterParts) + "," : string.Empty;
                args.Add("-vf");
                args.Add($"{baseChain}split[s0][s1];[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer");
            }
            else if (filterParts.Count > 0)
            {
                args.Add("-vf");
                args.Add(string.Join(",", filterParts));
            }

            args.Add("-loop");
            args.Add((loop ?? 0).ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            List<string> vfParts = [];
            if (fps is { } outFps)
                vfParts.Add(string.Create(CultureInfo.InvariantCulture, $"fps={Math.Clamp(outFps, 1.0, 60.0):0.###}"));
            if (width is > 0 || height is > 0)
            {
                int w = width is > 0 ? Math.Clamp(width.Value, 16, 2048) : -2;
                int h = height is > 0 ? Math.Clamp(height.Value, 16, 2048) : -2;
                vfParts.Add(string.Create(CultureInfo.InvariantCulture, $"scale={w}:{h}"));
            }

            if (vfParts.Count > 0)
            {
                args.Add("-vf");
                args.Add(string.Join(",", vfParts));
            }

            if (audioBitrateKbps is { } kbps)
            {
                args.Add("-b:a");
                args.Add(string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(kbps, 32, 320)}k"));
            }
        }

        args.Add(outputPath);

        (int exitCode, _, string stderr) = await RunProcessAsync(
            ffmpegExe,
            args,
            inv.StagingDir,
            inv.TimeoutMs,
            MAX_TRANSCODE_STDOUT_BYTES,
            ct);
        if (exitCode != 0 || !File.Exists(outputPath))
            return NanocellHostToolReply.FromError($"ffmpeg 失败（exit={exitCode}）：{TrimText(stderr)}");

        FileInfo info = new(outputPath);
        string vfsOut = FindOriginalVfsOutput(inv, outputPath);
        return NanocellHostToolReply.FromJson(
            JsonSerializer.Serialize(
                new
                {
                    outputPath = vfsOut,
                    bytes      = info.Length
                }));
    }

    private async Task<NanocellHostToolReply> ExecuteRenderSvgOrHtmlAsync(NanocellStagedInvocation inv, CancellationToken ct)
    {
        if (_browser is null)
            return NanocellHostToolReply.FromError("当前环境未提供无头浏览器渲染能力");

        string inputPath = AgentToolArgReader.ReadString(inv.StagedArgs, "inputPath");
        string outputPath = AgentToolArgReader.ReadString(inv.StagedArgs, "outputPath");
        string outputDir = AgentToolArgReader.ReadString(inv.StagedArgs, "outputDir");

        if (!IsInsideStageRoot(inputPath, inv.StagingDir) || !File.Exists(inputPath))
            return NanocellHostToolReply.FromError("inputPath 缺失或未指向有效的 SVG/HTML 文件");
        if (outputPath.Length == 0 && outputDir.Length == 0)
            return NanocellHostToolReply.FromError("必须提供 outputPath（单帧）或 outputDir（多帧序列）");
        if (outputPath.Length > 0 && !IsInsideStageRoot(outputPath, inv.StagingDir))
            return NanocellHostToolReply.FromError("outputPath 越出暂存目录");
        if (outputDir.Length > 0 && !IsInsideStageRoot(outputDir, inv.StagingDir))
            return NanocellHostToolReply.FromError("outputDir 越出暂存目录");

        long inputSize = new FileInfo(inputPath).Length;
        if (inputSize > MAX_RENDER_SOURCE_BYTES)
            return NanocellHostToolReply.FromError($"待渲染 SVG/HTML 文件体积（{inputSize} 字节）超过上限（2 MiB）");

        int width = Math.Clamp(AgentToolArgReader.TryReadInt(inv.StagedArgs, "width") ?? 800, MIN_RENDER_DIM, MAX_RENDER_DIM);
        int height = Math.Clamp(AgentToolArgReader.TryReadInt(inv.StagedArgs, "height") ?? 600, MIN_RENDER_DIM, MAX_RENDER_DIM);
        double dpr = Math.Clamp(AgentToolArgReader.TryReadDouble(inv.StagedArgs, "deviceScaleFactor") ?? 1.0, 1.0, 2.0);
        bool transparent = AgentToolArgReader.ReadBool(inv.StagedArgs, "transparent", defaultValue: false);
        int frames = Math.Clamp(AgentToolArgReader.TryReadInt(inv.StagedArgs, "frames") ?? 1, 1, MAX_RENDER_FRAMES);
        int frameDelayMs = Math.Clamp(AgentToolArgReader.TryReadInt(inv.StagedArgs, "frameDelayMs") ?? 80, 16, 1000);
        int waitMs = Math.Clamp(AgentToolArgReader.TryReadInt(inv.StagedArgs, "waitMs") ?? 100, 0, 5000);

        string source = await File.ReadAllTextAsync(inputPath, ct);
        bool isSvg = inputPath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
                     || source.TrimStart().StartsWith("<svg", StringComparison.OrdinalIgnoreCase);
        string html = isSvg ? WrapSvgInHtml(source, width, height, transparent) : InjectStrictCsp(source);

        // 使用宿主无痕离网渲染通道：每次独立无痕上下文、停在 about:blank、网络层封死且叠加请求拦截与严格 CSP。
        return await _browser.RunOfflineRenderAsync(
            async page =>
            {
                await page.SetRequestInterceptionAsync(true).WaitAsync(ct);
                void OnRequest(object? sender, RequestEventArgs args) => _ = HandleOfflineRequestAsync(args);
                page.Request += OnRequest;
                try
                {
                    await page.SetViewportAsync(
                        new ViewPortOptions
                        {
                            Width             = width,
                            Height            = height,
                            DeviceScaleFactor = dpr
                        }).WaitAsync(ct);
                    await page.SetContentAsync(
                        html,
                        new SetContentOptions
                        {
                            WaitUntil = [WaitUntilNavigation.Load]
                        }).WaitAsync(ct);

                    if (waitMs > 0)
                        await Task.Delay(waitMs, ct);

                    if (outputDir.Length > 0 && frames > 1)
                    {
                        Directory.CreateDirectory(outputDir);
                        List<string> writtenNames = new(frames);
                        for (int i = 0; i < frames; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            bool handledByHook = await page.EvaluateFunctionAsync<bool>(
                                "(idx, total) => { if (typeof window.__shinanoRenderFrame === 'function') { window.__shinanoRenderFrame(idx, total); return true; } return false; }",
                                i,
                                frames).WaitAsync(ct);
                            if (!handledByHook && i > 0)
                                await Task.Delay(frameDelayMs, ct);

                            string fileName = string.Create(CultureInfo.InvariantCulture, $"frame_{i + 1:D3}.png");
                            string frameFile = Path.Combine(outputDir, fileName);
                            await page.ScreenshotAsync(
                                frameFile,
                                new ScreenshotOptions
                                {
                                    Type           = ScreenshotType.Png,
                                    OmitBackground = transparent
                                }).WaitAsync(ct);
                            writtenNames.Add(fileName);
                        }

                        string vfsOutDir = FindOriginalVfsOutput(inv, outputDir);
                        return NanocellHostToolReply.FromJson(
                            JsonSerializer.Serialize(
                                new
                                {
                                    outputDir    = vfsOutDir,
                                    frameCount   = writtenNames.Count,
                                    framePattern = "frame_%03d.png",
                                    width,
                                    height
                                }));
                    }

                    string singleTarget = outputPath.Length > 0
                        ? outputPath
                        : Path.Combine(outputDir, "frame_001.png");
                    string? parentDir = Path.GetDirectoryName(singleTarget);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);

                    ScreenshotType screenshotType = singleTarget.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                        ? ScreenshotType.Webp
                        : singleTarget.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || singleTarget.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                            ? ScreenshotType.Jpeg
                            : ScreenshotType.Png;

                    await page.ScreenshotAsync(
                        singleTarget,
                        new ScreenshotOptions
                        {
                            Type           = screenshotType,
                            OmitBackground = transparent && screenshotType != ScreenshotType.Jpeg
                        }).WaitAsync(ct);

                    FileInfo renderedInfo = new(singleTarget);
                    string vfsSingle = outputPath.Length > 0
                        ? FindOriginalVfsOutput(inv, outputPath)
                        : $"{FindOriginalVfsOutput(inv, outputDir).TrimEnd('/')}/frame_001.png";
                    return NanocellHostToolReply.FromJson(
                        JsonSerializer.Serialize(
                            new
                            {
                                outputPath = vfsSingle,
                                bytes      = renderedInfo.Length,
                                width,
                                height
                            }));
                }
                finally
                {
                    page.Request -= OnRequest;
                }
            },
            ct);
    }

    private static async Task HandleOfflineRequestAsync(RequestEventArgs args)
    {
        string url = args.Request.Url ?? string.Empty;
        bool allow = url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                     || url.Equals("about:blank", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (allow)
                await args.Request.ContinueAsync();
            else
                await args.Request.AbortAsync();
        }
        catch
        {
            // 页面关闭时忽略拦截回调异常。
        }
    }

    private static string FindOriginalVfsOutput(NanocellStagedInvocation inv, string stagedTarget)
    {
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (KeyValuePair<string, string> pair in inv.OutputMappings)
        {
            if (string.Equals(pair.Value, stagedTarget, cmp))
                return pair.Key;
        }

        return Path.GetFileName(stagedTarget);
    }

    private static string WrapSvgInHtml(string svg, int width, int height, bool transparent)
    {
        string bg = transparent ? "transparent" : "#ffffff";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"<!doctype html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"{RENDER_STRICT_CSP}\"><style>html,body{{margin:0;padding:0;width:{width}px;height:{height}px;overflow:hidden;background:{bg};display:flex;align-items:center;justify-content:center;font-family:'Noto Sans SC','Microsoft YaHei','PingFang SC',sans-serif;}}svg{{max-width:100%;max-height:100%;}}</style></head><body>{svg}</body></html>");
    }

    private static string InjectStrictCsp(string html)
    {
        string meta = $"<meta http-equiv=\"Content-Security-Policy\" content=\"{RENDER_STRICT_CSP}\">";
        Match headMatch = HeadOpenTagRegex().Match(html);
        if (headMatch.Success)
            return html.Insert(headMatch.Index + headMatch.Length, meta);

        Match htmlMatch = HtmlOpenTagRegex().Match(html);
        if (htmlMatch.Success)
            return html.Insert(htmlMatch.Index + htmlMatch.Length, $"<head>{meta}</head>");

        return $"<!doctype html><html><head><meta charset=\"utf-8\">{meta}</head><body>{html}</body></html>";
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string                executable,
        IReadOnlyList<string> args,
        string                workingDir,
        ulong                 timeoutMs,
        int                   maxStdoutBytes,
        CancellationToken     ct)
    {
        ProcessStartInfo psi = new()
        {
            FileName               = executable,
            WorkingDirectory       = workingDir,
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using Process process = new() { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"无法启动外部程序：{Path.GetFileName(executable)}");

        int effectiveTimeoutMs = (int)Math.Clamp(
            timeoutMs == 0 ? (ulong)(DEFAULT_PROCESS_TIMEOUT_SEC * 1000) : timeoutMs,
            5_000UL,
            120_000UL);
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(effectiveTimeoutMs));

        Task<string> stdoutTask = ReadStreamBoundedAsync(process.StandardOutput.BaseStream, maxStdoutBytes, timeoutCts.Token);
        Task<string> stderrTask = ReadStreamBoundedAsync(process.StandardError.BaseStream, MAX_PROCESS_STDERR_BYTES, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3_000);
            }
            catch
            {
                // 进程可能已自行退出。
            }

            await DrainQuietlyAsync(stdoutTask, stderrTask);
            throw;
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        return (process.ExitCode, stdout, stderr);
    }

    private static async Task<string> ReadStreamBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using MemoryStream captured = new();
        byte[] buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            int remaining = maxBytes - (int)captured.Length;
            if (remaining > 0)
                captured.Write(buffer, 0, Math.Min(remaining, read));
        }

        return Encoding.UTF8.GetString(captured.GetBuffer(), 0, (int)captured.Length);
    }

    private static async Task DrainQuietlyAsync(Task stdoutTask, Task stderrTask)
    {
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 进程被杀后读取流被取消或关闭属于预期，统一观察避免 UnobservedTaskException。
        }
    }

    private static string ResolveExecutable(string directory, string baseName) =>
        Path.Combine(directory, OperatingSystem.IsWindows() ? $"{baseName}.exe" : baseName);

    private static bool IsInsideStageRoot(string path, string stageRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(stageRoot))
            return false;

        string fullPath = Path.GetFullPath(path);
        string fullRoot = Path.GetFullPath(stageRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullPath.StartsWith(fullRoot, cmp) || string.Equals(fullPath + Path.DirectorySeparatorChar, fullRoot, cmp);
    }

    private static NanocellStagedToolSpec BuildMediaProbeSpec() =>
        new()
        {
            Name             = TOOL_MEDIA_PROBE,
            Description      = "读取沙箱 VFS 中音频/视频/图片文件的媒体元数据（时长、分辨率、编码、码率等，基于 ffprobe）",
            ParametersSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["inputPath"] = new JsonObject
                    {
                        ["type"]        = "string",
                        ["description"] = "沙箱 VFS 中的输入文件路径，例如 /inbox/clip.mp4"
                    }
                },
                ["required"] = new JsonArray("inputPath")
            },
            PathFields =
            [
                new NanocellStagedPathField { Field = "inputPath", Role = "inputFile", Required = true }
            ]
        };

    private static NanocellStagedToolSpec BuildMediaTranscodeSpec() =>
        new()
        {
            Name             = TOOL_MEDIA_TRANSCODE,
            Description      = "在受控暂存目录中调用 ffmpeg 进行音视频转码、裁剪、抽音频，或将帧图片序列合成为高质量 GIF/MP4",
            ParametersSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["inputPath"]        = new JsonObject { ["type"] = "string", ["description"] = "单文件输入路径（与 inputDir 二选一）" },
                    ["inputDir"]         = new JsonObject { ["type"] = "string", ["description"] = "图片帧序列目录路径（与 inputPath 二选一）" },
                    ["framePattern"]     = new JsonObject { ["type"] = "string", ["description"] = "帧文件名模板，默认 frame_%03d.png" },
                    ["outputPath"]       = new JsonObject { ["type"] = "string", ["description"] = "输出文件路径，如 /work/out.gif 或 /work/out.mp3" },
                    ["fps"]              = new JsonObject { ["type"] = "number", ["description"] = "帧率（1-60）" },
                    ["width"]            = new JsonObject { ["type"] = "integer", ["description"] = "缩放目标宽度（像素）" },
                    ["height"]           = new JsonObject { ["type"] = "integer", ["description"] = "缩放目标高度（像素）" },
                    ["startSeconds"]     = new JsonObject { ["type"] = "number", ["description"] = "裁剪起始秒数" },
                    ["durationSeconds"]  = new JsonObject { ["type"] = "number", ["description"] = "裁剪时长秒数" },
                    ["audioOnly"]        = new JsonObject { ["type"] = "boolean", ["description"] = "仅导出音频轨" },
                    ["audioBitrateKbps"] = new JsonObject { ["type"] = "integer", ["description"] = "音频比特率 kbps（32-320）" },
                    ["loop"]             = new JsonObject { ["type"] = "integer", ["description"] = "GIF 循环次数（0 表示无限循环）" },
                    ["gifPalette"]       = new JsonObject { ["type"] = "boolean", ["description"] = "GIF 调色板优化（默认 true）" }
                },
                ["required"] = new JsonArray("outputPath")
            },
            PathFields =
            [
                new NanocellStagedPathField { Field = "inputPath", Role = "inputFile", Required = false },
                new NanocellStagedPathField { Field = "inputDir", Role = "inputDir", Required = false },
                new NanocellStagedPathField { Field = "outputPath", Role = "outputFile", Required = true }
            ]
        };

    private static NanocellStagedToolSpec BuildRenderSvgOrHtmlSpec() =>
        new()
        {
            Name             = TOOL_RENDER_SVG_OR_HTML,
            Description      = "在离线隔离的无头浏览器中将 SVG 或 HTML 渲染为 PNG/WebP 图片，或逐帧输出 PNG 序列供 media_transcode 合成 GIF（支持 window.__shinanoRenderFrame(frameIndex, totalFrames) 钩子）",
            ParametersSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["inputPath"]         = new JsonObject { ["type"] = "string", ["description"] = "沙箱 VFS 中的 .svg 或 .html 文件路径" },
                    ["outputPath"]        = new JsonObject { ["type"] = "string", ["description"] = "单帧输出图片路径（如 /work/out.png）" },
                    ["outputDir"]         = new JsonObject { ["type"] = "string", ["description"] = "多帧输出目录路径（如 /work/frames，输出 frame_001.png...）" },
                    ["width"]             = new JsonObject { ["type"] = "integer", ["description"] = "视口宽度（64-2048，默认 800）" },
                    ["height"]            = new JsonObject { ["type"] = "integer", ["description"] = "视口高度（64-2048，默认 600）" },
                    ["deviceScaleFactor"] = new JsonObject { ["type"] = "number", ["description"] = "像素倍率（1.0-2.0，默认 1.0）" },
                    ["transparent"]       = new JsonObject { ["type"] = "boolean", ["description"] = "是否透明背景（默认 false）" },
                    ["frames"]            = new JsonObject { ["type"] = "integer", ["description"] = "渲染帧数（1-120，>1 且提供 outputDir 时输出序列）" },
                    ["frameDelayMs"]      = new JsonObject { ["type"] = "integer", ["description"] = "未使用帧钩子时的帧间隔毫秒数（16-1000，默认 80）" },
                    ["waitMs"]            = new JsonObject { ["type"] = "integer", ["description"] = "初始渲染等待毫秒数（默认 100）" }
                },
                ["required"] = new JsonArray("inputPath")
            },
            PathFields =
            [
                new NanocellStagedPathField { Field = "inputPath", Role = "inputFile", Required = true },
                new NanocellStagedPathField { Field = "outputPath", Role = "outputFile", Required = false },
                new NanocellStagedPathField { Field = "outputDir", Role = "outputDir", Required = false }
            ]
        };

    private static string TrimText(string s)
    {
        string compact = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length > 400 ? compact[..400] + "…" : compact;
    }

    [GeneratedRegex("^[a-zA-Z0-9._%-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeFramePatternRegex();

    [GeneratedRegex(@"<head\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HeadOpenTagRegex();

    [GeneratedRegex(@"<html\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlOpenTagRegex();
}
