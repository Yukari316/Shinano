using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// Gemini Interactions API 工具调用循环执行器：在共享总超时预算内处理 <c>requires_action</c> 多步循环
/// （含同一步多个并行 <c>function_call</c>），为单工具施加 30 秒独立超时与异常隔离，对回传的多模态图片做 14 MiB 压缩预算控制，
/// 达到步数上限后强制不带工具收口作答，并按每跳准确累加 token 用量与估算费用。
/// </summary>
public sealed class GeminiToolExecutor
{
    /// <summary>单个 Agent 工具执行的默认超时秒数。</summary>
    public const int PER_TOOL_TIMEOUT_SECONDS = 30;

    private const string MAX_STEPS_WRAP_UP_NOTE =
        "\n\n[系统提示] 已达到本轮工具调用次数上限，请直接基于已有信息给出最终回答，不要再请求调用工具。";

    private readonly GeminiApiClient             _api;
    private readonly TimeProvider                _time;
    private readonly ILogger<GeminiToolExecutor> _logger;

    /// <summary>创建工具循环执行器。</summary>
    public GeminiToolExecutor(GeminiApiClient api, TimeProvider time, ILogger<GeminiToolExecutor> logger)
    {
        _api    = api;
        _time   = time;
        _logger = logger;
    }

    /// <summary>执行一次可能包含多步 Tool Call 的完整对话轮，返回汇总后的最终响应与累加费用。</summary>
    public async Task<GeminiTurnExecutionResult> ExecuteAsync(
        GeminiGenerateRequest              initialRequest,
        IReadOnlyList<RegisteredAgentTool> activeTools,
        AgentToolInvocationContext         invocationContext,
        int                                maxToolSteps,
        CancellationToken                  cancellationToken)
    {
        int clampedMaxSteps = Math.Clamp(maxToolSteps, 1, 20);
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
                // 若此前已有成功的中间跳，把已消耗的 token 与费用保留到外层统计。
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
        DateTimeOffset                           deadline,
        CancellationToken                        cancellationToken)
    {
        List<RawToolExecution> executed = new(calls.Count);
        foreach (GeminiFunctionCall call in calls)
        {
            executed.Add(await ExecuteSingleCallAsync(call, toolMap, invocationContext, deadline, cancellationToken));
        }

        // 将本步所有工具返回的图片统一纳入单次请求 14 MiB 体积预算，超限时渐进缩放或按最旧舍弃。
        List<IndexedMedia> allImages = [];
        List<(int ExecIndex, int Key)> imageOwners = [];
        for (int execIndex = 0; execIndex < executed.Count; execIndex++)
        {
            foreach (AgentToolImage image in executed[execIndex].Images)
            {
                GeminiMediaPart? normalized = GeminiImageCompressor.NormalizeImage(image.Data, image.MediaType);
                if (normalized is null) continue;

                int key = allImages.Count;
                allImages.Add(
                    new IndexedMedia
                    {
                        Key   = key,
                        Media = normalized
                    });
                imageOwners.Add((execIndex, key));
            }
        }

        GeminiImageBudgetResult budgeted = allImages.Count > 0
            ? GeminiImageCompressor.FitHistoryOnlyWithinBudget(allImages, GeminiApiClient.MAX_INLINE_MEDIA_BYTES)
            : new GeminiImageBudgetResult
            {
                PromptImages         = [],
                KeptHistoryImages    = [],
                DroppedHistoryKeys   = new HashSet<int>(),
                PromptExceededBudget = false
            };

        Dictionary<int, GeminiMediaPart> keptByKey = budgeted.KeptHistoryImages.ToDictionary(item => item.Key, item => item.Media);
        List<GeminiMediaPart>[] groupedImages = [.. Enumerable.Range(0, executed.Count).Select(_ => new List<GeminiMediaPart>())];
        foreach ((int execIndex, int key) in imageOwners)
        {
            if (keptByKey.TryGetValue(key, out GeminiMediaPart? kept))
                groupedImages[execIndex].Add(kept);
        }

        List<GeminiFunctionResultPart> parts = new(executed.Count);
        for (int i = 0; i < executed.Count; i++)
        {
            RawToolExecution item = executed[i];
            parts.Add(
                new GeminiFunctionResultPart
                {
                    CallId  = item.CallId,
                    Name    = item.Name,
                    Text    = item.Text,
                    Images  = groupedImages[i],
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
                IsError = true
            };
        }

        TimeSpan toolBudget = remaining < TimeSpan.FromSeconds(PER_TOOL_TIMEOUT_SECONDS)
            ? remaining
            : TimeSpan.FromSeconds(PER_TOOL_TIMEOUT_SECONDS);
        using CancellationTokenSource toolCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        toolCts.CancelAfter(toolBudget);

        try
        {
            AgentToolResult result = await registered.Definition.ExecuteAsync(invocationContext, call.Arguments, toolCts.Token);
            TimeSpan elapsed = _time.GetUtcNow() - toolStart;
            _logger.LogInformation(
                "Gemini 工具调用完成：tool={ToolName}（插件 {PluginId}），call_id={CallId}，结果={Outcome}，文本 {TextLength} 字，图片 {ImageCount} 张，耗时 {ElapsedMs} ms",
                call.Name,
                registered.PluginId,
                call.CallId,
                result.IsError ? "失败" : "成功",
                result.Text.Length,
                result.Images.Count,
                (long)elapsed.TotalMilliseconds);
            return new RawToolExecution
            {
                CallId  = call.CallId,
                Name    = call.Name,
                Text    = result.Text,
                Images  = result.Images,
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
                IsError = true
            };
        }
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
