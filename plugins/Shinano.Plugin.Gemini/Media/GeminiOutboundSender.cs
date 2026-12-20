using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using Shinano.Framework.Rendering;
using Shinano.Plugin.Gemini.Chat;
using Shinano.Plugin.Gemini.Persistence;
using Shinano.Plugin.Gemini.Sandbox;
using Sora.Core.Types;
using Sora.Entities.Interfaces;
using Sora.Entities.Message;
using Sora.Entities.Segments;

namespace Shinano.Plugin.Gemini.Media;

/// <summary>
/// Gemini 富媒体出站发送器（注册为 <c>gemini_send_message</c> Agent 工具）：
/// 支持在单轮内按序组合发送纯文本、终末地 Markdown 长文卡片、图片/动图（含 GIF）、语音（单独语音条）与群/私聊文件。
/// 严格遵守 QQ / Milky 协议约束（语音与文件独立发送）、单轮防刷屏配额，并通过插件专属 RustFS bucket
/// （<c>gemini-artifacts</c>）生成预签名直链传递大体积媒体与文件，由定时任务自动回收过期临时对象。
/// </summary>
public sealed class GeminiOutboundSender
{
    /// <summary>结构化富媒体出站工具名。</summary>
    public const string TOOL_SEND_MESSAGE = "gemini_send_message";

    /// <summary>在 <c>plugin.json</c> 中声明的插件独立 RustFS bucket 用途名。</summary>
    public const string ARTIFACTS_BUCKET_PURPOSE = "gemini-artifacts";

    private const string BASE64_PREFIX            = "base64://";
    private const long   INLINE_BASE64_THRESHOLD  = 4L * 1024 * 1024;
    private static readonly TimeSpan ArtifactTtl  = TimeSpan.FromHours(1);

    private readonly IBotAccessor                         _bot;
    private readonly IPluginImages                        _images;
    private readonly IPluginBucket?                       _artifactsBucket;
    private readonly NanocellSessionManager               _sandbox;
    private readonly GeminiOutboundSettingsStore?         _settingsStore;
    private readonly TimeProvider                         _time;
    private readonly ILogger<GeminiOutboundSender>        _logger;
    private readonly ConcurrentDictionary<string, TurnOutboundState> _turns = new(StringComparer.Ordinal);

    /// <summary>创建富媒体出站发送器。</summary>
    public GeminiOutboundSender(
        IPluginInitializationContext  context,
        IBotAccessor                  bot,
        IPluginImages                 images,
        NanocellSessionManager        sandbox,
        GeminiOutboundSettingsStore   settingsStore,
        TimeProvider                  time,
        ILogger<GeminiOutboundSender> logger)
        : this(bot, images, context.Buckets.Get(ARTIFACTS_BUCKET_PURPOSE), sandbox, settingsStore, time, logger)
    {
    }

    /// <summary>创建可注入依赖的富媒体出站发送器（供单元测试使用）。</summary>
    internal GeminiOutboundSender(
        IBotAccessor                  bot,
        IPluginImages                 images,
        IPluginBucket?                artifactsBucket,
        NanocellSessionManager        sandbox,
        GeminiOutboundSettingsStore?  settingsStore,
        TimeProvider                  time,
        ILogger<GeminiOutboundSender> logger)
    {
        _bot             = bot;
        _images          = images;
        _artifactsBucket = artifactsBucket;
        _sandbox         = sandbox;
        _settingsStore   = settingsStore;
        _time            = time;
        _logger          = logger;
    }

    /// <summary>构造向宿主登记的 <c>gemini_send_message</c> 工具定义。</summary>
    public AgentToolDefinition CreateDefinition() =>
        new()
        {
            Name               = TOOL_SEND_MESSAGE,
            DisplayName        = "发送富媒体与结构化消息",
            Description        = "向当前群聊或好友私聊发送一条或多条结构化内容，支持纯文本（text）、终末地 Markdown 长文卡片（markdown_card）、沙箱生成的图片/GIF 动图（image）、语音消息（audio，独立发送）以及群/私聊文件（file，独立上传）。调用此工具发出最终内容后，若无补充文字可直接结束本轮回答。",
            ParametersSchema   = BuildSchema(),
            IsReadOnly         = false,
            DefaultHostEnabled = true,
            AllowedSessions    = AgentSessionKind.Group | AgentSessionKind.Private,
            ExecuteAsync       = ExecuteAsync
        };

    /// <summary>为本轮对话开启出站计数追踪，并在轮次结束时清理。</summary>
    public TurnOutboundScope BeginTurn(string turnId)
    {
        TurnOutboundState state = new();
        _turns[turnId] = state;
        return new TurnOutboundScope(this, turnId, state);
    }

    /// <summary>定时清理 <c>gemini-artifacts</c> 中超过 1 小时的临时出站对象。</summary>
    public async Task CleanupExpiredArtifactsAsync(CancellationToken cancellationToken)
    {
        if (_artifactsBucket is null)
            return;

        DateTimeOffset cutoff = _time.GetUtcNow() - ArtifactTtl;
        int deleted = 0;
        try
        {
            await foreach (PluginBucketObject obj in _artifactsBucket.ListAsync("outbound/", cancellationToken))
            {
                if (obj.LastModified >= cutoff)
                    continue;

                try
                {
                    await _artifactsBucket.DeleteObjectAsync(obj.Key, cancellationToken);
                    deleted++;
                }
                catch (Exception exception)
                {
                    _logger.LogDebug(exception, "清理过期出站临时对象 {Key} 失败", obj.Key);
                }
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(exception, "列举 gemini-artifacts 清理过期对象失败");
        }

        if (deleted > 0)
            _logger.LogInformation("已清理 {Count} 个过期 Gemini 出站临时文件", deleted);
    }

    /// <summary>执行一次富媒体出站工具调用。</summary>
    public async Task<AgentToolResult> ExecuteAsync(
        AgentToolInvocationContext context,
        JsonElement                arguments,
        CancellationToken          cancellationToken)
    {
        IBotApi? api = _bot.Api;
        if (api is null)
            return AgentToolResult.Failure("Bot API 当前不可用，无法发送消息");

        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("items", out JsonElement itemsEl)
            || itemsEl.ValueKind != JsonValueKind.Array)
        {
            return AgentToolResult.Failure("缺少必填数组参数 items");
        }

        JsonElement[] items = [.. itemsEl.EnumerateArray()];
        if (items.Length == 0)
            return AgentToolResult.Failure("items 数组不能为空");

        GeminiOutboundSettingsRecord settings = _settingsStore?.Current ?? new GeminiOutboundSettingsRecord();
        int maxMsgs = Math.Clamp(settings.MaxMessagesPerTurn, 1, 20);
        int maxFiles = Math.Clamp(settings.MaxFilesPerTurn, 1, 10);
        long maxFileBytes = (long)Math.Clamp(settings.MaxFileSizeMb, 1, 200) * 1024L * 1024L;

        TurnOutboundState? state;
        if (string.IsNullOrEmpty(context.TurnId))
        {
            // 未携带 TurnId 的孤立调用使用临时计数状态，绝不写入 _turns 避免字典永久泄漏。
            state = new TurnOutboundState();
        }
        else if (!_turns.TryGetValue(context.TurnId, out state))
        {
            return AgentToolResult.Failure("当前对话轮已结束，取消迟到的出站发送。");
        }

        List<object> sentReport = [];

        foreach (JsonElement item in items)
        {
            if (item.ValueKind != JsonValueKind.Object)
                return AgentToolResult.Failure(FormatPartialFailure("items 中的每个元素必须是对象", sentReport.Count));

            string type = AgentToolArgReader.ReadString(item, "type").ToLowerInvariant();
            if (type is not ("text" or "markdown_card" or "image" or "audio" or "file"))
            {
                string reason = type.Length == 0
                    ? "item 缺少 type 字段（text、markdown_card、image、audio、file）"
                    : $"不支持的出站类型：{type}";
                return AgentToolResult.Failure(FormatPartialFailure(reason, sentReport.Count));
            }

            bool isFile = type == "file";
            bool reserved = isFile
                ? state.TryConsumeFile(maxFiles, maxMsgs)
                : state.TryConsumeMessage(maxMsgs);
            if (!reserved)
            {
                string quotaError = isFile
                    ? $"已达到本轮发送配额上限（最多 {maxMsgs} 条消息 / {maxFiles} 个文件）"
                    : $"已达到本轮消息发送条数上限（最多 {maxMsgs} 条）";
                return AgentToolResult.Failure(FormatPartialFailure(quotaError, sentReport.Count));
            }

            (bool ok, string detail) outcome;
            try
            {
                outcome = type switch
                {
                    "text"          => await SendTextAsync(api, context, item, cancellationToken),
                    "markdown_card" => await SendMarkdownCardAsync(api, context, item, cancellationToken),
                    "image"         => await SendImageAsync(api, context, item, maxFileBytes, cancellationToken),
                    "audio"         => await SendAudioAsync(api, context, item, maxFileBytes, cancellationToken),
                    "file"          => await SendFileAsync(api, context, item, maxFileBytes, cancellationToken),
                    _               => (false, $"不支持的出站类型：{type}")
                };
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "发送富媒体出站项 {Type} 异常", type);
                outcome = (false, exception.Message);
            }

            if (!outcome.ok)
            {
                state.ReleaseQuota(isFile);
                return AgentToolResult.Failure(FormatPartialFailure($"发送 {type} 失败：{outcome.detail}", sentReport.Count));
            }

            state.MarkDelivered();
            sentReport.Add(new { type, status = "sent", detail = outcome.detail });
        }

        return AgentToolResult.Success(
            JsonSerializer.Serialize(
                new
                {
                    delivered = sentReport.Count,
                    items     = sentReport
                }));
    }

    private static string FormatPartialFailure(string reason, int alreadyDelivered) =>
        alreadyDelivered > 0
            ? $"{reason}（注意：本次调用前 {alreadyDelivered} 项已成功发出，请勿重复发送已发出的内容。）"
            : reason;

    private async Task<(bool Ok, string Detail)> SendTextAsync(
        IBotApi                    api,
        AgentToolInvocationContext context,
        JsonElement                item,
        CancellationToken          ct)
    {
        string text = AgentToolArgReader.ReadString(item, "text", trim: false);
        if (string.IsNullOrWhiteSpace(text))
            return (false, "text 内容不能为空");

        SendMessageResult res = await SendBodyAsync(api, context, new MessageBody(text), ct);
        return res.IsSuccess ? (true, $"{text.Length} chars") : (false, $"{res.Code} {res.ErrorMessage}");
    }

    private async Task<(bool Ok, string Detail)> SendMarkdownCardAsync(
        IBotApi                    api,
        AgentToolInvocationContext context,
        JsonElement                item,
        CancellationToken          ct)
    {
        string markdown = AgentToolArgReader.ReadString(item, "markdown", trim: false);
        if (string.IsNullOrWhiteSpace(markdown))
            return (false, "markdown 内容不能为空");

        string title = AgentToolArgReader.ReadString(item, "title");
        string note = AgentToolArgReader.ReadString(item, "note");
        string finalMarkdown = title.Length > 0 ? $"# {title}\n\n{markdown}" : markdown;
        RenderedDocument rendered = await _images.RenderDocumentAsync(
            new DocumentCard
            {
                Markdown      = finalMarkdown,
                Note          = note.Length > 0 ? note : "Gemini",
                MaxPageHeight = GeminiReplyFormatter.MAX_SINGLE_IMAGE_HEIGHT,
                MaxPageBytes  = GeminiReplyFormatter.MAX_SINGLE_IMAGE_BYTES
            },
            ct);

        IReadOnlyList<byte[]> pages = rendered.Pages.Count > 0 ? rendered.Pages : [rendered.Image];
        if (pages.Count == 1)
        {
            SendMessageResult single = await SendBodyAsync(
                api,
                context,
                new MessageBody().AddImage(BASE64_PREFIX + Convert.ToBase64String(pages[0])),
                ct);
            return single.IsSuccess ? (true, "1 page card") : (false, $"{single.Code} {single.ErrorMessage}");
        }

        long senderId = _bot.SelfId > 0 ? _bot.SelfId : 10000L;
        ForwardedMessageNode[] nodes =
        [
            .. pages.Select(page => new ForwardedMessageNode
            {
                UserId     = (UserId)senderId,
                SenderName = "Gemini",
                Segments   = new MessageBody().AddImage(BASE64_PREFIX + Convert.ToBase64String(page))
            })
        ];
        MessageBody forward = new();
        forward.Add(SegmentBuilder.Forward(nodes, title: title.Length > 0 ? title : "Gemini 回复", summary: $"共 {pages.Count} 页"));
        SendMessageResult res = await SendBodyAsync(api, context, forward, ct);
        return res.IsSuccess ? (true, $"{pages.Count} pages card") : (false, $"{res.Code} {res.ErrorMessage}");
    }

    private async Task<(bool Ok, string Detail)> SendImageAsync(
        IBotApi                    api,
        AgentToolInvocationContext context,
        JsonElement                item,
        long                       maxBytes,
        CancellationToken          ct)
    {
        (byte[]? bytes, string? path, string? error) = ReadSandboxFile(context, item, maxBytes);
        if (bytes is null || path is null)
            return (false, error ?? "读取沙箱图片失败");

        string ext = GeminiSilkDecoder.InferExtension(null, path, bytes);
        string mime = GuessMimeFromExtension(ext, "image/png");
        string uri = await PrepareImUriAsync(bytes, mime, ext, preferPresigned: bytes.Length > INLINE_BASE64_THRESHOLD, maxBytes, ct);
        SendMessageResult res = await SendBodyAsync(api, context, new MessageBody().AddImage(uri), ct);
        return res.IsSuccess
            ? (true, $"{Path.GetFileName(path)} ({bytes.Length} bytes)")
            : (false, $"{res.Code} {res.ErrorMessage}");
    }

    private async Task<(bool Ok, string Detail)> SendAudioAsync(
        IBotApi                    api,
        AgentToolInvocationContext context,
        JsonElement                item,
        long                       maxBytes,
        CancellationToken          ct)
    {
        (byte[]? bytes, string? path, string? error) = ReadSandboxFile(context, item, maxBytes);
        if (bytes is null || path is null)
            return (false, error ?? "读取沙箱音频失败");

        string ext = GeminiSilkDecoder.InferExtension(null, path, bytes);
        string mime = GuessMimeFromExtension(ext, "audio/mpeg");
        // 语音消息始终作为独立消息段发送，优先使用 RustFS 预签名直链，离线且体积较小时兜底 base64。
        string uri = await PrepareImUriAsync(bytes, mime, ext, preferPresigned: true, maxBytes, ct);
        MessageBody body = new();
        body.Add(SegmentBuilder.Audio(uri));
        SendMessageResult res = await SendBodyAsync(api, context, body, ct);
        return res.IsSuccess
            ? (true, $"{Path.GetFileName(path)} ({bytes.Length} bytes)")
            : (false, $"{res.Code} {res.ErrorMessage}");
    }

    private async Task<(bool Ok, string Detail)> SendFileAsync(
        IBotApi                    api,
        AgentToolInvocationContext context,
        JsonElement                item,
        long                       maxBytes,
        CancellationToken          ct)
    {
        (byte[]? bytes, string? path, string? error) = ReadSandboxFile(context, item, maxBytes);
        if (bytes is null || path is null)
            return (false, error ?? "读取沙箱文件失败");

        string rawFileName = AgentToolArgReader.ReadString(item, "file_name");
        if (rawFileName.Length == 0)
            rawFileName = Path.GetFileName(path);
        string fileName = GeminiHttpHelpers.SanitizeFileName(rawFileName, fallback: "artifact.bin");

        string ext = GeminiSilkDecoder.InferExtension(null, fileName, bytes);
        string mime = GuessMimeFromExtension(ext, "application/octet-stream");
        string uri = await PrepareImUriAsync(bytes, mime, ext, preferPresigned: true, maxBytes, ct);

        ApiResult<string> upload = context.SessionKind == AgentSessionKind.Group
            ? await api.UploadGroupFileAsync((GroupId)context.GroupId, uri, fileName, parentFolderId: "/", ct)
            : await api.UploadPrivateFileAsync((UserId)context.SenderId, uri, fileName, ct);

        return upload.IsSuccess
            ? (true, $"{fileName} ({bytes.Length} bytes)")
            : (false, $"{upload.Code} {upload.Message}");
    }

    private (byte[]? Bytes, string? Path, string? Error) ReadSandboxFile(
        AgentToolInvocationContext context,
        JsonElement                item,
        long                       maxBytes)
    {
        string path = AgentToolArgReader.ReadString(item, "path");
        if (path.Length == 0)
            return (null, null, "缺少必填参数 path（沙箱 VFS 路径，如 /work/out.gif）");

        TurnSandboxBinding? binding = _sandbox.TryGetTurnBinding(context.TurnId);
        if (binding is null)
            return (null, null, "当前对话轮未绑定沙箱工作区");

        ManagedSandboxSession? session;
        if (path.StartsWith("/inbox/", StringComparison.Ordinal))
        {
            try
            {
                session = _sandbox.GetOrCreateSession(
                    binding.SessionKey,
                    binding.ActiveTools,
                    binding.IncomingAttachments,
                    binding.InvocationContext);
            }
            catch (Exception exception)
            {
                return (null, null, $"初始化沙箱工作区读取 {path} 失败：{exception.Message}");
            }
        }
        else
        {
            session = _sandbox.TryGetExistingSession(binding.SessionKey);
            if (session is null)
                return (null, null, $"当前会话尚未创建沙箱工作区，找不到文件 {path}");
        }

        try
        {
            NanocellVfsStat st = session.Stat(path);
            if (!string.Equals(st.Type, "file", StringComparison.OrdinalIgnoreCase))
                return (null, null, $"{path} 不是普通文件");
            if ((long)st.Size > maxBytes)
                return (null, null, $"文件 {path} 体积（{st.Size} 字节）超过出站上限（{maxBytes / (1024 * 1024)} MiB）");

            byte[] bytes = session.ReadFile(path);
            if (bytes.Length == 0)
                return (null, null, $"文件 {path} 为空");

            return (bytes, path, null);
        }
        catch (Exception exception)
        {
            return (null, null, $"读取沙箱文件 {path} 失败：{exception.Message}");
        }
    }

    private async Task<string> PrepareImUriAsync(
        byte[]            bytes,
        string            mediaType,
        string            ext,
        bool              preferPresigned,
        long              maxBytes,
        CancellationToken ct)
    {
        if (preferPresigned && _artifactsBucket is not null)
        {
            try
            {
                await _artifactsBucket.EnsureCreatedAsync(ct);
                string key = string.Create(
                    CultureInfo.InvariantCulture,
                    $"outbound/{_time.GetUtcNow():yyyyMMddHHmmss}_{Guid.NewGuid():N}{ext}");
                await using MemoryStream ms = new(bytes, writable: false);
                await _artifactsBucket.PutAsync(key, ms, mediaType, maxBytes, ct);
                return await _artifactsBucket.CreateImUrlAsync(key);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "上传出站媒体到 gemini-artifacts 失败，尝试 base64 兜底");
            }
        }

        if (bytes.Length > INLINE_BASE64_THRESHOLD && _artifactsBucket is not null)
            throw new InvalidOperationException("RustFS 对象存储暂不可用，无法发送大体积文件或媒体");

        return BASE64_PREFIX + Convert.ToBase64String(bytes);
    }

    private static ValueTask<SendMessageResult> SendBodyAsync(
        IBotApi                    api,
        AgentToolInvocationContext context,
        MessageBody                body,
        CancellationToken          ct) =>
        context.SessionKind == AgentSessionKind.Group
            ? api.SendGroupMessageAsync((GroupId)context.GroupId, body, ct)
            : api.SendFriendMessageAsync((UserId)context.SenderId, body, ct);

    private static string GuessMimeFromExtension(string ext, string fallback) =>
        ext.ToLowerInvariant() switch
        {
            ".png"  => "image/png",
            ".jpg"  => "image/jpeg",
            ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif"  => "image/gif",
            ".mp3"  => "audio/mpeg",
            ".wav"  => "audio/wav",
            ".ogg"  => "audio/ogg",
            ".opus" => "audio/opus",
            ".flac" => "audio/flac",
            ".aac"  => "audio/aac",
            ".m4a"  => "audio/mp4",
            ".mp4"  => "video/mp4",
            ".pdf"  => "application/pdf",
            ".txt"  => "text/plain",
            ".md"   => "text/markdown",
            ".json" => "application/json",
            ".csv"  => "text/csv",
            ".svg"  => "image/svg+xml",
            ".zip"  => "application/zip",
            _       => fallback
        };

    private static JsonObject BuildSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["items"] = new JsonObject
                {
                    ["type"]        = "array",
                    ["description"] = "按顺序发送的消息项数组。",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["type"] = new JsonObject
                            {
                                ["type"]        = "string",
                                ["description"] = "消息类型：text=纯文本，markdown_card=终末地长文卡片，image=沙箱图片或 GIF 动图，audio=沙箱语音文件，file=沙箱文件上传。",
                                ["enum"]        = new JsonArray("text", "markdown_card", "image", "audio", "file")
                            },
                            ["text"]      = new JsonObject { ["type"] = "string", ["description"] = "type=text 时的纯文本内容。" },
                            ["markdown"]  = new JsonObject { ["type"] = "string", ["description"] = "type=markdown_card 时的 Markdown 正文（原生支持 ```mermaid 与 ```svg 内嵌图形）。" },
                            ["title"]     = new JsonObject { ["type"] = "string", ["description"] = "type=markdown_card 时的可选标题。" },
                            ["note"]      = new JsonObject { ["type"] = "string", ["description"] = "type=markdown_card 时的可选底部注释。" },
                            ["path"]      = new JsonObject { ["type"] = "string", ["description"] = "type=image/audio/file 时的沙箱 VFS 文件路径（例如 /work/out.gif）。" },
                            ["file_name"] = new JsonObject { ["type"] = "string", ["description"] = "type=file 时在 QQ 中展示的文件名（省略则取路径文件名）。" }
                        },
                        ["required"] = new JsonArray("type")
                    }
                }
            },
            ["required"] = new JsonArray("items")
        };

    internal void EndTurn(string turnId) => _turns.TryRemove(turnId, out _);
}

/// <summary>单轮对话的出站状态追踪。</summary>
public sealed class TurnOutboundState
{
    private readonly Lock _sync = new();
    private int _messagesConsumed;
    private int _filesConsumed;
    private int _deliveredCount;

    /// <summary>本轮已通过 <c>gemini_send_message</c> 成功发出的条目总数。</summary>
    public int DeliveredCount
    {
        get
        {
            lock (_sync) return _deliveredCount;
        }
    }

    internal bool TryConsumeMessage(int maxMessages)
    {
        lock (_sync)
        {
            if (_messagesConsumed >= maxMessages)
                return false;
            _messagesConsumed++;
            return true;
        }
    }

    internal bool TryConsumeFile(int maxFiles, int maxMessages)
    {
        lock (_sync)
        {
            if (_filesConsumed >= maxFiles || _messagesConsumed >= maxMessages)
                return false;
            _filesConsumed++;
            _messagesConsumed++;
            return true;
        }
    }

    internal void ReleaseQuota(bool isFile)
    {
        lock (_sync)
        {
            if (_messagesConsumed > 0) _messagesConsumed--;
            if (isFile && _filesConsumed > 0) _filesConsumed--;
        }
    }

    internal void MarkDelivered()
    {
        lock (_sync) _deliveredCount++;
    }
}

/// <summary>单轮对话出站状态的作用域句柄。</summary>
public sealed class TurnOutboundScope : IDisposable
{
    private readonly GeminiOutboundSender _owner;
    private readonly string               _turnId;

    internal TurnOutboundScope(GeminiOutboundSender owner, string turnId, TurnOutboundState state)
    {
        _owner  = owner;
        _turnId = turnId;
        State   = state;
    }

    /// <summary>本轮出站计数与投递状态。</summary>
    public TurnOutboundState State { get; }

    /// <inheritdoc />
    public void Dispose() => _owner.EndTurn(_turnId);
}
