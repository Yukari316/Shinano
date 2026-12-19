using Sora.Core.Types;
using Sora.Entities.Message;
using Sora.Entities.Segments;

namespace Shinano.Framework.Commands;

/// <summary>指令消息体的便捷处理方法。</summary>
public static class MessageBodyExtensions
{
    /// <summary>
    /// 剥离消息开头可选的空白文本与单个指向当前 Bot（<paramref name="selfId" />）的 <c>@</c> 段，
    /// 以及紧随其后的空白文本段和首个文本段的前导空白。
    /// 若消息不以指向 <paramref name="selfId" /> 的 <c>@</c> 开头（或 <paramref name="selfId" /> 为默认值），原样返回 <paramref name="body" />。
    /// </summary>
    public static MessageBody StripLeadingSelfMention(this MessageBody body, UserId selfId)
    {
        if (selfId == default || body.Count == 0)
            return body;

        int index = 0;
        while (index < body.Count && body[index] is TextSegment leading && string.IsNullOrWhiteSpace(leading.Text))
            index++;

        if (index >= body.Count || body[index] is not MentionSegment mention || mention.Target != selfId)
            return body;

        // 跳过单个前导 @Bot 及其后的纯空白文本段，后续若有其他 @ 段则保留给调用方判定。
        int next = index + 1;
        while (next < body.Count && body[next] is TextSegment trailing && string.IsNullOrWhiteSpace(trailing.Text))
            next++;

        if (next >= body.Count)
            return new MessageBody();

        List<Segment> stripped = new(body.Count - next);
        if (body[next] is TextSegment firstText)
        {
            stripped.Add(firstText with { Text = firstText.Text.TrimStart() });
            next++;
        }

        for (int i = next; i < body.Count; i++)
            stripped.Add(body[i]);

        return new MessageBody(stripped);
    }
}
