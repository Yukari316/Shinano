using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// Gemini 插件内置的只读 Agent 工具（<c>gemini_fetch_group_history</c>）：
/// 仅在群共享会话中暴露且严格限定查询当前群归档记录，支持按游标往前翻页、按发言者查最近发言、
/// 按消息 ID 或某人最新发言锚点拉取前后上下文。单次上限 30 条、单轮提问累计上限 100 条。
/// </summary>
public sealed class GeminiGroupHistoryTool
{
    /// <summary>工具唯一名称。</summary>
    public const string TOOL_NAME = "gemini_fetch_group_history";

    /// <summary>单次工具调用最多返回的群聊记录条数。</summary>
    public const int MAX_CALL_MESSAGES = 30;

    /// <summary>单次用户提问内通过工具累计拉取的群聊记录上限。</summary>
    public const int MAX_TURN_MESSAGES = 100;

    private const int DEFAULT_LIST_LIMIT   = 15;
    private const int DEFAULT_AROUND_COUNT = 5;
    private const int MAX_AROUND_SIDE      = 15;

    private readonly GeminiGroupHistoryReader    _reader;
    private readonly GeminiTurnHistoryTracker    _tracker;
    private readonly IPluginConfig<GeminiConfig> _config;

    /// <summary>创建内置群聊记录工具。</summary>
    public GeminiGroupHistoryTool(
        GeminiGroupHistoryReader    reader,
        GeminiTurnHistoryTracker    tracker,
        IPluginConfig<GeminiConfig> config)
    {
        _reader  = reader;
        _tracker = tracker;
        _config  = config;
    }

    /// <summary>构造向宿主 <see cref="IPluginAgentTools" /> 登记的工具定义。</summary>
    public AgentToolDefinition CreateDefinition() =>
        new()
        {
            Name             = TOOL_NAME,
            DisplayName      = "拉取当前群聊记录",
            Description      = "查询当前群聊的历史聊天记录（含文字、图片与表情包，已排除 Bot 自身与个人私密对话）。支持往前翻页、按发言者 QQ 号查询最近发言、按消息 ID 或某人最新发言拉取前后上下文。",
            ParametersSchema = BuildParametersSchema(),
            IsReadOnly       = true,
            AllowedSessions  = AgentSessionKind.GroupShared,
            ExecuteAsync     = ExecuteAsync
        };

    /// <summary>执行一次群聊记录查询。</summary>
    public async Task<AgentToolResult> ExecuteAsync(
        AgentToolInvocationContext context,
        JsonElement                arguments,
        CancellationToken          cancellationToken)
    {
        if (context.SessionKind != AgentSessionKind.GroupShared || context.GroupId <= 0)
            return AgentToolResult.Failure("仅在群聊共享会话中允许拉取当前群聊记录");

        TurnHistoryState? turnState = _tracker.TryGet(context.TurnId);
        int remainingTurnBudget = turnState?.RemainingBudget(MAX_TURN_MESSAGES) ?? MAX_TURN_MESSAGES;
        if (remainingTurnBudget <= 0)
            return AgentToolResult.Success($"本轮已达到群聊记录工具累计拉取上限（{MAX_TURN_MESSAGES} 条），请直接结合已有上下文回答。");

        string mode = ReadString(arguments, "mode");
        if (mode.Length == 0)
            return AgentToolResult.Failure("缺少必填参数 mode（可选值：before、by_sender、around_message、around_sender_latest）");

        GeminiConfig config = _config.Value;
        string prefix = config.TriggerPrefix.Trim();
        bool includeImages = ReadBool(arguments, "include_images", defaultValue: true);
        int maxImages = includeImages ? Math.Clamp(config.HistoryMaxImages, 0, 30) : 0;
        IReadOnlyDictionary<long, string> memberNames = turnState?.MemberNames
                                                        ?? await _reader.GetMemberNamesAsync(context.GroupId, cancellationToken);

        GroupHistoryDraft draft;
        switch (mode)
        {
            case "before":
            {
                int limit = Math.Min(Math.Clamp(ReadInt(arguments, "limit", DEFAULT_LIST_LIMIT), 1, MAX_CALL_MESSAGES), remainingTurnBudget);
                long? beforeMessageId = TryReadInt64(arguments, "before_message_id");
                ChatArchiveCursor? cursor = beforeMessageId is { } mid && mid > 0
                    ? await _reader.ResolveCursorByMessageIdAsync(context.GroupId, mid, cancellationToken)
                    : turnState?.GetOldestCursor();
                if (beforeMessageId is { } requestedMid && requestedMid > 0 && cursor is null)
                    return AgentToolResult.Success($"未在当前群归档中找到消息 msg:{requestedMid}，无法定位更早记录。");

                IReadOnlySet<long> skipIds = turnState?.SnapshotSeenMessageIds() ?? new HashSet<long>();
                draft = await _reader.FetchBeforeAsync(
                    context.GroupId,
                    context.TriggerMessageId,
                    cursor,
                    skipIds,
                    limit,
                    maxImages,
                    prefix,
                    memberNames,
                    cancellationToken);
                break;
            }

            case "by_sender":
            {
                long senderId = TryReadInt64(arguments, "sender_id") ?? 0;
                if (senderId <= 0)
                    return AgentToolResult.Failure("mode=by_sender 时必须提供有效的正整数 sender_id（QQ 号）");

                int limit = Math.Min(Math.Clamp(ReadInt(arguments, "limit", DEFAULT_LIST_LIMIT), 1, MAX_CALL_MESSAGES), remainingTurnBudget);
                draft = await _reader.FetchBySenderAsync(
                    context.GroupId,
                    senderId,
                    context.TriggerMessageId,
                    limit,
                    maxImages,
                    prefix,
                    memberNames,
                    cancellationToken);
                break;
            }

            case "around_message":
            {
                long anchorMessageId = TryReadInt64(arguments, "anchor_message_id") ?? 0;
                if (anchorMessageId <= 0)
                    return AgentToolResult.Failure("mode=around_message 时必须提供有效的正整数 anchor_message_id");

                (int beforeCount, int afterCount) = ResolveAroundCounts(arguments, remainingTurnBudget);
                draft = await _reader.FetchAroundMessageAsync(
                    context.GroupId,
                    anchorMessageId,
                    beforeCount,
                    afterCount,
                    maxImages,
                    prefix,
                    memberNames,
                    cancellationToken);
                break;
            }

            case "around_sender_latest":
            {
                long senderId = TryReadInt64(arguments, "sender_id") ?? 0;
                if (senderId <= 0)
                    return AgentToolResult.Failure("mode=around_sender_latest 时必须提供有效的正整数 sender_id（QQ 号）");

                (int beforeCount, int afterCount) = ResolveAroundCounts(arguments, remainingTurnBudget);
                draft = await _reader.FetchAroundSenderLatestAsync(
                    context.GroupId,
                    senderId,
                    context.TriggerMessageId,
                    beforeCount,
                    afterCount,
                    maxImages,
                    prefix,
                    memberNames,
                    cancellationToken);
                break;
            }

            default:
                return AgentToolResult.Failure($"不支持的 mode 值：{mode}（可选值：before、by_sender、around_message、around_sender_latest）");
        }

        if (draft.Messages.Count == 0)
            return AgentToolResult.Success("未查询到符合条件的更早或相关群聊记录。");

        turnState?.RecordFetched(draft.Messages, draft.OldestCursor);
        GeminiImageBudgetResult budgeted = GeminiImageCompressor.FitHistoryOnlyWithinBudget(
            draft.LoadedImages,
            GeminiApiClient.MAX_INLINE_MEDIA_BYTES);
        string timeline = draft.RenderTimelineText(budgeted.KeptHistoryImages);
        int remainingAfter = turnState?.RemainingBudget(MAX_TURN_MESSAGES) ?? Math.Max(0, remainingTurnBudget - draft.Messages.Count);

        string header = string.Create(
            CultureInfo.InvariantCulture,
            $"[群聊记录查询结果：返回 {draft.Messages.Count} 条，附带图片 {budgeted.KeptHistoryImages.Count} 张，本轮剩余可拉取额度 {remainingAfter} 条]");
        AgentToolImage[] images =
        [
            .. budgeted.KeptHistoryImages.Select(item => new AgentToolImage
            {
                MediaType = item.Media.MediaType,
                Data      = item.Media.Data
            })
        ];

        return AgentToolResult.Success($"{header}\n{timeline}", images);
    }

    private static (int BeforeCount, int AfterCount) ResolveAroundCounts(JsonElement arguments, int remainingTurnBudget)
    {
        int maxTotal = Math.Min(MAX_CALL_MESSAGES, remainingTurnBudget);
        int before = Math.Clamp(ReadInt(arguments, "before_count", DEFAULT_AROUND_COUNT), 0, MAX_AROUND_SIDE);
        int after = Math.Clamp(ReadInt(arguments, "after_count", DEFAULT_AROUND_COUNT), 0, MAX_AROUND_SIDE);
        // 锚点本身占 1 条，确保 before + 1 + after 不超过本次允许返回的总条数。
        int sideBudget = Math.Max(0, maxTotal - 1);
        while (before + after > sideBudget)
        {
            if (after >= before && after > 0) after--;
            else if (before > 0) before--;
            else break;
        }

        return (before, after);
    }

    private static JsonObject BuildParametersSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["mode"] = new JsonObject
                {
                    ["type"]        = "string",
                    ["description"] = "查询模式：before=拉取某条消息之前的更早记录；by_sender=拉取指定 QQ 号成员的最近发言；around_message=拉取指定消息 ID 前后的上下文；around_sender_latest=定位指定成员最新发言并拉取前后上下文。",
                    ["enum"]        = new JsonArray("before", "by_sender", "around_message", "around_sender_latest")
                },
                ["limit"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "用于 before 或 by_sender 模式的返回条数上限（1 到 30，默认 15）。",
                    ["minimum"]     = 1,
                    ["maximum"]     = MAX_CALL_MESSAGES
                },
                ["before_message_id"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "用于 before 模式：拉取早于此消息 ID（msg:数字）的记录；省略时从当前已见最早一条继续往前翻页。"
                },
                ["sender_id"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "用于 by_sender 或 around_sender_latest 模式：目标群成员的 QQ 号。"
                },
                ["anchor_message_id"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "用于 around_message 模式：作为锚点的消息 ID（msg:数字）。"
                },
                ["before_count"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "用于 around_message / around_sender_latest 模式：锚点之前拉取的条数（0 到 15，默认 5）。",
                    ["minimum"]     = 0,
                    ["maximum"]     = MAX_AROUND_SIDE
                },
                ["after_count"] = new JsonObject
                {
                    ["type"]        = "integer",
                    ["description"] = "用于 around_message / around_sender_latest 模式：锚点之后拉取的条数（0 到 15，默认 5）。",
                    ["minimum"]     = 0,
                    ["maximum"]     = MAX_AROUND_SIDE
                },
                ["include_images"] = new JsonObject
                {
                    ["type"]        = "boolean",
                    ["description"] = "是否附带历史消息中的图片与表情包，默认 true。"
                }
            },
            ["required"] = new JsonArray("mode")
        };

    private static string ReadString(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out JsonElement element)
        && element.ValueKind == JsonValueKind.String
            ? element.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static int ReadInt(JsonElement arguments, string name, int defaultValue)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out JsonElement element))
            return defaultValue;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int parsed))
            return parsed;
        if (element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fromString))
            return fromString;
        return defaultValue;
    }

    private static long? TryReadInt64(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out JsonElement element))
            return null;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out long parsed))
            return parsed;
        if (element.ValueKind == JsonValueKind.String && long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long fromString))
            return fromString;
        return null;
    }

    private static bool ReadBool(JsonElement arguments, string name, bool defaultValue)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out JsonElement element))
            return defaultValue;
        return element.ValueKind switch
        {
            JsonValueKind.True  => true,
            JsonValueKind.False => false,
            _                   => defaultValue
        };
    }
}
