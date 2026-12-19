namespace Shinano.Framework.Plugins;

/// <summary>
/// 当前机器人账号的只读聊天记录与聊天媒体查询能力，由宿主直查 PostgreSQL 归档表与 RustFS 聊天媒体 bucket，
/// 不依赖协议端历史接口。接口不设单轮对话条数硬上限，由调用方按自身业务场景控制查询窗口。
/// </summary>
public interface IPluginChatArchive
{
    /// <summary>
    /// 按条件查询群聊归档消息，结果统一按时间升序（<c>sent_at ASC, id ASC</c>）返回。
    /// 当 <see cref="GroupChatQuery.TakeLatest" /> 为 true 时截取最新的 <see cref="GroupChatQuery.Limit" /> 条后再按时间升序排列。
    /// </summary>
    Task<IReadOnlyList<PluginChatMessage>> QueryGroupMessagesAsync(GroupChatQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// 以指定协议消息 ID 为锚点，拉取同一群聊中该消息之前最多 <paramref name="beforeCount" /> 条与之后最多
    /// <paramref name="afterCount" /> 条消息（包含锚点本身，除非被排除），按时间升序返回。锚点不存在时返回空列表。
    /// </summary>
    Task<IReadOnlyList<PluginChatMessage>> GetGroupMessagesAroundAsync(
        long              groupId,
        long              anchorMessageId,
        int               beforeCount,
        int               afterCount,
        bool              excludeBotMessages,
        CancellationToken cancellationToken);

    /// <summary>查询指定成员在群聊中最新的一条已归档消息；不存在时返回 null。</summary>
    Task<PluginChatMessage?> FindLatestGroupMessageAsync(
        long              groupId,
        long              senderId,
        long?             excludeMessageId,
        CancellationToken cancellationToken);

    /// <summary>
    /// 按条件查询好友私聊归档消息，结果统一按时间升序（<c>sent_at ASC, id ASC</c>）返回。
    /// 当 <see cref="PrivateChatQuery.TakeLatest" /> 为 true 时截取最新的 <see cref="PrivateChatQuery.Limit" /> 条后再按时间升序排列。
    /// </summary>
    Task<IReadOnlyList<PluginChatMessage>> QueryPrivateMessagesAsync(PrivateChatQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// 以指定协议消息 ID 为锚点，拉取同一好友私聊中该消息之前最多 <paramref name="beforeCount" /> 条与之后最多
    /// <paramref name="afterCount" /> 条消息（包含锚点本身，除非被排除），按时间升序返回。锚点不存在时返回空列表。
    /// </summary>
    Task<IReadOnlyList<PluginChatMessage>> GetPrivateMessagesAroundAsync(
        long              friendUserId,
        long              anchorMessageId,
        int               beforeCount,
        int               afterCount,
        bool              excludeBotMessages,
        CancellationToken cancellationToken);

    /// <summary>
    /// 按聊天媒体 ID 打开只读流（对应归档段 JSON 中的 <c>m</c> 字段），调用方负责释放。
    /// RustFS 不可用、记录不存在或对象已过期删除时返回 null。
    /// </summary>
    Task<PluginChatMediaStream?> OpenMediaAsync(long mediaId, CancellationToken cancellationToken);
}
