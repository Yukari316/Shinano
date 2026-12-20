using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Shinano.Framework.Commands;
using Shinano.Framework.Plugins;
using Shinano.Framework.Rendering;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Media;
using Shinano.Plugin.Gemini.Persistence;
using Shinano.Plugin.Gemini.Sandbox;
using Sora.Core.Enums;
using Sora.Core.Types;
using Sora.Entities.Events;
using Sora.Entities.Message;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// Gemini 普通事件消息处理器：按响应白名单过滤群聊与好友私聊（忽略临时会话），通过
/// <see cref="GeminiTriggerParser" /> 精确区分群共享会话、群内个人会话与好友私聊会话，
/// 处理新对话清空命令、原生多模态附件入站与 Gemini Files API 优先上传、群共享自动增量聊天记录拉取、
/// 沙箱 PTC 按需绑定与富媒体结构化出站、按发言者全局冷却、超时等待提示与终末地长文卡片回复。
/// 回复聊天的只有固定文案，失败原因只写日志。
/// </summary>
public sealed class GeminiMessageHandler
{
    private const string BASE64_PREFIX = "base64://";

    private readonly GeminiScopeStore              _scope;
    private readonly GeminiModelSettingsStore      _modelSettings;
    private readonly GeminiToolSettingsStore       _toolSettings;
    private readonly GeminiSandboxSettingsStore    _sandboxSettings;
    private readonly GeminiSpeechSettingsStore     _speechSettings;
    private readonly GeminiOutboundSettingsStore   _outboundSettings;
    private readonly GeminiUsageStore              _usage;
    private readonly GeminiFilesClient             _filesClient;
    private readonly GeminiToolExecutor            _executor;
    private readonly GeminiCooldownTracker         _cooldown;
    private readonly GeminiInputReader             _inputReader;
    private readonly GeminiGroupHistoryReader      _historyReader;
    private readonly GeminiTurnHistoryTracker      _turnTracker;
    private readonly GeminiConversationStore       _conversations;
    private readonly NanocellSessionManager        _sandboxManager;
    private readonly GeminiOutboundSender          _outboundSender;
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
        GeminiSandboxSettingsStore    sandboxSettings,
        GeminiSpeechSettingsStore     speechSettings,
        GeminiOutboundSettingsStore   outboundSettings,
        GeminiUsageStore              usage,
        GeminiFilesClient             filesClient,
        GeminiToolExecutor            executor,
        GeminiCooldownTracker         cooldown,
        GeminiInputReader             inputReader,
        GeminiGroupHistoryReader      historyReader,
        GeminiTurnHistoryTracker      turnTracker,
        GeminiConversationStore       conversations,
        NanocellSessionManager        sandboxManager,
        GeminiOutboundSender          outboundSender,
        IPluginConfig<GeminiConfig>   config,
        IPluginSecrets<GeminiSecrets> secrets,
        IPluginImages                 images,
        IPluginAgentTools             agentTools,
        IBotAccessor                  bot,
        TimeProvider                  time,
        ILogger<GeminiMessageHandler> logger)
    {
        _scope            = scope;
        _modelSettings    = modelSettings;
        _toolSettings     = toolSettings;
        _sandboxSettings  = sandboxSettings;
        _speechSettings   = speechSettings;
        _outboundSettings = outboundSettings;
        _usage            = usage;
        _filesClient      = filesClient;
        _executor         = executor;
        _cooldown         = cooldown;
        _inputReader      = inputReader;
        _historyReader    = historyReader;
        _turnTracker      = turnTracker;
        _conversations    = conversations;
        _sandboxManager   = sandboxManager;
        _outboundSender   = outboundSender;
        _config           = config;
        _secrets          = secrets;
        _images           = images;
        _agentTools       = agentTools;
        _bot              = bot;
        _time             = time;
        _logger           = logger;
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

        // 新对话清空命令：受白名单约束、不消耗冷却、终止事件链（同时清理沙箱与 Files API 文件）。
        if (trigger.IsResetCommand)
        {
            e.IsContinueEventChain = false;
            _conversations.Clear(sessionKind, groupId, userId);
            _logger.LogInformation("Gemini 清空对话上下文：{Session}，发言者 {UserId}", session, (long)userId);
            await e.ReplyAsync(new MessageBody(ReplyTexts.NEW_CONVERSATION));
            return;
        }

        // 纯前缀且不带媒体、未引用消息时直接静默忽略，不占事件链也不消耗冷却。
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

        GeminiModelSettingsRecord settings = _modelSettings.Current;
        string model = GeminiModelCapabilities.NormalizeModelId(settings.Model);
        if (model.Length == 0) model = GeminiModelCapabilities.DEFAULT_MODEL;
        string effort = settings.Effort.Length == 0 ? string.Empty : GeminiModelCapabilities.NormalizeEffort(model, settings.Effort);

        int totalTimeoutSeconds = Math.Clamp(config.TimeoutSeconds, GeminiApiClient.MIN_TOTAL_TIMEOUT_SEC, GeminiApiClient.MAX_TOTAL_TIMEOUT_SEC);
        DateTimeOffset turnDeadline = _time.GetUtcNow() + TimeSpan.FromSeconds(totalTimeoutSeconds);
        using CancellationTokenSource turnTimeoutCts = new();
        turnTimeoutCts.CancelAfter(TimeSpan.FromSeconds(totalTimeoutSeconds));
        using SlowReplyNoticeGuard slowNotice = StartSlowReplyNotice(e, config.SlowReplyNoticeSeconds);

        // 优先经 Gemini Files API 上传全部入站与历史媒体，并受整轮 TimeoutSeconds / deadline 约束；
        // 仅对 Files API 不可用而回退为内联字节的图片/媒体应用 14 MiB 内联体积预算压缩。
        List<GeminiMediaPart> preparedPromptImages;
        List<IndexedMedia> preparedHistoryImages;
        List<GeminiMediaPart> preparedNativeMedia;
        bool promptTooLarge;
        try
        {
            (preparedPromptImages, preparedHistoryImages, preparedNativeMedia, promptTooLarge) =
                await PrepareTurnMediaAsync(lease.SessionKey, config, apiKey, input.Images, autoHistory.LoadedImages, input.NativeMedia, turnTimeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            await slowNotice.FinishBeforeReplyAsync();
            _logger.LogWarning("Gemini 上传入站媒体至 Files API 超出整轮总超时（{TimeoutSec} 秒）：{Session}，发言者 {UserId}", totalTimeoutSeconds, session, (long)userId);
            await FailRequestAsync(e, lease, ticket, model, ReplyTexts.REQUEST_TIMEOUT);
            return;
        }

        if (promptTooLarge)
        {
            await slowNotice.FinishBeforeReplyAsync();
            ReleaseTurn(lease, ticket);
            _logger.LogWarning("Gemini 输入媒体压缩与 Files API 均无法满足体积上限：{Session}，发言者 {UserId}", session, (long)userId);
            await e.ReplyAsync(new MessageBody(input.NativeMedia.Count > 0 ? ReplyTexts.MEDIA_TOO_LARGE : ReplyTexts.IMAGE_TOO_LARGE));
            return;
        }

        List<GeminiMediaPart> combinedImages = new(preparedPromptImages.Count + preparedHistoryImages.Count);
        combinedImages.AddRange(preparedPromptImages);
        foreach (IndexedMedia kept in preparedHistoryImages)
            combinedImages.Add(kept.Media);

        string promptText = BuildFinalPrompt(
            sessionKind,
            e,
            memberNames,
            input.Prompt,
            autoHistory,
            preparedHistoryImages,
            preparedPromptImages.Count,
            input.RawAttachments);

        AgentSessionKind toolSessionKind = ToAgentSessionKind(sessionKind);
        IReadOnlyList<RegisteredAgentTool> activeTools = ResolveActiveTools(sessionKind);
        string effectiveSystemPrompt = BuildEffectiveSystemPrompt(settings.SystemPrompt ?? string.Empty, activeTools);

        string turnId = Guid.NewGuid().ToString("N");
        List<long> turnConsumedIds = [.. lease.ConsumedMessageIds];
        if (triggerMessageId > 0) turnConsumedIds.Add(triggerMessageId);
        foreach (PluginChatMessage historyMsg in autoHistory.Messages)
            turnConsumedIds.Add(historyMsg.MessageId);

        _logger.LogInformation(
            "Gemini 触发对话：{Session}，发言者 {UserId}，模型 {Model}（effort={Effort}），轮数 [{Turn}/{Limit}]{ResetFlag}，自动历史 {HistoryCount} 条，可用工具 {ToolCount} 个，文本 {TextLength} 字，图片 {ImageCount} 张，原生媒体 {NativeMediaCount} 项",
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
            combinedImages.Count,
            preparedNativeMedia.Count);

        GeminiGenerateRequest request = new()
        {
            BaseUrl               = config.BaseUrl,
            ProxyUrl              = config.ProxyUrl,
            ApiKey                = apiKey,
            Model                 = model,
            Effort                = effort,
            SystemPrompt          = effectiveSystemPrompt,
            PreviousInteractionId = lease.PreviousInteractionId,
            Prompt                = promptText,
            Images                = combinedImages,
            Media                 = preparedNativeMedia,
            IncludeThoughts       = config.IncludeThoughts,
            EnableGoogleSearch    = config.EnableGoogleSearch,
            MaxSearchSources      = config.MaxSearchSources,
            TimeoutSeconds        = config.TimeoutSeconds,
            Deadline              = turnDeadline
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
            ? _turnTracker.BeginTurn(turnId, autoHistory.OldestCursor, turnConsumedIds, memberNames, autoHistory.Messages)
            : null;
        using IDisposable sandboxBinding = _sandboxManager.BindTurn(turnId, lease.SessionKey, invocationContext, activeTools, input.RawAttachments);
        using TurnOutboundScope outboundScope = _outboundSender.BeginTurn(turnId);

        GeminiTurnExecutionResult execution;
        try
        {
            execution = await _executor.ExecuteAsync(
                request,
                activeTools,
                invocationContext,
                config.MaxToolCallSteps,
                CancellationToken.None,
                lease.SessionKey);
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
        bool alreadyDelivered = outboundScope.State.DeliveredCount > 0;
        if (string.IsNullOrWhiteSpace(response.AnswerText) && !alreadyDelivered)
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

        try
        {
            if (!string.IsNullOrWhiteSpace(response.AnswerText))
            {
                int shortThreshold = _outboundSettings.Current.ShortPlainTextThreshold;
                if (!alreadyDelivered
                    && shortThreshold > 0
                    && ShouldSendPlainText(response, config, shortThreshold))
                {
                    await e.ReplyAsync(new MessageBody(response.AnswerText));
                }
                else
                {
                    string markdown = GeminiReplyFormatter.BuildMarkdown(response, config.IncludeThoughts, config.EnableGoogleSearch);
                    string footerLeft = GeminiReplyFormatter.BuildFooterLeft(model, effort);
                    double speed = response.Usage?.TokensPerSecond(response.Elapsed) ?? 0;
                    string footerRight = GeminiReplyFormatter.BuildFooterRight(lease.TurnNumber, lease.TurnLimit, speed, conversationTotalTokens);
                    await ReplyCardOrFallbackAsync(e, markdown, footerLeft, footerRight);
                }
            }
        }
        finally
        {
            _cooldown.Complete(ticket);
        }

        _logger.LogInformation(
            "Gemini 回复完成：{Session}，发言者 {UserId}，轮数 [{Turn}/{Limit}]，工具步数 {ToolSteps}，结构化出站 {OutboundCount} 条，轮询 {PollCount} 次，回复 {AnswerLength} 字，总耗时 {ElapsedMs} ms，{Usage}",
            session,
            (long)userId,
            lease.TurnNumber,
            lease.TurnLimit,
            execution.ToolCallSteps,
            outboundScope.State.DeliveredCount,
            response.PollCount,
            response.AnswerText.Length,
            (long)response.Elapsed.TotalMilliseconds,
            response.Usage?.FormatSummary(response.Elapsed, costUsd) ?? "未返回 token 用量");
    }

    private async Task<(List<GeminiMediaPart> PromptImages, List<IndexedMedia> HistoryImages, List<GeminiMediaPart> NativeMedia, bool PromptTooLarge)> PrepareTurnMediaAsync(
        GeminiSessionKey               sessionKey,
        GeminiConfig                   config,
        string                         apiKey,
        IReadOnlyList<GeminiMediaPart> promptImages,
        IReadOnlyList<IndexedMedia>    historyImages,
        IReadOnlyList<GeminiMediaPart> nativeMedia,
        CancellationToken              ct)
    {
        GeminiMediaPart?[] orderedPrompt = new GeminiMediaPart?[promptImages.Count];
        List<GeminiMediaPart> inlinePromptImages = [];
        List<int> inlinePromptSlots = [];
        for (int i = 0; i < promptImages.Count; i++)
        {
            GeminiMediaPart? uploaded = await _filesClient.UploadOrFallbackAsync(sessionKey, config.BaseUrl, config.ProxyUrl, apiKey, promptImages[i], ct);
            if (uploaded is null)
                return ([], [], [], true);
            if (!string.IsNullOrWhiteSpace(uploaded.FileUri))
            {
                orderedPrompt[i] = uploaded;
            }
            else
            {
                inlinePromptImages.Add(uploaded);
                inlinePromptSlots.Add(i);
            }
        }

        List<IndexedMedia> uriHistoryImages = [];
        List<IndexedMedia> inlineHistoryImages = [];
        foreach (IndexedMedia item in historyImages)
        {
            GeminiMediaPart? uploaded = await _filesClient.UploadOrFallbackAsync(sessionKey, config.BaseUrl, config.ProxyUrl, apiKey, item.Media, ct);
            if (uploaded is null) continue;
            if (!string.IsNullOrWhiteSpace(uploaded.FileUri))
                uriHistoryImages.Add(new IndexedMedia { Key = item.Key, Media = uploaded });
            else
                inlineHistoryImages.Add(new IndexedMedia { Key = item.Key, Media = uploaded });
        }

        List<GeminiMediaPart> preparedNative = [];
        long inlineNativeBytes = 0;
        foreach (GeminiMediaPart media in nativeMedia)
        {
            GeminiMediaPart? uploaded = await _filesClient.UploadOrFallbackAsync(sessionKey, config.BaseUrl, config.ProxyUrl, apiKey, media, ct);
            if (uploaded is null)
                return ([], [], [], true);

            if (string.IsNullOrWhiteSpace(uploaded.FileUri))
            {
                inlineNativeBytes += uploaded.Data.Length;
                if (inlineNativeBytes > GeminiApiClient.MAX_INLINE_MEDIA_BYTES)
                    return ([], [], [], true);
            }

            preparedNative.Add(uploaded);
        }

        long remainingInlineBudget = Math.Max(0, GeminiApiClient.MAX_INLINE_MEDIA_BYTES - inlineNativeBytes);
        if (inlinePromptImages.Count > 0 || inlineHistoryImages.Count > 0)
        {
            GeminiImageBudgetResult budget = GeminiImageCompressor.FitWithinBudget(
                inlinePromptImages,
                inlineHistoryImages,
                remainingInlineBudget);
            if (budget.PromptExceededBudget)
                return ([], [], [], true);

            for (int i = 0; i < budget.PromptImages.Count && i < inlinePromptSlots.Count; i++)
                orderedPrompt[inlinePromptSlots[i]] = budget.PromptImages[i];

            uriHistoryImages.AddRange(budget.KeptHistoryImages);
            uriHistoryImages.Sort((a, b) => a.Key.CompareTo(b.Key));
        }

        List<GeminiMediaPart> finalPromptImages = [.. orderedPrompt.OfType<GeminiMediaPart>()];
        return (finalPromptImages, uriHistoryImages, preparedNative, false);
    }

    /// <summary>按 Gemini 专用面板卡片总开关判断内置工具当前是否可用（语音合成/克隆依赖沙箱工作区暂存）。</summary>
    internal static bool IsCardManagedToolAvailable(
        string toolName,
        bool   sandboxEnabled,
        bool   speechEnabled,
        bool   cloneEnabled)
    {
        if (!sandboxEnabled && toolName is GeminiSandboxTools.TOOL_SANDBOX_EXEC
                                        or GeminiSandboxTools.TOOL_SANDBOX_FILES
                                        or GeminiSpeechClient.TOOL_TTS_SYNTHESIZE
                                        or GeminiSpeechClient.TOOL_TTS_CLONE)
        {
            return false;
        }

        if (!speechEnabled && toolName is GeminiSpeechClient.TOOL_TTS_LIST_VOICES
                                       or GeminiSpeechClient.TOOL_TTS_SYNTHESIZE
                                       or GeminiSpeechClient.TOOL_TTS_CLONE)
        {
            return false;
        }

        if (!cloneEnabled && toolName == GeminiSpeechClient.TOOL_TTS_CLONE)
            return false;

        return true;
    }

    private IReadOnlyList<RegisteredAgentTool> ResolveActiveTools(GeminiSessionKind sessionKind)
    {
        bool sandboxEnabled = _sandboxSettings.Current.Enabled;
        GeminiSpeechSettingsRecord speech = _speechSettings.Current;
        bool speechEnabled = speech.Enabled && !string.IsNullOrWhiteSpace(speech.BaseUrl);
        bool cloneEnabled = speechEnabled && speech.AllowVoiceClone;

        return SelectActiveTools(
            sessionKind,
            _toolSettings.ToolCallEnabled,
            _agentTools.GetAvailableTools(),
            (name, isReadOnly) =>
                IsCardManagedToolAvailable(name, sandboxEnabled, speechEnabled, cloneEnabled)
                && _toolSettings.IsToolEnabled(name, isReadOnly));
    }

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

    internal static string BuildEffectiveSystemPrompt(string userSystemPrompt, IReadOnlyList<RegisteredAgentTool> activeTools)
    {
        if (activeTools.Count == 0)
            return userSystemPrompt;

        HashSet<string> names = [.. activeTools.Select(t => t.Definition.Name)];
        bool hasSandbox = names.Contains(GeminiSandboxTools.TOOL_SANDBOX_EXEC);
        bool hasOutbound = names.Contains(GeminiOutboundSender.TOOL_SEND_MESSAGE);
        bool hasMediaFetch = names.Contains(GeminiMediaTools.TOOL_FETCH_CHAT_MEDIA) || names.Contains(GeminiMediaTools.TOOL_LIST_GROUP_FILES);
        bool hasTts = names.Contains(GeminiSpeechClient.TOOL_TTS_SYNTHESIZE);

        if (!hasSandbox && !hasOutbound && !hasMediaFetch && !hasTts)
            return userSystemPrompt;

        StringBuilder guidance = new();
        guidance.AppendLine("[运行环境能力指引]");
        guidance.AppendLine("- 普通闲聊、问答或单步文字解释请直接用自然语言回答，无需启动沙箱；回复的 Markdown 文档卡片原生支持 ```mermaid 图表与 ```svg（或顶层 <svg>）矢量图，配图/流程图/架构图直接写在 Markdown 中即可，无需为此进入沙箱。");

        if (hasSandbox)
        {
            guidance.AppendLine("- 需要编写代码、处理文件、导出独立图片或 GIF 动图、转码音视频、或在一次执行中编排多个工具（PTC）时，请调用 gemini_sandbox_exec（tier 可选 ts/py/bash，工作目录 /work，入站附件位于 /inbox）。");
            guidance.AppendLine("- 沙箱内通过 await ptc.<工具名>(args)（TS/JS）、await <工具名>(**kwargs)（Python）或命令名（Bash）可直接调用全部已启用工具，以及三个内置受控外部工具：render_svg_or_html（离网无头浏览器渲染 SVG/HTML 单帧或多帧序列）、media_transcode（ffmpeg 转码/剪辑/合成高质量 GIF）、media_probe（ffprobe 媒体元数据）。需要精确签名时可调用 gemini_sandbox_files(action=\"stubs\")。");
        }

        if (hasOutbound)
            guidance.AppendLine("- 需要发送纯文本、终末地长文卡片（支持内嵌 ```mermaid 与 ```svg）、图片/GIF 动图、语音条或文件时，请调用 gemini_send_message（可组合多项；发完最终内容后如无补充文字可直接输出空内容结束本轮）。");

        if (hasMediaFetch)
            guidance.AppendLine("- 聊天记录中只包含媒体轻量占位（如 media:123），需要查看/聆听历史语音、视频、原图或群文件时，请按需调用 gemini_fetch_chat_media、gemini_list_group_files 与 gemini_fetch_group_file。");

        if (hasTts)
            guidance.AppendLine("- 需要语音回复时，可用 gemini_tts_list_voices 搜索音色、gemini_tts_synthesize 合成音频到沙箱路径，再通过 gemini_send_message 的 audio 类型发送。");

        string block = guidance.ToString().Trim();
        return string.IsNullOrWhiteSpace(userSystemPrompt)
            ? block
            : $"{userSystemPrompt.Trim()}\n\n{block}";
    }

    private static bool ShouldSendPlainText(GeminiGenerateResponse response, GeminiConfig config, int threshold)
    {
        if (response.AnswerText.Length > threshold)
            return false;
        if (config.IncludeThoughts && !string.IsNullOrWhiteSpace(response.ThoughtSummary))
            return false;
        if (config.EnableGoogleSearch && response.Sources.Count > 0)
            return false;
        if (response.AnswerText.Contains("```", StringComparison.Ordinal)
            || response.AnswerText.Contains("<svg", StringComparison.OrdinalIgnoreCase)
            || response.AnswerText.Contains("\n# ", StringComparison.Ordinal)
            || response.AnswerText.StartsWith("# ", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private string BuildFinalPrompt(
        GeminiSessionKind                      sessionKind,
        MessageReceivedEvent                   e,
        IReadOnlyDictionary<long, string>      memberNames,
        string                                 prompt,
        GroupHistoryDraft                      autoHistory,
        IReadOnlyList<IndexedMedia>            keptHistoryImages,
        int                                    promptImageCount,
        IReadOnlyList<GeminiIncomingAttachment> rawAttachments)
    {
        string attachmentNote = BuildAttachmentNote(rawAttachments);
        string enrichedPrompt = attachmentNote.Length == 0
            ? prompt
            : prompt.Length == 0
                ? attachmentNote
                : $"{prompt}\n\n{attachmentNote}";

        if (sessionKind != GeminiSessionKind.GroupShared)
            return enrichedPrompt;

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

        string currentSection = enrichedPrompt.Length > 0
            ? $"[当前发言 | {speaker}]\n{enrichedPrompt}"
            : $"[当前发言 | {speaker}]\n（仅附带媒体）";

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

    private static string BuildAttachmentNote(IReadOnlyList<GeminiIncomingAttachment> attachments)
    {
        if (attachments.Count == 0)
            return string.Empty;

        // 仅当包含非原生文件或沙箱可处理的语音/视频/文件/动图时给出轻量路径提示。
        bool hasInteresting = attachments.Any(a => !a.IsNativeMedia || !a.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || a.FileName.EndsWith(".gif", StringComparison.OrdinalIgnoreCase));
        if (!hasInteresting)
            return string.Empty;

        StringBuilder sb = new();
        sb.Append("[本轮附带文件（进入沙箱后自动挂载于 /inbox/）：");
        for (int i = 0; i < attachments.Count; i++)
        {
            if (i > 0) sb.Append("；");
            GeminiIncomingAttachment att = attachments[i];
            sb.Append(CultureInfo.InvariantCulture, $"/inbox/{att.FileName} ({att.MediaType}, {att.RawBytes.Length}B{(att.IsNativeMedia ? ", 已直传模型" : ", 需在沙箱中读取")})");
        }

        sb.Append(']');
        return sb.ToString();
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
            RenderedDocument rendered = await _images.RenderDocumentAsync(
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

    private sealed class SlowReplyNoticeGuard : IDisposable
    {
        public static SlowReplyNoticeGuard Inactive { get; } = new(cts: null);

        private readonly CancellationTokenSource? _cts;
        private          Task                     _task = Task.CompletedTask;
        private          int                      _state;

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
