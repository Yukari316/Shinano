using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Chat;
using Shinano.Plugin.Gemini.Persistence;
using Shinano.Plugin.Gemini.Sandbox;
using Sora.Core.Enums;
using Sora.Core.Types;
using Sora.Entities.Info;
using Sora.Entities.Interfaces;
using Sora.Entities.Message;
using Sora.Entities.Segments;

namespace Shinano.Plugin.Gemini.Media;

/// <summary>
/// Gemini 独立多媒体与群文件按需拉取工具集：
/// 将图片/语音/视频/文件拉取与历史记录检索解耦，聊天记录仅展示轻量占位与 <c>media:ID</c>，
/// 模型按需调用以下三个只读工具拉取当前会话（群聊或好友私聊）内的真实附件，严格校验会话归属，杜绝跨群/跨好友越权读取：
/// <list type="bullet">
///   <item><c>gemini_fetch_chat_media</c>：按归档 <c>media_id</c> 或协议 <c>message_id</c> 拉取当前会话的媒体/语音/文件；</item>
///   <item><c>gemini_list_group_files</c>：检索与分页列举当前 QQ 群文件目录；</item>
///   <item><c>gemini_fetch_group_file</c>：按 <c>file_id</c> 下载当前 QQ 群文件到沙箱 <c>/inbox/</c> 或直传模型。</item>
/// </list>
/// </summary>
public sealed class GeminiMediaTools : IDisposable
{
    /// <summary>按需拉取当前会话聊天媒体的工具名。</summary>
    public const string TOOL_FETCH_CHAT_MEDIA = "gemini_fetch_chat_media";

    /// <summary>列举与搜索当前 QQ 群文件的工具名。</summary>
    public const string TOOL_LIST_GROUP_FILES = "gemini_list_group_files";

    /// <summary>按 file_id 拉取当前 QQ 群文件的工具名。</summary>
    public const string TOOL_FETCH_GROUP_FILE = "gemini_fetch_group_file";

    private const int OWNERSHIP_SCAN_PAGE_SIZE = 200;
    private const int OWNERSHIP_MAX_SCAN_PAGES = 5;
    private const int DEFAULT_FILE_LIMIT       = 20;
    private const int MAX_FILE_LIMIT           = 50;
    private const int BUFFER_BYTES             = 81920;

    private readonly IPluginChatArchive            _archive;
    private readonly IBotAccessor                  _bot;
    private readonly NanocellSessionManager        _sandbox;
    private readonly GeminiOutboundSettingsStore?  _outboundSettings;
    private readonly GeminiTurnHistoryTracker?     _turnTracker;
    private readonly IPluginConfig<GeminiConfig>?  _config;
    private readonly ILogger<GeminiMediaTools>     _logger;
    private readonly HttpClient                    _http = GeminiHttpHelpers.CreatePooledHttpClient(TimeSpan.FromSeconds(60));

    /// <summary>创建多媒体拉取工具集。</summary>
    public GeminiMediaTools(
        IPluginInitializationContext context,
        IBotAccessor                 bot,
        NanocellSessionManager       sandbox,
        GeminiOutboundSettingsStore  outboundSettings,
        GeminiTurnHistoryTracker     turnTracker,
        IPluginConfig<GeminiConfig>  config,
        ILogger<GeminiMediaTools>    logger)
        : this(context.ChatArchive, bot, sandbox, outboundSettings, logger, turnTracker, config)
    {
    }

    /// <summary>创建可注入依赖的多媒体拉取工具集（供单元测试使用）。</summary>
    internal GeminiMediaTools(
        IPluginChatArchive           archive,
        IBotAccessor                 bot,
        NanocellSessionManager       sandbox,
        GeminiOutboundSettingsStore? outboundSettings,
        ILogger<GeminiMediaTools>    logger,
        GeminiTurnHistoryTracker?    turnTracker = null,
        IPluginConfig<GeminiConfig>? config      = null)
    {
        _archive          = archive;
        _bot              = bot;
        _sandbox          = sandbox;
        _outboundSettings = outboundSettings;
        _turnTracker      = turnTracker;
        _config           = config;
        _logger           = logger;
    }

    /// <summary>构造全部只读多媒体拉取工具定义。</summary>
    public IReadOnlyList<AgentToolDefinition> CreateDefinitions() =>
        [
            new AgentToolDefinition
            {
                Name             = TOOL_FETCH_CHAT_MEDIA,
                DisplayName      = "按需拉取当前会话媒体/语音/文件",
                Description      = "根据聊天记录中标注的 media_id（如 media:123）或消息 ID（msg:456），按需拉取当前群聊或好友私聊中的图片、语音（自动解码 QQ SILK 为 WAV）、视频或文件。支持直接交给模型原生查看（target=model）、写入沙箱 /inbox/（target=sandbox）或两者兼得（target=both）。",
                ParametersSchema = BuildFetchChatMediaSchema(),
                IsReadOnly       = true,
                AllowedSessions  = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync     = ExecuteFetchChatMediaAsync
            },
            new AgentToolDefinition
            {
                Name             = TOOL_LIST_GROUP_FILES,
                DisplayName      = "列举当前群文件目录",
                Description      = "列举或按关键字搜索当前 QQ 群文件目录中的文件与文件夹元数据（不下载文件内容），支持分页。",
                ParametersSchema = BuildListGroupFilesSchema(),
                IsReadOnly       = true,
                AllowedSessions  = AgentSessionKind.Group,
                ExecuteAsync     = ExecuteListGroupFilesAsync
            },
            new AgentToolDefinition
            {
                Name             = TOOL_FETCH_GROUP_FILE,
                DisplayName      = "下载当前群文件",
                Description      = "根据 gemini_list_group_files 返回的 file_id 下载当前 QQ 群中的文件，可写入沙箱 /inbox/ 供代码/ffmpeg 处理，或将图片/音频/视频/PDF 直接交给模型原生读取。",
                ParametersSchema = BuildFetchGroupFileSchema(),
                IsReadOnly       = true,
                AllowedSessions  = AgentSessionKind.Group,
                ExecuteAsync     = ExecuteFetchGroupFileAsync
            }
        ];

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    private long MaxFetchBytes =>
        (long)Math.Clamp(_outboundSettings?.Current.MaxFileSizeMb ?? 50, 1, 200) * 1024L * 1024L;

    internal async Task<AgentToolResult> ExecuteFetchChatMediaAsync(
        AgentToolInvocationContext context,
        JsonElement                arguments,
        CancellationToken          cancellationToken)
    {
        long? mediaId = AgentToolArgReader.TryReadInt64(arguments, "media_id", allowString: true);
        long? messageId = AgentToolArgReader.TryReadInt64(arguments, "message_id", allowString: true);
        if (mediaId is null or <= 0 && messageId is null or <= 0)
            return AgentToolResult.Failure("必须提供正整数 media_id 或 message_id 至少一个参数");

        string target = ParseTarget(arguments, defaultTarget: "model");
        string saveAs = AgentToolArgReader.ReadString(arguments, "save_as");

        // 1. 若提供了 media_id，先校验归属当前群/好友（且排除他人 @Bot 个人触发消息）后再打开归档媒体流。
        if (mediaId is { } requestedMediaId && requestedMediaId > 0)
        {
            (bool owned, string? archivedFileName) = await VerifyMediaOwnershipAsync(context, requestedMediaId, messageId, cancellationToken);
            if (!owned)
                return AgentToolResult.Failure($"未在当前会话的归档记录中找到 media:{requestedMediaId}，拒绝跨会话访问。");

            return await LoadArchivedMediaAsync(context, requestedMediaId, archivedFileName, target, saveAs, cancellationToken);
        }

        // 2. 仅提供 message_id：先查当前会话归档消息中的媒体 ID，找不到再回退调用 get_message。
        long targetMessageId = messageId!.Value; // SAFE: 前方已校验至少有一个正整数 ID。
        IReadOnlyList<PluginChatMessage> around = context.SessionKind == AgentSessionKind.Group
            ? await _archive.GetGroupMessagesAroundAsync(context.GroupId, targetMessageId, 0, 0, excludeBotMessages: false, cancellationToken)
            : await _archive.GetPrivateMessagesAroundAsync(context.SenderId, targetMessageId, 0, 0, excludeBotMessages: false, cancellationToken);

        PluginChatMessage? archived = around.FirstOrDefault(m => m.MessageId == targetMessageId);
        if (archived is not null)
        {
            if (IsOtherUsersPersonalTrigger(context, archived))
                return AgentToolResult.Failure($"消息 msg:{targetMessageId} 属于群内其他成员的个人对话，拒绝跨会话访问。");

            if (TryExtractFirstArchivedMedia(archived.SegmentsJson) is { } extracted)
                return await LoadArchivedMediaAsync(context, extracted.MediaId, extracted.FileName, target, saveAs, cancellationToken);
        }

        return await FetchFromProtocolMessageAsync(context, targetMessageId, target, saveAs, cancellationToken);
    }

    internal async Task<AgentToolResult> ExecuteListGroupFilesAsync(
        AgentToolInvocationContext context,
        JsonElement                arguments,
        CancellationToken          cancellationToken)
    {
        if (context.SessionKind != AgentSessionKind.Group || context.GroupId <= 0)
            return AgentToolResult.Failure("仅在群聊会话中可列举群文件");

        IBotApi? api = _bot.Api;
        if (api is null)
            return AgentToolResult.Failure("Bot API 当前不可用");

        string folderId = AgentToolArgReader.ReadString(arguments, "folder_id");
        if (folderId.Length == 0) folderId = "/";
        string query = AgentToolArgReader.ReadString(arguments, "query");
        int offset = Math.Max(0, AgentToolArgReader.TryReadInt(arguments, "offset") ?? 0);
        int limit = Math.Clamp(AgentToolArgReader.TryReadInt(arguments, "limit") ?? DEFAULT_FILE_LIMIT, 1, MAX_FILE_LIMIT);

        ApiResult<GroupFilesResult> result = await api.GetGroupFilesAsync((GroupId)context.GroupId, folderId, cancellationToken);
        if (!result.IsSuccess || result.Data is null)
            return AgentToolResult.Failure($"拉取群文件目录失败：{result.Message}");

        IEnumerable<GroupFolderInfo> folders = result.Data.Folders;
        IEnumerable<GroupFileInfo> files = result.Data.Files;
        if (query.Length > 0)
        {
            folders = folders.Where(f => f.FolderName.Contains(query, StringComparison.OrdinalIgnoreCase));
            files   = files.Where(f => f.FileName.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        GroupFolderInfo[] matchedFolders = [.. folders];
        GroupFileInfo[] matchedFiles = [.. files.OrderByDescending(f => f.UploadedTime ?? DateTime.MinValue)];
        GroupFileInfo[] pageFiles = [.. matchedFiles.Skip(offset).Take(limit)];

        string payload = JsonSerializer.Serialize(
            new
            {
                folderId,
                query,
                totalFolders = matchedFolders.Length,
                totalFiles   = matchedFiles.Length,
                offset,
                limit,
                folders = matchedFolders.Take(MAX_FILE_LIMIT).Select(f => new
                {
                    folderId   = f.FolderId,
                    folderName = f.FolderName,
                    fileCount  = f.FileCount
                }),
                files = pageFiles.Select(f => new
                {
                    fileId       = f.FileId,
                    fileName     = f.FileName,
                    fileSize     = f.FileSize,
                    uploaderId   = (long)f.UploaderId,
                    uploadedTime = f.UploadedTime?.ToString("O", CultureInfo.InvariantCulture)
                })
            });
        return AgentToolResult.Success(payload);
    }

    internal async Task<AgentToolResult> ExecuteFetchGroupFileAsync(
        AgentToolInvocationContext context,
        JsonElement                arguments,
        CancellationToken          cancellationToken)
    {
        if (context.SessionKind != AgentSessionKind.Group || context.GroupId <= 0)
            return AgentToolResult.Failure("仅在群聊会话中可下载群文件");

        string fileId = AgentToolArgReader.ReadString(arguments, "file_id");
        if (fileId.Length == 0)
            return AgentToolResult.Failure("缺少必填参数 file_id");

        IBotApi? api = _bot.Api;
        if (api is null)
            return AgentToolResult.Failure("Bot API 当前不可用");

        string fileName = AgentToolArgReader.ReadString(arguments, "file_name");
        string target = ParseTarget(arguments, defaultTarget: "sandbox");
        string saveAs = AgentToolArgReader.ReadString(arguments, "save_as");

        ApiResult<string> urlResult = await api.GetGroupFileDownloadUrlAsync((GroupId)context.GroupId, fileId, cancellationToken);
        if (!urlResult.IsSuccess || string.IsNullOrWhiteSpace(urlResult.Data))
            return AgentToolResult.Failure($"获取群文件下载地址失败：{urlResult.Message}");

        (byte[]? raw, string? contentType, string? error) = await DownloadUrlAsync(urlResult.Data, MaxFetchBytes, cancellationToken);
        if (raw is null)
            return AgentToolResult.Failure(error ?? "下载群文件失败");

        string effectiveName = !string.IsNullOrWhiteSpace(saveAs)
            ? saveAs
            : !string.IsNullOrWhiteSpace(fileName)
                ? fileName
                : $"group_file_{SanitizeToken(fileId)}{GeminiSilkDecoder.InferExtension(contentType, null, raw)}";

        return DeliverFetchedBytes(context, raw, contentType, effectiveName, target);
    }

    private async Task<AgentToolResult> LoadArchivedMediaAsync(
        AgentToolInvocationContext context,
        long                       mediaId,
        string?                    archivedFileName,
        string                     target,
        string                     saveAs,
        CancellationToken          cancellationToken)
    {
        await using PluginChatMediaStream? stream = await _archive.OpenMediaAsync(mediaId, cancellationToken);
        if (stream is null)
            return AgentToolResult.Failure($"归档媒体 media:{mediaId} 不存在或已过期清理");

        long limit = MaxFetchBytes;
        if (stream.Size > limit)
            return AgentToolResult.Failure($"归档媒体 media:{mediaId} 体积（{stream.Size} 字节）超出单文件拉取上限（{limit} 字节）");

        using MemoryStream ms = new();
        byte[] chunk = new byte[BUFFER_BYTES];
        int read;
        while ((read = await stream.Content.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (ms.Length + read > limit)
                return AgentToolResult.Failure($"归档媒体 media:{mediaId} 超出单文件拉取上限");
            ms.Write(chunk, 0, read);
        }

        byte[] raw = ms.ToArray();
        string effectiveName = !string.IsNullOrWhiteSpace(saveAs)
            ? saveAs
            : !string.IsNullOrWhiteSpace(archivedFileName)
                ? archivedFileName
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"media_{mediaId}{GeminiSilkDecoder.InferExtension(stream.MediaType, null, raw)}");
        return DeliverFetchedBytes(context, raw, stream.MediaType, effectiveName, target);
    }

    private async Task<AgentToolResult> FetchFromProtocolMessageAsync(
        AgentToolInvocationContext context,
        long                       messageId,
        string                     target,
        string                     saveAs,
        CancellationToken          cancellationToken)
    {
        IBotApi? api = _bot.Api;
        if (api is null)
            return AgentToolResult.Failure($"未在归档中找到消息 msg:{messageId}，且 Bot API 不可用");

        MessageSourceType sourceType = context.SessionKind == AgentSessionKind.Group ? MessageSourceType.Group : MessageSourceType.Friend;
        long peer = context.SessionKind == AgentSessionKind.Group ? context.GroupId : context.SenderId;
        ApiResult<MessageContext> msgResult = await api.GetMessageAsync(sourceType, peer, (MessageId)messageId, cancellationToken);
        if (!msgResult.IsSuccess || msgResult.Data is null)
            return AgentToolResult.Failure($"无法获取消息 msg:{messageId}：{msgResult.Message}");

        MessageBody body = msgResult.Data.Body;
        if (context.SessionKind == AgentSessionKind.Group
            && (long)msgResult.Data.SenderId != context.SenderId
            && IsProtocolPersonalTrigger(body))
        {
            return AgentToolResult.Failure($"消息 msg:{messageId} 属于群内其他成员的个人对话，拒绝跨会话访问。");
        }

        string? url = null;
        string? nameHint = null;
        string? mimeHint = null;

        if (body.OfType<AudioSegment>().FirstOrDefault() is { } audio)
        {
            url      = await GeminiHttpHelpers.ResolveTempUrlAsync(api, audio.Url, audio.ResourceId, cancellationToken);
            nameHint = string.Create(CultureInfo.InvariantCulture, $"msg_{messageId}_voice.silk");
            mimeHint = "audio/silk";
        }
        else if (body.OfType<FileSegment>().FirstOrDefault() is { } file)
        {
            ApiResult<string> dl = context.SessionKind == AgentSessionKind.Group
                ? await api.GetGroupFileDownloadUrlAsync((GroupId)context.GroupId, file.FileId, cancellationToken)
                : await api.GetPrivateFileDownloadUrlAsync((UserId)context.SenderId, file.FileId, file.FileHash, false, cancellationToken);
            url      = dl is { IsSuccess: true, Data: { Length: > 0 } u } ? u : null;
            nameHint = file.FileName;
        }
        else if (body.OfType<VideoSegment>().FirstOrDefault() is { } video)
        {
            url      = await GeminiHttpHelpers.ResolveTempUrlAsync(api, video.Url, video.ResourceId, cancellationToken);
            nameHint = string.Create(CultureInfo.InvariantCulture, $"msg_{messageId}_video.mp4");
            mimeHint = "video/mp4";
        }
        else if (body.OfType<ImageSegment>().FirstOrDefault() is { } image)
        {
            url      = await GeminiHttpHelpers.ResolveTempUrlAsync(api, image.Url, image.ResourceId, cancellationToken);
            nameHint = string.Create(CultureInfo.InvariantCulture, $"msg_{messageId}_image");
        }

        if (string.IsNullOrWhiteSpace(url))
            return AgentToolResult.Failure($"消息 msg:{messageId} 中不包含可下载的媒体或文件附件");

        (byte[]? raw, string? contentType, string? error) = await DownloadUrlAsync(url, MaxFetchBytes, cancellationToken);
        if (raw is null)
            return AgentToolResult.Failure(error ?? "下载消息附件失败");

        string effectiveName = !string.IsNullOrWhiteSpace(saveAs)
            ? saveAs
            : !string.IsNullOrWhiteSpace(nameHint)
                ? nameHint
                : string.Create(CultureInfo.InvariantCulture, $"msg_{messageId}{GeminiSilkDecoder.InferExtension(contentType ?? mimeHint, null, raw)}");
        return DeliverFetchedBytes(context, raw, contentType ?? mimeHint, effectiveName, target);
    }

    private AgentToolResult DeliverFetchedBytes(
        AgentToolInvocationContext context,
        byte[]                     raw,
        string?                    declaredMediaType,
        string                     fileName,
        string                     target)
    {
        GeminiMediaPart? native = GeminiSilkDecoder.TryNormalizeNativeMedia(raw, declaredMediaType, fileName);
        bool decodedSilk = native?.Kind == GeminiMediaKind.Audio && GeminiSilkDecoder.IsSilkAudio(raw);
        byte[] sandboxBytes = decodedSilk ? native!.Data : raw; // SAFE: decodedSilk 为 true 时 native 非空。
        string effectiveFileName = decodedSilk
            ? Path.ChangeExtension(GeminiHttpHelpers.SanitizeFileName(fileName), ".wav")
            : GeminiHttpHelpers.SanitizeFileName(fileName);
        string effectiveMime = native?.MediaType ?? (string.IsNullOrWhiteSpace(declaredMediaType) ? "application/octet-stream" : declaredMediaType);

        string? sandboxPath = null;
        if (target is "sandbox" or "both" || native is null)
        {
            if (_sandbox.IsEnabled && _sandbox.TryGetTurnBinding(context.TurnId) is { } binding)
            {
                try
                {
                    ManagedSandboxSession session = _sandbox.GetOrCreateSession(
                        binding.SessionKey,
                        binding.ActiveTools,
                        binding.IncomingAttachments,
                        binding.InvocationContext);
                    sandboxPath = $"/inbox/{effectiveFileName}";
                    session.WriteFile(sandboxPath, sandboxBytes, recursive: true);
                }
                catch (Exception exception)
                {
                    if (target == "sandbox")
                        return AgentToolResult.Failure($"写入沙箱 /inbox/ 失败：{exception.Message}");
                    _logger.LogWarning(exception, "媒体已拉取但写入沙箱失败，仅返回模型直读");
                }
            }
            else if (target == "sandbox")
            {
                return AgentToolResult.Failure("沙箱当前未启用或未绑定会话，无法写入 /inbox/；可改用 target=model。");
            }
        }

        List<AgentToolMedia> mediaList = [];
        if (target is "model" or "both" && native is not null)
        {
            mediaList.Add(
                new AgentToolMedia
                {
                    MediaType = native.MediaType,
                    Data      = native.Data,
                    FileName  = effectiveFileName
                });
        }

        string summary = JsonSerializer.Serialize(
            new
            {
                fileName        = effectiveFileName,
                mediaType       = effectiveMime,
                bytes           = sandboxBytes.Length,
                decodedFromSilk = decodedSilk,
                attachedToModel = mediaList.Count > 0,
                sandboxPath
            });
        return AgentToolResult.Success(summary, media: mediaList);
    }

    private async Task<(bool Owned, string? FileName)> VerifyMediaOwnershipAsync(
        AgentToolInvocationContext context,
        long                       mediaId,
        long?                      hintMessageId,
        CancellationToken          cancellationToken)
    {
        if (hintMessageId is { } mid && mid > 0)
        {
            IReadOnlyList<PluginChatMessage> around = context.SessionKind == AgentSessionKind.Group
                ? await _archive.GetGroupMessagesAroundAsync(context.GroupId, mid, 0, 0, excludeBotMessages: false, cancellationToken)
                : await _archive.GetPrivateMessagesAroundAsync(context.SenderId, mid, 0, 0, excludeBotMessages: false, cancellationToken);
            foreach (PluginChatMessage row in around)
            {
                if (IsOtherUsersPersonalTrigger(context, row))
                    continue;
                if (TryFindMediaIdInSegments(row.SegmentsJson, mediaId, out string? name))
                    return (true, name);
            }
        }

        // 优先命中本轮已通过合法历史查询索引的媒体 ID（可覆盖任意历史深度的群聊记录且已过滤个人对话）。
        if (_turnTracker?.TryGet(context.TurnId) is { } turnState
            && turnState.TryGetAuthorizedMedia(mediaId, out string? trackedName))
        {
            return (true, trackedName);
        }

        ChatArchiveCursor? beforeCursor = null;
        for (int page = 0; page < OWNERSHIP_MAX_SCAN_PAGES; page++)
        {
            IReadOnlyList<PluginChatMessage> recent = context.SessionKind == AgentSessionKind.Group
                ? await _archive.QueryGroupMessagesAsync(
                    new GroupChatQuery
                    {
                        GroupId            = context.GroupId,
                        ExcludeBotMessages = false,
                        Before             = beforeCursor,
                        Limit              = OWNERSHIP_SCAN_PAGE_SIZE,
                        TakeLatest         = true
                    },
                    cancellationToken)
                : await _archive.QueryPrivateMessagesAsync(
                    new PrivateChatQuery
                    {
                        FriendUserId       = context.SenderId,
                        ExcludeBotMessages = false,
                        Before             = beforeCursor,
                        Limit              = OWNERSHIP_SCAN_PAGE_SIZE,
                        TakeLatest         = true
                    },
                    cancellationToken);

            if (recent.Count == 0)
                break;

            foreach (PluginChatMessage row in recent)
            {
                if (IsOtherUsersPersonalTrigger(context, row))
                    continue;
                if (TryFindMediaIdInSegments(row.SegmentsJson, mediaId, out string? name))
                    return (true, name);
            }

            if (recent.Count < OWNERSHIP_SCAN_PAGE_SIZE)
                break;

            PluginChatMessage oldest = recent[0];
            beforeCursor = new ChatArchiveCursor
            {
                SentAt = oldest.SentAt,
                RowId  = oldest.RowId
            };
        }

        return (false, null);
    }

    private bool IsOtherUsersPersonalTrigger(AgentToolInvocationContext context, PluginChatMessage row)
    {
        if (context.SessionKind != AgentSessionKind.Group || row.SenderId == context.SenderId)
            return false;

        string prefix = (_config?.Value.TriggerPrefix ?? "#").Trim();
        return GeminiTriggerParser.IsArchivedPersonalTrigger(row.SegmentsJson, _bot.SelfId, prefix);
    }

    private bool IsProtocolPersonalTrigger(MessageBody body)
    {
        string prefix = (_config?.Value.TriggerPrefix ?? "#").Trim();
        GeminiTriggerMatch? parsed = GeminiTriggerParser.TryParse(body, isGroup: true, _bot.SelfId, prefix);
        return parsed?.SessionKind == GeminiSessionKind.GroupPersonal;
    }

    private static bool TryFindMediaIdInSegments(string? segmentsJson, long targetMediaId, out string? fileName)
    {
        fileName = null;
        if (string.IsNullOrWhiteSpace(segmentsJson))
            return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(segmentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return false;

            return SearchArrayForMediaId(doc.RootElement, targetMediaId, out fileName);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool SearchArrayForMediaId(JsonElement array, long targetMediaId, out string? fileName)
    {
        fileName = null;
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("m", out JsonElement mEl)
                && mEl.ValueKind == JsonValueKind.Number
                && mEl.TryGetInt64(out long mid)
                && mid == targetMediaId)
            {
                if (item.TryGetProperty("n", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String)
                    fileName = nEl.GetString();
                return true;
            }

            // 递归扫描归档 reply 段内嵌的 s 子数组。
            if (item.TryGetProperty("s", out JsonElement replyInner)
                && replyInner.ValueKind == JsonValueKind.Array
                && SearchArrayForMediaId(replyInner, targetMediaId, out fileName))
            {
                return true;
            }

            if (item.TryGetProperty("msgs", out JsonElement msgs) && msgs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement fwdMsg in msgs.EnumerateArray())
                {
                    if (fwdMsg.TryGetProperty("s", out JsonElement inner)
                        && inner.ValueKind == JsonValueKind.Array
                        && SearchArrayForMediaId(inner, targetMediaId, out fileName))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static (long MediaId, string? FileName)? TryExtractFirstArchivedMedia(string? segmentsJson)
    {
        if (string.IsNullOrWhiteSpace(segmentsJson))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(segmentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            return ExtractFirstMediaFromArray(doc.RootElement);
        }
        catch (JsonException)
        {
            // 忽略异常 JSON。
        }

        return null;
    }

    private static (long MediaId, string? FileName)? ExtractFirstMediaFromArray(JsonElement array)
    {
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("m", out JsonElement mEl)
                && mEl.ValueKind == JsonValueKind.Number
                && mEl.TryGetInt64(out long mid)
                && mid > 0)
            {
                string? name = item.TryGetProperty("n", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                    ? nEl.GetString()
                    : null;
                return (mid, name);
            }

            if (item.TryGetProperty("s", out JsonElement replyInner)
                && replyInner.ValueKind == JsonValueKind.Array
                && ExtractFirstMediaFromArray(replyInner) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private Task<(byte[]? Bytes, string? ContentType, string? Error)> DownloadUrlAsync(
        string            url,
        long              maxBytes,
        CancellationToken ct)
    {
        string tooLarge = $"附件体积超出上限（{maxBytes / (1024 * 1024)} MiB）";
        return GeminiHttpHelpers.DownloadBoundedAsync(_http, url, maxBytes, tooLarge, "下载附件失败", ct, _logger);
    }

    private static string SanitizeToken(string raw)
    {
        string cleaned = new([.. raw.Where(char.IsLetterOrDigit).Take(16)]);
        return cleaned.Length > 0 ? cleaned : "item";
    }

    private static string ParseTarget(JsonElement args, string defaultTarget)
    {
        string raw = AgentToolArgReader.ReadString(args, "target").ToLowerInvariant();
        return raw is "model" or "sandbox" or "both" ? raw : defaultTarget;
    }

    private static JsonObject BuildFetchChatMediaSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["media_id"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "聊天记录占位中显示的归档媒体编号（如 media:123 中的 123）；建议同时提供对应 message_id 以精准定位较早历史消息。"
                },
                ["message_id"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "聊天记录中的协议消息编号（如 msg:456 中的 456）；与 media_id 配合可精准定位历史消息，单独提供时按消息读取首个附件。"
                },
                ["target"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "交付目标：model=直传模型原生阅读/聆听（默认），sandbox=写入沙箱 /inbox/ 供代码或 ffmpeg 处理，both=同时执行。",
                    ["enum"]        = new JsonArray("model", "sandbox", "both")
                },
                ["save_as"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "写入沙箱 /inbox/ 时的可选文件名（不含目录路径）。"
                }
            }
        };

    private static JsonObject BuildListGroupFilesSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["folder_id"] = new JsonObject { ["type"] = "string", ["description"] = "群文件夹 ID，默认为根目录 /。" },
                ["query"]     = new JsonObject { ["type"] = "string", ["description"] = "按文件名或文件夹名过滤的关键字（不区分大小写）。" },
                ["offset"]    = new JsonObject { ["type"] = "integer", ["description"] = "分页起始偏移（默认 0）。", ["minimum"] = 0 },
                ["limit"]     = new JsonObject { ["type"] = "integer", ["description"] = "每页最多返回条数（1-50，默认 20）。", ["minimum"] = 1, ["maximum"] = MAX_FILE_LIMIT }
            }
        };

    private static JsonObject BuildFetchGroupFileSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["file_id"]   = new JsonObject { ["type"] = "string", ["description"] = "群文件 ID（来自 gemini_list_group_files）。" },
                ["file_name"] = new JsonObject { ["type"] = "string", ["description"] = "原始文件名提示（可选，有助于识别扩展名与格式）。" },
                ["target"]    = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "交付目标：sandbox=写入 /inbox/（默认），model=图片/音频/视频/PDF 直传模型阅读，both=同时执行。",
                    ["enum"]        = new JsonArray("sandbox", "model", "both")
                },
                ["save_as"]   = new JsonObject { ["type"] = "string", ["description"] = "写入沙箱 /inbox/ 时的可选文件名。" }
            },
            ["required"] = new JsonArray("file_id")
        };
}
