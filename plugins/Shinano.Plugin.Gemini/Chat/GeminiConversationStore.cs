using Shinano.Framework.Plugins;
using Sora.Core.Types;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// 纯内存的 Gemini 对话会话状态存储：分为群共享会话（按群共用）、群内个人会话（按「群 + 发言者」独立）
/// 与好友私聊会话（按发言者独立）三类。多轮上下文由 Google 服务端保存，此处仅维护上一轮成功的
/// <c>interaction_id</c>、已完成轮数、当前对话累计 token 消耗、最后回复时间、群共享历史增量水位线与并发锁；
/// 达到轮数上限、闲置超时、清空或进程重启均丢弃本地引用并开启新对话。线程安全。
/// </summary>
public sealed class GeminiConversationStore
{
    private const int MAX_CONSUMED_MESSAGE_IDS = 512;

    private readonly Lock                                      _sync     = new();
    private readonly Dictionary<GeminiSessionKey, Session>     _sessions = [];
    private readonly TimeProvider                              _time;

    /// <summary>当某个对话会话被重置、清空、达到轮数上限、上下文失效或闲置过期时触发，供清理沙箱工作区与远端 Files API 文件。</summary>
    public event Action<GeminiSessionKey>? SessionDisposed;

    /// <summary>创建会话存储。</summary>
    public GeminiConversationStore(TimeProvider time) => _time = time;

    /// <summary>
    /// 尝试开始一轮对话：若目标会话已有生成中的请求则返回 false；
    /// 否则返回用于本次 Interactions API 请求的上一轮 <c>interaction_id</c>、群共享增量水位线、
    /// 已消费消息集合与本轮序号（超轮或闲置超时时从第 1 轮开始，提交前不破坏旧状态）。
    /// </summary>
    public bool TryBeginTurn(
        GeminiSessionKind   sessionKind,
        GroupId             groupId,
        UserId              userId,
        int                 maxTurns,
        TimeSpan            idleTimeout,
        out GeminiTurnLease lease)
    {
        int effectiveLimit = Math.Max(1, maxTurns);
        GeminiSessionKey key = GeminiSessionKey.Normalize(sessionKind, groupId, userId);
        DateTimeOffset now = _time.GetUtcNow();
        bool notifyDisposed = false;

        lock (_sync)
        {
            if (!_sessions.TryGetValue(key, out Session? session))
            {
                session = new Session();
                _sessions[key] = session;
            }

            if (session.InFlight)
            {
                lease = default;
                return false;
            }

            session.InFlight = true;
            bool willReset = session.CompletedTurns >= effectiveLimit
                             || string.IsNullOrEmpty(session.LastInteractionId)
                             || IsExpired(session, now, idleTimeout);
            notifyDisposed = willReset && session.CompletedTurns > 0;

            lease = new GeminiTurnLease
            {
                SessionKind              = key.Kind,
                GroupId                  = key.GroupId,
                UserId                   = key.UserId,
                ResetPrevious            = notifyDisposed,
                TurnNumber               = willReset ? 1 : session.CompletedTurns + 1,
                TurnLimit                = effectiveLimit,
                PreviousInteractionId    = willReset ? null : session.LastInteractionId,
                PreviousTotalTokens      = willReset ? 0 : session.CumulativeTotalTokens,
                PreviousHistoryWatermark = willReset ? null : session.HistoryWatermark,
                ConsumedMessageIds       = willReset ? new HashSet<long>() : new HashSet<long>(session.ConsumedMessageIds),
                SessionVersion           = session.Version
            };
        }

        if (notifyDisposed)
            NotifyDisposed(key);

        return true;
    }

    /// <summary>
    /// 提交一轮成功完成的对话，更新最新 <c>interaction_id</c>、累计 token 消耗、闲置计时与群共享历史水位线；
    /// 若本轮执行期间会话被清空，则仅释放并发锁不回写已失效的上下文；达到轮数上限时直接释放会话。
    /// </summary>
    public void CommitTurn(
        GeminiTurnLease       lease,
        string                interactionId,
        long                  turnTotalTokens    = 0,
        ChatArchiveCursor?    newHistoryWatermark = null,
        IEnumerable<long>?    consumedMessageIds = null)
    {
        GeminiSessionKey key = lease.SessionKey;
        long addedTokens = Math.Max(0, turnTotalTokens);
        DateTimeOffset now = _time.GetUtcNow();
        bool notifyDisposed = false;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(key, out Session? session)) return;

            if (session.Version != lease.SessionVersion)
            {
                session.InFlight = false;
                if (session.CompletedTurns == 0)
                {
                    _sessions.Remove(key);
                    notifyDisposed = true;
                }
            }
            else
            {
                if (lease.ResetPrevious)
                {
                    session.LastInteractionId = null;
                    session.CompletedTurns = 0;
                    session.CumulativeTotalTokens = 0;
                    session.HistoryWatermark = null;
                    session.ConsumedMessageIds.Clear();
                    session.ConsumedOrder.Clear();
                }

                session.CompletedTurns++;
                session.CumulativeTotalTokens += addedTokens;
                if (session.CompletedTurns >= lease.TurnLimit)
                {
                    _sessions.Remove(key);
                    notifyDisposed = true;
                }
                else
                {
                    session.LastInteractionId = interactionId;
                    session.LastReplyAt = now;
                    if (newHistoryWatermark is { } watermark)
                        session.HistoryWatermark = watermark;
                    if (consumedMessageIds is not null)
                        RecordConsumedMessageIds(session, consumedMessageIds);
                    session.InFlight = false;
                }
            }
        }

        if (notifyDisposed)
            NotifyDisposed(key);
    }

    /// <summary>
    /// 取消一轮未成功的对话，释放并发锁（不推进群共享水位线）；
    /// <paramref name="invalidateContext" /> 为 true 时同时清除本地已失效的上游引用与累计消耗。
    /// </summary>
    public void AbortTurn(GeminiTurnLease lease, bool invalidateContext = false)
    {
        GeminiSessionKey key = lease.SessionKey;
        bool notifyDisposed = false;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(key, out Session? session)) return;
            session.InFlight = false;

            if (invalidateContext)
            {
                session.LastInteractionId = null;
                session.CompletedTurns = 0;
                session.CumulativeTotalTokens = 0;
                session.HistoryWatermark = null;
                session.ConsumedMessageIds.Clear();
                session.ConsumedOrder.Clear();
                session.Version++;
                _sessions.Remove(key);
                notifyDisposed = true;
            }
            else if (session.CompletedTurns == 0)
            {
                _sessions.Remove(key);
                notifyDisposed = true;
            }
        }

        if (notifyDisposed)
            NotifyDisposed(key);
    }

    /// <summary>清空指定会话的对话上下文；若当前有生成中请求，仍可递增版本号阻止其完成时回写旧上下文。</summary>
    public void Clear(GeminiSessionKind sessionKind, GroupId groupId, UserId userId)
    {
        GeminiSessionKey key = GeminiSessionKey.Normalize(sessionKind, groupId, userId);
        bool hadSession = false;
        lock (_sync)
        {
            if (_sessions.TryGetValue(key, out Session? session))
            {
                hadSession = true;
                session.LastInteractionId = null;
                session.CompletedTurns = 0;
                session.CumulativeTotalTokens = 0;
                session.HistoryWatermark = null;
                session.ConsumedMessageIds.Clear();
                session.ConsumedOrder.Clear();
                session.Version++;
                if (!session.InFlight) _sessions.Remove(key);
            }
        }

        // 即使会话尚未提交过上下文，也可能在执行中途创建了沙箱或上传了远端文件，统一触发清理。
        if (hadSession || SessionDisposed is not null)
            NotifyDisposed(key);
    }

    /// <summary>释放闲置超过 <paramref name="idleTimeout" /> 的会话，由插件的后台任务定期调用；生成中的会话不受影响。</summary>
    /// <returns>释放的会话数。</returns>
    public int PurgeExpired(TimeSpan idleTimeout)
    {
        DateTimeOffset now = _time.GetUtcNow();
        GeminiSessionKey[] expired;
        lock (_sync)
        {
            expired =
            [
                .. _sessions.Where(pair => !pair.Value.InFlight && (pair.Value.CompletedTurns == 0 || IsExpired(pair.Value, now, idleTimeout)))
                            .Select(pair => pair.Key)
            ];
            foreach (GeminiSessionKey key in expired) _sessions.Remove(key);
        }

        foreach (GeminiSessionKey key in expired)
            NotifyDisposed(key);

        return expired.Length;
    }

    /// <summary>查询当前已完成轮数（供测试核对）。</summary>
    internal int GetCompletedTurns(GeminiSessionKind sessionKind, GroupId groupId, UserId userId)
    {
        lock (_sync)
        {
            return _sessions.TryGetValue(GeminiSessionKey.Normalize(sessionKind, groupId, userId), out Session? session) ? session.CompletedTurns : 0;
        }
    }

    /// <summary>查询当前会话持有的上游交互 ID（供测试核对）。</summary>
    internal string? GetLastInteractionId(GeminiSessionKind sessionKind, GroupId groupId, UserId userId)
    {
        lock (_sync)
        {
            return _sessions.TryGetValue(GeminiSessionKey.Normalize(sessionKind, groupId, userId), out Session? session) ? session.LastInteractionId : null;
        }
    }

    /// <summary>查询当前会话累计消耗的总 token 数（供测试核对）。</summary>
    internal long GetCumulativeTotalTokens(GeminiSessionKind sessionKind, GroupId groupId, UserId userId)
    {
        lock (_sync)
        {
            return _sessions.TryGetValue(GeminiSessionKey.Normalize(sessionKind, groupId, userId), out Session? session) ? session.CumulativeTotalTokens : 0;
        }
    }

    /// <summary>查询群共享会话当前的增量水位线（供测试核对）。</summary>
    internal ChatArchiveCursor? GetHistoryWatermark(GroupId groupId)
    {
        lock (_sync)
        {
            return _sessions.TryGetValue(GeminiSessionKey.Normalize(GeminiSessionKind.GroupShared, groupId, default), out Session? session)
                ? session.HistoryWatermark
                : null;
        }
    }

    private void NotifyDisposed(GeminiSessionKey key)
    {
        Action<GeminiSessionKey>? handlers = SessionDisposed;
        if (handlers is null) return;
        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<GeminiSessionKey>)d)(key);
            }
            catch
            {
                // 清理回调异常不阻断会话状态机。
            }
        }
    }

    private static void RecordConsumedMessageIds(Session session, IEnumerable<long> messageIds)
    {
        foreach (long messageId in messageIds)
        {
            if (messageId <= 0 || !session.ConsumedMessageIds.Add(messageId)) continue;
            session.ConsumedOrder.Enqueue(messageId);
            while (session.ConsumedOrder.Count > MAX_CONSUMED_MESSAGE_IDS)
            {
                long oldest = session.ConsumedOrder.Dequeue();
                session.ConsumedMessageIds.Remove(oldest);
            }
        }
    }

    private static bool IsExpired(Session session, DateTimeOffset now, TimeSpan idleTimeout) =>
        session.CompletedTurns > 0 && now - session.LastReplyAt >= idleTimeout;

    private sealed class Session
    {
        public string?            LastInteractionId     { get; set; }
        public int                CompletedTurns        { get; set; }
        public long               CumulativeTotalTokens { get; set; }
        public DateTimeOffset     LastReplyAt           { get; set; }
        public ChatArchiveCursor? HistoryWatermark      { get; set; }
        public HashSet<long>      ConsumedMessageIds    { get; } = [];
        public Queue<long>        ConsumedOrder         { get; } = [];
        public bool               InFlight              { get; set; }
        public long               Version               { get; set; }
    }
}

/// <summary>一次已占位的对话轮次租约。</summary>
public readonly struct GeminiTurnLease
{
    /// <summary>会话类型。</summary>
    public GeminiSessionKind SessionKind { get; init; }

    /// <summary>群号；私聊为 default。</summary>
    public GroupId GroupId { get; init; }

    /// <summary>发言者；群共享会话为 default。</summary>
    public UserId UserId { get; init; }

    /// <summary>规范化后的会话唯一键。</summary>
    public GeminiSessionKey SessionKey => GeminiSessionKey.Normalize(SessionKind, GroupId, UserId);

    /// <summary>本次是否因超轮或闲置超时而重置了之前的上下文。</summary>
    public bool ResetPrevious { get; init; }

    /// <summary>本次若成功，对应的轮数序号（从 1 开始）。</summary>
    public int TurnNumber { get; init; }

    /// <summary>本次对话适用的轮数上限。</summary>
    public int TurnLimit { get; init; }

    /// <summary>续聊时传给上游的上一轮交互 ID；新对话第 1 轮为 null。</summary>
    public string? PreviousInteractionId { get; init; }

    /// <summary>本次对话在当前轮之前已累计消耗的总 token 数；新对话第 1 轮为 0。</summary>
    public long PreviousTotalTokens { get; init; }

    /// <summary>群共享会话上一轮已注入记录的水位线；新对话第 1 轮或非共享会话为 null。</summary>
    public ChatArchiveCursor? PreviousHistoryWatermark { get; init; }

    /// <summary>本次会话此前已消费的协议消息 ID 快照（含历史轮次触发消息与已注入群聊记录），防止重复拉取。</summary>
    public IReadOnlySet<long> ConsumedMessageIds { get; init; }

    /// <summary>占位时的会话版本号，用于防止执行中途清空会话后回写旧上下文。</summary>
    public long SessionVersion { get; init; }
}
