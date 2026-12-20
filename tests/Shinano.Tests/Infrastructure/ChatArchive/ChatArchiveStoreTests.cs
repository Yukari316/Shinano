using System.Text.Json.Nodes;
using Npgsql;
using Shinano.Infrastructure.ChatArchive;
using Shinano.Infrastructure.ChatArchive.Persistence;
using Shinano.Infrastructure.Hosting;
using Shinano.Tests.Support;

namespace Shinano.Tests.Infrastructure.ChatArchive;

[Collection(InfrastructureCollection.NAME)]
public sealed class ChatArchiveStoreTests
{
    private const long SELF_ID = InfrastructureFixture.SELF_ID;

    private readonly InfrastructureFixture _fixture;

    public ChatArchiveStoreTests(InfrastructureFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MarkInterrupted_TurnsPendingIntoMissing()
    {
        HostInfrastructure infrastructure = _fixture.Ready;
        ArchivedChatMessage message = Message(ChatArchiveFlags.MediaPending, DateTimeOffset.UtcNow);
        long? id = await infrastructure.ChatArchive.InsertAsync(SELF_ID, message, Token);
        Assert.NotNull(id);

        Assert.True(await infrastructure.ChatArchive.MarkInterruptedAsync(SELF_ID, Token) >= 1);

        Assert.Equal(
            (short)ChatArchiveFlags.ContentMissing,
            await ScalarAsync<short>(infrastructure, $"select archive_flags from {Schema}.chat_message where id = {id}"));
    }

    [Fact]
    public async Task Gaps_AreWritten_AndOldStatsAreDeleted()
    {
        HostInfrastructure infrastructure = _fixture.Ready;
        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-5);
        await infrastructure.ChatArchive.WriteGapsAsync(
            SELF_ID,
            [
                new ArchiveGap
                {
                    Cause     = ArchiveGapCause.BotDisconnected,
                    StartedAt = started,
                    EndedAt   = started.AddMinutes(1)
                }
            ],
            Token);
        Assert.True(
            await ScalarAsync<long>(
                infrastructure,
                $"select count(*) from {Schema}.archive_gap where cause = {(short)ArchiveGapCause.BotDisconnected}") >= 1);

        ArchivedChatMessage old = Message(ChatArchiveFlags.None, DateTimeOffset.UtcNow);
        ArchivedChatMessage stale = new()
        {
            SentAt           = old.SentAt,
            StatDate         = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-400),
            ConversationType = old.ConversationType,
            ConversationId   = old.ConversationId,
            SenderId         = old.SenderId,
            MessageId        = old.MessageId,
            Text             = old.Text,
            Segments         = old.Segments,
            Flags            = old.Flags,
            Counts           = old.Counts
        };
        Assert.NotNull(await infrastructure.ChatArchive.InsertAsync(SELF_ID, stale, Token));

        Assert.True(
            await infrastructure.ChatArchive.DeleteStatsBeforeAsync(SELF_ID, stale.StatDate.AddDays(1), Token) >= 1);
        Assert.Equal(
            0,
            await ScalarAsync<long>(
                infrastructure,
                $"select count(*) from {Schema}.chat_stat_daily where conversation_id = {stale.ConversationId}"));
    }

    [Fact]
    public async Task QueryGroupMessages_SupportsSameSecondCursorPagingSenderAnchorAndTimeRange()
    {
        HostInfrastructure infrastructure = _fixture.Ready;
        long groupId = Random.Shared.NextInt64(10_000_000, 99_000_000);
        DateTimeOffset t0 = DateTimeOffset.UtcNow.AddMinutes(-2);
        // 第 2、3 条共用同一时间戳，测试 (sent_at, id) 复合游标精确去重。
        (long SenderId, long MessageId, DateTimeOffset SentAt, string Text)[] seed =
        [
            (1001, 5001, t0, "m1"),
            (1002, 5002, t0.AddSeconds(1), "m2"),
            (SELF_ID, 5003, t0.AddSeconds(1), "bot-reply"),
            (1001, 5004, t0.AddSeconds(1), "m4"),
            (1002, 5005, t0.AddSeconds(2), "m5"),
            (1001, 5006, t0.AddSeconds(3), "m6")
        ];
        List<long> rowIds = [];
        foreach ((long senderId, long messageId, DateTimeOffset sentAt, string text) in seed)
        {
            long? rowId = await infrastructure.ChatArchive.InsertAsync(
                SELF_ID,
                new ArchivedChatMessage
                {
                    SentAt           = sentAt,
                    StatDate         = DateOnly.FromDateTime(sentAt.UtcDateTime),
                    ConversationType = ChatConversationType.Group,
                    ConversationId   = groupId,
                    SenderId         = senderId,
                    MessageId        = messageId,
                    Text             = text,
                    Segments         = null,
                    Flags            = ChatArchiveFlags.None,
                    Counts           = new ChatMessageCounts { CharCount = text.Length }
                },
                Token);
            Assert.NotNull(rowId);
            rowIds.Add(rowId.Value);
        }

        // 1. 排除 Bot 消息并按最新取 3 条（时间升序返回）。
        IReadOnlyList<ChatMessageRecord> latest3 = await infrastructure.ChatArchive.QueryGroupMessagesAsync(
            SELF_ID,
            groupId,
            senderId: null,
            excludeSenderId: SELF_ID,
            excludeMessageId: null,
            after: null,
            before: null,
            from: null,
            to: null,
            limit: 3,
            takeLatest: true,
            Token);
        Assert.Equal([5004L, 5005L, 5006L], [.. latest3.Select(r => r.MessageId)]);

        // 2. 从 m2 (同秒第一条) 之后增量查询，应命中同秒的 m4（跳过 Bot 的 5003）以及 m5、m6。
        IReadOnlyList<ChatMessageRecord> afterM2 = await infrastructure.ChatArchive.QueryGroupMessagesAsync(
            SELF_ID,
            groupId,
            senderId: null,
            excludeSenderId: SELF_ID,
            excludeMessageId: null,
            after: (seed[1].SentAt, rowIds[1]),
            before: null,
            from: null,
            to: null,
            limit: 10,
            takeLatest: true,
            Token);
        Assert.Equal([5004L, 5005L, 5006L], [.. afterM2.Select(r => r.MessageId)]);

        // 3. 按成员查找最新消息并取前后上下文。
        ChatMessageRecord? latestFrom1002 = await infrastructure.ChatArchive.FindLatestGroupMessageAsync(SELF_ID, groupId, 1002, excludeMessageId: null, Token);
        Assert.NotNull(latestFrom1002);
        Assert.Equal(5005L, latestFrom1002.MessageId);

        IReadOnlyList<ChatMessageRecord> around = await infrastructure.ChatArchive.GetGroupMessagesAroundAsync(
            SELF_ID,
            groupId,
            anchorMessageId: 5004L,
            beforeCount: 2,
            afterCount: 2,
            excludeSenderId: SELF_ID,
            Token);
        Assert.Equal([5001L, 5002L, 5004L, 5005L, 5006L], [.. around.Select(r => r.MessageId)]);
    }

    [Fact]
    public async Task QueryPrivateMessages_IsolatesFromSameIdGroupAndSupportsAroundAnchor()
    {
        HostInfrastructure infrastructure = _fixture.Ready;
        long sharedNumericId = Random.Shared.NextInt64(10_000_000, 99_000_000);
        DateTimeOffset t0 = DateTimeOffset.UtcNow.AddMinutes(-2);

        // 同数值 ID 下分别写入群消息与好友私聊消息，验证私聊查询严格按 ConversationType.Friend 隔离。
        await infrastructure.ChatArchive.InsertAsync(
            SELF_ID,
            new ArchivedChatMessage
            {
                SentAt           = t0,
                StatDate         = DateOnly.FromDateTime(t0.UtcDateTime),
                ConversationType = ChatConversationType.Group,
                ConversationId   = sharedNumericId,
                SenderId         = 8888,
                MessageId        = 7000,
                Text             = "group-msg",
                Segments         = null,
                Flags            = ChatArchiveFlags.None,
                Counts           = new ChatMessageCounts { CharCount = 9 }
            },
            Token);

        (long SenderId, long MessageId, DateTimeOffset SentAt, string Text)[] privateSeed =
        [
            (sharedNumericId, 7001, t0.AddSeconds(1), "p1"),
            (SELF_ID, 7002, t0.AddSeconds(2), "bot-p2"),
            (sharedNumericId, 7003, t0.AddSeconds(3), "p3"),
            (sharedNumericId, 7004, t0.AddSeconds(4), "p4")
        ];
        foreach ((long senderId, long messageId, DateTimeOffset sentAt, string text) in privateSeed)
        {
            await infrastructure.ChatArchive.InsertAsync(
                SELF_ID,
                new ArchivedChatMessage
                {
                    SentAt           = sentAt,
                    StatDate         = DateOnly.FromDateTime(sentAt.UtcDateTime),
                    ConversationType = ChatConversationType.Friend,
                    ConversationId   = sharedNumericId,
                    SenderId         = senderId,
                    MessageId        = messageId,
                    Text             = text,
                    Segments         = null,
                    Flags            = ChatArchiveFlags.None,
                    Counts           = new ChatMessageCounts { CharCount = text.Length }
                },
                Token);
        }

        IReadOnlyList<ChatMessageRecord> latest = await infrastructure.ChatArchive.QueryPrivateMessagesAsync(
            SELF_ID,
            sharedNumericId,
            excludeSenderId: SELF_ID,
            excludeMessageId: null,
            after: null,
            before: null,
            from: null,
            to: null,
            limit: 10,
            takeLatest: true,
            Token);
        Assert.Equal([7001L, 7003L, 7004L], [.. latest.Select(r => r.MessageId)]);

        IReadOnlyList<ChatMessageRecord> around = await infrastructure.ChatArchive.GetPrivateMessagesAroundAsync(
            SELF_ID,
            sharedNumericId,
            anchorMessageId: 7003L,
            beforeCount: 2,
            afterCount: 2,
            excludeSenderId: SELF_ID,
            Token);
        Assert.Equal([7001L, 7003L, 7004L], [.. around.Select(r => r.MessageId)]);
    }

    private string Schema => _fixture.Schemas.Account(SELF_ID);

    private static ArchivedChatMessage Message(ChatArchiveFlags flags, DateTimeOffset sentAt) =>
        new()
        {
            SentAt           = sentAt,
            StatDate         = DateOnly.FromDateTime(sentAt.UtcDateTime),
            ConversationType = ChatConversationType.Group,
            ConversationId   = Random.Shared.NextInt64(1_000_000, 9_000_000),
            SenderId         = 222,
            MessageId        = Random.Shared.NextInt64(1, long.MaxValue),
            Text             = null,
            Segments         = [new JsonObject { ["t"] = "img" }],
            Flags            = flags,
            Counts           = new ChatMessageCounts { ImageCount = 1 }
        };

    private static async Task<T> ScalarAsync<T>(HostInfrastructure infrastructure, string sql)
    {
        await using NpgsqlConnection connection = await infrastructure.Database.OpenConnectionAsync(Token);
        await using NpgsqlCommand command = new(sql, connection);
        object? value = await command.ExecuteScalarAsync(Token);
        return Assert.IsType<T>(value);
    }
}
