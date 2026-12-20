using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;
using Sora.Core.Types;
using Sora.Entities.Info;
using Sora.Entities.Interfaces;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// 群聊归档历史读取与格式化服务：从宿主 <see cref="IPluginChatArchive" /> 读取当前群的非 Bot 归档消息，
/// 排除个人对话触发消息、短期缓存并解析群成员名片/昵称、按最新优先读取并规范化历史图片与表情包，
/// 并支持在 14 MiB 预算裁剪后重新渲染文本占位，确保正文中的 <c>[图#N]</c> 与实际附带图片严格一致。
/// </summary>
public sealed class GeminiGroupHistoryReader
{
    private const int  FILTER_OVERFETCH_PADDING  = 15;
    private const int  MAX_FILTER_PAGES          = 4;
    private const int  MAX_ARCHIVE_IMAGE_BYTES   = 20 * 1024 * 1024;
    private const int  MAX_FORWARD_PREVIEW_ITEMS = 6;
    private const int  MAX_TEXT_ITEM_CHARS       = 1000;

    private static readonly TimeSpan MemberCacheTtl = TimeSpan.FromMinutes(10);

    private readonly IPluginChatArchive              _archive;
    private readonly IBotAccessor                    _bot;
    private readonly TimeZoneInfo                    _timeZone;
    private readonly TimeProvider                    _time;
    private readonly ILogger<GeminiGroupHistoryReader> _logger;
    private readonly Lock                            _cacheLock   = new();
    private readonly Dictionary<long, MemberCache>   _memberCache = [];

    /// <summary>创建群聊历史读取器。</summary>
    public GeminiGroupHistoryReader(
        IPluginInitializationContext      context,
        IBotAccessor                      bot,
        TimeProvider                      time,
        ILogger<GeminiGroupHistoryReader> logger)
        : this(context.ChatArchive, bot, context.TimeZone, time, logger)
    {
    }

    /// <summary>创建可注入依赖的群聊历史读取器（供单元测试使用）。</summary>
    internal GeminiGroupHistoryReader(
        IPluginChatArchive                archive,
        IBotAccessor                      bot,
        TimeZoneInfo                      timeZone,
        TimeProvider                      time,
        ILogger<GeminiGroupHistoryReader> logger)
    {
        _archive  = archive;
        _bot      = bot;
        _timeZone = timeZone;
        _time     = time;
        _logger   = logger;
    }

    /// <summary>获取群内成员的显示名映射表（带短期缓存），供提问正文中的 <c>@</c> 与历史记录复用。</summary>
    public async Task<IReadOnlyDictionary<long, string>> GetMemberNamesAsync(long groupId, CancellationToken cancellationToken)
    {
        if (groupId <= 0) return EmptyNames;

        DateTimeOffset now = _time.GetUtcNow();
        lock (_cacheLock)
        {
            if (_memberCache.TryGetValue(groupId, out MemberCache? cached) && now < cached.ExpiresAt)
                return cached.Names;
        }

        Dictionary<long, string> names = [];
        if (_bot.Api is { } api)
        {
            try
            {
                ApiResult<IReadOnlyList<GroupMemberInfo>> result = await api.GetGroupMemberListAsync(groupId, noCache: false, cancellationToken);
                if (result is { IsSuccess: true, Data: { } members })
                {
                    foreach (GroupMemberInfo member in members)
                    {
                        long uid = (long)member.UserId;
                        string display = !string.IsNullOrWhiteSpace(member.Card)
                            ? member.Card.Trim()
                            : !string.IsNullOrWhiteSpace(member.Nickname)
                                ? member.Nickname.Trim()
                                : string.Empty;
                        if (uid > 0 && display.Length > 0)
                            names[uid] = display;
                    }
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(exception, "获取群 {GroupId} 成员列表失败，回退使用 QQ 号标注", groupId);
            }
        }

        lock (_cacheLock)
        {
            _memberCache[groupId] = new MemberCache
            {
                Names     = names,
                ExpiresAt = now + MemberCacheTtl
            };
        }

        return names;
    }

    /// <summary>为群共享会话自动拉取本次触发所需的群聊历史（首次取最新 N 条，续聊严格取上次水位线之后且不重复的增量记录）。</summary>
    public async Task<GroupHistoryDraft> FetchAutoHistoryAsync(
        long                                groupId,
        long                                excludeTriggerMessageId,
        ChatArchiveCursor?                  previousWatermark,
        IReadOnlySet<long>                  consumedMessageIds,
        int                                 maxMessages,
        int                                 maxImages,
        string                              triggerPrefix,
        IReadOnlyDictionary<long, string>   memberNames,
        CancellationToken                   cancellationToken)
    {
        if (maxMessages <= 0)
            return GroupHistoryDraft.Empty;

        IReadOnlyList<PluginChatMessage> rows = await QueryFilteredLatestAsync(
            groupId,
            senderId: null,
            excludeTriggerMessageId,
            after: previousWatermark,
            before: null,
            skipMessageIds: consumedMessageIds,
            limit: maxMessages,
            triggerPrefix,
            cancellationToken);

        return await BuildDraftAsync(rows, maxImages, memberNames, cancellationToken);
    }

    /// <summary>拉取指定游标/消息之前的更早群聊记录（跳过本轮已注入过的消息）。</summary>
    public async Task<GroupHistoryDraft> FetchBeforeAsync(
        long                                groupId,
        long                                excludeTriggerMessageId,
        ChatArchiveCursor?                  beforeCursor,
        IReadOnlySet<long>                  skipMessageIds,
        int                                 limit,
        int                                 maxImages,
        string                              triggerPrefix,
        IReadOnlyDictionary<long, string>   memberNames,
        CancellationToken                   cancellationToken)
    {
        if (limit <= 0) return GroupHistoryDraft.Empty;

        IReadOnlyList<PluginChatMessage> rows = await QueryFilteredLatestAsync(
            groupId,
            senderId: null,
            excludeTriggerMessageId,
            after: null,
            before: beforeCursor,
            skipMessageIds,
            limit,
            triggerPrefix,
            cancellationToken);

        return await BuildDraftAsync(rows, maxImages, memberNames, cancellationToken);
    }

    /// <summary>按发言者 QQ 号拉取该成员在当前群最近的发言记录。</summary>
    public async Task<GroupHistoryDraft> FetchBySenderAsync(
        long                                groupId,
        long                                senderId,
        long                                excludeTriggerMessageId,
        int                                 limit,
        int                                 maxImages,
        string                              triggerPrefix,
        IReadOnlyDictionary<long, string>   memberNames,
        CancellationToken                   cancellationToken)
    {
        if (limit <= 0 || senderId <= 0) return GroupHistoryDraft.Empty;

        IReadOnlyList<PluginChatMessage> rows = await QueryFilteredLatestAsync(
            groupId,
            senderId,
            excludeTriggerMessageId,
            after: null,
            before: null,
            skipMessageIds: EmptyLongSet,
            limit,
            triggerPrefix,
            cancellationToken);

        return await BuildDraftAsync(rows, maxImages, memberNames, cancellationToken);
    }

    /// <summary>按协议消息 ID 锚点拉取前后上下文。</summary>
    public async Task<GroupHistoryDraft> FetchAroundMessageAsync(
        long                                groupId,
        long                                anchorMessageId,
        int                                 beforeCount,
        int                                 afterCount,
        int                                 maxImages,
        string                              triggerPrefix,
        IReadOnlyDictionary<long, string>   memberNames,
        CancellationToken                   cancellationToken)
    {
        if (anchorMessageId <= 0) return GroupHistoryDraft.Empty;

        long selfId = _bot.SelfId;
        IReadOnlyList<PluginChatMessage> raw = await _archive.GetGroupMessagesAroundAsync(
            groupId,
            anchorMessageId,
            beforeCount,
            afterCount,
            excludeBotMessages: true,
            cancellationToken);
        List<PluginChatMessage> filtered =
        [
            .. raw.Where(row => !GeminiTriggerParser.IsArchivedPersonalTrigger(row.SegmentsJson, selfId, triggerPrefix))
        ];
        return await BuildDraftAsync(filtered, maxImages, memberNames, cancellationToken);
    }

    /// <summary>定位指定成员在当前群最新的一条非个人对话消息，并拉取该消息前后的上下文。</summary>
    public async Task<GroupHistoryDraft> FetchAroundSenderLatestAsync(
        long                                groupId,
        long                                senderId,
        long                                excludeTriggerMessageId,
        int                                 beforeCount,
        int                                 afterCount,
        int                                 maxImages,
        string                              triggerPrefix,
        IReadOnlyDictionary<long, string>   memberNames,
        CancellationToken                   cancellationToken)
    {
        if (senderId <= 0) return GroupHistoryDraft.Empty;

        long selfId = _bot.SelfId;
        PluginChatMessage? latest = await _archive.FindLatestGroupMessageAsync(
            groupId,
            senderId,
            excludeTriggerMessageId,
            cancellationToken);
        // 若该成员最新一条恰好是 @Bot #... 个人触发消息，则往回找一条公开群消息作为锚点。
        if (latest is not null && GeminiTriggerParser.IsArchivedPersonalTrigger(latest.SegmentsJson, selfId, triggerPrefix))
        {
            IReadOnlyList<PluginChatMessage> recent = await QueryFilteredLatestAsync(
                groupId,
                senderId,
                excludeTriggerMessageId,
                after: null,
                before: null,
                skipMessageIds: EmptyLongSet,
                limit: 1,
                triggerPrefix,
                cancellationToken);
            latest = recent.Count > 0 ? recent[^1] : null;
        }

        if (latest is null) return GroupHistoryDraft.Empty;

        return await FetchAroundMessageAsync(
            groupId,
            latest.MessageId,
            beforeCount,
            afterCount,
            maxImages,
            triggerPrefix,
            memberNames,
            cancellationToken);
    }

    /// <summary>按协议消息 ID 查找对应游标（供工具按 <c>before_message_id</c> 往前翻页）。</summary>
    public async Task<ChatArchiveCursor?> ResolveCursorByMessageIdAsync(
        long              groupId,
        long              messageId,
        CancellationToken cancellationToken)
    {
        if (messageId <= 0) return null;

        IReadOnlyList<PluginChatMessage> around = await _archive.GetGroupMessagesAroundAsync(
            groupId,
            messageId,
            beforeCount: 0,
            afterCount: 0,
            excludeBotMessages: false,
            cancellationToken);
        PluginChatMessage? anchor = around.FirstOrDefault(row => row.MessageId == messageId);
        if (anchor is null) return null;

        return new ChatArchiveCursor
        {
            SentAt = anchor.SentAt,
            RowId  = anchor.RowId
        };
    }

    private async Task<IReadOnlyList<PluginChatMessage>> QueryFilteredLatestAsync(
        long               groupId,
        long?              senderId,
        long               excludeTriggerMessageId,
        ChatArchiveCursor? after,
        ChatArchiveCursor? before,
        IReadOnlySet<long> skipMessageIds,
        int                limit,
        string             triggerPrefix,
        CancellationToken  cancellationToken)
    {
        long selfId = _bot.SelfId;
        List<PluginChatMessage> collected = [];
        ChatArchiveCursor? pageBefore = before;

        for (int page = 0; page < MAX_FILTER_PAGES && collected.Count < limit; page++)
        {
            int fetchLimit = limit - collected.Count + FILTER_OVERFETCH_PADDING;
            IReadOnlyList<PluginChatMessage> batch = await _archive.QueryGroupMessagesAsync(
                new GroupChatQuery
                {
                    GroupId            = groupId,
                    SenderId           = senderId,
                    ExcludeBotMessages = true,
                    ExcludeMessageId   = excludeTriggerMessageId > 0 ? excludeTriggerMessageId : null,
                    After              = after,
                    Before             = pageBefore,
                    Limit              = fetchLimit,
                    TakeLatest         = true
                },
                cancellationToken);
            if (batch.Count == 0) break;

            // 从最新往最旧筛选，保留最新的 limit 条。
            for (int i = batch.Count - 1; i >= 0 && collected.Count < limit; i--)
            {
                PluginChatMessage row = batch[i];
                if (skipMessageIds.Contains(row.MessageId)) continue;
                if (GeminiTriggerParser.IsArchivedPersonalTrigger(row.SegmentsJson, selfId, triggerPrefix)) continue;
                collected.Add(row);
            }

            if (batch.Count < fetchLimit) break;

            PluginChatMessage oldestInBatch = batch[0];
            pageBefore = new ChatArchiveCursor
            {
                SentAt = oldestInBatch.SentAt,
                RowId  = oldestInBatch.RowId
            };
        }

        // 恢复时间升序（旧 -> 新）。
        collected.Reverse();
        return collected;
    }

    private async Task<GroupHistoryDraft> BuildDraftAsync(
        IReadOnlyList<PluginChatMessage>  rows,
        int                               maxImages,
        IReadOnlyDictionary<long, string> memberNames,
        CancellationToken                 cancellationToken)
    {
        if (rows.Count == 0) return GroupHistoryDraft.Empty;

        List<RenderedMessageLine> lines = new(rows.Count);
        List<MediaSlot> allSlots = [];

        foreach (PluginChatMessage row in rows)
        {
            string speaker = FormatSpeaker(row.SenderId, memberNames);
            DateTimeOffset localTime = TimeZoneInfo.ConvertTime(row.SentAt, _timeZone);
            string timeText = localTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            List<LineToken> tokens = [];
            if (string.IsNullOrWhiteSpace(row.SegmentsJson))
            {
                string plain = TruncateText(row.Text ?? string.Empty);
                tokens.Add(LineToken.Literal(plain.Length > 0 ? plain : "[空消息]"));
            }
            else
            {
                ParseArchiveSegments(row.SegmentsJson, tokens, allSlots, memberNames);
                if (tokens.Count == 0)
                    tokens.Add(LineToken.Literal(TruncateText(row.Text ?? string.Empty)));
            }

            lines.Add(
                new RenderedMessageLine
                {
                    MessageId = row.MessageId,
                    Header    = string.Create(CultureInfo.InvariantCulture, $"[msg:{row.MessageId} | {timeText} | {speaker}] "),
                    Tokens    = tokens
                });
        }

        // 仅按从最新到最旧顺序拉取最多 maxImages 张存在归档媒体 ID 的图片/表情包。
        List<IndexedMedia> loadedImages = [];
        HashSet<int> loadedKeys = [];
        if (maxImages > 0 && allSlots.Count > 0)
        {
            List<MediaSlot> selectedNewestFirst = [];
            for (int i = allSlots.Count - 1; i >= 0 && selectedNewestFirst.Count < maxImages; i--)
            {
                MediaSlot slot = allSlots[i];
                if (slot.MediaId is null) continue;
                selectedNewestFirst.Add(slot);
            }

            // 按时间升序载入，确保最终附带顺序与聊天记录时间顺序一致。
            selectedNewestFirst.Reverse();
            foreach (MediaSlot slot in selectedNewestFirst)
            {
                if (slot.MediaId is not { } mediaId) continue;
                GeminiMediaPart? media = await LoadArchiveImageAsync(mediaId, cancellationToken);
                if (media is null) continue;

                loadedKeys.Add(slot.Key);
                loadedImages.Add(
                    new IndexedMedia
                    {
                        Key   = slot.Key,
                        Media = media
                    });
            }
        }

        PluginChatMessage oldest = rows[0];
        PluginChatMessage latest = rows[^1];
        return new GroupHistoryDraft
        {
            Messages     = rows,
            Lines        = lines,
            LoadedImages = loadedImages,
            LoadedKeys   = loadedKeys,
            OldestCursor = new ChatArchiveCursor
            {
                SentAt = oldest.SentAt,
                RowId  = oldest.RowId
            },
            LatestCursor = new ChatArchiveCursor
            {
                SentAt = latest.SentAt,
                RowId  = latest.RowId
            }
        };
    }

    private async Task<GeminiMediaPart?> LoadArchiveImageAsync(long mediaId, CancellationToken cancellationToken)
    {
        try
        {
            await using PluginChatMediaStream? mediaStream = await _archive.OpenMediaAsync(mediaId, cancellationToken);
            if (mediaStream is null) return null;
            if (mediaStream.Size > MAX_ARCHIVE_IMAGE_BYTES) return null;

            using MemoryStream buffer = new();
            byte[] chunk = new byte[81920];
            int read;
            while ((read = await mediaStream.Content.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > MAX_ARCHIVE_IMAGE_BYTES) return null;
                buffer.Write(chunk, 0, read);
            }

            return GeminiImageCompressor.NormalizeImage(buffer.ToArray(), mediaStream.MediaType);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(exception, "读取归档聊天图片 {MediaId} 失败，降级为文字占位", mediaId);
            return null;
        }
    }

    private static void ParseArchiveSegments(
        string                            segmentsJson,
        List<LineToken>                   tokens,
        List<MediaSlot>                   slots,
        IReadOnlyDictionary<long, string> memberNames)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(segmentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return;

            AppendArchiveSegmentArray(document.RootElement, tokens, slots, memberNames, allowMediaSlots: true);
        }
        catch (JsonException)
        {
            // 段 JSON 异常时由调用方回退纯文本。
        }
    }

    private static void AppendArchiveSegmentArray(
        JsonElement                       array,
        List<LineToken>                   tokens,
        List<MediaSlot>                   slots,
        IReadOnlyDictionary<long, string> memberNames,
        bool                              allowMediaSlots)
    {
        foreach (JsonElement segment in array.EnumerateArray())
        {
            if (segment.ValueKind != JsonValueKind.Object) continue;
            string type = GetString(segment, "t");
            switch (type)
            {
                case "text":
                    string text = TruncateText(GetString(segment, "v"));
                    if (text.Length > 0) tokens.Add(LineToken.Literal(text));
                    break;

                case "at":
                    long mentionedId = GetInt64(segment, "u");
                    tokens.Add(LineToken.Literal($"@{FormatSpeaker(mentionedId, memberNames)}"));
                    break;

                case "atall":
                    tokens.Add(LineToken.Literal("@全体成员"));
                    break;

                case "face":
                    string faceId = GetString(segment, "id");
                    tokens.Add(LineToken.Literal(faceId.Length > 0 ? $"[QQ表情:{faceId}]" : "[QQ表情]"));
                    break;

                case "reply":
                    long replyMid = GetInt64(segment, "mid");
                    long replyUser = GetInt64(segment, "u");
                    string replyHeader = replyUser > 0
                        ? string.Create(CultureInfo.InvariantCulture, $"[回复 msg:{replyMid} {FormatSpeaker(replyUser, memberNames)}]")
                        : string.Create(CultureInfo.InvariantCulture, $"[回复 msg:{replyMid}]");
                    tokens.Add(LineToken.Literal(replyHeader + " "));
                    break;

                case "img":
                    bool isSticker = string.Equals(GetString(segment, "sub"), "sticker", StringComparison.OrdinalIgnoreCase);
                    string summary = GetString(segment, "sum");
                    long? imgMediaId = TryGetInt64(segment, "m");
                    AddMediaToken(tokens, slots, imgMediaId, isSticker, summary, allowMediaSlots);
                    break;

                case "mface":
                    string mfaceSummary = GetString(segment, "sum");
                    long? mfaceMediaId = TryGetInt64(segment, "m");
                    AddMediaToken(tokens, slots, mfaceMediaId, isSticker: true, mfaceSummary, allowMediaSlots);
                    break;

                case "audio":
                    int audioDuration = (int)GetInt64(segment, "d");
                    long? audioMediaId = TryGetInt64(segment, "m");
                    string audioBase = audioDuration > 0 ? $"语音 {audioDuration}s" : "语音";
                    tokens.Add(
                        LineToken.Literal(
                            audioMediaId is > 0
                                ? string.Create(CultureInfo.InvariantCulture, $"[{audioBase} | media:{audioMediaId.Value}]")
                                : $"[{audioBase}]"));
                    break;

                case "video":
                    int videoDuration = (int)GetInt64(segment, "d");
                    long? videoMediaId = TryGetInt64(segment, "m");
                    string videoBase = videoDuration > 0 ? $"视频 {videoDuration}s" : "视频";
                    tokens.Add(
                        LineToken.Literal(
                            videoMediaId is > 0
                                ? string.Create(CultureInfo.InvariantCulture, $"[{videoBase} | media:{videoMediaId.Value}]")
                                : $"[{videoBase}]"));
                    break;

                case "file":
                    string fileName = GetString(segment, "n");
                    long fileSize = GetInt64(segment, "z");
                    long? fileMediaId = TryGetInt64(segment, "m");
                    string fileBase = fileName.Length > 0 ? $"文件:{fileName}" : "文件";
                    if (fileSize > 0)
                        fileBase = $"{fileBase} {FormatCompactSize(fileSize)}";
                    tokens.Add(
                        LineToken.Literal(
                            fileMediaId is > 0
                                ? string.Create(CultureInfo.InvariantCulture, $"[{fileBase} | media:{fileMediaId.Value}]")
                                : $"[{fileBase}]"));
                    break;

                case "fwd":
                    AppendForwardPreview(segment, tokens, slots, memberNames);
                    break;

                case "app":
                    string appName = GetString(segment, "app");
                    tokens.Add(LineToken.Literal(appName.Length > 0 ? $"[卡片:{appName}]" : "[卡片消息]"));
                    break;

                case "md":
                    string md = TruncateText(GetString(segment, "v"));
                    if (md.Length > 0) tokens.Add(LineToken.Literal(md));
                    break;

                default:
                    if (type.Length > 0) tokens.Add(LineToken.Literal($"[{type}]"));
                    break;
            }
        }
    }

    private static void AddMediaToken(
        List<LineToken> tokens,
        List<MediaSlot> slots,
        long?           mediaId,
        bool            isSticker,
        string          summary,
        bool            allowMediaSlots)
    {
        string cleanSummary = summary.Trim().Trim('[', ']');
        string baseLabel = isSticker
            ? (cleanSummary.Length > 0 ? $"表情:{cleanSummary}" : "表情")
            : (cleanSummary.Length > 0 ? $"图片:{cleanSummary}" : "图片");
        string fallback = mediaId is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"[{baseLabel} | media:{mediaId.Value}]")
            : $"[{baseLabel}]";

        if (!allowMediaSlots || mediaId is null or <= 0)
        {
            tokens.Add(LineToken.Literal(fallback));
            return;
        }

        int key = slots.Count;
        slots.Add(
            new MediaSlot
            {
                Key          = key,
                MediaId      = mediaId,
                IsSticker    = isSticker,
                Summary      = cleanSummary,
                FallbackText = fallback
            });
        tokens.Add(LineToken.Media(key, isSticker, cleanSummary, fallback));
    }

    private static void AppendForwardPreview(
        JsonElement                       forward,
        List<LineToken>                   tokens,
        List<MediaSlot>                   slots,
        IReadOnlyDictionary<long, string> memberNames)
    {
        string title = GetString(forward, "title");
        if (!forward.TryGetProperty("msgs", out JsonElement msgs) || msgs.ValueKind != JsonValueKind.Array)
        {
            tokens.Add(LineToken.Literal(title.Length > 0 ? $"[合并转发:{title}]" : "[合并转发]"));
            return;
        }

        StringBuilder preview = new();
        preview.Append(title.Length > 0 ? $"[合并转发:{title}: " : "[合并转发: ");
        int shown = 0;
        int total = 0;
        foreach (JsonElement item in msgs.EnumerateArray())
        {
            total++;
            if (shown >= MAX_FORWARD_PREVIEW_ITEMS) continue;
            if (shown > 0) preview.Append(" | ");

            string sender = GetString(item, "n");
            if (sender.Length == 0 && TryGetInt64(item, "u") is { } uid && uid > 0)
                sender = FormatSpeaker(uid, memberNames);
            if (sender.Length > 0)
                preview.Append(sender).Append(": ");

            if (item.TryGetProperty("s", out JsonElement innerSegments) && innerSegments.ValueKind == JsonValueKind.Array)
            {
                List<LineToken> innerTokens = [];
                AppendArchiveSegmentArray(innerSegments, innerTokens, slots, memberNames, allowMediaSlots: false);
                foreach (LineToken inner in innerTokens) preview.Append(inner.FallbackText);
            }

            shown++;
        }

        if (total > shown)
            preview.Append(CultureInfo.InvariantCulture, $" ...(共 {total} 条)");
        preview.Append(']');
        tokens.Add(LineToken.Literal(preview.ToString()));
    }

    /// <summary>格式化发言者标识为 <c>群名片/昵称(QQ:号码)</c> 或 <c>QQ:号码</c>。</summary>
    public static string FormatSpeaker(long userId, IReadOnlyDictionary<long, string> memberNames)
    {
        if (userId <= 0) return "未知成员";
        return memberNames.TryGetValue(userId, out string? name) && !string.IsNullOrWhiteSpace(name)
            ? string.Create(CultureInfo.InvariantCulture, $"{name}(QQ:{userId})")
            : string.Create(CultureInfo.InvariantCulture, $"QQ:{userId}");
    }

    private static string TruncateText(string text)
    {
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        return normalized.Length > MAX_TEXT_ITEM_CHARS ? normalized[..MAX_TEXT_ITEM_CHARS] + "…" : normalized;
    }

    private static string FormatCompactSize(long bytes)
    {
        if (bytes >= 1024L * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.#}MB");
        if (bytes >= 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#}KB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes}B");
    }

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static long GetInt64(JsonElement element, string property) =>
        TryGetInt64(element, property) ?? 0;

    private static long? TryGetInt64(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out long parsed)
            ? parsed
            : null;

    private static readonly IReadOnlyDictionary<long, string> EmptyNames   = new Dictionary<long, string>();
    private static readonly IReadOnlySet<long>                EmptyLongSet = new HashSet<long>();

    private sealed class MemberCache
    {
        public required IReadOnlyDictionary<long, string> Names     { get; init; }
        public required DateTimeOffset                    ExpiresAt { get; init; }
    }

    private sealed class MediaSlot
    {
        public required int    Key          { get; init; }
        public required long?  MediaId      { get; init; }
        public required bool   IsSticker    { get; init; }
        public required string Summary      { get; init; }
        public required string FallbackText { get; init; }
    }
}

/// <summary>一次群聊记录查询的中间草稿：在完成 14 MiB 图片预算裁剪后调用 <see cref="RenderTimelineText" /> 生成最终文本。</summary>
public sealed class GroupHistoryDraft
{
    /// <summary>空草稿单例。</summary>
    public static GroupHistoryDraft Empty { get; } = new()
    {
        Messages     = [],
        Lines        = [],
        LoadedImages = [],
        LoadedKeys   = new HashSet<int>()
    };

    /// <summary>命中的原始归档消息列表（按时间升序）。</summary>
    public required IReadOnlyList<PluginChatMessage> Messages { get; init; }

    /// <summary>结构化待渲染消息行。</summary>
    internal IReadOnlyList<RenderedMessageLine> Lines { get; init; } = [];

    /// <summary>已下载并规范化的历史图片/表情包（按时间升序）。</summary>
    public required IReadOnlyList<IndexedMedia> LoadedImages { get; init; }

    /// <summary>成功载入的媒体槽位集合。</summary>
    internal IReadOnlySet<int> LoadedKeys { get; init; } = new HashSet<int>();

    /// <summary>本批最早一条消息游标（无记录时为 null）。</summary>
    public ChatArchiveCursor? OldestCursor { get; init; }

    /// <summary>本批最新一条消息游标（无记录时为 null）。</summary>
    public ChatArchiveCursor? LatestCursor { get; init; }

    /// <summary>
    /// 结合最终保留的图片槽位集合渲染时间线文本；被保留的图片标注为 <c>[图#N]</c> / <c>[表情图#N:摘要]</c>（编号与图片数组一一对应），
    /// 未载入或被预算舍弃的图片降级为文字占位。
    /// </summary>
    public string RenderTimelineText(IReadOnlyList<IndexedMedia> keptImages, int imageIndexOffset = 0)
    {
        if (Lines.Count == 0) return string.Empty;

        Dictionary<int, int> keyToNumber = new(keptImages.Count);
        for (int i = 0; i < keptImages.Count; i++)
            keyToNumber[keptImages[i].Key] = imageIndexOffset + i + 1;

        StringBuilder builder = new();
        for (int i = 0; i < Lines.Count; i++)
        {
            if (i > 0) builder.Append('\n');
            RenderedMessageLine line = Lines[i];
            builder.Append(line.Header);
            foreach (LineToken token in line.Tokens)
            {
                if (!token.IsMedia)
                {
                    builder.Append(token.FallbackText);
                    continue;
                }

                if (keyToNumber.TryGetValue(token.MediaKey, out int number))
                {
                    if (token.IsSticker)
                    {
                        builder.Append(
                            token.Summary.Length > 0
                                ? string.Create(CultureInfo.InvariantCulture, $"[表情图#{number}:{token.Summary}]")
                                : string.Create(CultureInfo.InvariantCulture, $"[表情图#{number}]"));
                    }
                    else
                    {
                        builder.Append(
                            token.Summary.Length > 0
                                ? string.Create(CultureInfo.InvariantCulture, $"[图#{number}:{token.Summary}]")
                                : string.Create(CultureInfo.InvariantCulture, $"[图#{number}]"));
                    }
                }
                else
                {
                    builder.Append(token.FallbackText);
                }
            }
        }

        return builder.ToString();
    }
}

internal sealed class RenderedMessageLine
{
    public required long                    MessageId { get; init; }
    public required string                  Header    { get; init; }
    public required IReadOnlyList<LineToken> Tokens   { get; init; }
}

internal readonly struct LineToken
{
    public bool   IsMedia      { get; init; }
    public int    MediaKey     { get; init; }
    public bool   IsSticker    { get; init; }
    public string Summary      { get; init; }
    public string FallbackText { get; init; }

    public static LineToken Literal(string text) =>
        new()
        {
            IsMedia      = false,
            FallbackText = text
        };

    public static LineToken Media(int key, bool isSticker, string summary, string fallbackText) =>
        new()
        {
            IsMedia      = true,
            MediaKey     = key,
            IsSticker    = isSticker,
            Summary      = summary,
            FallbackText = fallbackText
        };
}

/// <summary>
/// 单次用户提问生命周期内的群聊历史工具状态追踪器：按 <c>TurnId</c> 维护本轮累计已拉取条数（防超过 100 条）、
/// 最早游标与已下发消息集合，在提问结束时立即清理。线程安全。
/// </summary>
public sealed class GeminiTurnHistoryTracker
{
    private readonly ConcurrentDictionary<string, TurnHistoryState> _turns = new(StringComparer.Ordinal);

    /// <summary>开始追踪一轮提问的工具拉取状态。</summary>
    public IDisposable BeginTurn(
        string                             turnId,
        ChatArchiveCursor?                 oldestCursor,
        IEnumerable<long>                  initialSeenMessageIds,
        IReadOnlyDictionary<long, string>  memberNames,
        IReadOnlyList<PluginChatMessage>?  initialHistoryMessages = null)
    {
        TurnHistoryState state = new(oldestCursor, initialSeenMessageIds, memberNames, initialHistoryMessages);
        _turns[turnId] = state;
        return new Scope(this, turnId);
    }

    /// <summary>读取指定轮次的追踪状态；非群聊会话或已结束时返回 null。</summary>
    internal TurnHistoryState? TryGet(string turnId) =>
        turnId.Length > 0 && _turns.TryGetValue(turnId, out TurnHistoryState? state) ? state : null;

    private sealed class Scope : IDisposable
    {
        private readonly GeminiTurnHistoryTracker _owner;
        private readonly string                   _turnId;

        public Scope(GeminiTurnHistoryTracker owner, string turnId)
        {
            _owner  = owner;
            _turnId = turnId;
        }

        public void Dispose() => _owner._turns.TryRemove(_turnId, out _);
    }
}

internal sealed class TurnHistoryState
{
    private readonly Lock                       _sync = new();
    private readonly HashSet<long>              _seenMessageIds;
    private readonly Dictionary<long, string?>  _authorizedMedia = [];
    private          int                        _toolFetchedCount;
    private          ChatArchiveCursor?         _oldestCursor;

    public TurnHistoryState(
        ChatArchiveCursor?                oldestCursor,
        IEnumerable<long>                 initialSeenMessageIds,
        IReadOnlyDictionary<long, string> memberNames,
        IReadOnlyList<PluginChatMessage>? initialHistoryMessages = null)
    {
        _oldestCursor   = oldestCursor;
        _seenMessageIds = [.. initialSeenMessageIds];
        MemberNames     = memberNames;
        if (initialHistoryMessages is { Count: > 0 })
            IndexAuthorizedMediaLocked(initialHistoryMessages);
    }

    public IReadOnlyDictionary<long, string> MemberNames { get; }

    public int RemainingBudget(int maxPerTurn)
    {
        lock (_sync)
        {
            return Math.Max(0, maxPerTurn - _toolFetchedCount);
        }
    }

    public ChatArchiveCursor? GetOldestCursor()
    {
        lock (_sync)
        {
            return _oldestCursor;
        }
    }

    public IReadOnlySet<long> SnapshotSeenMessageIds()
    {
        lock (_sync)
        {
            return new HashSet<long>(_seenMessageIds);
        }
    }

    public bool TryGetAuthorizedMedia(long mediaId, out string? fileName)
    {
        lock (_sync)
        {
            return _authorizedMedia.TryGetValue(mediaId, out fileName);
        }
    }

    public void RecordFetched(IReadOnlyList<PluginChatMessage> messages, ChatArchiveCursor? oldestCursor)
    {
        lock (_sync)
        {
            _toolFetchedCount += messages.Count;
            foreach (PluginChatMessage message in messages)
                _seenMessageIds.Add(message.MessageId);
            IndexAuthorizedMediaLocked(messages);

            if (oldestCursor is { } candidate
                && (_oldestCursor is null
                    || candidate.SentAt < _oldestCursor.Value.SentAt
                    || (candidate.SentAt == _oldestCursor.Value.SentAt && candidate.RowId < _oldestCursor.Value.RowId)))
            {
                _oldestCursor = candidate;
            }
        }
    }

    private void IndexAuthorizedMediaLocked(IReadOnlyList<PluginChatMessage> messages)
    {
        foreach (PluginChatMessage message in messages)
        {
            if (string.IsNullOrWhiteSpace(message.SegmentsJson)) continue;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(message.SegmentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    CollectMediaIdsLocked(doc.RootElement);
            }
            catch (JsonException)
            {
                // 忽略损坏 JSON。
            }
        }
    }

    private void CollectMediaIdsLocked(JsonElement array)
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
                _authorizedMedia[mid] = name;
            }

            // 递归扫描引用消息（reply.s）与合并转发（fwd.msgs[].s）中出现的合法归档媒体 ID。
            if (item.TryGetProperty("s", out JsonElement replySegs) && replySegs.ValueKind == JsonValueKind.Array)
                CollectMediaIdsLocked(replySegs);

            if (item.TryGetProperty("msgs", out JsonElement msgs) && msgs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement fwdMsg in msgs.EnumerateArray())
                {
                    if (fwdMsg.TryGetProperty("s", out JsonElement inner) && inner.ValueKind == JsonValueKind.Array)
                        CollectMediaIdsLocked(inner);
                }
            }
        }
    }
}
