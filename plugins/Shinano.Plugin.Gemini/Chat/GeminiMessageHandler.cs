using System.Globalization;
using Microsoft.Extensions.Logging;
using Shinano.Framework.Commands;
using Shinano.Framework.Plugins;
using Shinano.Framework.Rendering;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Persistence;
using Sora.Core.Enums;
using Sora.Core.Types;
using Sora.Entities.Events;
using Sora.Entities.Message;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// Gemini 普通事件消息处理器：按响应白名单过滤群聊与好友私聊（忽略临时会话），通过
/// <see cref="GeminiTriggerParser" /> 精确区分群共享会话、群内个人会话与好友私聊会话，
/// 处理新对话清空命令、群共享自动增量聊天记录拉取、图片 14 MiB 压缩、按发言者全局冷却、
/// 超过延迟阈值的等待进度提示、多步 Tool Call 服务端交互与终末地长文卡片回复。
/// 回复聊天的只有固定文案，失败原因只写日志。
/// </summary>
public sealed class GeminiMessageHandler
{
    private const string BASE64_PREFIX = "base64://";

    private readonly GeminiScopeStore              _scope;
    private readonly GeminiModelSettingsStore      _modelSettings;
    private readonly GeminiToolSettingsStore       _toolSettings;
    private readonly GeminiUsageStore              _usage;
    private readonly GeminiToolExecutor            _executor;
    private readonly GeminiCooldownTracker         _cooldown;
    private readonly GeminiInputReader             _inputReader;
    private readonly GeminiGroupHistoryReader      _historyReader;
    private readonly GeminiTurnHistoryTracker      _turnTracker;
    private readonly GeminiConversationStore       _conversations;
    private readonly IPluginConfig<GeminiConfig>   _config;
    private readonly IPluginSecrets<GeminiSecrets> _secrets;
    private readonly IPluginImages                 _images;
    private readonly IPluginAgentTools             _agentTools;
    private readonly IBotAccessor                  _bot;
    private readonly TimeProvider                  _time;
    private readonly ILogger<GeminiMessageHandler> _logger;

    /// <summary>创建消息处理器。</summary>
    public GeminiMessageHandler(
        GeminiScopeStore              scope,
        GeminiModelSettingsStore      modelSettings,
        GeminiToolSettingsStore       toolSettings,
        GeminiUsageStore              usage,
        GeminiToolExecutor            executor,
        GeminiCooldownTracker         cooldown,
        GeminiInputReader             inputReader,
        GeminiGroupHistoryReader      historyReader,
        GeminiTurnHistoryTracker      turnTracker,
        GeminiConversationStore       conversations,
        IPluginConfig<GeminiConfig>   config,
        IPluginSecrets<GeminiSecrets> secrets,
        IPluginImages                 images,
        IPluginAgentTools             agentTools,
        IBotAccessor                  bot,
        TimeProvider                  time,
        ILogger<GeminiMessageHandler> logger)
    {
        _scope         = scope;
        _modelSettings = modelSettings;
        _toolSettings  = toolSettings;
        _usage         = usage;
        _executor      = executor;
        _cooldown      = cooldown;
        _inputReader   = inputReader;
        _historyReader = historyReader;
        _turnTracker   = turnTracker;
        _conversations = conversations;
        _config        = config;
        _secrets       = secrets;
        _images        = images;
        _agentTools    = agentTools;
        _bot           = bot;
        _time          = time;
        _logger        = logger;
    }

    /// <summary>处理一条收到的消息事件。</summary>
    public async ValueTask HandleAsync(MessageReceivedEvent e)
    {
        // 仅支持群聊与好友私聊，临时会话一律忽略。
        if (e.Message.SourceType is not (MessageSourceType.Group or MessageSourceType.Friend))
            return;

        bool isGroup = e.Message.SourceType == MessageSourceType.Group;
        GeminiScopeKind scopeKind = isGroup ? GeminiScopeKind.Group : GeminiScopeKind.Private;
        long scopeId = isGroup ? (long)e.Message.GroupId : (long)e.Message.SenderId;
        if (!_scope.Allows(scopeKind, scopeId))
            return;

        GeminiConfig config = _config.Value;
        string prefix = config.TriggerPrefix.Trim();
        if (prefix.Length == 0) return;

        long selfId = _bot.SelfId;
        GeminiTriggerMatch? trigger = GeminiTriggerParser.TryParse(e.Message.Body, isGroup, selfId, prefix);
        if (trigger is null)
            return;

        GroupId groupId = isGroup ? e.Message.GroupId : default;
        UserId userId = e.Message.SenderId;
        GeminiSessionKind sessionKind = trigger.SessionKind;
        string session = FormatSession(sessionKind, groupId, userId);

        // 新对话清空命令：受白名单约束、不消耗冷却、终止事件链。
        if (trigger.IsResetCommand)
        {
            e.IsContinueEventChain = false;
            _conversations.Clear(sessionKind, groupId, userId);
            _logger.LogInformation("Gemini 清空对话上下文：{Session}，发言者 {UserId}", session, (long)userId);
            await e.ReplyAsync(new MessageBody(ReplyTexts.NEW_CONVERSATION));
            return;
        }

        // 纯前缀且不带图片、未引用消息时直接静默忽略，不占事件链也不消耗冷却。
        if (trigger.AfterPrefix.Length == 0 && !trigger.HasImageOrReply)
            return;

        string apiKey = _secrets.Value.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            e.IsContinueEventChain = false;
            _logger.LogWarning("Gemini 触发失败（未配置 API Key）：{Session}，发言者 {UserId}", session, (long)userId);
            await e.ReplyAsync(new MessageBody(ReplyTexts.API_KEY_MISSING));
            return;
        }

        // 先占用会话与冷却再读取输入，生成中或冷却中的触发不必下载图片。
        int maxTurns = sessionKind switch
        {
            GeminiSessionKind.GroupShared   => config.GroupSharedMaxTurns,
            GeminiSessionKind.GroupPersonal => config.GroupPersonalMaxTurns,
            _                               => config.PrivateMaxTurns
        };
        TimeSpan idleTimeout = TimeSpan.FromMinutes(config.ConversationTimeoutMinutes);
        if (!_conversations.TryBeginTurn(sessionKind, groupId, userId, maxTurns, idleTimeout, out GeminiTurnLease lease))
        {
            e.IsContinueEventChain = false;
            _logger.LogInformation("Gemini 跳过触发（上一条仍在生成中）：{Session}，发言者 {UserId}", session, (long)userId);
            await e.ReplyAsync(new MessageBody(ReplyTexts.BUSY));
            return;
        }

        TimeSpan cooldown = TimeSpan.FromSeconds(Math.Max(0, config.UserCooldownSeconds));
        CooldownResult cooldownResult = _cooldown.TryAcquire(userId, cooldown, out CooldownTicket ticket, out int remainingSeconds);
        if (cooldownResult != CooldownResult.Acquired)
        {
            _conversations.AbortTurn(lease);
            e.IsContinueEventChain = false;
            if (cooldownResult == CooldownResult.Busy)
            {
                _logger.LogInformation("Gemini 跳过触发（该发言者在其他会话的请求仍在生成中）：{Session}，发言者 {UserId}", session, (long)userId);
                await e.ReplyAsync(new MessageBody(ReplyTexts.BUSY));
                return;
            }

            _logger.LogInformation(
                "Gemini 跳过触发（冷却中，剩余 {RemainingSeconds} 秒）：{Session}，发言者 {UserId}",
                remainingSeconds,
                session,
                (long)userId);
            await e.ReplyAsync(new MessageBody(ReplyTexts.Cooldown(remainingSeconds)));
            return;
        }

        IReadOnlyDictionary<long, string> memberNames = isGroup
            ? await _historyReader.GetMemberNamesAsync((long)groupId, CancellationToken.None)
            : EmptyMemberNames;
        Func<long, string?>? resolveName = isGroup
            ? uid => memberNames.TryGetValue(uid, out string? name) ? name : null
            : null;
        // 若消息包含被 @ 的成员且协议未带显示名，重新用群名片缓存格式化一次正文。
        GeminiTriggerMatch resolvedTrigger = isGroup && trigger.MentionedUserIds.Count > 0
            ? GeminiTriggerParser.TryParse(e.Message.Body, isGroup, selfId, prefix, resolveName) ?? trigger
            : trigger;

        GeminiInputReadResult input;
        try
        {
            input = await _inputReader.ReadAsync(e, resolvedTrigger.AfterPrefix, CancellationToken.None, resolveName);
        }
        catch
        {
            // 异常由宿主记录；先释放占用，否则该会话/发言者会一直被视为生成中。
            ReleaseTurn(lease, ticket);
            throw;
        }

        if (input.Status == GeminiInputReadStatus.Empty)
        {
            ReleaseTurn(lease, ticket);
            return;
        }

        e.IsContinueEventChain = false;
        if (input.Status == GeminiInputReadStatus.Failed)
        {
            ReleaseTurn(lease, ticket);
            _logger.LogWarning("Gemini 输入校验失败：{Session}，发言者 {UserId}，原因 {Reason}", session, (long)userId, input.ErrorMessage);
            await e.ReplyAsync(new MessageBody(input.ErrorMessage));
            return;
        }

        long triggerMessageId = (long)e.Message.MessageId;
        GroupHistoryDraft autoHistory = GroupHistoryDraft.Empty;
        if (sessionKind == GeminiSessionKind.GroupShared && config.AutoHistoryCount > 0)
        {
            try
            {
                autoHistory = await _historyReader.FetchAutoHistoryAsync(
                    (long)groupId,
                    triggerMessageId,
                    lease.PreviousHistoryWatermark,
                    lease.ConsumedMessageIds,
                    config.AutoHistoryCount,
                    config.HistoryMaxImages,
                    prefix,
                    memberNames,
                    CancellationToken.None);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "自动拉取群 {GroupId} 聊天记录失败，本次仅使用当前提问继续对话", (long)groupId);
            }
        }

        GeminiImageBudgetResult imageBudget = GeminiImageCompressor.FitWithinBudget(
            input.Images,
            autoHistory.LoadedImages,
            GeminiApiClient.MAX_INLINE_MEDIA_BYTES);
        if (imageBudget.PromptExceededBudget)
        {
            ReleaseTurn(lease, ticket);
            _logger.LogWarning("Gemini 输入图片压缩后仍超过 14 MiB：{Session}，发言者 {UserId}", session, (long)userId);
            await e.ReplyAsync(new MessageBody(ReplyTexts.IMAGE_TOO_LARGE));
            return;
        }

        List<GeminiMediaPart> combinedImages = new(imageBudget.PromptImages.Count + imageBudget.KeptHistoryImages.Count);
        combinedImages.AddRange(imageBudget.PromptImages);
        foreach (IndexedMedia kept in imageBudget.KeptHistoryImages)
            combinedImages.Add(kept.Media);

        string promptText = BuildFinalPrompt(
            sessionKind,
            e,
            memberNames,
            input.Prompt,
            autoHistory,
            imageBudget.KeptHistoryImages,
            imageBudget.PromptImages.Count);

        GeminiModelSettingsRecord settings = _modelSettings.Current;
        string model = GeminiModelCapabilities.NormalizeModelId(settings.Model);
        if (model.Length == 0) model = GeminiModelCapabilities.DEFAULT_MODEL;
        // 空 effort 表示保存模型时已确认它不支持思考，不能再按模型名推断出档位。
        string effort = settings.Effort.Length == 0 ? string.Empty : GeminiModelCapabilities.NormalizeEffort(model, settings.Effort);

        AgentSessionKind toolSessionKind = ToAgentSessionKind(sessionKind);
        IReadOnlyList<RegisteredAgentTool> activeTools = ResolveActiveTools(sessionKind);
        string turnId = Guid.NewGuid().ToString("N");
        List<long> turnConsumedIds = [.. lease.ConsumedMessageIds];
        if (triggerMessageId > 0) turnConsumedIds.Add(triggerMessageId);
        foreach (PluginChatMessage historyMsg in autoHistory.Messages)
            turnConsumedIds.Add(historyMsg.MessageId);

        _logger.LogInformation(
            "Gemini 触发对话：{Session}，发言者 {UserId}，模型 {Model}（effort={Effort}），轮数 [{Turn}/{Limit}]{ResetFlag}，自动历史 {HistoryCount} 条，可用工具 {ToolCount} 个，文本 {TextLength} 字，图片 {ImageCount} 张",
            session,
            (long)userId,
            model,
            effort.Length > 0 ? effort : "无",
            lease.TurnNumber,
            lease.TurnLimit,
            lease.ResetPrevious ? "（新对话）" : string.Empty,
            autoHistory.Messages.Count,
            activeTools.Count,
            promptText.Length,
            combinedImages.Count);

        GeminiGenerateRequest request = new()
        {
            BaseUrl               = config.BaseUrl,
            ProxyUrl              = config.ProxyUrl,
            ApiKey                = apiKey,
            Model                 = model,
            Effort                = effort,
            SystemPrompt          = settings.SystemPrompt ?? string.Empty,
            PreviousInteractionId = lease.PreviousInteractionId,
            Prompt                = promptText,
            Images                = combinedImages,
            IncludeThoughts       = config.IncludeThoughts,
            EnableGoogleSearch    = config.EnableGoogleSearch,
            MaxSearchSources      = config.MaxSearchSources,
            TimeoutSeconds        = config.TimeoutSeconds
        };

        AgentToolInvocationContext invocationContext = new()
        {
            SessionKind      = toolSessionKind,
            GroupId          = isGroup ? (long)groupId : 0,
            SenderId         = (long)userId,
            IsSuperUser      = _bot.SuperUsers.Contains((long)userId),
            SenderRole       = isGroup ? e.Member.Role : null,
            TriggerMessageId = triggerMessageId,
            TurnId           = turnId
        };

        using IDisposable? turnScope = isGroup
            ? _turnTracker.BeginTurn(turnId, autoHistory.OldestCursor, turnConsumedIds, memberNames)
            : null;
        using SlowReplyNoticeGuard slowNotice = StartSlowReplyNotice(e, config.SlowReplyNoticeSeconds);

        GeminiTurnExecutionResult execution;
        try
        {
            execution = await _executor.ExecuteAsync(
                request,
                activeTools,
                invocationContext,
                config.MaxToolCallSteps,
                CancellationToken.None);
        }
        catch (GeminiTurnExecutionException wrapped) when (wrapped.InnerException is GeminiApiTimeoutException timeoutException)
        {
            await slowNotice.FinishBeforeReplyAsync();
            _logger.LogWarning(
                "Gemini 请求超时：{Session}，发言者 {UserId}，模型 {Model}，阶段 {Phase}，id={InteractionId}，轮询 {PollCount} 次，已耗时 {ElapsedMs} ms，原因 {Reason}",
                session,
                (long)userId,
                model,
                timeoutException.Phase,
                timeoutException.InteractionId ?? "未生成",
                timeoutException.PollCount,
                (long)timeoutException.Elapsed.TotalMilliseconds,
                timeoutException.Message);
            await FailRequestAsync(e, lease, ticket, model, ReplyTexts.REQUEST_TIMEOUT, wrapped.AccumulatedUsage, wrapped.AccumulatedCostUsd);
            return;
        }
        catch (GeminiTurnExecutionException wrapped) when (wrapped.InnerException is GeminiApiException apiException && apiException.IsContextExpired)
        {
            await slowNotice.FinishBeforeReplyAsync();
            _logger.LogWarning(
                "Gemini 续聊上下文已失效，已重置本地会话：{Session}，发言者 {UserId}，模型 {Model}，previousId={PreviousInteractionId}，已耗时 {ElapsedMs} ms，原因 {Reason}",
                session,
                (long)userId,
                model,
                lease.PreviousInteractionId ?? string.Empty,
                (long)apiException.Elapsed.TotalMilliseconds,
                apiException.Message);
            await FailRequestAsync(e, lease, ticket, model, ReplyTexts.CONTEXT_EXPIRED, wrapped.AccumulatedUsage, wrapped.AccumulatedCostUsd, invalidateContext: true);
            return;
        }
        catch (GeminiTurnExecutionException wrapped) when (wrapped.InnerException is GeminiApiException apiException)
        {
            await slowNotice.FinishBeforeReplyAsync();
            _logger.LogWarning(
                "Gemini 请求失败：{Session}，发言者 {UserId}，模型 {Model}，阶段 {Phase}，已耗时 {ElapsedMs} ms，原因 {Reason}",
                session,
                (long)userId,
                model,
                apiException.Phase.Length > 0 ? apiException.Phase : "unknown",
                (long)apiException.Elapsed.TotalMilliseconds,
                apiException.Message);
            await FailRequestAsync(e, lease, ticket, model, ReplyTexts.REQUEST_FAILED, wrapped.AccumulatedUsage, wrapped.AccumulatedCostUsd);
            return;
        }
        catch (OperationCanceledException)
        {
            await slowNotice.FinishBeforeReplyAsync();
            _logger.LogWarning("Gemini 请求被取消：{Session}，发言者 {UserId}，模型 {Model}", session, (long)userId, model);
            await FailRequestAsync(e, lease, ticket, model, ReplyTexts.REQUEST_TIMEOUT);
            return;
        }
        catch (Exception exception)
        {
            await slowNotice.FinishBeforeReplyAsync();
            _logger.LogError(exception, "处理 Gemini 对话请求时出现未预期异常：{Session}，发言者 {UserId}", session, (long)userId);
            await FailRequestAsync(e, lease, ticket, model, ReplyTexts.REQUEST_FAILED);
            return;
        }

        await slowNotice.FinishBeforeReplyAsync();

        GeminiGenerateResponse response = execution.Response;
        decimal costUsd = execution.CostUsd;
        if (string.IsNullOrWhiteSpace(response.AnswerText))
        {
            ReleaseTurn(lease, ticket);
            await _usage.RecordAsync(model, succeeded: false, response.Usage, costUsd);
            _logger.LogWarning(
                "Gemini 返回空内容：{Session}，发言者 {UserId}，模型 {Model}，id={InteractionId}，状态={Status}",
                session,
                (long)userId,
                model,
                response.InteractionId,
                response.IsIncomplete ? "incomplete" : "completed");
            await e.ReplyAsync(new MessageBody(ReplyTexts.EMPTY_RESPONSE));
            return;
        }

        if (response.IsIncomplete)
        {
            _logger.LogWarning(
                "Gemini 响应已截断（status=incomplete），仍发送已生成正文：{Session}，发言者 {UserId}，模型 {Model}，id={InteractionId}",
                session,
                (long)userId,
                model,
                response.InteractionId);
        }

        await _usage.RecordAsync(model, succeeded: true, response.Usage, costUsd);
        long turnTotalTokens = GeminiReplyFormatter.ResolveTurnTotalTokens(response.Usage);
        long conversationTotalTokens = lease.PreviousTotalTokens + turnTotalTokens;

        ChatArchiveCursor? nextWatermark = ResolveNextWatermark(sessionKind, lease.PreviousHistoryWatermark, autoHistory.LatestCursor, e.Message.Time);
        List<long> newlyConsumed = [];
        if (sessionKind == GeminiSessionKind.GroupShared)
        {
            if (triggerMessageId > 0) newlyConsumed.Add(triggerMessageId);
            foreach (PluginChatMessage historyMsg in autoHistory.Messages)
                newlyConsumed.Add(historyMsg.MessageId);
        }

        _conversations.CommitTurn(lease, response.InteractionId, turnTotalTokens, nextWatermark, newlyConsumed);

        string markdown = GeminiReplyFormatter.BuildMarkdown(response, config.IncludeThoughts, config.EnableGoogleSearch);
        string footerLeft = GeminiReplyFormatter.BuildFooterLeft(model, effort);
        double speed = response.Usage?.TokensPerSecond(response.Elapsed) ?? 0;
        string footerRight = GeminiReplyFormatter.BuildFooterRight(lease.TurnNumber, lease.TurnLimit, speed, conversationTotalTokens);
        try
        {
            await ReplyCardOrFallbackAsync(e, markdown, footerLeft, footerRight);
        }
        finally
        {
            // 冷却从回复发出后开始计时。
            _cooldown.Complete(ticket);
        }

        _logger.LogInformation(
            "Gemini 回复完成：{Session}，发言者 {UserId}，轮数 [{Turn}/{Limit}]，工具步数 {ToolSteps}，轮询 {PollCount} 次，回复 {AnswerLength} 字，总耗时 {ElapsedMs} ms，{Usage}",
            session,
            (long)userId,
            lease.TurnNumber,
            lease.TurnLimit,
            execution.ToolCallSteps,
            response.PollCount,
            response.AnswerText.Length,
            (long)response.Elapsed.TotalMilliseconds,
            response.Usage?.FormatSummary(response.Elapsed, costUsd) ?? "未返回 token 用量");
    }

    private IReadOnlyList<RegisteredAgentTool> ResolveActiveTools(GeminiSessionKind sessionKind) =>
        SelectActiveTools(
            sessionKind,
            _toolSettings.ToolCallEnabled,
            _agentTools.GetAvailableTools(),
            _toolSettings.IsToolEnabled);

    /// <summary>将 Gemini 对话上下文类型映射为跨插件 Agent 工具的会话范围（群聊不区分群共享与群内个人）。</summary>
    internal static AgentSessionKind ToAgentSessionKind(GeminiSessionKind sessionKind) =>
        sessionKind == GeminiSessionKind.Private ? AgentSessionKind.Private : AgentSessionKind.Group;

    /// <summary>按总开关、会话适用范围与单工具启用状态筛选本次提问暴露给模型的工具列表。</summary>
    internal static IReadOnlyList<RegisteredAgentTool> SelectActiveTools(
        GeminiSessionKind                  sessionKind,
        bool                               toolCallEnabled,
        IReadOnlyList<RegisteredAgentTool> availableTools,
        Func<string, bool, bool>           isToolEnabled)
    {
        if (!toolCallEnabled)
            return [];

        AgentSessionKind toolSessionKind = ToAgentSessionKind(sessionKind);
        List<RegisteredAgentTool> active = [];
        foreach (RegisteredAgentTool tool in availableTools)
        {
            if ((tool.Definition.AllowedSessions & toolSessionKind) == 0) continue;
            if (!isToolEnabled(tool.Definition.Name, tool.Definition.IsReadOnly)) continue;
            active.Add(tool);
        }

        return active;
    }

    private string BuildFinalPrompt(
        GeminiSessionKind                 sessionKind,
        MessageReceivedEvent              e,
        IReadOnlyDictionary<long, string> memberNames,
        string                            prompt,
        GroupHistoryDraft                 autoHistory,
        IReadOnlyList<IndexedMedia>       keptHistoryImages,
        int                               promptImageCount)
    {
        if (sessionKind != GeminiSessionKind.GroupShared)
            return prompt;

        long senderId = (long)e.Message.SenderId;
        string displayName = !string.IsNullOrWhiteSpace(e.Member.Card)
            ? e.Member.Card.Trim()
            : !string.IsNullOrWhiteSpace(e.Member.Nickname)
                ? e.Member.Nickname.Trim()
                : !string.IsNullOrWhiteSpace(e.Sender.Nickname)
                    ? e.Sender.Nickname.Trim()
                    : memberNames.TryGetValue(senderId, out string? cached)
                        ? cached
                        : string.Empty;
        string speaker = displayName.Length > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{displayName}(QQ:{senderId})")
            : string.Create(CultureInfo.InvariantCulture, $"QQ:{senderId}");

        string currentSection = prompt.Length > 0
            ? $"[当前发言 | {speaker}]\n{prompt}"
            : $"[当前发言 | {speaker}]\n（仅附带图片）";

        if (autoHistory.Messages.Count == 0)
            return currentSection;

        string historyTimeline = autoHistory.RenderTimelineText(keptHistoryImages, imageIndexOffset: promptImageCount);
        string imageHint = keptHistoryImages.Count > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"（历史图片已按编号从 [图#{promptImageCount + 1}] 起附在本次输入图片末尾）")
            : string.Empty;
        return $"[近期群聊记录（共 {autoHistory.Messages.Count} 条，按时间升序）]{imageHint}\n{historyTimeline}\n\n{currentSection}";
    }

    private ChatArchiveCursor? ResolveNextWatermark(
        GeminiSessionKind  sessionKind,
        ChatArchiveCursor? previousWatermark,
        ChatArchiveCursor? fetchedLatestCursor,
        DateTime           triggerMessageTime)
    {
        if (sessionKind != GeminiSessionKind.GroupShared) return null;
        if (fetchedLatestCursor is not null) return fetchedLatestCursor;
        if (previousWatermark is not null) return previousWatermark;

        // 首次触发时群聊尚无更早归档记录：以当前触发时间建立起点水位线，避免后续轮次倒拉更早记录。
        DateTimeOffset triggerUtc = triggerMessageTime == default
            ? _time.GetUtcNow()
            : new DateTimeOffset(triggerMessageTime).ToUniversalTime();
        return new ChatArchiveCursor
        {
            SentAt = triggerUtc,
            RowId  = 0
        };
    }

    private SlowReplyNoticeGuard StartSlowReplyNotice(MessageReceivedEvent e, int delaySeconds)
    {
        if (delaySeconds <= 0) return SlowReplyNoticeGuard.Inactive;
        return SlowReplyNoticeGuard.Start(e, TimeSpan.FromSeconds(delaySeconds), _time, _logger);
    }

    private static string FormatSession(GeminiSessionKind sessionKind, GroupId groupId, UserId userId) =>
        sessionKind switch
        {
            GeminiSessionKind.GroupShared   => $"群共享 {(long)groupId}",
            GeminiSessionKind.GroupPersonal => $"群个人 {(long)groupId}/{(long)userId}",
            _                               => $"好友私聊 {(long)userId}"
        };

    // 本轮未产生回复：释放会话与冷却占用，不计入轮数也不开始冷却。
    private void ReleaseTurn(GeminiTurnLease lease, CooldownTicket ticket, bool invalidateContext = false)
    {
        _conversations.AbortTurn(lease, invalidateContext);
        _cooldown.Release(ticket);
    }

    private async Task FailRequestAsync(
        MessageReceivedEvent e,
        GeminiTurnLease      lease,
        CooldownTicket       ticket,
        string               model,
        string               reply,
        GeminiUsageMetadata? usage             = null,
        decimal?             costUsd           = null,
        bool                 invalidateContext = false)
    {
        ReleaseTurn(lease, ticket, invalidateContext);
        decimal finalCost = costUsd ?? (usage is null
            ? 0m
            : GeminiPricing.EstimateCostUsd(model, usage, DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime)));
        await _usage.RecordAsync(model, succeeded: false, usage, finalCost);
        await e.ReplyAsync(new MessageBody(reply));
    }

    private async Task ReplyCardOrFallbackAsync(
        MessageReceivedEvent e,
        string               markdown,
        string               footerLeft,
        string               footerRight)
    {
        IReadOnlyList<byte[]>? pages = null;
        try
        {
            RenderedDocument rendered = _images.RenderDocument(
                new DocumentCard
                {
                    Markdown      = markdown,
                    Note          = footerLeft,
                    FooterRight   = footerRight,
                    MaxPageHeight = GeminiReplyFormatter.MAX_SINGLE_IMAGE_HEIGHT,
                    MaxPageBytes  = GeminiReplyFormatter.MAX_SINGLE_IMAGE_BYTES
                });
            pages = rendered.Pages.Count > 0 ? rendered.Pages : [rendered.Image];
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "渲染 Gemini 长文卡片失败，降级发送纯文本");
        }

        if (pages is { Count: 1 })
        {
            SendMessageResult sent = await e.ReplyAsync(new MessageBody().AddImage(BASE64_PREFIX + Convert.ToBase64String(pages[0])));
            if (sent.IsSuccess) return;
            _logger.LogWarning("发送 Gemini 长文卡片失败（{Code} {Error}），降级发送纯文本", sent.Code, sent.ErrorMessage);
        }
        else if (pages is { Count: > 1 })
        {
            _logger.LogInformation("Gemini 长文卡片已分页为 {PageCount} 张独立终末地卡片并合并转发发送", pages.Count);
            MessageBody forwardImages = BuildForwardMessage(
                [.. pages.Select(page => new MessageBody().AddImage(BASE64_PREFIX + Convert.ToBase64String(page)))],
                $"共 {pages.Count} 页");
            SendMessageResult sent = await e.ReplyAsync(forwardImages);
            if (sent.IsSuccess) return;
            _logger.LogWarning("发送 Gemini 分页卡片合并转发失败（{Code} {Error}），降级发送纯文本", sent.Code, sent.ErrorMessage);
        }

        await SendPlainTextFallbackAsync(e, markdown, footerLeft, footerRight);
    }

    private async Task SendPlainTextFallbackAsync(
        MessageReceivedEvent e,
        string               markdown,
        string               footerLeft,
        string               footerRight)
    {
        IReadOnlyList<string> chunks = GeminiReplyFormatter.SplitPlainTextFallback(markdown, footerLeft, footerRight);
        if (chunks.Count <= 1)
        {
            await e.ReplyAsync(new MessageBody(chunks.Count == 1 ? chunks[0] : string.Empty));
            return;
        }

        MessageBody forwardText = BuildForwardMessage(
            [.. chunks.Select(chunk => new MessageBody(chunk))],
            $"共 {chunks.Count} 段");
        SendMessageResult sent = await e.ReplyAsync(forwardText);
        if (sent.IsSuccess) return;

        _logger.LogWarning("发送 Gemini 纯文本合并转发失败（{Code} {Error}），逐段发送纯文本兜底", sent.Code, sent.ErrorMessage);
        foreach (string chunk in chunks)
            await e.ReplyAsync(new MessageBody(chunk));
    }

    private MessageBody BuildForwardMessage(IReadOnlyList<MessageBody> itemBodies, string summary)
    {
        long senderId = _bot.SelfId > 0 ? _bot.SelfId : 10000L;
        ForwardedMessageNode[] nodes =
        [
            .. itemBodies.Select(body => new ForwardedMessageNode
            {
                UserId     = (UserId)senderId,
                SenderName = "Gemini",
                Segments   = body
            })
        ];
        MessageBody forward = new();
        forward.Add(SegmentBuilder.Forward(nodes, title: "Gemini 回复", summary: summary));
        return forward;
    }

    private static readonly IReadOnlyDictionary<long, string> EmptyMemberNames = new Dictionary<long, string>();

    /// <summary>
    /// 负责在等待超过阈值时向聊天发送一次进度提示，并通过原子状态与任务等待确保提示绝不会在最终回复或错误回复之后发出。
    /// </summary>
    private sealed class SlowReplyNoticeGuard : IDisposable
    {
        public static SlowReplyNoticeGuard Inactive { get; } = new(cts: null);

        private readonly CancellationTokenSource? _cts;
        private          Task                     _task = Task.CompletedTask;
        // 0 = 未触发，1 = 正在/已发提示，2 = 已结束（禁止再发提示）。
        private int _state;

        private SlowReplyNoticeGuard(CancellationTokenSource? cts) => _cts = cts;

        public static SlowReplyNoticeGuard Start(
            MessageReceivedEvent          e,
            TimeSpan                      delay,
            TimeProvider                  time,
            ILogger<GeminiMessageHandler> logger)
        {
            CancellationTokenSource cts = new();
            SlowReplyNoticeGuard guard = new(cts);
            guard._task = guard.RunAsync(e, delay, time, logger, cts.Token);
            return guard;
        }

        public async Task FinishBeforeReplyAsync()
        {
            if (_cts is null) return;

            Interlocked.CompareExchange(ref _state, 2, 0);
            try
            {
                await _cts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // 已释放时忽略。
            }

            try
            {
                await _task;
            }
            catch (OperationCanceledException)
            {
                // 正常取消。
            }
        }

        public void Dispose() => _cts?.Dispose();

        private async Task RunAsync(
            MessageReceivedEvent          e,
            TimeSpan                      delay,
            TimeProvider                  time,
            ILogger<GeminiMessageHandler> logger,
            CancellationToken             cancellationToken)
        {
            try
            {
                await Task.Delay(delay, time, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
                return;

            try
            {
                await e.ReplyAsync(new MessageBody(ReplyTexts.SLOW_REPLY_NOTICE));
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "发送 Gemini 等待进度提示失败");
            }
        }
    }
}
