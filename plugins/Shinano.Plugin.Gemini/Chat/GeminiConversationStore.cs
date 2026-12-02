using Sora.Core.Types;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// 纯内存的 Gemini 对话会话状态存储：群聊按「群 + 发言者」独立，好友私聊按发言者独立。
/// 多轮上下文保存在 Google 服务端，此处仅保存上一轮成功回复的 <c>interaction_id</c>、已完成轮数、当前对话累计 token 消耗、最后回复时间与并发锁；
/// 达到轮数上限、闲置超时、清空或进程重启均丢弃本地引用并开启新对话。线程安全。
/// </summary>
public sealed class GeminiConversationStore
{
    private readonly Lock                                                  _sync     = new();
    private readonly Dictionary<(GroupId GroupId, UserId UserId), Session> _sessions = [];
    private readonly TimeProvider                                          _time;

    /// <summary>创建会话存储。</summary>
    public GeminiConversationStore(TimeProvider time) => _time = time;

    /// <summary>
    /// 尝试开始一轮对话：若该发言者在当前会话已有生成中的请求则返回 false；
    /// 否则返回用于本次 Interactions API 请求的上一轮 <c>interaction_id</c>、累计 token 与本轮序号（超轮或闲置超时时从第 1 轮开始，提交前不破坏旧状态）。
    /// </summary>
    public bool TryBeginTurn(GroupId groupId, UserId userId, int maxTurns, TimeSpan idleTimeout, out GeminiTurnLease lease)
    {
        int effectiveLimit = Math.Max(1, maxTurns);
        (GroupId GroupId, UserId UserId) key = (groupId, userId);
        DateTimeOffset now = _time.GetUtcNow();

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

            lease = new GeminiTurnLease
            {
                GroupId               = groupId,
                UserId                = userId,
                ResetPrevious         = willReset && session.CompletedTurns > 0,
                TurnNumber            = willReset ? 1 : session.CompletedTurns + 1,
                TurnLimit             = effectiveLimit,
                PreviousInteractionId = willReset ? null : session.LastInteractionId,
                PreviousTotalTokens   = willReset ? 0 : session.CumulativeTotalTokens,
                SessionVersion        = session.Version
            };
            return true;
        }
    }

    /// <summary>
    /// 提交一轮成功完成的对话，更新最新 <c>interaction_id</c>、累计 token 消耗与闲置计时；
    /// 若本轮执行期间会话被清空，则仅释放并发锁不回写已失效的上下文；达到轮数上限时直接释放会话。
    /// </summary>
    public void CommitTurn(GeminiTurnLease lease, string interactionId, long turnTotalTokens = 0)
    {
        (GroupId GroupId, UserId UserId) key = (lease.GroupId, lease.UserId);
        long addedTokens = Math.Max(0, turnTotalTokens);
        DateTimeOffset now = _time.GetUtcNow();
        lock (_sync)
        {
            if (!_sessions.TryGetValue(key, out Session? session)) return;

            if (session.Version != lease.SessionVersion)
            {
                session.InFlight = false;
                if (session.CompletedTurns == 0) _sessions.Remove(key);
                return;
            }

            if (lease.ResetPrevious)
            {
                session.LastInteractionId = null;
                session.CompletedTurns = 0;
                session.CumulativeTotalTokens = 0;
            }

            session.CompletedTurns++;
            session.CumulativeTotalTokens += addedTokens;
            if (session.CompletedTurns >= lease.TurnLimit)
            {
                _sessions.Remove(key);
                return;
            }

            session.LastInteractionId = interactionId;
            session.LastReplyAt = now;
            session.InFlight = false;
        }
    }

    /// <summary>
    /// 取消一轮未成功的对话，释放并发锁；<paramref name="invalidateContext" /> 为 true 时同时清除本地已失效的上游引用与累计消耗。
    /// </summary>
    public void AbortTurn(GeminiTurnLease lease, bool invalidateContext = false)
    {
        (GroupId GroupId, UserId UserId) key = (lease.GroupId, lease.UserId);
        lock (_sync)
        {
            if (!_sessions.TryGetValue(key, out Session? session)) return;
            session.InFlight = false;

            if (invalidateContext)
            {
                session.LastInteractionId = null;
                session.CompletedTurns = 0;
                session.CumulativeTotalTokens = 0;
                session.Version++;
                _sessions.Remove(key);
                return;
            }

            if (session.CompletedTurns == 0) _sessions.Remove(key);
        }
    }

    /// <summary>清空发言者在当前会话的对话上下文；若当前有生成中请求，仍可递增版本号阻止其完成时回写旧上下文。</summary>
    public void Clear(GroupId groupId, UserId userId)
    {
        (GroupId GroupId, UserId UserId) key = (groupId, userId);
        lock (_sync)
        {
            if (!_sessions.TryGetValue(key, out Session? session)) return;
            session.LastInteractionId = null;
            session.CompletedTurns = 0;
            session.CumulativeTotalTokens = 0;
            session.Version++;
            if (!session.InFlight) _sessions.Remove(key);
        }
    }

    /// <summary>释放闲置超过 <paramref name="idleTimeout" /> 的会话，由插件的后台任务定期调用；生成中的会话不受影响。</summary>
    /// <returns>释放的会话数。</returns>
    public int PurgeExpired(TimeSpan idleTimeout)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_sync)
        {
            (GroupId GroupId, UserId UserId)[] expired =
            [
                .. _sessions.Where(pair => !pair.Value.InFlight && (pair.Value.CompletedTurns == 0 || IsExpired(pair.Value, now, idleTimeout)))
                            .Select(pair => pair.Key)
            ];
            foreach ((GroupId GroupId, UserId UserId) key in expired) _sessions.Remove(key);
            return expired.Length;
        }
    }

    /// <summary>查询当前已完成轮数（供测试核对）。</summary>
    internal int GetCompletedTurns(GroupId groupId, UserId userId)
    {
        lock (_sync)
        {
            return _sessions.TryGetValue((groupId, userId), out Session? session) ? session.CompletedTurns : 0;
        }
    }

    /// <summary>查询当前会话持有的上游交互 ID（供测试核对）。</summary>
    internal string? GetLastInteractionId(GroupId groupId, UserId userId)
    {
        lock (_sync)
        {
            return _sessions.TryGetValue((groupId, userId), out Session? session) ? session.LastInteractionId : null;
        }
    }

    /// <summary>查询当前会话累计消耗的总 token 数（供测试核对）。</summary>
    internal long GetCumulativeTotalTokens(GroupId groupId, UserId userId)
    {
        lock (_sync)
        {
            return _sessions.TryGetValue((groupId, userId), out Session? session) ? session.CumulativeTotalTokens : 0;
        }
    }

    private static bool IsExpired(Session session, DateTimeOffset now, TimeSpan idleTimeout) =>
        session.CompletedTurns > 0 && now - session.LastReplyAt >= idleTimeout;

    private sealed class Session
    {
        public string?        LastInteractionId     { get; set; }
        public int            CompletedTurns        { get; set; }
        public long           CumulativeTotalTokens { get; set; }
        public DateTimeOffset LastReplyAt           { get; set; }
        public bool           InFlight              { get; set; }
        public long           Version               { get; set; }
    }
}

/// <summary>一次已占位的对话轮次租约。</summary>
public readonly struct GeminiTurnLease
{
    /// <summary>群号；私聊为 default。</summary>
    public GroupId GroupId { get; init; }

    /// <summary>发言者。</summary>
    public UserId UserId { get; init; }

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

    /// <summary>占位时的会话版本号，用于防止执行中途清空会话后回写旧上下文。</summary>
    public long SessionVersion { get; init; }
}
