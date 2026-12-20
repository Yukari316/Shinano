using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Persistence;

namespace Shinano.Plugin.Gemini.Sandbox;

/// <summary>
/// Gemini 沙箱 Agent 工具集（注册到宿主 <see cref="IPluginAgentTools" />）：
/// <list type="bullet">
///   <item><c>gemini_sandbox_exec</c>：在当前会话专属的 <c>nanocell</c> 沙箱中执行 TypeScript / JavaScript / Python / Bash，
///   自动注入已启用的 PTC 工具与受控外部媒体工具（<c>media_probe</c>、<c>media_transcode</c>、<c>render_svg_or_html</c>）；</item>
///   <item><c>gemini_sandbox_files</c>：轻量读写、列出、查询与删除沙箱虚拟文件系统中的文件（<c>/work</c>、<c>/inbox</c>）。</item>
/// </list>
/// </summary>
public sealed class GeminiSandboxTools
{
    /// <summary>执行沙箱代码与命令的工具名。</summary>
    public const string TOOL_SANDBOX_EXEC = "gemini_sandbox_exec";

    /// <summary>操作沙箱虚拟文件系统的工具名。</summary>
    public const string TOOL_SANDBOX_FILES = "gemini_sandbox_files";

    private const int MAX_RETURN_OUTPUT_CHARS = 16_000;
    private const int MAX_READ_TEXT_BYTES     = 256 * 1024;
    private const int DEFAULT_PREVIEW_BYTES   = 4096;

    private readonly NanocellSessionManager _manager;

    /// <summary>创建沙箱工具集。</summary>
    public GeminiSandboxTools(NanocellSessionManager manager) => _manager = manager;

    /// <summary>构造全部沙箱工具定义列表。</summary>
    public IReadOnlyList<AgentToolDefinition> CreateDefinitions() =>
        [
            new AgentToolDefinition
            {
                Name               = TOOL_SANDBOX_EXEC,
                DisplayName        = "沙箱代码与命令执行（PTC）",
                Description        = "在当前对话专属的隔离沙箱（nanocell）中运行 TypeScript(ts)、JavaScript(js)、Python(py) 或 Bash(bash) 脚本，适合多步任务编排、数据处理、生成 SVG/HTML 并调用内置受控工具（render_svg_or_html、media_transcode、media_probe）与所有已启用 PTC 工具（如 gemini_send_message、gemini_tts_synthesize、gemini_fetch_chat_media 等）。普通闲聊或简单问答无需进入沙箱。",
                ParametersSchema   = BuildExecSchema(),
                IsReadOnly         = false,
                DefaultHostEnabled = true,
                AllowedSessions    = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync       = ExecuteSandboxAsync
            },
            new AgentToolDefinition
            {
                Name               = TOOL_SANDBOX_FILES,
                DisplayName        = "沙箱工作区文件操作",
                Description        = "查看、读取、写入或删除当前对话沙箱虚拟文件系统（/work 与 /inbox）中的文件与目录，也可获取沙箱内可用 PTC/外部工具的 TypeScript/Python 声明存根（action=stubs）。",
                ParametersSchema   = BuildFilesSchema(),
                IsReadOnly         = false,
                DefaultHostEnabled = true,
                AllowedSessions    = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync       = ExecuteFilesAsync
            }
        ];

    private async Task<AgentToolResult> ExecuteSandboxAsync(
        AgentToolInvocationContext context,
        JsonElement                arguments,
        CancellationToken          cancellationToken)
    {
        if (!_manager.IsEnabled)
            return AgentToolResult.Failure("沙箱功能当前未启用，请在管理面板中开启后再使用。");

        string code = AgentToolArgReader.ReadString(arguments, "code");
        if (code.Length == 0)
            return AgentToolResult.Failure("缺少必填参数 code（要执行的脚本或命令）");

        string tier = AgentToolArgReader.ReadString(arguments, "tier").ToLowerInvariant();
        if (tier.Length == 0)
            tier = "ts";
        if (tier is not ("ts" or "js" or "py" or "bash" or "l3"))
            return AgentToolResult.Failure($"不支持的执行层 tier：{tier}（可选值：ts、js、py、bash）");

        if (tier == "l3" && !_manager.CurrentSettings.EnableL3)
            return AgentToolResult.Failure("L3 微虚拟机层尚未开启，请改用 ts、py 或 bash。");

        TurnSandboxBinding? binding = _manager.TryGetTurnBinding(context.TurnId);
        if (binding is null)
            return AgentToolResult.Failure("当前对话轮未绑定沙箱上下文，无法启动沙箱。");

        ManagedSandboxSession session;
        try
        {
            session = _manager.GetOrCreateSession(
                binding.SessionKey,
                binding.ActiveTools,
                binding.IncomingAttachments,
                binding.InvocationContext);
        }
        catch (Exception exception)
        {
            return AgentToolResult.Failure($"启动沙箱失败：{exception.Message}");
        }

        GeminiSandboxSettingsRecord settings = _manager.CurrentSettings;
        int requestedTimeout = AgentToolArgReader.TryReadInt(arguments, "timeout_seconds", allowString: true) ?? settings.ExecTimeoutSeconds;
        int clampedTimeout = Math.Clamp(requestedTimeout, 1, Math.Clamp(settings.ExecTimeoutSeconds, 5, 600));
        string cwd = AgentToolArgReader.ReadString(arguments, "cwd");
        if (cwd.Length == 0) cwd = "/work";

        bool atomic = AgentToolArgReader.ReadBool(arguments, "atomic", defaultValue: false);
        string stdinText = AgentToolArgReader.ReadString(arguments, "stdin");
        byte[]? stdinBytes = stdinText.Length > 0 ? Encoding.UTF8.GetBytes(stdinText) : null;

        NanocellExecResult result;
        try
        {
            result = await session.ExecAsync(
                new NanocellExecRequest
                {
                    Code                  = code,
                    Tier                  = tier,
                    Cwd                   = cwd,
                    TimeoutMs             = (ulong)clampedTimeout * 1000UL,
                    MemoryLimitBytes      = (ulong)Math.Clamp(settings.MemoryLimitMb, 32, 2048) * 1024UL * 1024UL,
                    Atomic                = atomic,
                    RollbackOnNonZeroExit = atomic
                },
                stdinBytes,
                cancellationToken);
        }
        catch (Exception exception)
        {
            return AgentToolResult.Failure($"沙箱执行异常：{exception.Message}");
        }

        string[] workFiles = SafeListNames(session, "/work");
        string[] inboxFiles = SafeListNames(session, "/inbox");
        string summaryJson = JsonSerializer.Serialize(
            new
            {
                tier                  = result.Tier,
                exitCode              = result.ExitCode,
                durationMs            = Math.Round(result.DurationMs, 1),
                timedOut              = result.TimedOut,
                aborted               = result.Aborted,
                stdout                = Truncate(result.Stdout, MAX_RETURN_OUTPUT_CHARS),
                stderr                = Truncate(result.Stderr, MAX_RETURN_OUTPUT_CHARS),
                stdoutTruncated       = result.StdoutTruncated || result.Stdout.Length > MAX_RETURN_OUTPUT_CHARS,
                stderrTruncated       = result.StderrTruncated || result.Stderr.Length > MAX_RETURN_OUTPUT_CHARS,
                valueJson             = result.ValueJson is not null ? Truncate(result.ValueJson, MAX_RETURN_OUTPUT_CHARS) : null,
                error                 = result.Error,
                networkBlockedCount   = result.NetworkBlockedCount,
                networkBlockedTargets = result.NetworkBlockedTargets,
                networkBlockedNote    = result.NetworkBlockedCount > 0
                    ? "部分出站网络请求已被沙箱安全策略拦截，请勿重复请求被拦截地址。"
                    : null,
                workFiles,
                inboxFiles
            });

        return result.ExitCode == 0 && !result.TimedOut && !result.Aborted
            ? AgentToolResult.Success(summaryJson)
            : AgentToolResult.Failure(summaryJson);
    }

    private Task<AgentToolResult> ExecuteFilesAsync(
        AgentToolInvocationContext context,
        JsonElement                arguments,
        CancellationToken          cancellationToken)
    {
        if (!_manager.IsEnabled)
            return Task.FromResult(AgentToolResult.Failure("沙箱功能当前未启用。"));

        TurnSandboxBinding? binding = _manager.TryGetTurnBinding(context.TurnId);
        if (binding is null)
            return Task.FromResult(AgentToolResult.Failure("当前对话轮未绑定沙箱上下文。"));

        string action = AgentToolArgReader.ReadString(arguments, "action").ToLowerInvariant();
        if (action.Length == 0)
            return Task.FromResult(AgentToolResult.Failure("缺少必填参数 action（list、read、write、stat、delete、stubs）"));

        ManagedSandboxSession session;
        try
        {
            session = _manager.GetOrCreateSession(
                binding.SessionKey,
                binding.ActiveTools,
                binding.IncomingAttachments,
                binding.InvocationContext);
        }
        catch (Exception exception)
        {
            return Task.FromResult(AgentToolResult.Failure($"初始化沙箱工作区失败：{exception.Message}"));
        }

        try
        {
            switch (action)
            {
                case "stubs":
                {
                    string lang = AgentToolArgReader.ReadString(arguments, "lang").ToLowerInvariant();
                    if (lang != "py") lang = "ts";
                    string stubs = session.GenerateStubs(lang);
                    return Task.FromResult(AgentToolResult.Success(stubs));
                }

                case "list":
                {
                    string path = AgentToolArgReader.ReadString(arguments, "path");
                    if (path.Length == 0) path = "/work";
                    NanocellVfsDirEntry[] entries = session.ListDir(path);
                    return Task.FromResult(AgentToolResult.Success(JsonSerializer.Serialize(new { path, entries })));
                }

                case "stat":
                {
                    string path = AgentToolArgReader.ReadString(arguments, "path");
                    if (path.Length == 0) return Task.FromResult(AgentToolResult.Failure("缺少 path 参数"));
                    NanocellVfsStat st = session.Stat(path);
                    return Task.FromResult(AgentToolResult.Success(JsonSerializer.Serialize(new { path, stat = st })));
                }

                case "read":
                {
                    string path = AgentToolArgReader.ReadString(arguments, "path");
                    if (path.Length == 0) return Task.FromResult(AgentToolResult.Failure("缺少 path 参数"));
                    NanocellVfsStat st = session.Stat(path);
                    if (!string.Equals(st.Type, "file", StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult(AgentToolResult.Failure($"{path} 不是普通文件"));

                    long? rawOffset = AgentToolArgReader.TryReadInt64(arguments, "offset", allowString: true);
                    int? rawMaxBytes = AgentToolArgReader.TryReadInt(arguments, "max_bytes", allowString: true);
                    bool explicitRange = rawOffset is not null || rawMaxBytes is not null;
                    ulong offset = rawOffset is > 0 ? (ulong)rawOffset.Value : 0UL;

                    // 未显式指定范围且文件超过单次文本上限时，使用原生范围读只拉取前 4 KiB 预览，避免大文件整文件拷贝。
                    int readLimit = rawMaxBytes is not null
                        ? Math.Clamp(rawMaxBytes.Value, 1, MAX_READ_TEXT_BYTES)
                        : st.Size > MAX_READ_TEXT_BYTES
                            ? DEFAULT_PREVIEW_BYTES
                            : MAX_READ_TEXT_BYTES;

                    byte[] slice = session.ReadFileRange(path, offset, readLimit);
                    bool truncated = offset + (ulong)slice.Length < st.Size;
                    string decoded = DecodeUtf8Safe(slice, trimIncompleteTail: truncated);

                    if (!explicitRange && !truncated && offset == 0)
                        return Task.FromResult(AgentToolResult.Success(decoded));

                    return Task.FromResult(
                        AgentToolResult.Success(
                            JsonSerializer.Serialize(
                                new
                                {
                                    path,
                                    offset,
                                    bytesRead  = slice.Length,
                                    totalBytes = st.Size,
                                    truncated,
                                    content    = decoded
                                })));
                }

                case "write":
                {
                    string path = AgentToolArgReader.ReadString(arguments, "path");
                    if (path.Length == 0) return Task.FromResult(AgentToolResult.Failure("缺少 path 参数"));
                    string content = AgentToolArgReader.ReadString(arguments, "content", trim: false);
                    byte[] bytes = Encoding.UTF8.GetBytes(content);
                    session.WriteFile(path, bytes, recursive: true);
                    return Task.FromResult(
                        AgentToolResult.Success(
                            JsonSerializer.Serialize(new { path, bytes = bytes.Length, written = true })));
                }

                case "delete":
                {
                    string path = AgentToolArgReader.ReadString(arguments, "path");
                    if (path.Length == 0) return Task.FromResult(AgentToolResult.Failure("缺少 path 参数"));
                    bool recursive = AgentToolArgReader.ReadBool(arguments, "recursive", defaultValue: false);
                    session.Remove(path, recursive, force: true);
                    return Task.FromResult(AgentToolResult.Success(JsonSerializer.Serialize(new { path, deleted = true })));
                }

                default:
                    return Task.FromResult(AgentToolResult.Failure($"不支持的 action：{action}"));
            }
        }
        catch (Exception exception)
        {
            return Task.FromResult(AgentToolResult.Failure($"沙箱文件操作失败（{action}）：{exception.Message}"));
        }
    }

    private static string[] SafeListNames(ManagedSandboxSession session, string dir)
    {
        try
        {
            return [.. session.ListDir(dir).Select(e => e.Type == "dir" ? $"{e.Name}/" : e.Name).Take(64)];
        }
        catch
        {
            return [];
        }
    }

    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars] + "\n...[已截断]";

    private static string DecodeUtf8Safe(byte[] bytes, bool trimIncompleteTail)
    {
        int length = bytes.Length;
        if (trimIncompleteTail && length > 0)
        {
            // 按字节截断可能落在多字节 UTF-8 字符中间，向前最多回退 3 字节剥离残缺尾序列。
            int back = 0;
            while (back < 3 && back < length && (bytes[length - 1 - back] & 0xC0) == 0x80)
                back++;

            if (back < length)
            {
                byte lead = bytes[length - 1 - back];
                int expectedLen = lead switch
                {
                    >= 0xF0 => 4,
                    >= 0xE0 => 3,
                    >= 0xC0 => 2,
                    _       => 1
                };
                if (expectedLen > back + 1)
                    length -= back + 1;
            }
        }

        return Encoding.UTF8.GetString(bytes, 0, length);
    }

    private static JsonObject BuildExecSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["tier"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "执行层：ts（TypeScript，推荐用于 PTC 编排）、js（JavaScript）、py（Python 3）、bash（WASI 0.3 Brush Bash + curl/rg/jq/coreutils）。",
                    ["enum"]        = new JsonArray("ts", "js", "py", "bash")
                },
                ["code"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "待执行的源码或命令。在 ts/js 中可通过 globalThis.fs 读写 /work 与 /inbox，通过 await ptc.<工具名>(args) 调用全部 PTC 与受控外部工具（如 ptc.render_svg_or_html、ptc.media_transcode、ptc.media_probe、ptc.gemini_send_message 等）；在 py 中可直接 await <工具名>(**kwargs)；在 bash 中可直接作为命令名调用。"
                },
                ["cwd"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "工作目录，默认 /work。"
                },
                ["stdin"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "可选标准输入文本。"
                },
                ["timeout_seconds"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "单次执行超时秒数（不超过面板配置的上限）。"
                },
                ["atomic"] = new JsonObject
                {
                    ["type"]        = "boolean",
                    ["description"] = "为 true 时若执行失败自动回滚本次对 VFS 的修改，默认 false。"
                }
            },
            ["required"] = new JsonArray("code")
        };

    private static JsonObject BuildFilesSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "操作类型：list=列目录，read=读文本文件，write=写文本文件，stat=查文件信息，delete=删除，stubs=查看沙箱 PTC 与受控工具声明存根。",
                    ["enum"]        = new JsonArray("list", "read", "write", "stat", "delete", "stubs")
                },
                ["path"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "沙箱 VFS 路径，如 /work/demo.svg 或 /inbox。"
                },
                ["offset"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "action=read 时的起始字节偏移（可选，默认 0，支持大文件分段读取）。"
                },
                ["max_bytes"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "action=read 时的最大读取字节数（可选，上限 262144 字节）。"
                },
                ["content"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "action=write 时写入的 UTF-8 文本内容。"
                },
                ["lang"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "action=stubs 时的存根语言：ts 或 py。",
                    ["enum"]        = new JsonArray("ts", "py")
                },
                ["recursive"] = new JsonObject
                {
                    ["type"]        = "boolean",
                    ["description"] = "action=delete 时是否递归删除目录。"
                }
            },
            ["required"] = new JsonArray("action")
        };
}
