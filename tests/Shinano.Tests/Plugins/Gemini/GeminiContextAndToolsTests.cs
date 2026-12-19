using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shinano.Framework.Plugins;
using Shinano.Host.Plugins;
using Shinano.Plugin.Gemini;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Chat;
using Shinano.Plugin.Gemini.Panel;
using Shinano.Plugin.Gemini.Persistence;
using SkiaSharp;
using Sora.Core.Types;
using Sora.Entities.Interfaces;
using Sora.Entities.Message;
using Sora.Entities.Segments;

namespace Shinano.Tests.Plugins.Gemini;

/// <summary>
/// Gemini 新增能力单元测试：触发与 @ 边界、群共享会话与增量水位线、图片压缩预算、
/// 群聊记录读取与内置查询工具、Interactions API Tool Call 循环以及宿主跨插件工具登记生命周期。
/// </summary>
public sealed class GeminiContextAndToolsTests
{
    private const long BOT_ID   = 900001;
    private const long USER_A   = 100001;
    private const long USER_B   = 100002;
    private const long GROUP_ID = 500001;

    [Fact]
    public void TriggerParser_SeparatesSharedPersonalIgnoredAndPreservesInlineMentions()
    {
        static string? ResolveName(long uid) => uid == USER_B ? "群友B" : null;

        // [@非bot][#消息] 必须忽略（修复需求 1）。
        MessageBody atOther = new([new MentionSegment { Target = USER_B }, new TextSegment { Text = " #你好" }]);
        Assert.Null(GeminiTriggerParser.TryParse(atOther, isGroup: true, BOT_ID, "#"));

        // [引用][@非bot][#消息] 必须忽略。
        MessageBody replyAtOther = new([new ReplySegment { TargetId = 10 }, new MentionSegment { Target = USER_B }, new TextSegment { Text = "#你好" }]);
        Assert.Null(GeminiTriggerParser.TryParse(replyAtOther, isGroup: true, BOT_ID, "#"));

        // [@全体][#消息] 与 [引用][@全体][#消息] 必须忽略。
        MessageBody atAll = new([new MentionAllSegment(), new TextSegment { Text = " #通知" }]);
        Assert.Null(GeminiTriggerParser.TryParse(atAll, isGroup: true, BOT_ID, "#"));
        MessageBody replyAtAll = new([new ReplySegment { TargetId = 10 }, new MentionAllSegment(), new TextSegment { Text = " #通知" }]);
        Assert.Null(GeminiTriggerParser.TryParse(replyAtAll, isGroup: true, BOT_ID, "#"));

        // [@bot][#消息] 与 [引用][@bot][#消息] 进入群内个人会话。
        MessageBody atBot = new([new MentionSegment { Target = BOT_ID }, new TextSegment { Text = " #单独问个问题" }]);
        GeminiTriggerMatch? personal = GeminiTriggerParser.TryParse(atBot, isGroup: true, BOT_ID, "#");
        Assert.NotNull(personal);
        Assert.Equal(GeminiSessionKind.GroupPersonal, personal.SessionKind);
        Assert.Equal("单独问个问题", personal.AfterPrefix);

        MessageBody replyAtBot = new([new ReplySegment { TargetId = 11 }, new MentionSegment { Target = BOT_ID }, new TextSegment { Text = " #结合引用单独问" }]);
        GeminiTriggerMatch? replyPersonal = GeminiTriggerParser.TryParse(replyAtBot, isGroup: true, BOT_ID, "#");
        Assert.NotNull(replyPersonal);
        Assert.Equal(GeminiSessionKind.GroupPersonal, replyPersonal.SessionKind);
        Assert.Equal("结合引用单独问", replyPersonal.AfterPrefix);

        // [@bot][@他人][#消息] 不符合个人会话触发格式，忽略。
        MessageBody doubleMention = new([new MentionSegment { Target = BOT_ID }, new MentionSegment { Target = USER_B }, new TextSegment { Text = " #你好" }]);
        Assert.Null(GeminiTriggerParser.TryParse(doubleMention, isGroup: true, BOT_ID, "#"));

        // [图片][@bot][#消息] 非标准个人触发，忽略；[图片][#消息] 进共享会话。
        MessageBody imgAtBot = new([new ImageSegment { FileUri = "https://example.invalid/a.png" }, new MentionSegment { Target = BOT_ID }, new TextSegment { Text = "#看图" }]);
        Assert.Null(GeminiTriggerParser.TryParse(imgAtBot, isGroup: true, BOT_ID, "#"));

        MessageBody imgShared = new([new ImageSegment { FileUri = "https://example.invalid/a.png" }, new TextSegment { Text = "#看图" }]);
        GeminiTriggerMatch? imgMatch = GeminiTriggerParser.TryParse(imgShared, isGroup: true, BOT_ID, "#");
        Assert.NotNull(imgMatch);
        Assert.Equal(GeminiSessionKind.GroupShared, imgMatch.SessionKind);
        Assert.Equal("看图", imgMatch.AfterPrefix);

        // [引用][#消息] 与 [引用][#消息][@他人] 进入群共享会话，且保留被 @ 成员名称与 QQ 号。
        MessageBody replySharedWithAt = new([
            new ReplySegment { TargetId = 12 },
            new TextSegment { Text = "#帮我总结一下 " },
            new MentionSegment { Target = USER_B },
            new TextSegment { Text = " 刚才说了啥" }
        ]);
        GeminiTriggerMatch? shared = GeminiTriggerParser.TryParse(replySharedWithAt, isGroup: true, BOT_ID, "#", ResolveName);
        Assert.NotNull(shared);
        Assert.Equal(GeminiSessionKind.GroupShared, shared.SessionKind);
        Assert.Equal($"帮我总结一下 @群友B(QQ:{USER_B}) 刚才说了啥", shared.AfterPrefix);
        Assert.Equal([USER_B], shared.MentionedUserIds);

        // 清空命令区分群共享与群个人。
        GeminiTriggerMatch? sharedReset = GeminiTriggerParser.TryParse(new MessageBody("#新对话"), isGroup: true, BOT_ID, "#");
        Assert.NotNull(sharedReset);
        Assert.Equal(GeminiSessionKind.GroupShared, sharedReset.SessionKind);
        Assert.True(sharedReset.IsResetCommand);

        GeminiTriggerMatch? personalReset = GeminiTriggerParser.TryParse(
            new MessageBody([new MentionSegment { Target = BOT_ID }, new TextSegment { Text = " #reset" }]),
            isGroup: true,
            BOT_ID,
            "#");
        Assert.NotNull(personalReset);
        Assert.Equal(GeminiSessionKind.GroupPersonal, personalReset.SessionKind);
        Assert.True(personalReset.IsResetCommand);

        // 归档段 JSON 识别个人对话触发消息。
        string archivedPersonal = $$"""[{"t":"reply","mid":1},{"t":"at","u":{{BOT_ID}}},{"t":"text","v":" #私密提问"}]""";
        string archivedOther = $$"""[{"t":"at","u":{{USER_B}}},{"t":"text","v":" #普通消息"}]""";
        Assert.True(GeminiTriggerParser.IsArchivedPersonalTrigger(archivedPersonal, BOT_ID, "#"));
        Assert.False(GeminiTriggerParser.IsArchivedPersonalTrigger(archivedOther, BOT_ID, "#"));
    }

    [Fact]
    public void ConversationStore_IsolatesGroupSharedFromPersonalAndTracksWatermarkOnlyOnCommit()
    {
        FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero));
        GeminiConversationStore store = new(time);
        TimeSpan timeout = TimeSpan.FromMinutes(30);

        // 群共享会话按群加锁：A 生成中时 B 发共享消息被阻塞，但 B 可以同时发群个人消息。
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupShared, GROUP_ID, USER_A, maxTurns: 10, timeout, out GeminiTurnLease shared1));
        Assert.False(store.TryBeginTurn(GeminiSessionKind.GroupShared, GROUP_ID, USER_B, maxTurns: 10, timeout, out _));
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, GROUP_ID, USER_B, maxTurns: 5, timeout, out GeminiTurnLease personalB));
        store.AbortTurn(personalB);

        // 失败中止不推进水位线。
        store.AbortTurn(shared1);
        Assert.Null(store.GetHistoryWatermark(GROUP_ID));

        // 成功后写入水位线与已消费消息集合，第 2 轮由 B 续聊继承同一份上下文与水位线。
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupShared, GROUP_ID, USER_A, maxTurns: 10, timeout, out GeminiTurnLease sharedCommit));
        ChatArchiveCursor wm1 = new()
        {
            SentAt = new DateTimeOffset(2026, 12, 10, 8, 0, 10, TimeSpan.Zero),
            RowId  = 42
        };
        store.CommitTurn(sharedCommit, "v1_shared_1", turnTotalTokens: 1000, newHistoryWatermark: wm1, consumedMessageIds: [100, 101]);

        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupShared, GROUP_ID, USER_B, maxTurns: 10, timeout, out GeminiTurnLease shared2));
        Assert.Equal(2, shared2.TurnNumber);
        Assert.Equal("v1_shared_1", shared2.PreviousInteractionId);
        Assert.Equal(wm1, shared2.PreviousHistoryWatermark);
        Assert.Contains(100L, shared2.ConsumedMessageIds);
        Assert.Contains(101L, shared2.ConsumedMessageIds);
        store.AbortTurn(shared2);
    }

    [Fact]
    public void ImageCompressor_CompressesHistoryFirstDropsOldestAndCompressesLargePrompt()
    {
        byte[] largePng1 = CreateSyntheticPng(1800, 1200, seed: 1);
        byte[] largePng2 = CreateSyntheticPng(1800, 1200, seed: 2);
        byte[] smallPrompt = CreateSyntheticPng(300, 200, seed: 3);

        GeminiMediaPart promptPart = new()
        {
            MediaType = "image/png",
            Data      = smallPrompt
        };
        List<IndexedMedia> historyParts =
        [
            new IndexedMedia
            {
                Key   = 0,
                Media = new GeminiMediaPart { MediaType = "image/png", Data = largePng1 }
            },
            new IndexedMedia
            {
                Key   = 1,
                Media = new GeminiMediaPart { MediaType = "image/png", Data = largePng2 }
            }
        ];

        long originalTotal = smallPrompt.Length + largePng1.Length + largePng2.Length;
        // 设定比原体积小、但压缩后足以容纳的预算：优先压缩历史图，保留提问图原样。
        long compressedBudget = smallPrompt.Length + 250_000;
        Assert.True(originalTotal > compressedBudget);

        GeminiImageBudgetResult compressed = GeminiImageCompressor.FitWithinBudget([promptPart], historyParts, compressedBudget);
        Assert.False(compressed.PromptExceededBudget);
        Assert.Same(smallPrompt, compressed.PromptImages[0].Data);
        Assert.Equal(2, compressed.KeptHistoryImages.Count);
        Assert.True(compressed.PromptImages[0].Data.Length + compressed.KeptHistoryImages.Sum(x => x.Media.Data.Length) <= compressedBudget);

        // 预算极端紧张但恰好容纳提问图 + 1 张保底压缩后的历史图：应优先舍弃最旧的 key=0，保留最新的 key=1。
        int floorSingleHistoryBytes = GeminiImageCompressor.CompressIfSmaller(historyParts[1].Media, maxLongSide: 384, quality: 42).Data.Length;
        long tightBudget = smallPrompt.Length + floorSingleHistoryBytes + 100;
        GeminiImageBudgetResult dropped = GeminiImageCompressor.FitWithinBudget([promptPart], historyParts, tightBudget);
        Assert.False(dropped.PromptExceededBudget);
        Assert.Contains(0, dropped.DroppedHistoryKeys);
        Assert.Single(dropped.KeptHistoryImages);
        Assert.Equal(1, dropped.KeptHistoryImages[0].Key);
        Assert.True(dropped.PromptImages[0].Data.Length + dropped.KeptHistoryImages.Sum(x => x.Media.Data.Length) <= tightBudget);

        // 预算小到提问图自身彻底放不下：返回 PromptExceededBudget = true。
        GeminiImageBudgetResult impossible = GeminiImageCompressor.FitWithinBudget([promptPart], [], maxTotalBytes: 32);
        Assert.True(impossible.PromptExceededBudget);
    }

    [Fact]
    public void ToolSettingsAndPanelView_AutoEnablesReadOnlyDefaultsSideEffectOffAndPreservesDisabledPluginEntry()
    {
        HostAgentToolRegistry registry = new();
        bool readOnlyPluginEnabled = false;
        registry.Register(
            "gemini",
            "Gemini",
            "1.3.0",
            () => true,
            new AgentToolDefinition
            {
                Name             = "ro_active",
                DisplayName      = "启用中的只读工具",
                Description      = "只读查询",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                IsReadOnly       = true,
                AllowedSessions  = AgentSessionKind.Group,
                ExecuteAsync     = (_, _, _) => Task.FromResult(AgentToolResult.Success("ok"))
            });
        registry.Register(
            "demo",
            "演示插件",
            "2.0.0",
            () => readOnlyPluginEnabled,
            new AgentToolDefinition
            {
                Name             = "ro_disabled_plugin",
                Version          = "2.1.0-beta",
                DisplayName      = "停用插件的只读工具",
                Description      = "所属插件停用后保留显示",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                IsReadOnly       = true,
                ExecuteAsync     = (_, _, _) => Task.FromResult(AgentToolResult.Success("ok"))
            });
        registry.Register(
            "demo",
            "演示插件",
            "2.0.0",
            () => true,
            new AgentToolDefinition
            {
                Name             = "side_effect_tool",
                DisplayName      = "副作用工具",
                Description      = "需要管理员手动添加",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                IsReadOnly       = false,
                AllowedSessions  = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync     = (_, _, _) => Task.FromResult(AgentToolResult.Success("ok"))
            });

        GeminiToolSettingsStore settings = new(new StubToolContext(registry), NullLogger<GeminiToolSettingsStore>.Instance);
        Assert.True(settings.ToolCallEnabled);
        Assert.True(settings.IsToolEnabled("ro_active", isReadOnly: true));
        Assert.False(settings.IsToolEnabled("side_effect_tool", isReadOnly: false));

        GeminiToolsView view = GeminiPanelEndpoints.BuildToolsView(settings, new RegistryAgentToolsAdapter(registry));
        Assert.True(view.ToolCallEnabled);
        Assert.Equal(2, view.EnabledTools.Count);
        Assert.Contains(
            view.EnabledTools,
            item => item.Name == "ro_active"
                    && item.Version == "1.3.0"
                    && item.PluginEnabled
                    && item.HostEnabled
                    && item.AllowedSessions.SequenceEqual(["group"]));
        Assert.Contains(
            view.EnabledTools,
            item => item.Name == "ro_disabled_plugin"
                    && item.Version == "2.1.0-beta"
                    && !item.PluginEnabled
                    && item.HostEnabled
                    && item.AllowedSessions.SequenceEqual(["group", "private"]));
        GeminiAgentToolView sideEffect = Assert.Single(view.AvailableToAdd);
        Assert.Equal("side_effect_tool", sideEffect.Name);
        Assert.Equal("2.0.0", sideEffect.Version);
        Assert.False(sideEffect.IsReadOnly);
        Assert.False(sideEffect.HostEnabled);
        Assert.Equal(["group", "private"], sideEffect.AllowedSessions);
    }

    [Fact]
    public void MessageHandler_SelectActiveTools_EnablesToolsAcrossGroupSharedAndPersonalContexts()
    {
        HostAgentToolRegistry registry = new();
        registry.Register(
            "gemini",
            "Gemini",
            "1.0.0",
            () => true,
            new AgentToolDefinition
            {
                Name             = GeminiGroupHistoryTool.TOOL_NAME,
                DisplayName      = "拉取当前群聊记录",
                Description      = "仅限群聊使用",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                IsReadOnly       = true,
                AllowedSessions  = AgentSessionKind.Group,
                ExecuteAsync     = (_, _, _) => Task.FromResult(AgentToolResult.Success("ok"))
            });
        // 新增工具不显式指定 AllowedSessions 时默认同时适用于群聊与私聊。
        registry.Register(
            "demo",
            "演示插件",
            "1.0.0",
            () => true,
            new AgentToolDefinition
            {
                Name             = "new_default_readonly_tool",
                DisplayName      = "新只读工具",
                Description      = "默认全会话启用",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                IsReadOnly       = true,
                ExecuteAsync     = (_, _, _) => Task.FromResult(AgentToolResult.Success("ok"))
            });
        registry.Register(
            "demo",
            "演示插件",
            "1.0.0",
            () => true,
            new AgentToolDefinition
            {
                Name             = "new_side_effect_tool",
                DisplayName      = "新副作用工具",
                Description      = "默认关闭",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                IsReadOnly       = false,
                ExecuteAsync     = (_, _, _) => Task.FromResult(AgentToolResult.Success("ok"))
            });

        GeminiToolSettingsStore settings = new(new StubToolContext(registry), NullLogger<GeminiToolSettingsStore>.Instance);
        IReadOnlyList<RegisteredAgentTool> available = registry.GetAvailableTools();

        IReadOnlyList<RegisteredAgentTool> groupSharedTools = GeminiMessageHandler.SelectActiveTools(
            GeminiSessionKind.GroupShared,
            settings.ToolCallEnabled,
            available,
            settings.IsToolEnabled);
        IReadOnlyList<RegisteredAgentTool> groupPersonalTools = GeminiMessageHandler.SelectActiveTools(
            GeminiSessionKind.GroupPersonal,
            settings.ToolCallEnabled,
            available,
            settings.IsToolEnabled);
        IReadOnlyList<RegisteredAgentTool> privateTools = GeminiMessageHandler.SelectActiveTools(
            GeminiSessionKind.Private,
            settings.ToolCallEnabled,
            available,
            settings.IsToolEnabled);
        IReadOnlyList<RegisteredAgentTool> disabledTools = GeminiMessageHandler.SelectActiveTools(
            GeminiSessionKind.GroupPersonal,
            toolCallEnabled: false,
            available,
            settings.IsToolEnabled);

        string[] expectedGroupTools = [GeminiGroupHistoryTool.TOOL_NAME, "new_default_readonly_tool"];
        Assert.Equal<string>(expectedGroupTools, groupSharedTools.Select(tool => tool.Definition.Name));
        Assert.Equal<string>(expectedGroupTools, groupPersonalTools.Select(tool => tool.Definition.Name));
        Assert.Equal<string>(["new_default_readonly_tool"], privateTools.Select(tool => tool.Definition.Name));
        Assert.Empty(disabledTools);
    }

    [Fact]
    public void ReplyFormatter_SplitsLongPlainTextFallbackWithoutTruncationOrSurrogateBreak()
    {
        // 超长纯文本分段且绝不截断，保留完整内容与末尾页脚，也不拆断 emoji 代理对。
        string longParagraph = string.Concat(Enumerable.Repeat("这是一段包含表情😀的完整回复内容。", 120));
        string longMarkdown = $"{longParagraph}\n\n{longParagraph}\n\n结尾标记END";
        IReadOnlyList<string> chunks = GeminiReplyFormatter.SplitPlainTextFallback(longMarkdown, "gemini-4-hydrogen · high", "[2/10]", maxChunkLength: 800);

        Assert.True(chunks.Count >= 4);
        Assert.All(chunks, chunk => Assert.True(chunk.Length <= 800));
        Assert.All(chunks, chunk => Assert.False(char.IsHighSurrogate(chunk[^1])));
        string rejoined = string.Join("\n\n", chunks);
        Assert.Contains("结尾标记END", rejoined);
        Assert.Contains("[gemini-4-hydrogen · high] [2/10]", rejoined);
        Assert.DoesNotContain("已截断", rejoined);

        // 短文本保持单段返回。
        IReadOnlyList<string> shortChunks = GeminiReplyFormatter.SplitPlainTextFallback("短回复", "gemini-4-hydrogen", "[1/10]", maxChunkLength: 800);
        Assert.Single(shortChunks);
        Assert.Contains("短回复", shortChunks[0]);
    }

    [Fact]
    public async Task GroupHistoryReaderAndTool_FilterPersonalMessagesLoadStickersAndEnforceTurnCap()
    {
        byte[] stickerPng = CreateSyntheticPng(64, 64, seed: 9);
        DateTimeOffset baseTime = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        List<PluginChatMessage> archiveRows = [];
        for (int i = 1; i <= 120; i++)
        {
            string? segments = i == 118
                ? $$"""[{"t":"at","u":{{BOT_ID}}},{"t":"text","v":" #这是个人私密对话"}]"""
                : i == 120
                    ? """[{"t":"text","v":"看看这个表情"},{"t":"img","sub":"sticker","sum":"[动画表情]","m":77}]"""
                    : null;
            archiveRows.Add(
                new PluginChatMessage
                {
                    RowId          = i,
                    SentAt         = baseTime.AddSeconds(i),
                    ConversationId = GROUP_ID,
                    SenderId       = i % 2 == 0 ? USER_A : USER_B,
                    MessageId      = 1000 + i,
                    Text           = i == 118 ? " #这是个人私密对话" : $"消息第 {i} 条",
                    SegmentsJson   = segments
                });
        }

        FakeChatArchive archive = new(archiveRows, new Dictionary<long, byte[]> { [77] = stickerPng });
        FakeBotAccessor bot = new(BOT_ID);
        GeminiGroupHistoryReader reader = new(archive, bot, TimeZoneInfo.Utc, TimeProvider.System, NullLogger<GeminiGroupHistoryReader>.Instance);
        GeminiTurnHistoryTracker tracker = new();
        GeminiConfig config = new()
        {
            TriggerPrefix    = "#",
            AutoHistoryCount = 10,
            HistoryMaxImages = 10
        };
        GeminiGroupHistoryTool tool = new(reader, tracker, new FixedPluginConfig<GeminiConfig>(config));

        // 1. 自动拉取第 1 轮：排除个人对话 msg:1118，包含带表情图的 msg:1120。
        IReadOnlyDictionary<long, string> names = new Dictionary<long, string> { [USER_A] = "甲", [USER_B] = "乙" };
        GroupHistoryDraft turn1Draft = await reader.FetchAutoHistoryAsync(
            GROUP_ID,
            excludeTriggerMessageId: 9999,
            previousWatermark: null,
            consumedMessageIds: new HashSet<long>(),
            maxMessages: 10,
            maxImages: 10,
            "#",
            names,
            CancellationToken.None);

        Assert.Equal(10, turn1Draft.Messages.Count);
        Assert.DoesNotContain(turn1Draft.Messages, msg => msg.MessageId == 1118);
        Assert.Equal(1120, turn1Draft.Messages[^1].MessageId);
        Assert.Single(turn1Draft.LoadedImages);
        string rendered = turn1Draft.RenderTimelineText(turn1Draft.LoadedImages);
        Assert.Contains("[表情图#1:动画表情]", rendered);

        // 2. 第 2 轮在没有新消息时，严格按水位线返回 0 条（绝不重复拉取）。
        GroupHistoryDraft turn2Empty = await reader.FetchAutoHistoryAsync(
            GROUP_ID,
            excludeTriggerMessageId: 9998,
            previousWatermark: turn1Draft.LatestCursor,
            consumedMessageIds: new HashSet<long>(turn1Draft.Messages.Select(m => m.MessageId)),
            maxMessages: 10,
            maxImages: 10,
            "#",
            names,
            CancellationToken.None);
        Assert.Empty(turn2Empty.Messages);

        Assert.Equal(AgentSessionKind.Group, tool.CreateDefinition().AllowedSessions);

        // 3. 好友私聊（无群号）拒绝调用工具。
        using JsonDocument beforeArgs = JsonDocument.Parse("""{"mode":"before","limit":30}""");
        AgentToolResult denied = await tool.ExecuteAsync(
            new AgentToolInvocationContext
            {
                SessionKind = AgentSessionKind.Private,
                GroupId     = 0,
                SenderId    = USER_A,
                TurnId      = "private-turn"
            },
            beforeArgs.RootElement,
            CancellationToken.None);
        Assert.True(denied.IsError);

        // 4. 群聊会话连续翻页：单次上限 30 条，单轮累计硬上限 100 条（30 + 30 + 30 + 10 = 100，第 5 次提示达上限）。
        using IDisposable turnScope = tracker.BeginTurn(
            "shared-turn-1",
            turn1Draft.OldestCursor,
            turn1Draft.Messages.Select(m => m.MessageId),
            names);
        AgentToolInvocationContext groupCtx = new()
        {
            SessionKind      = AgentSessionKind.Group,
            GroupId          = GROUP_ID,
            SenderId         = USER_A,
            TriggerMessageId = 9999,
            TurnId           = "shared-turn-1"
        };

        AgentToolResult call1 = await tool.ExecuteAsync(groupCtx, beforeArgs.RootElement, CancellationToken.None);
        Assert.False(call1.IsError);
        Assert.Contains("返回 30 条", call1.Text);
        Assert.Contains("剩余可拉取额度 70 条", call1.Text);

        AgentToolResult call2 = await tool.ExecuteAsync(groupCtx, beforeArgs.RootElement, CancellationToken.None);
        Assert.Contains("返回 30 条", call2.Text);
        Assert.Contains("剩余可拉取额度 40 条", call2.Text);

        AgentToolResult call3 = await tool.ExecuteAsync(groupCtx, beforeArgs.RootElement, CancellationToken.None);
        Assert.Contains("返回 30 条", call3.Text);
        Assert.Contains("剩余可拉取额度 10 条", call3.Text);

        AgentToolResult call4 = await tool.ExecuteAsync(groupCtx, beforeArgs.RootElement, CancellationToken.None);
        Assert.Contains("返回 10 条", call4.Text);
        Assert.Contains("剩余可拉取额度 0 条", call4.Text);

        AgentToolResult call5 = await tool.ExecuteAsync(groupCtx, beforeArgs.RootElement, CancellationToken.None);
        Assert.False(call5.IsError);
        Assert.Contains("累计拉取上限（100 条）", call5.Text);

        // 5. around_sender_latest 能定位指定发言者最新一条消息并拉取前后上下文。
        using IDisposable turnScope2 = tracker.BeginTurn("shared-turn-2", oldestCursor: null, [], names);
        using JsonDocument aroundSenderArgs = JsonDocument.Parse($$"""{"mode":"around_sender_latest","sender_id":{{USER_B}},"before_count":2,"after_count":2}""");
        AgentToolResult aroundRes = await tool.ExecuteAsync(
            new AgentToolInvocationContext
            {
                SessionKind      = AgentSessionKind.Group,
                GroupId          = GROUP_ID,
                SenderId         = USER_A,
                TriggerMessageId = 9999,
                TurnId           = "shared-turn-2"
            },
            aroundSenderArgs.RootElement,
            CancellationToken.None);
        Assert.False(aroundRes.IsError);
        Assert.Contains("msg:1119", aroundRes.Text);

        // 6. 群内个人上下文（无自动历史、初始游标为空）同样支持按需拉取与连续翻页，且继续排除 @Bot 个人私密对话。
        using IDisposable personalTurnScope = tracker.BeginTurn("personal-group-turn", oldestCursor: null, [9997], names);
        AgentToolInvocationContext personalGroupCtx = new()
        {
            SessionKind      = AgentSessionKind.Group,
            GroupId          = GROUP_ID,
            SenderId         = USER_B,
            TriggerMessageId = 9997,
            TurnId           = "personal-group-turn"
        };
        using JsonDocument personalPageArgs = JsonDocument.Parse("""{"mode":"before","limit":15}""");
        AgentToolResult personalPage1 = await tool.ExecuteAsync(personalGroupCtx, personalPageArgs.RootElement, CancellationToken.None);
        Assert.False(personalPage1.IsError);
        Assert.Contains("返回 15 条", personalPage1.Text);
        Assert.Contains("剩余可拉取额度 85 条", personalPage1.Text);
        Assert.Contains("msg:1120", personalPage1.Text);
        Assert.DoesNotContain("msg:1118", personalPage1.Text);

        AgentToolResult personalPage2 = await tool.ExecuteAsync(personalGroupCtx, personalPageArgs.RootElement, CancellationToken.None);
        Assert.False(personalPage2.IsError);
        Assert.Contains("返回 15 条", personalPage2.Text);
        Assert.Contains("剩余可拉取额度 70 条", personalPage2.Text);
        Assert.DoesNotContain("msg:1120", personalPage2.Text);
    }

    [Fact]
    public async Task ToolExecutor_HandlesParallelFunctionCallsMultimodalResultStepLimitAndErrorRecovery()
    {
        FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        List<JsonObject> capturedPayloads = [];
        int hop = 0;

        using GeminiApiClient client = new(
            NullLogger<GeminiApiClient>.Instance,
            time,
            handlerFactory: _ => new StubHttpMessageHandler(request =>
            {
                string rawBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                capturedPayloads.Add(JsonNode.Parse(rawBody)!.AsObject());
                hop++;
                return hop switch
                {
                    1 => JsonResponse(
                        HttpStatusCode.OK,
                        """
                        {
                          "id": "v1_hop_1",
                          "status": "requires_action",
                          "steps": [
                            { "type": "thought", "summary": [{ "type": "text", "text": "先调工具" }] },
                            { "type": "function_call", "id": "call_ok", "name": "echo_tool", "arguments": { "q": "hi" } },
                            { "type": "function_call", "id": "call_boom", "name": "boom_tool", "arguments": {} }
                          ],
                          "usage": { "total_input_tokens": 100, "total_output_tokens": 50, "total_tokens": 150 }
                        }
                        """),
                    2 => JsonResponse(
                        HttpStatusCode.OK,
                        """
                        {
                          "id": "v1_hop_2",
                          "status": "requires_action",
                          "steps": [
                            { "type": "function_call", "id": "call_limit", "name": "echo_tool", "arguments": { "q": "step2" } }
                          ],
                          "usage": { "total_input_tokens": 200, "total_output_tokens": 40, "total_tokens": 240 }
                        }
                        """),
                    _ => JsonResponse(
                        HttpStatusCode.OK,
                        """
                        {
                          "id": "v1_hop_3",
                          "status": "completed",
                          "steps": [
                            { "type": "model_output", "content": [{ "type": "text", "text": "最终汇总答复" }] }
                          ],
                          "usage": { "total_input_tokens": 300, "total_output_tokens": 60, "total_tokens": 360 }
                        }
                        """)
                };
            }));

        byte[] tinyPng = CreateSyntheticPng(32, 32, seed: 5);
        RegisteredAgentTool echoTool = new()
        {
            PluginId      = "gemini",
            PluginName    = "Gemini",
            PluginEnabled = true,
            Definition = new AgentToolDefinition
            {
                Name             = "echo_tool",
                DisplayName      = "回显工具",
                Description      = "测试工具",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                ExecuteAsync = (_, _, _) => Task.FromResult(
                    AgentToolResult.Success(
                        "ok_result",
                        [new AgentToolImage { MediaType = "image/png", Data = tinyPng }]))
            }
        };
        RegisteredAgentTool boomTool = new()
        {
            PluginId      = "demo",
            PluginName    = "Demo",
            PluginEnabled = true,
            Definition = new AgentToolDefinition
            {
                Name             = "boom_tool",
                DisplayName      = "故障工具",
                Description      = "模拟异常",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                ExecuteAsync     = (_, _, _) => throw new InvalidOperationException("模拟故障")
            }
        };

        GeminiToolExecutor executor = new(client, time, NullLogger<GeminiToolExecutor>.Instance);
        GeminiTurnExecutionResult result = await executor.ExecuteAsync(
            new GeminiGenerateRequest
            {
                BaseUrl            = "https://api.example.test",
                ApiKey             = "secret",
                Model              = "gemini-4-hydrogen",
                Prompt             = "测试工具循环",
                EnableGoogleSearch = true,
                TimeoutSeconds     = 240
            },
            [echoTool, boomTool],
            new AgentToolInvocationContext
            {
                SessionKind = AgentSessionKind.Group,
                GroupId     = GROUP_ID,
                SenderId    = USER_A,
                TurnId      = "t1"
            },
            maxToolSteps: 2,
            CancellationToken.None);

        Assert.Equal("v1_hop_3", result.Response.InteractionId);
        Assert.Equal("最终汇总答复", result.Response.AnswerText);
        Assert.Equal(2, result.ToolCallSteps);
        Assert.Equal(750, result.Response.Usage?.TotalTokens);
        Assert.Equal(600, result.Response.Usage?.PromptTokens);
        Assert.Equal(150, result.Response.Usage?.CandidatesTokens);

        // 第 1 跳同时带 google_search 与 2 个自定义函数工具。
        Assert.Equal(3, capturedPayloads[0]["tools"]!.AsArray().Count);

        // 第 2 跳携带两个 function_result，其中 call_ok 含图片、call_boom 标记 is_error=true。
        JsonArray hop2Input = capturedPayloads[1]["input"]!.AsArray();
        Assert.Equal(2, hop2Input.Count);
        Assert.Equal("function_result", hop2Input[0]!["type"]?.GetValue<string>());
        Assert.Equal("call_ok", hop2Input[0]!["call_id"]?.GetValue<string>());
        Assert.Equal("image", hop2Input[0]!["result"]![1]!["type"]?.GetValue<string>());
        Assert.True(hop2Input[1]!["is_error"]?.GetValue<bool>());

        // 第 3 跳达到 maxToolSteps=2 上限：不再下发 function 工具（仅保留 google_search），并附加收口提示。
        JsonArray hop3Tools = capturedPayloads[2]["tools"]!.AsArray();
        Assert.Single(hop3Tools);
        Assert.Equal("google_search", hop3Tools[0]!["type"]?.GetValue<string>());
        Assert.Contains("已达到本轮工具调用次数上限", capturedPayloads[2]["input"]![0]!["result"]![0]!["text"]?.GetValue<string>());
    }

    [Fact]
    public void HostAgentToolRegistry_TracksHostStateVersionsConsumersAndValidatesUniqueness()
    {
        HostAgentToolRegistry registry = new();
        bool pluginEnabled = true;
        bool consumerPluginEnabled = true;
        bool consumerSwitch = true;

        AgentToolDefinition readonlyTool = new()
        {
            Name             = "sample_readonly_tool",
            DisplayName      = "示例只读工具",
            Description      = "测试登记与版本继承",
            ParametersSchema = new JsonObject { ["type"] = "object" },
            IsReadOnly       = true,
            ExecuteAsync     = (_, _, _) => Task.FromResult(AgentToolResult.Success("ok"))
        };
        AgentToolDefinition sideEffectTool = new()
        {
            Name             = "sample_write_tool",
            Version          = "0.9.0",
            DisplayName      = "示例副作用工具",
            Description      = "测试独立版本与默认停用",
            ParametersSchema = new JsonObject { ["type"] = "object" },
            IsReadOnly       = false,
            ExecuteAsync     = (_, _, _) => Task.FromResult(AgentToolResult.Success("ok"))
        };

        registry.Register("sample", "示例插件", "1.4.2", () => pluginEnabled, readonlyTool);
        registry.Register("sample", "示例插件", "1.4.2", () => pluginEnabled, sideEffectTool);
        registry.RegisterConsumer("gemini", "Gemini", () => consumerPluginEnabled, () => consumerSwitch, t => t.Definition.IsReadOnly);

        // 同名工具禁止跨插件重复登记。
        Assert.Throws<InvalidOperationException>(() => registry.Register("other", "其他插件", "1.0.0", () => true, readonlyTool));

        // 默认分级：只读默认宿主启用且继承插件版本，副作用默认宿主停用且使用工具独立版本。
        IReadOnlyList<RegisteredAgentTool> available = registry.GetAvailableTools();
        RegisteredAgentTool onlyAvailable = Assert.Single(available);
        Assert.Equal("sample_readonly_tool", onlyAvailable.Definition.Name);
        Assert.Equal("1.4.2", onlyAvailable.Version);
        Assert.True(onlyAvailable.HostEnabled);

        IReadOnlyList<AgentToolSnapshot> snapshots = registry.GetSnapshots();
        Assert.Equal(2, snapshots.Count);
        AgentToolSnapshot roSnap = Assert.Single(snapshots, s => s.Name == "sample_readonly_tool");
        AgentToolSnapshot rwSnap = Assert.Single(snapshots, s => s.Name == "sample_write_tool");
        Assert.Equal("1.4.2", roSnap.Version);
        Assert.True(roSnap.EffectiveEnabled);
        Assert.Equal(["group", "private"], roSnap.AllowedSessions);
        Assert.Equal("gemini", Assert.Single(roSnap.Consumers).PluginId);
        Assert.True(roSnap.Consumers[0].PluginEnabled);
        Assert.Equal("0.9.0", rwSnap.Version);
        Assert.False(rwSnap.HostEnabled);
        Assert.False(rwSnap.EffectiveEnabled);
        Assert.Empty(rwSnap.Consumers);

        // 宿主层停用只读工具、启用副作用工具：立即影响 GetAvailableTools 与快照。
        Assert.True(registry.SetHostEnabled("sample_readonly_tool", false));
        Assert.True(registry.SetHostEnabled("sample_write_tool", true));
        Assert.Equal("sample_write_tool", Assert.Single(registry.GetAvailableTools()).Definition.Name);

        // 消费插件停用时保留使用条目并标 PluginEnabled = false；关闭消费方总开关则不再列为使用者。
        consumerPluginEnabled = false;
        AgentToolConsumerSnapshot pausedConsumer = Assert.Single(registry.GetSnapshots().Single(s => s.Name == "sample_readonly_tool").Consumers);
        Assert.False(pausedConsumer.PluginEnabled);
        consumerSwitch = false;
        Assert.Empty(registry.GetSnapshots().Single(s => s.Name == "sample_readonly_tool").Consumers);

        // 停用提供插件：从可用列表消失，但保留在已登记列表中并标记 PluginEnabled = false。
        pluginEnabled = false;
        Assert.Empty(registry.GetAvailableTools());
        Assert.All(registry.GetRegisteredTools(), item => Assert.False(item.PluginEnabled));

        // 持久化加载恢复只读启用，重新启用插件后恢复可用。
        pluginEnabled = true;
        registry.LoadPersistedStates(new Dictionary<string, bool> { ["sample_readonly_tool"] = true, ["sample_write_tool"] = false });
        Assert.Equal("sample_readonly_tool", Assert.Single(registry.GetAvailableTools()).Definition.Name);

        // 重置清理同时清空工具与消费方登记。
        registry.ResetPlugin("sample");
        registry.ResetPlugin("gemini");
        Assert.Empty(registry.GetRegisteredTools());
    }

    private static byte[] CreateSyntheticPng(int width, int height, int seed)
    {
        using SKBitmap bitmap = new(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        Random random = new(seed);
        byte[] pixels = new byte[width * height * 4];
        random.NextBytes(pixels);
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }

    private sealed class FixedPluginConfig<T> : IPluginConfig<T> where T : class
    {
        public FixedPluginConfig(T value) => Value = value;

        public T Value { get; }
    }

    private sealed class FakeBotAccessor : IBotAccessor
    {
        public FakeBotAccessor(long selfId) => SelfId = selfId;

        public IBotApi? Api => null;

        public long SelfId { get; }

        public IReadOnlyList<long> SuperUsers => [];

        public Task<MilkyCallResult> CallMilkyAsync(string action, JsonObject parameters, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeChatArchive : IPluginChatArchive
    {
        private readonly IReadOnlyList<PluginChatMessage> _rows;
        private readonly IReadOnlyDictionary<long, byte[]> _media;

        public FakeChatArchive(IReadOnlyList<PluginChatMessage> rows, IReadOnlyDictionary<long, byte[]> media)
        {
            _rows  = rows;
            _media = media;
        }

        public Task<IReadOnlyList<PluginChatMessage>> QueryGroupMessagesAsync(GroupChatQuery query, CancellationToken cancellationToken)
        {
            IEnumerable<PluginChatMessage> filtered = _rows.Where(row => row.ConversationId == query.GroupId);
            if (query.SenderId is { } sid) filtered = filtered.Where(row => row.SenderId == sid);
            if (query.ExcludeMessageId is { } mid) filtered = filtered.Where(row => row.MessageId != mid);
            if (query.After is { } after)
                filtered = filtered.Where(row => row.SentAt > after.SentAt || (row.SentAt == after.SentAt && row.RowId > after.RowId));
            if (query.Before is { } before)
                filtered = filtered.Where(row => row.SentAt < before.SentAt || (row.SentAt == before.SentAt && row.RowId < before.RowId));

            List<PluginChatMessage> ordered = query.TakeLatest
                ? [.. filtered.OrderByDescending(row => row.SentAt).ThenByDescending(row => row.RowId).Take(query.Limit).Reverse()]
                : [.. filtered.OrderBy(row => row.SentAt).ThenBy(row => row.RowId).Take(query.Limit)];
            return Task.FromResult<IReadOnlyList<PluginChatMessage>>(ordered);
        }

        public Task<IReadOnlyList<PluginChatMessage>> GetGroupMessagesAroundAsync(
            long              groupId,
            long              anchorMessageId,
            int               beforeCount,
            int               afterCount,
            bool              excludeBotMessages,
            CancellationToken cancellationToken)
        {
            PluginChatMessage? anchor = _rows.LastOrDefault(row => row.ConversationId == groupId && row.MessageId == anchorMessageId);
            if (anchor is null) return Task.FromResult<IReadOnlyList<PluginChatMessage>>([]);

            List<PluginChatMessage> before =
            [
                .. _rows.Where(row => row.ConversationId == groupId
                                      && (row.SentAt < anchor.SentAt || (row.SentAt == anchor.SentAt && row.RowId < anchor.RowId)))
                        .OrderByDescending(row => row.SentAt)
                        .ThenByDescending(row => row.RowId)
                        .Take(beforeCount)
                        .Reverse()
            ];
            List<PluginChatMessage> after =
            [
                .. _rows.Where(row => row.ConversationId == groupId
                                      && (row.SentAt > anchor.SentAt || (row.SentAt == anchor.SentAt && row.RowId > anchor.RowId)))
                        .OrderBy(row => row.SentAt)
                        .ThenBy(row => row.RowId)
                        .Take(afterCount)
            ];
            return Task.FromResult<IReadOnlyList<PluginChatMessage>>([.. before, anchor, .. after]);
        }

        public Task<PluginChatMessage?> FindLatestGroupMessageAsync(
            long              groupId,
            long              senderId,
            long?             excludeMessageId,
            CancellationToken cancellationToken)
        {
            PluginChatMessage? match = _rows.Where(row => row.ConversationId == groupId
                                                          && row.SenderId == senderId
                                                          && (excludeMessageId is null || row.MessageId != excludeMessageId))
                                            .OrderByDescending(row => row.SentAt)
                                            .ThenByDescending(row => row.RowId)
                                            .FirstOrDefault();
            return Task.FromResult(match);
        }

        public Task<IReadOnlyList<PluginChatMessage>> QueryPrivateMessagesAsync(PrivateChatQuery query, CancellationToken cancellationToken) =>
            QueryGroupMessagesAsync(
                new GroupChatQuery
                {
                    GroupId            = query.FriendUserId,
                    ExcludeBotMessages = query.ExcludeBotMessages,
                    ExcludeMessageId   = query.ExcludeMessageId,
                    After              = query.After,
                    Before             = query.Before,
                    From               = query.From,
                    To                 = query.To,
                    Limit              = query.Limit,
                    TakeLatest         = query.TakeLatest
                },
                cancellationToken);

        public Task<IReadOnlyList<PluginChatMessage>> GetPrivateMessagesAroundAsync(
            long              friendUserId,
            long              anchorMessageId,
            int               beforeCount,
            int               afterCount,
            bool              excludeBotMessages,
            CancellationToken cancellationToken) =>
            GetGroupMessagesAroundAsync(
                friendUserId,
                anchorMessageId,
                beforeCount,
                afterCount,
                excludeBotMessages,
                cancellationToken);

        public Task<PluginChatMediaStream?> OpenMediaAsync(long mediaId, CancellationToken cancellationToken)
        {
            if (!_media.TryGetValue(mediaId, out byte[]? bytes))
                return Task.FromResult<PluginChatMediaStream?>(null);

            return Task.FromResult<PluginChatMediaStream?>(
                new PluginChatMediaStream
                {
                    Content   = new MemoryStream(bytes, writable: false),
                    MediaType = "image/png",
                    Size      = bytes.Length
                });
        }
    }

    private sealed class RegistryAgentToolsAdapter : IPluginAgentTools
    {
        private readonly HostAgentToolRegistry _registry;

        public RegistryAgentToolsAdapter(HostAgentToolRegistry registry) => _registry = registry;

        public void Register(AgentToolDefinition tool) => throw new NotSupportedException();

        public void RegisterConsumer(Func<bool> isConsumerEnabled, Func<RegisteredAgentTool, bool> usesTool) =>
            throw new NotSupportedException();

        public IReadOnlyList<RegisteredAgentTool> GetAvailableTools() => _registry.GetAvailableTools();

        public IReadOnlyList<RegisteredAgentTool> GetRegisteredTools() => _registry.GetRegisteredTools();
    }

    private sealed class StubToolContext : IPluginInitializationContext
    {
        public StubToolContext(HostAgentToolRegistry registry) => AgentTools = new RegistryAgentToolsAdapter(registry);

        public string PluginId => "gemini";
        public IPluginEvents Events => throw new NotSupportedException();
        public IPluginScheduler Scheduler => throw new NotSupportedException();
        public IPluginDatabase Database => throw new NotSupportedException();
        public IPluginMedia Media => throw new NotSupportedException();
        public IPluginBuckets Buckets => throw new NotSupportedException();
        public IBotAccessor Bot => throw new NotSupportedException();
        public IPluginAssets Assets => throw new NotSupportedException();
        public IPluginPanel Panel => throw new NotSupportedException();
        public IPluginFonts Fonts => throw new NotSupportedException();
        public IPluginImages Images => throw new NotSupportedException();
        public IPluginBrowser Browser => throw new NotSupportedException();
        public IPluginTools Tools => throw new NotSupportedException();
        public string DataDirectory => throw new NotSupportedException();
        public TimeZoneInfo TimeZone => TimeZoneInfo.Utc;
        public void OnEnabledChanged(Action<bool> handler) => throw new NotSupportedException();
        public IPluginNotices Notices => throw new NotSupportedException();
        public IPluginChatArchive ChatArchive => throw new NotSupportedException();
        public IPluginAgentTools AgentTools { get; }
        public IPluginConfig<T> Config<T>() where T : class, new() => throw new NotSupportedException();
        public IPluginSecrets<T> Secrets<T>() where T : class, new() => throw new NotSupportedException();
    }
}
