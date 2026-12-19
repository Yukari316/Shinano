using System.Globalization;
using System.Text;
using System.Text.Json;
using Sora.Entities.Message;
using Sora.Entities.Segments;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// Gemini 聊天触发与消息段解析器：按消息段顺序严格区分群共享会话、群内个人会话与忽略项，
/// 避免将 <c>@他人 #消息</c>、<c>@全体 #消息</c> 或 <c>[引用][@非bot][#消息]</c> 误判为触发，
/// 并在提取提问正文时保留正文中后段的 <c>@</c> 成员信息供模型调用工具按人检索上下文。
/// </summary>
public static class GeminiTriggerParser
{
    private static readonly string[] ResetCommands = ["新对话", "重置", "reset", "clear"];

    /// <summary>尝试解析一条收到消息的触发类型与前缀后正文；不满足触发规则时返回 null。</summary>
    /// <param name="body">消息体。</param>
    /// <param name="isGroup">是否为群聊。</param>
    /// <param name="selfId">当前机器人账号（<c>self_id</c>）。</param>
    /// <param name="prefix">已去除首尾空白的触发前缀。</param>
    /// <param name="resolveMemberName">可选：按 QQ 号解析群名片或昵称的回调。</param>
    public static GeminiTriggerMatch? TryParse(
        MessageBody          body,
        bool                 isGroup,
        long                 selfId,
        string               prefix,
        Func<long, string?>? resolveMemberName = null)
    {
        if (string.IsNullOrEmpty(prefix) || body.Count == 0)
            return null;

        int index = 0;
        // 允许消息最前面携带引用段与空白文本。
        while (index < body.Count && (body[index] is ReplySegment || IsWhitespaceText(body[index])))
            index++;

        if (index >= body.Count)
            return null;

        GeminiSessionKind sessionKind;
        switch (body[index])
        {
            case MentionAllSegment:
                return null;

            case MentionSegment mention:
                // 仅群聊下 [@bot][#消息] 与 [引用][@bot][#消息] 触发个人会话；@非bot 一律忽略。
                if (!isGroup || selfId <= 0 || (long)mention.Target != selfId)
                    return null;

                index++;
                while (index < body.Count && IsWhitespaceText(body[index]))
                    index++;

                if (index >= body.Count || body[index] is not TextSegment personalText)
                    return null;
                if (!StartsWithPrefix(personalText.Text, prefix, out string personalRemainder))
                    return null;

                sessionKind = GeminiSessionKind.GroupPersonal;
                return BuildMatch(body, sessionKind, index, personalRemainder, resolveMemberName);

            case TextSegment text:
                if (!StartsWithPrefix(text.Text, prefix, out string sharedRemainder))
                    return null;

                sessionKind = isGroup ? GeminiSessionKind.GroupShared : GeminiSessionKind.Private;
                return BuildMatch(body, sessionKind, index, sharedRemainder, resolveMemberName);

            case ImageSegment or AudioSegment or VideoSegment or FileSegment:
                // 允许用户先发图/语音/视频/文件再打 #消息（不带前置 @）；若媒体后先出现 @ 则按非标准触发忽略。
                while (index < body.Count && (body[index] is ImageSegment or AudioSegment or VideoSegment or FileSegment || IsWhitespaceText(body[index])))
                    index++;

                if (index >= body.Count || body[index] is not TextSegment afterImageText)
                    return null;
                if (!StartsWithPrefix(afterImageText.Text, prefix, out string afterImageRemainder))
                    return null;

                sessionKind = isGroup ? GeminiSessionKind.GroupShared : GeminiSessionKind.Private;
                return BuildMatch(body, sessionKind, index, afterImageRemainder, resolveMemberName);

            default:
                return null;
        }
    }

    /// <summary>判断前缀后文本是否为清空上下文指令。</summary>
    public static bool IsResetCommand(string afterPrefix) =>
        ResetCommands.Any(command => string.Equals(afterPrefix, command, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 判断归档表中的一条群聊精简段 JSON 是否为 <c>@Bot #...</c>（或 <c>[引用][@Bot][#...]</c>）个人对话触发消息，
    /// 供群共享会话拉取群聊历史时排除个人对话提问。
    /// </summary>
    public static bool IsArchivedPersonalTrigger(string? segmentsJson, long selfId, string prefix)
    {
        if (string.IsNullOrWhiteSpace(segmentsJson) || selfId <= 0 || string.IsNullOrEmpty(prefix))
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse(segmentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return false;

            JsonElement[] segments = [.. document.RootElement.EnumerateArray()];
            int index = 0;
            while (index < segments.Length && (IsArchiveSegmentType(segments[index], "reply") || IsArchiveWhitespaceText(segments[index])))
                index++;

            if (index >= segments.Length || !IsArchiveSegmentType(segments[index], "at"))
                return false;
            if (!segments[index].TryGetProperty("u", out JsonElement userElement)
                || userElement.ValueKind != JsonValueKind.Number
                || !userElement.TryGetInt64(out long targetUserId)
                || targetUserId != selfId)
                return false;

            index++;
            while (index < segments.Length && IsArchiveWhitespaceText(segments[index]))
                index++;

            if (index >= segments.Length || !IsArchiveSegmentType(segments[index], "text"))
                return false;

            string text = segments[index].TryGetProperty("v", out JsonElement textElement) && textElement.ValueKind == JsonValueKind.String
                ? textElement.GetString() ?? string.Empty
                : string.Empty;
            return StartsWithPrefix(text, prefix, out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>把消息体中的文本与 <c>@</c> 段格式化为保留成员标识的正文文本。</summary>
    public static string FormatBodyTextWithMentions(MessageBody body, Func<long, string?>? resolveMemberName = null)
    {
        StringBuilder builder = new();
        foreach (Segment segment in body)
            AppendSegmentText(builder, segment, resolveMemberName);
        return builder.ToString().Trim();
    }

    private static GeminiTriggerMatch BuildMatch(
        MessageBody          body,
        GeminiSessionKind    sessionKind,
        int                  prefixSegmentIndex,
        string               firstRemainder,
        Func<long, string?>? resolveMemberName)
    {
        StringBuilder prompt = new();
        prompt.Append(firstRemainder);
        List<long> mentionedUserIds = [];
        bool hasTrailingMention = false;

        for (int i = prefixSegmentIndex + 1; i < body.Count; i++)
        {
            Segment segment = body[i];
            if (segment is MentionSegment mention)
            {
                hasTrailingMention = true;
                long targetId = (long)mention.Target;
                if (targetId > 0 && !mentionedUserIds.Contains(targetId))
                    mentionedUserIds.Add(targetId);
            }
            else if (segment is MentionAllSegment)
            {
                hasTrailingMention = true;
            }

            AppendSegmentText(prompt, segment, resolveMemberName);
        }

        string afterPrefix = prompt.ToString().Trim();
        bool hasAnyMedia = body.Any(s => s is ImageSegment or AudioSegment or VideoSegment or FileSegment);
        bool hasImageOrReply = hasAnyMedia || body.OfType<ReplySegment>().Any();
        bool isReset = !hasTrailingMention && !hasAnyMedia && IsResetCommand(afterPrefix);

        return new GeminiTriggerMatch
        {
            SessionKind      = sessionKind,
            AfterPrefix      = afterPrefix,
            HasImageOrReply  = hasImageOrReply,
            IsResetCommand   = isReset,
            MentionedUserIds = mentionedUserIds
        };
    }

    private static void AppendSegmentText(StringBuilder builder, Segment segment, Func<long, string?>? resolveMemberName)
    {
        switch (segment)
        {
            case TextSegment text:
                builder.Append(text.Text);
                break;

            case MentionSegment mention:
                long targetId = (long)mention.Target;
                string? displayName = !string.IsNullOrWhiteSpace(mention.Name)
                    ? mention.Name.Trim()
                    : resolveMemberName?.Invoke(targetId);
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    builder.Append(
                        CultureInfo.InvariantCulture,
                        $"@{displayName}(QQ:{targetId})");
                }
                else
                {
                    builder.Append(CultureInfo.InvariantCulture, $"@QQ:{targetId}");
                }

                break;

            case MentionAllSegment:
                builder.Append("@全体成员");
                break;
        }
    }

    private static bool StartsWithPrefix(string rawText, string prefix, out string remainder)
    {
        ReadOnlySpan<char> trimmedStart = rawText.AsSpan().TrimStart();
        if (!trimmedStart.StartsWith(prefix.AsSpan(), StringComparison.Ordinal))
        {
            remainder = string.Empty;
            return false;
        }

        remainder = trimmedStart[prefix.Length..].ToString();
        return true;
    }

    private static bool IsWhitespaceText(Segment segment) =>
        segment is TextSegment text && string.IsNullOrWhiteSpace(text.Text);

    private static bool IsArchiveSegmentType(JsonElement element, string expectedType) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty("t", out JsonElement typeElement)
        && typeElement.ValueKind == JsonValueKind.String
        && string.Equals(typeElement.GetString(), expectedType, StringComparison.Ordinal);

    private static bool IsArchiveWhitespaceText(JsonElement element) =>
        IsArchiveSegmentType(element, "text")
        && (!element.TryGetProperty("v", out JsonElement textElement)
            || textElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(textElement.GetString()));
}

/// <summary>成功匹配到 Gemini 触发规则的解析结果。</summary>
public sealed class GeminiTriggerMatch
{
    /// <summary>目标会话类型（群共享、群内个人或好友私聊）。</summary>
    public required GeminiSessionKind SessionKind { get; init; }

    /// <summary>去掉前缀并保留正文中后段 <c>@</c> 标识后的文本。</summary>
    public required string AfterPrefix { get; init; }

    /// <summary>原消息是否包含图片或引用段。</summary>
    public required bool HasImageOrReply { get; init; }

    /// <summary>是否为清空当前会话上下文的重置指令。</summary>
    public required bool IsResetCommand { get; init; }

    /// <summary>提问正文中后段 <c>@</c> 提及的成员 QQ 号列表。</summary>
    public IReadOnlyList<long> MentionedUserIds { get; init; } = [];
}
