using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Media;
using Shinano.Plugin.Gemini.Persistence;
using Shinano.Plugin.Gemini.Sandbox;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// Gemini Interactions API 工具调用循环执行器：在共享总超时预算内处理 <c>requires_action</c> 多步循环
/// （含同一步多个并行 <c>function_call</c>），对普通工具施加 30 秒独立超时、对沙箱执行工具使用面板可配超时（默认 120 秒），
/// 优先经 Gemini Files API 上传工具返回的多模态结果（图片、音频、视频、PDF）并在不可用时回退 14 MiB 压缩预算，
/// 达到步数上限后强制不带工具收口作答，并按每跳准确累加 token 用量与估算费用。
/// </summary>
public sealed class GeminiToolExecutor
{
    /// <summary>普通 Agent 工具执行的默认超时秒数。</summary>
    public const int PER_TOOL_TIMEOUT_SECONDS = 30;

    /// <summary>沙箱执行工具的默认超时秒数（无配置存储时使用）。</summary>
    public const int DEFAULT_SANDBOX_TIMEOUT_SECONDS = 120;

    private const string MAX_STEPS_WRAP_UP_NOTE =
        "\n\n[系统提示] 已达到本轮工具调用次数上限，请直接基于已有信息给出最终回答，不要再请求调用工具。";

    private readonly GeminiApiClient             _api;
    private readonly GeminiFilesClient?          _filesClient;
    private readonly GeminiSandboxSettingsStore? _sandboxSettings;
    private readonly TimeProvider                _time;
    private readonly ILogger<GeminiToolExecutor> _logger;

    /// <summary>创建完整依赖的工具循环执行器。</summary>
    public GeminiToolExecutor(
        GeminiApiClient             api,
        GeminiFilesClient           filesClient,
        GeminiSandboxSettingsStore  sandboxSettings,
        TimeProvider                time,
        ILogger<GeminiToolExecutor> logger)
    {
        _api             = api;
        _filesClient     = filesClient;
        _sandboxSettings = sandboxSettings;
        _time            = time;
        _logger          = logger;
    }

    /// <summary>创建仅含基础依赖的工具循环执行器（兼容现有单元测试）。</summary>
    internal GeminiToolExecutor(
        GeminiApiClient             api,
        TimeProvider                time,
        ILogger<GeminiToolExecutor> logger,
        GeminiFilesClient?          filesClient = null)
    {
        _api         = api;
        _filesClient = filesClient;
        _time        = time;
        _logger      = logger;
    }

    /// <summary>执行一次可能包含多步 Tool Call 的完整对话轮，返回汇总后的最终响应与累加费用。</summary>
    public async Task<GeminiTurnExecutionResult> ExecuteAsync(
        GeminiGenerateRequest              initialRequest,
        IReadOnlyList<RegisteredAgentTool> activeTools,
        AgentToolInvocationContext         invocationContext,
        int                                maxToolSteps,
        CancellationToken                  cancellationToken,
        GeminiSessionKey?                  sessionKey = null)
    {
        int clampedMaxSteps = Math.Clamp(maxToolSteps, 1, 40);
        int totalTimeoutSeconds = Math.Clamp(
            initialRequest.TimeoutSeconds,
            GeminiApiClient.MIN_TOTAL_TIMEOUT_SEC,
            GeminiApiClient.MAX_TOTAL_TIMEOUT_SEC);
        DateTimeOffset startedAt = _time.GetUtcNow();
        DateTimeOffset deadline = initialRequest.Deadline ?? (startedAt + TimeSpan.FromSeconds(totalTimeoutSeconds));
        DateOnly billingDate = DateOnly.FromDateTime(startedAt.UtcDateTime);

        Dictionary<string, RegisteredAgentTool> toolMap = new(StringComparer.Ordinal);
        List<GeminiFunctionToolDeclaration> declarations = new(activeTools.Count);
        foreach (RegisteredAgentTool registered in activeTools)
        {
            if (toolMap.TryAdd(registered.Definition.Name, registered))
            {
                declarations.Add(
                    new GeminiFunctionToolDeclaration
                    {
                        Name             = registered.Definition.Name,
                        Description      = registered.Definition.Description,
                        ParametersSchema = registered.Definition.ParametersSchema
                    });
            }
        }

        GeminiGenerateRequest currentRequest = CloneWith(
            initialRequest,
            previousInteractionId: initialRequest.PreviousInteractionId,
            functionTools: declarations,
            functionResults: [],
            deadline: deadline);

        GeminiUsageMetadata? totalUsage = null;
        decimal totalCostUsd = 0m;
        int totalPollCount = 0;
        int toolCallSteps = 0;
        List<string> thoughtSegments = [];

        while (true)
        {
            GeminiGenerateResponse hopResponse;
            try
            {
                hopResponse = await _api.GenerateAsync(currentRequest, cancellationToken);
            }
            catch (GeminiApiException exception)
            {
                totalUsage = GeminiUsageMetadata.Combine(totalUsage, exception.Usage);
                totalCostUsd += GeminiPricing.EstimateCostUsd(initialRequest.Model, exception.Usage, billingDate);
                throw new GeminiTurnExecutionException(exception, totalUsage, totalCostUsd);
            }
            catch (GeminiApiTimeoutException exception)
            {
                throw new GeminiTurnExecutionException(exception, totalUsage, totalCostUsd);
            }

            totalUsage = GeminiUsageMetadata.Combine(totalUsage, hopResponse.Usage);
            totalCostUsd += GeminiPricing.EstimateCostUsd(initialRequest.Model, hopResponse.Usage, billingDate);
            totalPollCount += hopResponse.PollCount;
            if (!string.IsNullOrWhiteSpace(hopResponse.ThoughtSummary))
                thoughtSegments.Add(hopResponse.ThoughtSummary);

            if (!hopResponse.RequiresAction)
            {
                TimeSpan totalElapsed = _time.GetUtcNow() - startedAt;
                GeminiGenerateResponse merged = new()
                {
                    InteractionId  = hopResponse.InteractionId,
                    AnswerText     = hopResponse.AnswerText,
                    ThoughtSummary = string.Join("\n\n", thoughtSegments),
                    Sources        = hopResponse.Sources,
                    Usage          = totalUsage,
                    Elapsed        = totalElapsed,
                    PollCount      = totalPollCount,
                    IsIncomplete   = hopResponse.IsIncomplete
                };
                return new GeminiTurnExecutionResult
                {
                    Response      = merged,
                    CostUsd       = totalCostUsd,
                    ToolCallSteps = toolCallSteps
                };
            }

            toolCallSteps++;
            if (_time.GetUtcNow() >= deadline)
            {
                throw new GeminiTurnExecutionException(
                    new GeminiApiTimeoutException(
                        $"整轮 Gemini 交互在工具调用阶段超出总超时（{totalTimeoutSeconds} 秒）",
                        hopResponse.InteractionId,
                        _time.GetUtcNow() - startedAt,
                        totalPollCount,
                        "tool"),
                    totalUsage,
                    totalCostUsd);
            }

            List<GeminiFunctionResultPart> results = await ExecuteFunctionCallsAsync(
                hopResponse.FunctionCalls,
                toolMap,
                invocationContext,
                initialRequest,
                sessionKey,
                deadline,
                cancellationToken);

            bool reachedLimit = toolCallSteps >= clampedMaxSteps;
            if (reachedLimit && results.Count > 0)
            {
                GeminiFunctionResultPart last = results[^1];
                results[^1] = new GeminiFunctionResultPart
                {
                    CallId  = last.CallId,
                    Name    = last.Name,
                    Text    = last.Text + MAX_STEPS_WRAP_UP_NOTE,
                    Images  = last.Images,
                    Media   = last.Media,
                    IsError = last.IsError
                };
            }

            currentRequest = CloneWith(
                initialRequest,
                previousInteractionId: hopResponse.InteractionId,
                functionTools: reachedLimit ? [] : declarations,
                functionResults: results,
                deadline: deadline);
        }
    }

    private async Task<List<GeminiFunctionResultPart>> ExecuteFunctionCallsAsync(
        IReadOnlyList<GeminiFunctionCall>        calls,
        Dictionary<string, RegisteredAgentTool>  toolMap,
        AgentToolInvocationContext               invocationContext,
        GeminiGenerateRequest                    requestContext,
        GeminiSessionKey?                        sessionKey,
        DateTimeOffset                           deadline,
        CancellationToken                        cancellationToken)
    {
        List<RawToolExecution> executed = new(calls.Count);
        foreach (GeminiFunctionCall call in calls)
            executed.Add(await ExecuteSingleCallAsync(call, toolMap, invocationContext, deadline, cancellationToken));

        List<GeminiMediaPart?>[] orderedMedia = [.. Enumerable.Range(0, executed.Count).Select(_ => new List<GeminiMediaPart?>())];
        List<IndexedMedia> inlineImages = [];
        List<(int ExecIndex, int SlotIndex, int Key)> inlineImageOwners = [];
        long inlineNonImageBytes = 0;

        for (int execIndex = 0; execIndex < executed.Count; execIndex++)
        {
            List<GeminiMediaPart> candidates = [];
            foreach (AgentToolImage image in executed[execIndex].Images)
            {
                if (GeminiImageCompressor.NormalizeImage(image.Data, image.MediaType) is { } normalized)
                    candidates.Add(normalized);
            }

            foreach (AgentToolMedia media in executed[execIndex].Media)
            {
                if (GeminiSilkDecoder.TryNormalizeNativeMedia(media.Data, media.MediaType, media.FileName) is { } normalized)
                    candidates.Add(normalized);
            }

            foreach (GeminiMediaPart candidate in candidates)
            {
                int slotIndex = orderedMedia[execIndex].Count;
                orderedMedia[execIndex].Add(null);

                GeminiMediaPart? prepared = candidate;
                if (_filesClient is not null && sessionKey is { } key)
                {
                    TimeSpan remaining = deadline - _time.GetUtcNow();
                    if (remaining <= TimeSpan.Zero)
                    {
                        prepared = candidate.Data.Length <= GeminiApiClient.MAX_INLINE_MEDIA_BYTES ? candidate : null;
                    }
                    else
                    {
                        using CancellationTokenSource uploadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        uploadCts.CancelAfter(remaining);
                        try
                        {
                            prepared = await _filesClient.UploadOrFallbackAsync(
                                key,
                                requestContext.BaseUrl,
                                requestContext.ProxyUrl,
                                requestContext.ApiKey,
                                candidate,
                                uploadCts.Token);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            prepared = candidate.Data.Length <= GeminiApiClient.MAX_INLINE_MEDIA_BYTES ? candidate : null;
                        }
                    }
                }

                if (prepared is null)
                    continue;

                if (!string.IsNullOrWhiteSpace(prepared.FileUri))
                {
                    orderedMedia[execIndex][slotIndex] = prepared;
                }
                else if (prepared.Kind == GeminiMediaKind.Image)
                {
                    int idxKey = inlineImages.Count;
                    inlineImages.Add(
                        new IndexedMedia
                        {
                            Key   = idxKey,
                            Media = prepared
                        });
                    inlineImageOwners.Add((execIndex, slotIndex, idxKey));
                }
                else if (inlineNonImageBytes + prepared.Data.Length <= GeminiApiClient.MAX_INLINE_MEDIA_BYTES)
                {
                    inlineNonImageBytes += prepared.Data.Length;
                    orderedMedia[execIndex][slotIndex] = prepared;
                }
            }
        }

        long remainingImageBudget = Math.Max(0, GeminiApiClient.MAX_INLINE_MEDIA_BYTES - inlineNonImageBytes);
        GeminiImageBudgetResult budgeted = inlineImages.Count > 0 && remainingImageBudget > 0
            ? GeminiImageCompressor.FitHistoryOnlyWithinBudget(inlineImages, remainingImageBudget)
            : new GeminiImageBudgetResult
            {
                PromptImages         = [],
                KeptHistoryImages    = [],
                DroppedHistoryKeys   = new HashSet<int>(),
                PromptExceededBudget = false
            };

        Dictionary<int, GeminiMediaPart> keptByKey = budgeted.KeptHistoryImages.ToDictionary(item => item.Key, item => item.Media);
        foreach ((int execIndex, int slotIndex, int key) in inlineImageOwners)
        {
            if (keptByKey.TryGetValue(key, out GeminiMediaPart? kept))
                orderedMedia[execIndex][slotIndex] = kept;
        }

        List<GeminiFunctionResultPart> parts = new(executed.Count);
        for (int i = 0; i < executed.Count; i++)
        {
            RawToolExecution item = executed[i];
            List<GeminiMediaPart> finalMedia = [.. orderedMedia[i].OfType<GeminiMediaPart>()];
            parts.Add(
                new GeminiFunctionResultPart
                {
                    CallId  = item.CallId,
                    Name    = item.Name,
                    Text    = item.Text,
                    Images  = [],
                    Media   = finalMedia,
                    IsError = item.IsError
                });
        }

        return parts;
    }

    private async Task<RawToolExecution> ExecuteSingleCallAsync(
        GeminiFunctionCall                      call,
        Dictionary<string, RegisteredAgentTool> toolMap,
        AgentToolInvocationContext              invocationContext,
        DateTimeOffset                          deadline,
        CancellationToken                       cancellationToken)
    {
        if (!toolMap.TryGetValue(call.Name, out RegisteredAgentTool? registered))
        {
            _logger.LogWarning("Gemini 请求调用未启用或不存在的工具：{ToolName}（call_id={CallId}）", call.Name, call.CallId);
            return new RawToolExecution
            {
                CallId  = call.CallId,
                Name    = call.Name,
                Text    = $"工具 {call.Name} 不存在或未启用，无法调用。",
                Images  = [],
                Media   = [],
                IsError = true
            };
        }

        DateTimeOffset toolStart = _time.GetUtcNow();
        TimeSpan remaining = deadline - toolStart;
        if (remaining <= TimeSpan.Zero)
        {
            return new RawToolExecution
            {
                CallId  = call.CallId,
                Name    = call.Name,
                Text    = "整轮对话已接近总超时，跳过本次工具执行。",
                Images  = [],
                Media   = [],
                IsError = true
            };
        }

        int perToolTimeoutSec = ResolvePerToolTimeoutSeconds(call.Name);
        TimeSpan toolBudget = remaining < TimeSpan.FromSeconds(perToolTimeoutSec)
            ? remaining
            : TimeSpan.FromSeconds(perToolTimeoutSec);
        using CancellationTokenSource toolCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        toolCts.CancelAfter(toolBudget);

        try
        {
            AgentToolResult result = await registered.Definition.ExecuteAsync(invocationContext, call.Arguments, toolCts.Token);
            TimeSpan elapsed = _time.GetUtcNow() - toolStart;
            _logger.LogInformation(
                "Gemini 工具调用完成：tool={ToolName}（插件 {PluginId}），call_id={CallId}，结果={Outcome}，文本 {TextLength} 字，图片 {ImageCount} 张，媒体 {MediaCount} 项，耗时 {ElapsedMs} ms",
                call.Name,
                registered.PluginId,
                call.CallId,
                result.IsError ? "失败" : "成功",
                result.Text.Length,
                result.Images.Count,
                result.Media.Count,
                (long)elapsed.TotalMilliseconds);
            return new RawToolExecution
            {
                CallId  = call.CallId,
                Name    = call.Name,
                Text    = result.Text,
                Images  = result.Images,
                Media   = result.Media,
                IsError = result.IsError
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan elapsed = _time.GetUtcNow() - toolStart;
            _logger.LogWarning(
                "Gemini 工具调用超时：tool={ToolName}（插件 {PluginId}），call_id={CallId}，已耗时 {ElapsedMs} ms",
                call.Name,
                registered.PluginId,
                call.CallId,
                (long)elapsed.TotalMilliseconds);
            return new RawToolExecution
            {
                CallId  = call.CallId,
                Name    = call.Name,
                Text    = $"工具 {call.Name} 执行超时，请改用其他方式或直接根据已有信息回答。",
                Images  = [],
                Media   = [],
                IsError = true
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            TimeSpan elapsed = _time.GetUtcNow() - toolStart;
            _logger.LogWarning(
                exception,
                "Gemini 工具调用异常：tool={ToolName}（插件 {PluginId}），call_id={CallId}，耗时 {ElapsedMs} ms",
                call.Name,
                registered.PluginId,
                call.CallId,
                (long)elapsed.TotalMilliseconds);
            return new RawToolExecution
            {
                CallId  = call.CallId,
                Name    = call.Name,
                Text    = $"工具 {call.Name} 执行失败，请根据已有信息直接回答。",
                Images  = [],
                Media   = [],
                IsError = true
            };
        }
    }

    private int ResolvePerToolTimeoutSeconds(string toolName)
    {
        if (string.Equals(toolName, GeminiSandboxTools.TOOL_SANDBOX_EXEC, StringComparison.Ordinal))
        {
            int configured = _sandboxSettings?.Current.ExecTimeoutSeconds ?? DEFAULT_SANDBOX_TIMEOUT_SECONDS;
            return Math.Clamp(configured, 10, 600);
        }

        if (string.Equals(toolName, GeminiSpeechClient.TOOL_TTS_SYNTHESIZE, StringComparison.Ordinal)
            || string.Equals(toolName, GeminiSpeechClient.TOOL_TTS_CLONE, StringComparison.Ordinal))
        {
            return 90;
        }

        return PER_TOOL_TIMEOUT_SECONDS;
    }

    private static GeminiGenerateRequest CloneWith(
        GeminiGenerateRequest                       source,
        string?                                     previousInteractionId,
        IReadOnlyList<GeminiFunctionToolDeclaration> functionTools,
        IReadOnlyList<GeminiFunctionResultPart>     functionResults,
        DateTimeOffset                              deadline) =>
        new()
        {
            BaseUrl               = source.BaseUrl,
            ProxyUrl              = source.ProxyUrl,
            ApiKey                = source.ApiKey,
            Model                 = source.Model,
            Effort                = source.Effort,
            SystemPrompt          = source.SystemPrompt,
            PreviousInteractionId = previousInteractionId,
            Prompt                = functionResults.Count > 0 ? string.Empty : source.Prompt,
            Images                = functionResults.Count > 0 ? [] : source.Images,
            Media                 = functionResults.Count > 0 ? [] : source.Media,
            FunctionTools         = functionTools,
            FunctionResults       = functionResults,
            IncludeThoughts       = source.IncludeThoughts,
            EnableGoogleSearch    = source.EnableGoogleSearch,
            MaxSearchSources      = source.MaxSearchSources,
            TimeoutSeconds        = source.TimeoutSeconds,
            Deadline              = deadline
        };

    private sealed class RawToolExecution
    {
        public required string                         CallId  { get; init; }
        public required string                         Name    { get; init; }
        public required string                         Text    { get; init; }
        public required IReadOnlyList<AgentToolImage>  Images  { get; init; }
        public required IReadOnlyList<AgentToolMedia>  Media   { get; init; }
        public required bool                           IsError { get; init; }
    }
}

/// <summary>包含多步工具调用汇总后的整轮对话结果。</summary>
public sealed class GeminiTurnExecutionResult
{
    /// <summary>最终答复响应（已汇总全部中间跳的用量、思考摘要与耗时）。</summary>
    public required GeminiGenerateResponse Response { get; init; }

    /// <summary>按每跳精确累加的估算美元成本。</summary>
    public required decimal CostUsd { get; init; }

    /// <summary>本轮实际执行的工具调用步数。</summary>
    public required int ToolCallSteps { get; init; }
}

/// <summary>多步工具执行中途失败或超时时包装的异常，保留此前已完成中间跳累加的 token 用量与费用。</summary>
public sealed class GeminiTurnExecutionException : Exception
{
    /// <summary>创建异常。</summary>
    public GeminiTurnExecutionException(Exception innerException, GeminiUsageMetadata? accumulatedUsage, decimal accumulatedCostUsd)
        : base(innerException.Message, innerException)
    {
        AccumulatedUsage   = accumulatedUsage;
        AccumulatedCostUsd = accumulatedCostUsd;
    }

    /// <summary>失败前已累加的 token 用量。</summary>
    public GeminiUsageMetadata? AccumulatedUsage { get; }

    /// <summary>失败前已累加的美元费用估算。</summary>
    public decimal AccumulatedCostUsd { get; }
}
