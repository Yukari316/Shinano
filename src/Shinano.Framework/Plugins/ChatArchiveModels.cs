namespace Shinano.Framework.Plugins;

/// <summary>定位一条归档消息的复合游标（发送时间 + 行 ID），避免同一秒内多条消息产生漏读或重复。</summary>
public readonly struct ChatArchiveCursor
{
    /// <summary>消息发送时间（UTC）。</summary>
    public required DateTimeOffset SentAt { get; init; }

    /// <summary>数据库自增行 ID。</summary>
    public required long RowId { get; init; }
}

/// <summary>群聊归档消息的查询条件。</summary>
public sealed class GroupChatQuery
{
    /// <summary>目标群号。</summary>
    public required long GroupId { get; init; }

    /// <summary>可选：仅查询指定发言者的消息。</summary>
    public long? SenderId { get; init; }

    /// <summary>是否排除机器人自身账号发出的消息，默认 true。</summary>
    public bool ExcludeBotMessages { get; init; } = true;

    /// <summary>可选：排除指定的协议消息 ID（如当前正在处理的触发消息）。</summary>
    public long? ExcludeMessageId { get; init; }

    /// <summary>可选：仅查询严格晚于该游标的消息。</summary>
    public ChatArchiveCursor? After { get; init; }

    /// <summary>可选：仅查询严格早于该游标的消息。</summary>
    public ChatArchiveCursor? Before { get; init; }

    /// <summary>可选：时间下界（包含，<c>sent_at &gt;= From</c>）。</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>可选：时间上界（不包含，<c>sent_at &lt; To</c>）。</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>本次最多返回的消息条数。</summary>
    public int Limit { get; init; } = 20;

    /// <summary>为 true 时取满足条件的最新 <see cref="Limit" /> 条，为 false 时取最早 <see cref="Limit" /> 条；返回结果均按时间升序。</summary>
    public bool TakeLatest { get; init; } = true;
}

/// <summary>好友私聊归档消息的查询条件。</summary>
public sealed class PrivateChatQuery
{
    /// <summary>目标好友 QQ 号。</summary>
    public required long FriendUserId { get; init; }

    /// <summary>是否排除机器人自身账号发出的消息，默认 true。</summary>
    public bool ExcludeBotMessages { get; init; } = true;

    /// <summary>可选：排除指定的协议消息 ID（如当前正在处理的触发消息）。</summary>
    public long? ExcludeMessageId { get; init; }

    /// <summary>可选：仅查询严格晚于该游标的消息。</summary>
    public ChatArchiveCursor? After { get; init; }

    /// <summary>可选：仅查询严格早于该游标的消息。</summary>
    public ChatArchiveCursor? Before { get; init; }

    /// <summary>可选：时间下界（包含，<c>sent_at &gt;= From</c>）。</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>可选：时间上界（不包含，<c>sent_at &lt; To</c>）。</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>本次最多返回的消息条数。</summary>
    public int Limit { get; init; } = 20;

    /// <summary>为 true 时取满足条件的最新 <see cref="Limit" /> 条，为 false 时取最早 <see cref="Limit" /> 条；返回结果均按时间升序。</summary>
    public bool TakeLatest { get; init; } = true;
}

/// <summary>从聊天归档中读取的一条只读消息记录。</summary>
public sealed class PluginChatMessage
{
    /// <summary>归档表行 ID。</summary>
    public required long RowId { get; init; }

    /// <summary>消息发送时间（UTC）。</summary>
    public required DateTimeOffset SentAt { get; init; }

    /// <summary>所属会话 ID（群聊为群号）。</summary>
    public required long ConversationId { get; init; }

    /// <summary>发言者 QQ 号。</summary>
    public required long SenderId { get; init; }

    /// <summary>协议消息 ID。</summary>
    public required long MessageId { get; init; }

    /// <summary>纯文本内容（无文本段时为 null）。</summary>
    public string? Text { get; init; }

    /// <summary>精简段 JSON（纯文本消息为 null）。</summary>
    public string? SegmentsJson { get; init; }

    /// <summary>是否仍有媒体或合并转发在后台归档中。</summary>
    public bool HasMediaPending { get; init; }

    /// <summary>是否有媒体或合并转发内容缺失。</summary>
    public bool HasContentMissing { get; init; }
}

/// <summary>聊天媒体只读流。</summary>
public sealed class PluginChatMediaStream : IAsyncDisposable, IDisposable
{
    /// <summary>媒体字节流。</summary>
    public required Stream Content { get; init; }

    /// <summary>MIME 类型。</summary>
    public required string MediaType { get; init; }

    /// <summary>对象大小（字节）。</summary>
    public required long Size { get; init; }

    /// <inheritdoc />
    public void Dispose() => Content.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}
