using System.Text.Json.Nodes;
using Shinano.Framework.Commands;
using Shinano.Plugin.Cheru;
using Shinano.Tests.Support;
using Sora;
using Sora.Adapter.Milky;
using Sora.Command;
using Sora.Core.Types;
using Sora.Entities.Message;
using Sora.Entities.Segments;

namespace Shinano.Tests.Framework;

/// <summary>前导 <c>@Bot</c> 剥离与 Sora 3.3.0 前导指向性指令分发行为。</summary>
public sealed class MessageBodyExtensionsTests
{
    private const long BOT_ID    = 10000;
    private const long OTHER_ID  = 10001;
    private const long GROUP_ID  = 111;
    private const long SENDER_ID = 222;

    private static readonly UserId BotUser   = new(BOT_ID);
    private static readonly UserId OtherUser = new(OTHER_ID);

    [Fact]
    public void StripLeadingSelfMention_StripsOnlySingleLeadingBotMentionAndSurroundingWhitespace()
    {
        MessageBody stripped = new MessageBody(
            [
                SegmentBuilder.Text("  "),
                SegmentBuilder.Mention(BotUser),
                SegmentBuilder.Text(" "),
                SegmentBuilder.Text(" 有人问 a 你答 "),
                SegmentBuilder.Mention(OtherUser)
            ])
            .StripLeadingSelfMention(BotUser);

        Assert.Equal(2, stripped.Count);
        Assert.Equal("有人问 a 你答 ", Assert.IsType<TextSegment>(stripped[0]).Text);
        Assert.Equal(OtherUser, Assert.IsType<MentionSegment>(stripped[1]).Target);

        MessageBody doubleMention = new MessageBody(
            [
                SegmentBuilder.Mention(BotUser),
                SegmentBuilder.Mention(OtherUser),
                SegmentBuilder.Text(" 有人问 a 你答 b")
            ])
            .StripLeadingSelfMention(BotUser);
        Assert.Equal(2, doubleMention.Count);
        Assert.Equal(OtherUser, Assert.IsType<MentionSegment>(doubleMention[0]).Target);

        MessageBody mentionOnly = new MessageBody([SegmentBuilder.Mention(BotUser), SegmentBuilder.Text("   ")])
            .StripLeadingSelfMention(BotUser);
        Assert.Empty(mentionOnly);
    }

    [Fact]
    public void StripLeadingSelfMention_KeepsBodyUnchangedWhenNotAddressedToSelf()
    {
        MessageBody plain = new("  echo hello");
        Assert.Same(plain, plain.StripLeadingSelfMention(BotUser));

        MessageBody withDefaultSelf = new([SegmentBuilder.Mention(BotUser), SegmentBuilder.Text(" echo hello")]);
        Assert.Same(withDefaultSelf, withDefaultSelf.StripLeadingSelfMention(default));

        MessageBody otherMention = new([SegmentBuilder.Mention(OtherUser), SegmentBuilder.Text(" echo hello")]);
        Assert.Same(otherMention, otherMention.StripLeadingSelfMention(BotUser));

        MessageBody trailingBotMention = new([SegmentBuilder.Text("切噜一下你好"), SegmentBuilder.Mention(BotUser)]);
        Assert.Same(trailingBotMention, trailingBotMention.StripLeadingSelfMention(BotUser));

        MessageBody replyBeforeBotMention = new(
            [
                SegmentBuilder.Reply(new MessageId(42)),
                SegmentBuilder.Mention(BotUser),
                SegmentBuilder.Text(" 选择 A 还是 B")
            ]);
        Assert.Same(replyBeforeBotMention, replyBeforeBotMention.StripLeadingSelfMention(BotUser));
    }

    [Fact]
    public async Task CommandDispatch_RejectsLeadingOtherAndAllMentions_AllowsBotMentionAndPlainText()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using FakeMilkyServer server = await FakeMilkyServer.StartAsync(BOT_ID);
        await using SoraService service = SoraServiceFactory.Instance.CreateMilkyService(
            new MilkyConfig
            {
                Host                = "127.0.0.1",
                Port                = server.Port,
                Prefix              = FakeMilkyServer.PREFIX,
                ReconnectInterval   = TimeSpan.Zero,
                AutoMarkMessageRead = false
            });

        AssemblyRegistration registration = service.Commands.RegisterAssembly(typeof(CheruCommands).Assembly);
        registration.ScanCommandGroups();

        TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Events.OnConnected += _ =>
        {
            connected.TrySetResult();
            return ValueTask.CompletedTask;
        };

        await service.StartAsync(ct);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // [@其他人] 切噜一下你好 → 必须被 Sora 3.3.0 前导指向性拦截，不触发。
        await server.PushGroupMessageAsync(
            GROUP_ID,
            SENDER_ID,
            "member",
            [MentionSegment(OTHER_ID), TextSegment(" 切噜一下你好")],
            server.NextMessageSeq(),
            DateTimeOffset.UtcNow);
        Assert.Null(await server.WaitForSentAsync(TimeSpan.FromMilliseconds(500), ct));

        // [@全体成员] 切噜一下你好 → 同样拦截，不触发。
        await server.PushGroupMessageAsync(
            GROUP_ID,
            SENDER_ID,
            "member",
            [new JsonObject { ["type"] = "mention_all", ["data"] = new JsonObject() }, TextSegment(" 切噜一下你好")],
            server.NextMessageSeq(),
            DateTimeOffset.UtcNow);
        Assert.Null(await server.WaitForSentAsync(TimeSpan.FromMilliseconds(500), ct));

        // [@Bot] 切噜一下你好 → 放行并剥离前导 @Bot 后正常响应。
        await server.PushGroupMessageAsync(
            GROUP_ID,
            SENDER_ID,
            "member",
            [MentionSegment(BOT_ID), TextSegment(" 切噜一下你好")],
            server.NextMessageSeq(),
            DateTimeOffset.UtcNow);
        SentMessage? botMentionReply = await server.WaitForSentAsync(TimeSpan.FromSeconds(5), ct);
        Assert.NotNull(botMentionReply);
        Assert.Equal("切噜～切哔巴咧蹦噜噼咧巴", botMentionReply.Text);

        // 切噜一下你好 → 原有纯文本行为保持不变（改用另一发送者，避免 FakeMilkyServer 释放信号快于上一次 HTTP 响应收尾而触发防重入）。
        await server.PushGroupMessageAsync(GROUP_ID, SENDER_ID + 1, "member", "切噜一下你好");
        SentMessage? plainReply = await server.WaitForSentAsync(TimeSpan.FromSeconds(5), ct);
        Assert.NotNull(plainReply);
        Assert.Equal("切噜～切哔巴咧蹦噜噼咧巴", plainReply.Text);
    }

    private static JsonObject MentionSegment(long userId) =>
        new()
        {
            ["type"] = "mention",
            ["data"] = new JsonObject
            {
                ["user_id"] = userId,
                ["name"]    = $"u{userId}"
            }
        };

    private static JsonObject TextSegment(string text) =>
        new()
        {
            ["type"] = "text",
            ["data"] = new JsonObject { ["text"] = text }
        };
}
