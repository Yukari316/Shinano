using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Shinano.Plugin.Gemini.Api;

/// <summary>
/// 官方 Google Gemini Interactions API 客户端：支持拉取对话模型目录、以 <c>background: true</c> 提交多模态多轮交互、
/// 轮询获取 <c>steps</c> 结果（含思考摘要、Google Search 引用与 token 用量）、超时后主动取消后台任务与可选代理。
/// API Key 一律经 <c>x-goog-api-key</c> 请求头发送，不写入 URL 或日志。
/// </summary>
public sealed class GeminiApiClient : IDisposable
{
    /// <summary>
    /// 单次请求内联媒体的原始字节上限（14 MiB）。Gemini 限制单个请求体不超过 20 MB，
    /// 内联数据经 base64 编码膨胀为 4/3，按此上限编码后约 18.7 MiB，余量留给文字与 JSON 结构。
    /// </summary>
    public const long MAX_INLINE_MEDIA_BYTES = 14L * 1024 * 1024;

    /// <summary>整轮交互总等待超时的最小秒数。</summary>
    public const int MIN_TOTAL_TIMEOUT_SEC = 10;

    /// <summary>整轮交互总等待超时的最大秒数（30 分钟）。</summary>
    public const int MAX_TOTAL_TIMEOUT_SEC = 1800;

    private const string API_KEY_HEADER                     = "x-goog-api-key";
    private const string API_VERSION_PATH                   = "v1beta";
    private const string GENERATE_METHOD                    = "generateContent";
    private const string PHASE_MODELS                       = "models";
    private const string PHASE_CREATE                       = "create";
    private const string PHASE_POLL                         = "poll";
    private const string PHASE_CANCEL                       = "cancel";
    private const string STATUS_IN_PROGRESS                 = "in_progress";
    private const string STATUS_QUEUED                      = "queued";
    private const string STATUS_COMPLETED                   = "completed";
    private const string STATUS_INCOMPLETE                  = "incomplete";
    private const string STATUS_FAILED                      = "failed";
    private const string STATUS_CANCELLED                   = "cancelled";
    private const string STATUS_REQUIRES_ACTION             = "requires_action";
    private const int    MODELS_PAGE_SIZE                   = 200;
    private const int    MAX_MODEL_PAGES                    = 10;
    private const int    LIST_TIMEOUT_SEC                   = 30;
    private const int    CREATE_TIMEOUT_SEC                 = 60;
    private const int    POLL_TIMEOUT_SEC                   = 30;
    private const int    CANCEL_TIMEOUT_SEC                 = 15;
    private const int    INITIAL_POLL_INTERVAL_SEC          = 2;
    private const int    STEADY_POLL_INTERVAL_SEC           = 5;
    private const int    INITIAL_POLL_WINDOW_SEC            = 15;
    private const int    MAX_CONSECUTIVE_POLL_FAILURES      = 3;
    private const int    MAX_RATE_LIMIT_BACKOFF_SEC         = 60;
    private const int    MAX_RATE_LIMIT_EXPONENT            = 4;
    private const int    POOLED_CONNECTION_LIFETIME_MIN     = 10;
    private const int    POOLED_CONNECTION_IDLE_TIMEOUT_SEC = 90;
    private const int    MAX_EXCEPTION_CHAIN_DEPTH          = 8;

    private readonly ILogger<GeminiApiClient>                 _logger;
    private readonly TimeProvider                             _time;
    private readonly Func<string, HttpMessageHandler>?        _handlerFactory;
    private readonly Func<TimeSpan, CancellationToken, Task>  _delayAsync;
    private readonly ConcurrentDictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);

    /// <summary>创建默认客户端。</summary>
    public GeminiApiClient(ILogger<GeminiApiClient> logger, TimeProvider time)
        : this(logger, time, handlerFactory: null, delayAsync: null)
    {
    }

    /// <summary>创建可注入自定义消息处理器与等待委托的客户端（供单元测试使用）。</summary>
    internal GeminiApiClient(
        ILogger<GeminiApiClient>                  logger,
        TimeProvider?                             time           = null,
        Func<string, HttpMessageHandler>?         handlerFactory = null,
        Func<TimeSpan, CancellationToken, Task>?  delayAsync     = null)
    {
        _logger         = logger;
        _time           = time ?? TimeProvider.System;
        _handlerFactory = handlerFactory;
        _delayAsync     = delayAsync ?? ((delay, ct) => Task.Delay(delay, _time, ct));
    }

    /// <summary>拉取适合文本对话的可用模型列表（自动排除 agent、语音、音乐与转写专用模型）。</summary>
    public async Task<IReadOnlyList<GeminiModelInfo>> ListModelsAsync(
        string            baseUrl,
        string            proxyUrl,
        string            apiKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new GeminiApiException("尚未配置 Gemini API Key", phase: PHASE_MODELS);

        string root = NormalizeBaseUrl(baseUrl);
        HttpClient client = GetClient(proxyUrl);
        DateTimeOffset startedAt = _time.GetUtcNow();
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(LIST_TIMEOUT_SEC));

        List<GeminiModelInfo> models = [];
        HashSet<string> seenIds = new(StringComparer.OrdinalIgnoreCase);
        string? pageToken = null;

        for (int page = 0; page < MAX_MODEL_PAGES; page++)
        {
            string url = $"{root}/{API_VERSION_PATH}/models?pageSize={MODELS_PAGE_SIZE}";
            if (!string.IsNullOrEmpty(pageToken))
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

            using HttpRequestMessage message = new(HttpMethod.Get, url);
            message.Headers.TryAddWithoutValidation(API_KEY_HEADER, apiKey.Trim());

            (HttpStatusCode statusCode, string body, _) = await SendAndReadAsync(client, message, PHASE_MODELS, startedAt, timeout.Token);
            if ((int)statusCode < 200 || (int)statusCode >= 300)
                throw CreateHttpException(statusCode, body, PHASE_MODELS, _time.GetUtcNow() - startedAt);

            using JsonDocument document = ParseJson(body, PHASE_MODELS, _time.GetUtcNow() - startedAt);
            JsonElement rootElement = document.RootElement;
            if (rootElement.TryGetProperty("models", out JsonElement listElement) && listElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in listElement.EnumerateArray())
                {
                    if (TryParseModel(item) is not { } model || !seenIds.Add(model.Id)) continue;
                    models.Add(model);
                }
            }

            if (!rootElement.TryGetProperty("nextPageToken", out JsonElement tokenElement)
                || tokenElement.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(tokenElement.GetString()))
                break;

            pageToken = tokenElement.GetString();
        }

        models.Sort((left, right) => string.Compare(left.Id, right.Id, StringComparison.OrdinalIgnoreCase));
        return models;
    }

    /// <summary>
    /// 通过官方 Interactions API（<c>background: true</c>）提交对话任务并轮询至终态；
    /// 超出整轮总等待超时后主动发送一次 best-effort 取消请求并抛出 <see cref="GeminiApiTimeoutException" />。
    /// </summary>
    public async Task<GeminiGenerateResponse> GenerateAsync(GeminiGenerateRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            throw new GeminiApiException("尚未配置 Gemini API Key", phase: PHASE_CREATE);

        string modelId = GeminiModelCapabilities.NormalizeModelId(request.Model);
        if (modelId.Length == 0)
            throw new GeminiApiException("未配置 Gemini 模型", phase: PHASE_CREATE);

        string root = NormalizeBaseUrl(request.BaseUrl);
        string createUrl = $"{root}/{API_VERSION_PATH}/interactions";
        JsonObject payload = BuildCreatePayload(request, modelId);

        HttpClient client = GetClient(request.ProxyUrl);
        int totalTimeoutSeconds = Math.Clamp(request.TimeoutSeconds, MIN_TOTAL_TIMEOUT_SEC, MAX_TOTAL_TIMEOUT_SEC);
        TimeSpan totalTimeout = TimeSpan.FromSeconds(totalTimeoutSeconds);
        DateTimeOffset startedAt = _time.GetUtcNow();
        DateTimeOffset deadline = request.Deadline ?? (startedAt + totalTimeout);
        if (deadline <= startedAt)
        {
            throw new GeminiApiTimeoutException(
                $"整轮 Gemini 交互已超过总超时上限（{totalTimeoutSeconds} 秒）",
                interactionId: null,
                TimeSpan.Zero,
                pollCount: 0,
                PHASE_CREATE);
        }

        string createBody;
        HttpStatusCode createStatus;
        try
        {
            TimeSpan createBudget = MinDuration(TimeSpan.FromSeconds(CREATE_TIMEOUT_SEC), RemainingOrMinimum(deadline));
            using CancellationTokenSource createCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            createCts.CancelAfter(createBudget);

            using HttpRequestMessage createRequest = new(HttpMethod.Post, createUrl)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            createRequest.Headers.TryAddWithoutValidation(API_KEY_HEADER, request.ApiKey.Trim());

            (createStatus, createBody, _) = await SendAndReadAsync(client, createRequest, PHASE_CREATE, startedAt, createCts.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan elapsed = _time.GetUtcNow() - startedAt;
            throw new GeminiApiTimeoutException(
                $"提交 Gemini Interactions 任务超时（已耗时 {(long)elapsed.TotalMilliseconds} ms）",
                interactionId: null,
                elapsed,
                pollCount: 0,
                PHASE_CREATE,
                exception);
        }

        TimeSpan submitElapsed = _time.GetUtcNow() - startedAt;
        if ((int)createStatus < 200 || (int)createStatus >= 300)
        {
            throw CreateHttpException(
                createStatus,
                createBody,
                PHASE_CREATE,
                submitElapsed,
                sentPreviousInteractionId: !string.IsNullOrWhiteSpace(request.PreviousInteractionId));
        }

        (string interactionId, string initialStatus) = ReadInteractionHeader(createBody, PHASE_CREATE, submitElapsed);
        _logger.LogInformation(
            "Gemini Interactions 任务已提交：model={Model}，id={InteractionId}，状态={Status}，提交耗时 {SubmitMs} ms",
            modelId,
            interactionId,
            initialStatus,
            (long)submitElapsed.TotalMilliseconds);

        if (!IsRunningStatus(initialStatus))
            return ParseInteractionResponse(createBody, interactionId, request.MaxSearchSources, submitElapsed, pollCount: 0);

        return await PollUntilTerminalAsync(
            client,
            root,
            request,
            interactionId,
            startedAt,
            deadline,
            totalTimeoutSeconds,
            cancellationToken);
    }

    /// <summary>构造 <c>POST /v1beta/interactions</c> 请求体 JSON（独立公开便于单元测试断言）。</summary>
    internal static JsonObject BuildCreatePayload(GeminiGenerateRequest request, string modelId)
    {
        JsonArray inputItems = [];
        if (request.FunctionResults.Count > 0)
        {
            foreach (GeminiFunctionResultPart functionResult in request.FunctionResults)
                inputItems.Add(BuildFunctionResultNode(functionResult));
        }
        else
        {
            if (!string.IsNullOrEmpty(request.Prompt))
            {
                inputItems.Add(
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = request.Prompt
                    });
            }

            foreach (GeminiMediaPart media in request.Images)
                inputItems.Add(BuildMediaContentNode(media));

            foreach (GeminiMediaPart media in request.Media)
                inputItems.Add(BuildMediaContentNode(media));
        }

        JsonObject payload = new()
        {
            ["model"]      = modelId,
            ["input"]      = inputItems,
            ["background"] = true,
            ["store"]      = true
        };

        if (!string.IsNullOrWhiteSpace(request.PreviousInteractionId))
            payload["previous_interaction_id"] = request.PreviousInteractionId.Trim();

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            payload["system_instruction"] = request.SystemPrompt.Trim();

        // 空 effort 表示保存模型时已确认该模型不支持思考，不传递任何思考参数。
        if (request.Effort.Length > 0 && GeminiModelCapabilities.SupportsThinking(modelId))
        {
            JsonObject generationConfig = [];
            string normalizedEffort = GeminiModelCapabilities.NormalizeEffort(modelId, request.Effort);
            if (GeminiModelCapabilities.IsExplicitThinkingLevel(normalizedEffort))
                generationConfig["thinking_level"] = normalizedEffort;
            generationConfig["thinking_summaries"] = request.IncludeThoughts ? "auto" : "none";
            payload["generation_config"] = generationConfig;
        }

        JsonArray tools = [];
        if (request.EnableGoogleSearch)
        {
            tools.Add(
                new JsonObject
                {
                    ["type"] = "google_search"
                });
        }

        foreach (GeminiFunctionToolDeclaration tool in request.FunctionTools)
        {
            tools.Add(
                new JsonObject
                {
                    ["type"]        = "function",
                    ["name"]        = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"]  = tool.ParametersSchema.DeepClone()
                });
        }

        if (tools.Count > 0)
            payload["tools"] = tools;

        return payload;
    }

    private static JsonObject BuildFunctionResultNode(GeminiFunctionResultPart functionResult)
    {
        JsonArray resultItems = [];
        if (!string.IsNullOrEmpty(functionResult.Text))
        {
            resultItems.Add(
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = functionResult.Text
                });
        }

        foreach (GeminiMediaPart media in functionResult.Images)
            resultItems.Add(BuildMediaContentNode(media));

        foreach (GeminiMediaPart media in functionResult.Media)
            resultItems.Add(BuildMediaContentNode(media));

        if (resultItems.Count == 0)
        {
            resultItems.Add(
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = "{}"
                });
        }

        JsonObject node = new()
        {
            ["type"]    = "function_result",
            ["name"]    = functionResult.Name,
            ["call_id"] = functionResult.CallId,
            ["result"]  = resultItems
        };
        if (functionResult.IsError)
            node["is_error"] = true;
        return node;
    }

    private static JsonObject BuildMediaContentNode(GeminiMediaPart media)
    {
        string type = media.Kind switch
        {
            GeminiMediaKind.Audio    => "audio",
            GeminiMediaKind.Video    => "video",
            GeminiMediaKind.Document => "document",
            _                        => "image"
        };

        JsonObject node = new()
        {
            ["type"]      = type,
            ["mime_type"] = media.MediaType
        };

        if (!string.IsNullOrWhiteSpace(media.FileUri))
            node["uri"] = media.FileUri;
        else
            node["data"] = Convert.ToBase64String(media.Data);

        return node;
    }

    /// <summary>解析 Interactions API 终态响应体 JSON（独立公开便于单元测试断言）。</summary>
    internal static GeminiGenerateResponse ParseInteractionResponse(
        string   responseJson,
        string   expectedInteractionId,
        int      maxSearchSources,
        TimeSpan elapsed   = default,
        int      pollCount = 0)
    {
        using JsonDocument document = ParseJson(responseJson, PHASE_POLL, elapsed);
        JsonElement root = document.RootElement;

        string interactionId = root.TryGetProperty("id", out JsonElement idElement)
                               && idElement.ValueKind == JsonValueKind.String
                               && !string.IsNullOrWhiteSpace(idElement.GetString())
            ? idElement.GetString()!.Trim() // SAFE: 已在条件中校验非空白字符串。
            : expectedInteractionId;
        string status = root.TryGetProperty("status", out JsonElement statusElement) && statusElement.ValueKind == JsonValueKind.String
            ? statusElement.GetString()?.Trim() ?? string.Empty
            : string.Empty;
        GeminiUsageMetadata? usage = ParseUsage(root);

        if (string.Equals(status, STATUS_FAILED, StringComparison.OrdinalIgnoreCase))
        {
            (string detail, string? errorCode) = TryReadInteractionError(root);
            string message = detail.Length > 0 ? $"交互执行失败：{detail}" : "交互执行失败";
            throw new GeminiApiException(message, statusCode: null, errorCode: errorCode, usage: usage, elapsed: elapsed, phase: PHASE_POLL);
        }

        if (string.Equals(status, STATUS_CANCELLED, StringComparison.OrdinalIgnoreCase))
            throw new GeminiApiException("交互任务已被取消", usage: usage, elapsed: elapsed, phase: PHASE_POLL);

        bool isCompleted = string.Equals(status, STATUS_COMPLETED, StringComparison.OrdinalIgnoreCase);
        bool isIncomplete = string.Equals(status, STATUS_INCOMPLETE, StringComparison.OrdinalIgnoreCase);
        bool isRequiresAction = string.Equals(status, STATUS_REQUIRES_ACTION, StringComparison.OrdinalIgnoreCase);
        if (!isCompleted && !isIncomplete && !isRequiresAction)
            throw new GeminiApiException($"交互以未知状态结束（{(status.Length > 0 ? status : "空")}）", usage: usage, elapsed: elapsed, phase: PHASE_POLL);

        List<string> answerSegments = [];
        List<string> thoughtSegments = [];
        List<GeminiSearchSource> sources = [];
        List<GeminiFunctionCall> functionCalls = [];
        HashSet<string> seenSources = new(StringComparer.OrdinalIgnoreCase);
        int sourceLimit = Math.Clamp(maxSearchSources, 1, 20);

        if (root.TryGetProperty("steps", out JsonElement steps) && steps.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement step in steps.EnumerateArray())
            {
                if (!step.TryGetProperty("type", out JsonElement typeElement) || typeElement.ValueKind != JsonValueKind.String)
                    continue;

                string? stepType = typeElement.GetString();
                if (string.Equals(stepType, "thought", StringComparison.OrdinalIgnoreCase))
                {
                    ReadThoughtStep(step, thoughtSegments);
                }
                else if (string.Equals(stepType, "model_output", StringComparison.OrdinalIgnoreCase))
                {
                    ReadModelOutputStep(step, answerSegments, sources, seenSources, sourceLimit);
                }
                else if (string.Equals(stepType, "function_call", StringComparison.OrdinalIgnoreCase))
                {
                    if (ReadFunctionCallStep(step) is { } call)
                        functionCalls.Add(call);
                }
            }
        }

        if (isRequiresAction && functionCalls.Count == 0)
            throw new GeminiApiException("模型返回 requires_action 但未包含有效的 function_call 动作", usage: usage, elapsed: elapsed, phase: PHASE_POLL);

        return new GeminiGenerateResponse
        {
            InteractionId  = interactionId,
            AnswerText     = string.Concat(answerSegments).Trim(),
            ThoughtSummary = string.Join("\n\n", thoughtSegments),
            Sources        = sources,
            Usage          = usage,
            Elapsed        = elapsed,
            PollCount      = pollCount,
            IsIncomplete   = isIncomplete,
            RequiresAction = isRequiresAction,
            FunctionCalls  = functionCalls
        };
    }

    /// <summary>格式化异常及其全部内层异常链，保留网络与套接字错误码以便日志排障。</summary>
    internal static string FormatExceptionChain(Exception exception)
    {
        List<string> parts = [];
        Exception? current = exception;
        for (int depth = 0; current is not null && depth < MAX_EXCEPTION_CHAIN_DEPTH; depth++)
        {
            string entry = current switch
            {
                HttpRequestException http => $"HttpRequestException({http.HttpRequestError}): {http.Message}",
                SocketException socket    => $"SocketException({socket.SocketErrorCode}): {socket.Message}",
                _                         => $"{current.GetType().Name}: {current.Message}"
            };
            parts.Add(entry);
            current = current.InnerException;
        }

        return string.Join(" -> ", parts);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (HttpClient client in _clients.Values) client.Dispose();
        _clients.Clear();
    }

    private async Task<GeminiGenerateResponse> PollUntilTerminalAsync(
        HttpClient            client,
        string                root,
        GeminiGenerateRequest request,
        string                interactionId,
        DateTimeOffset        startedAt,
        DateTimeOffset        deadline,
        int                   totalTimeoutSeconds,
        CancellationToken     cancellationToken)
    {
        string pollUrl = $"{root}/{API_VERSION_PATH}/interactions/{Uri.EscapeDataString(interactionId)}";
        int pollCount = 0;
        int consecutiveFailures = 0;
        int consecutiveRateLimits = 0;
        TimeSpan? overrideDelay = null;

        while (true)
        {
            DateTimeOffset now = _time.GetUtcNow();
            TimeSpan remaining = deadline - now;
            if (remaining <= TimeSpan.Zero)
                throw await HandleTotalTimeoutAsync(client, root, request.ApiKey, interactionId, startedAt, totalTimeoutSeconds, pollCount);

            TimeSpan plannedDelay = overrideDelay ?? GetPollInterval(now - startedAt);
            overrideDelay = null;
            TimeSpan sleepDuration = MinDuration(plannedDelay, remaining);

            try
            {
                await _delayAsync(sleepDuration, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await TryCancelAsync(client, root, request.ApiKey, interactionId);
                throw;
            }

            now = _time.GetUtcNow();
            remaining = deadline - now;
            if (remaining <= TimeSpan.Zero)
                throw await HandleTotalTimeoutAsync(client, root, request.ApiKey, interactionId, startedAt, totalTimeoutSeconds, pollCount);

            pollCount++;
            TimeSpan pollBudget = MinDuration(TimeSpan.FromSeconds(POLL_TIMEOUT_SEC), remaining);
            using CancellationTokenSource pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            pollCts.CancelAfter(pollBudget);

            HttpStatusCode statusCode;
            string body;
            RetryConditionHeaderValue? retryAfter;
            try
            {
                using HttpRequestMessage pollRequest = new(HttpMethod.Get, pollUrl);
                pollRequest.Headers.TryAddWithoutValidation(API_KEY_HEADER, request.ApiKey.Trim());
                (statusCode, body, retryAfter) = await SendAndReadAsync(client, pollRequest, PHASE_POLL, startedAt, pollCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await TryCancelAsync(client, root, request.ApiKey, interactionId);
                throw;
            }
            catch (OperationCanceledException)
            {
                TimeSpan elapsed = _time.GetUtcNow() - startedAt;
                if (_time.GetUtcNow() >= deadline)
                    throw await HandleTotalTimeoutAsync(client, root, request.ApiKey, interactionId, startedAt, totalTimeoutSeconds, pollCount);

                consecutiveFailures++;
                _logger.LogWarning(
                    "Gemini Interactions 单次轮询超时（{PollTimeoutSec} 秒）：id={InteractionId}，第 {PollCount} 次轮询，连续失败 {Failures}/{MaxFailures}，已耗时 {ElapsedMs} ms",
                    POLL_TIMEOUT_SEC,
                    interactionId,
                    pollCount,
                    consecutiveFailures,
                    MAX_CONSECUTIVE_POLL_FAILURES,
                    (long)elapsed.TotalMilliseconds);
                if (consecutiveFailures >= MAX_CONSECUTIVE_POLL_FAILURES)
                {
                    throw new GeminiApiException(
                        $"轮询交互状态连续超时 {consecutiveFailures} 次",
                        elapsed: elapsed,
                        phase: PHASE_POLL);
                }

                continue;
            }
            catch (GeminiApiException exception)
            {
                consecutiveFailures++;
                TimeSpan elapsed = _time.GetUtcNow() - startedAt;
                _logger.LogWarning(
                    "Gemini Interactions 轮询网络异常：id={InteractionId}，第 {PollCount} 次轮询，连续失败 {Failures}/{MaxFailures}，已耗时 {ElapsedMs} ms，原因 {Reason}",
                    interactionId,
                    pollCount,
                    consecutiveFailures,
                    MAX_CONSECUTIVE_POLL_FAILURES,
                    (long)elapsed.TotalMilliseconds,
                    exception.Message);
                if (consecutiveFailures >= MAX_CONSECUTIVE_POLL_FAILURES)
                    throw;

                continue;
            }

            if (statusCode == HttpStatusCode.TooManyRequests)
            {
                consecutiveRateLimits++;
                TimeSpan backoff = ComputeRateLimitBackoff(consecutiveRateLimits, retryAfter, _time.GetUtcNow());
                _logger.LogWarning(
                    "Gemini Interactions 轮询触发限流（HTTP 429）：id={InteractionId}，第 {PollCount} 次轮询，第 {Attempt} 次指数退避等待 {DelaySec} 秒",
                    interactionId,
                    pollCount,
                    consecutiveRateLimits,
                    Math.Ceiling(backoff.TotalSeconds));
                overrideDelay = backoff;
                continue;
            }

            if ((int)statusCode >= 500)
            {
                consecutiveFailures++;
                TimeSpan elapsed = _time.GetUtcNow() - startedAt;
                GeminiApiException serverError = CreateHttpException(statusCode, body, PHASE_POLL, elapsed);
                _logger.LogWarning(
                    "Gemini Interactions 轮询收到服务端错误：id={InteractionId}，第 {PollCount} 次轮询，连续失败 {Failures}/{MaxFailures}，原因 {Reason}",
                    interactionId,
                    pollCount,
                    consecutiveFailures,
                    MAX_CONSECUTIVE_POLL_FAILURES,
                    serverError.Message);
                if (consecutiveFailures >= MAX_CONSECUTIVE_POLL_FAILURES)
                    throw serverError;

                continue;
            }

            if ((int)statusCode < 200 || (int)statusCode >= 300)
                throw CreateHttpException(statusCode, body, PHASE_POLL, _time.GetUtcNow() - startedAt);

            consecutiveFailures = 0;
            consecutiveRateLimits = 0;
            TimeSpan currentElapsed = _time.GetUtcNow() - startedAt;
            (_, string status) = ReadInteractionHeader(body, PHASE_POLL, currentElapsed, fallbackId: interactionId);
            if (IsRunningStatus(status))
                continue;

            return ParseInteractionResponse(body, interactionId, request.MaxSearchSources, currentElapsed, pollCount);
        }
    }

    private async Task<GeminiApiTimeoutException> HandleTotalTimeoutAsync(
        HttpClient     client,
        string         root,
        string         apiKey,
        string         interactionId,
        DateTimeOffset startedAt,
        int            totalTimeoutSeconds,
        int            pollCount)
    {
        TimeSpan elapsed = _time.GetUtcNow() - startedAt;
        await TryCancelAsync(client, root, apiKey, interactionId);
        return new GeminiApiTimeoutException(
            $"等待 Gemini Interactions 完成超过 {totalTimeoutSeconds} 秒（id={interactionId}，轮询 {pollCount} 次）",
            interactionId,
            elapsed,
            pollCount,
            PHASE_POLL);
    }

    private async Task TryCancelAsync(HttpClient client, string root, string apiKey, string interactionId)
    {
        string cancelUrl = $"{root}/{API_VERSION_PATH}/interactions/{Uri.EscapeDataString(interactionId)}/cancel";
        DateTimeOffset startedAt = _time.GetUtcNow();
        using CancellationTokenSource cancelCts = new(TimeSpan.FromSeconds(CANCEL_TIMEOUT_SEC));
        try
        {
            using HttpRequestMessage cancelRequest = new(HttpMethod.Post, cancelUrl)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            cancelRequest.Headers.TryAddWithoutValidation(API_KEY_HEADER, apiKey.Trim());

            using HttpResponseMessage response = await client.SendAsync(cancelRequest, HttpCompletionOption.ResponseHeadersRead, cancelCts.Token);
            string body = await response.Content.ReadAsStringAsync(cancelCts.Token);
            TimeSpan elapsed = _time.GetUtcNow() - startedAt;
            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "已向 Gemini 发送超时取消请求：id={InteractionId}，HTTP {StatusCode}，耗时 {CancelMs} ms",
                    interactionId,
                    (int)response.StatusCode,
                    (long)elapsed.TotalMilliseconds);
            }
            else
            {
                (string detail, _) = TryReadErrorDetail(body);
                _logger.LogWarning(
                    "向 Gemini 发送超时取消请求返回非成功状态：id={InteractionId}，HTTP {StatusCode}，详情 {Detail}",
                    interactionId,
                    (int)response.StatusCode,
                    detail);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "向 Gemini 发送超时取消请求失败（阶段 {Phase}）：id={InteractionId}，原因 {Reason}",
                PHASE_CANCEL,
                interactionId,
                FormatExceptionChain(exception));
        }
    }

    private async Task<(HttpStatusCode StatusCode, string Body, RetryConditionHeaderValue? RetryAfter)> SendAndReadAsync(
        HttpClient         client,
        HttpRequestMessage request,
        string             phase,
        DateTimeOffset     startedAt,
        CancellationToken  cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            return (response.StatusCode, body, response.Headers.RetryAfter);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            TimeSpan elapsed = _time.GetUtcNow() - startedAt;
            string detail = FormatExceptionChain(exception);
            throw new GeminiApiException(
                $"网络请求失败（阶段 {phase}，已耗时 {(long)elapsed.TotalMilliseconds} ms）：{detail}",
                statusCode: null,
                innerException: exception,
                elapsed: elapsed,
                phase: phase);
        }
    }

    private HttpClient GetClient(string? proxyUrl)
    {
        string key = proxyUrl?.Trim() ?? string.Empty;
        return _clients.GetOrAdd(
            key,
            static (proxy, factory) =>
            {
                HttpMessageHandler handler = factory is not null
                    ? factory(proxy)
                    : CreateHandler(proxy);
                return new HttpClient(handler, disposeHandler: true)
                {
                    // 单次短请求与整轮任务均通过 CancellationTokenSource 控制精确超时。
                    Timeout = Timeout.InfiniteTimeSpan
                };
            },
            _handlerFactory);
    }

    private static SocketsHttpHandler CreateHandler(string proxyUrl)
    {
        SocketsHttpHandler handler = new()
        {
            PooledConnectionLifetime    = TimeSpan.FromMinutes(POOLED_CONNECTION_LIFETIME_MIN),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(POOLED_CONNECTION_IDLE_TIMEOUT_SEC),
            AutomaticDecompression      = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        if (proxyUrl.Length > 0)
        {
            if (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out Uri? proxyUri))
                throw new GeminiApiException($"代理地址格式无效：{proxyUrl}", phase: PHASE_CREATE);

            handler.UseProxy = true;
            handler.Proxy = new WebProxy(proxyUri);
        }

        return handler;
    }

    private static TimeSpan GetPollInterval(TimeSpan elapsed) =>
        elapsed < TimeSpan.FromSeconds(INITIAL_POLL_WINDOW_SEC)
            ? TimeSpan.FromSeconds(INITIAL_POLL_INTERVAL_SEC)
            : TimeSpan.FromSeconds(STEADY_POLL_INTERVAL_SEC);

    private static TimeSpan ComputeRateLimitBackoff(int attempt, RetryConditionHeaderValue? retryAfter, DateTimeOffset now)
    {
        int shift = Math.Clamp(attempt - 1, 0, MAX_RATE_LIMIT_EXPONENT);
        double exponentialSec = Math.Min(MAX_RATE_LIMIT_BACKOFF_SEC, STEADY_POLL_INTERVAL_SEC * (1 << shift));

        double? headerSec = null;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            headerSec = delta.TotalSeconds;
        else if (retryAfter?.Date is { } date && date > now)
            headerSec = (date - now).TotalSeconds;

        double targetSec = headerSec.HasValue
            ? Math.Min(MAX_RATE_LIMIT_BACKOFF_SEC, Math.Max(exponentialSec, headerSec.Value))
            : exponentialSec;
        return TimeSpan.FromSeconds(targetSec);
    }

    private static bool IsRunningStatus(string status) =>
        string.Equals(status, STATUS_IN_PROGRESS, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, STATUS_QUEUED, StringComparison.OrdinalIgnoreCase);

    private static TimeSpan MinDuration(TimeSpan left, TimeSpan right) => left <= right ? left : right;

    private TimeSpan RemainingOrMinimum(DateTimeOffset deadline)
    {
        TimeSpan remaining = deadline - _time.GetUtcNow();
        return remaining > TimeSpan.FromMilliseconds(1) ? remaining : TimeSpan.FromMilliseconds(1);
    }

    private static (string Id, string Status) ReadInteractionHeader(string body, string phase, TimeSpan elapsed, string? fallbackId = null)
    {
        using JsonDocument document = ParseJson(body, phase, elapsed);
        JsonElement root = document.RootElement;

        string id = root.TryGetProperty("id", out JsonElement idElement)
                    && idElement.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(idElement.GetString())
            ? idElement.GetString()!.Trim() // SAFE: 已在条件中校验非空白字符串。
            : fallbackId ?? string.Empty;
        if (id.Length == 0)
            throw new GeminiApiException("上游交互响应缺少 id 字段", elapsed: elapsed, phase: phase);

        string status = root.TryGetProperty("status", out JsonElement statusElement) && statusElement.ValueKind == JsonValueKind.String
            ? statusElement.GetString()?.Trim() ?? string.Empty
            : string.Empty;
        return (id, status);
    }

    private static readonly JsonElement EmptyArgumentsObject = CreateEmptyArguments();

    private static JsonElement CreateEmptyArguments()
    {
        using JsonDocument doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    private static GeminiFunctionCall? ReadFunctionCallStep(JsonElement step)
    {
        string callId = TryReadString(step, "id");
        if (callId.Length == 0) callId = TryReadString(step, "call_id");
        string name = TryReadString(step, "name");
        if (callId.Length == 0 || name.Length == 0) return null;

        JsonElement arguments = EmptyArgumentsObject;
        if (step.TryGetProperty("arguments", out JsonElement argsElement))
        {
            if (argsElement.ValueKind == JsonValueKind.Object)
            {
                arguments = argsElement.Clone();
            }
            else if (argsElement.ValueKind == JsonValueKind.String && argsElement.GetString() is { Length: > 0 } rawJson)
            {
                try
                {
                    using JsonDocument parsed = JsonDocument.Parse(rawJson);
                    if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                        arguments = parsed.RootElement.Clone();
                }
                catch (JsonException)
                {
                    // 参数字符串无法解析为对象时保留空对象，交由工具边界返回参数错误给模型。
                }
            }
        }

        return new GeminiFunctionCall
        {
            CallId    = callId,
            Name      = name,
            Arguments = arguments
        };
    }

    private static string TryReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static void ReadThoughtStep(JsonElement step, List<string> thoughtSegments)
    {
        if (!step.TryGetProperty("summary", out JsonElement summary) || summary.ValueKind != JsonValueKind.Array)
            return;

        foreach (JsonElement item in summary.EnumerateArray())
        {
            if (item.TryGetProperty("text", out JsonElement textElement)
                && textElement.ValueKind == JsonValueKind.String
                && textElement.GetString() is { } text
                && !string.IsNullOrWhiteSpace(text))
            {
                thoughtSegments.Add(text.Trim());
            }
        }
    }

    private static void ReadModelOutputStep(
        JsonElement              step,
        List<string>             answerSegments,
        List<GeminiSearchSource> sources,
        HashSet<string>          seenSources,
        int                      sourceLimit)
    {
        if (!step.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
            return;

        foreach (JsonElement item in content.EnumerateArray())
        {
            if (item.TryGetProperty("text", out JsonElement textElement)
                && textElement.ValueKind == JsonValueKind.String
                && textElement.GetString() is { } text
                && text.Length > 0)
            {
                answerSegments.Add(text);
            }

            if (sources.Count >= sourceLimit
                || !item.TryGetProperty("annotations", out JsonElement annotations)
                || annotations.ValueKind != JsonValueKind.Array)
                continue;

            foreach (JsonElement annotation in annotations.EnumerateArray())
            {
                if (sources.Count >= sourceLimit) break;
                if (annotation.TryGetProperty("type", out JsonElement annotationType)
                    && annotationType.ValueKind == JsonValueKind.String
                    && !string.Equals(annotationType.GetString(), "url_citation", StringComparison.OrdinalIgnoreCase))
                    continue;

                string uri = annotation.TryGetProperty("url", out JsonElement urlElement) && urlElement.ValueKind == JsonValueKind.String
                    ? urlElement.GetString()?.Trim() ?? string.Empty
                    : string.Empty;
                string title = annotation.TryGetProperty("title", out JsonElement titleElement) && titleElement.ValueKind == JsonValueKind.String
                    ? titleElement.GetString()?.Trim() ?? string.Empty
                    : string.Empty;

                string domain = ExtractDomain(uri, title);
                if (title.Length == 0 && domain.Length == 0) continue;

                string displayTitle = title.Length > 0 ? title : domain;
                string dedupeKey = uri.Length > 0 ? uri : $"{displayTitle}|{domain}";
                if (!seenSources.Add(dedupeKey)) continue;

                sources.Add(
                    new GeminiSearchSource
                    {
                        Title  = displayTitle,
                        Domain = domain,
                        Uri    = uri
                    });
            }
        }
    }

    private static GeminiUsageMetadata? ParseUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out JsonElement usage) || usage.ValueKind != JsonValueKind.Object)
            return null;

        int? prompt = TryReadInt(usage, "total_input_tokens");
        int? cached = TryReadInt(usage, "total_cached_tokens");
        int? candidates = TryReadInt(usage, "total_output_tokens");
        int? thoughts = TryReadInt(usage, "total_thought_tokens");
        int? total = TryReadInt(usage, "total_tokens");
        if (!prompt.HasValue && !cached.HasValue && !candidates.HasValue && !thoughts.HasValue && !total.HasValue)
            return null;

        return new GeminiUsageMetadata
        {
            PromptTokens     = prompt,
            CachedTokens     = cached,
            CandidatesTokens = candidates,
            ThoughtsTokens   = thoughts,
            TotalTokens      = total
        };
    }

    private static int? TryReadInt(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out int parsed)
            ? parsed
            : null;

    private static string NormalizeBaseUrl(string baseUrl)
    {
        string trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/" + API_VERSION_PATH, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^(API_VERSION_PATH.Length + 1)];
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new GeminiApiException($"API Base URL 格式无效：{baseUrl}", phase: PHASE_CREATE);

        return trimmed;
    }

    private static JsonDocument ParseJson(string body, string phase, TimeSpan elapsed)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException exception)
        {
            throw new GeminiApiException("上游返回了无法解析的 JSON 响应", innerException: exception, elapsed: elapsed, phase: phase);
        }
    }

    private static GeminiApiException CreateHttpException(
        HttpStatusCode statusCode,
        string         body,
        string         phase,
        TimeSpan       elapsed,
        bool           sentPreviousInteractionId = false)
    {
        int code = (int)statusCode;
        (string detail, string? errorCode) = TryReadErrorDetail(body);
        string message = detail.Length > 0
            ? $"HTTP {code}：{detail}"
            : $"HTTP {code}（{statusCode}）";

        // 仅在续聊携带 previous_interaction_id 且收到 404（同时排除模型不存在的 404 报错）时判定为上下文失效。
        bool isContextExpired = sentPreviousInteractionId
                                && statusCode == HttpStatusCode.NotFound
                                && !detail.Contains("model", StringComparison.OrdinalIgnoreCase);

        return new GeminiApiException(
            message,
            statusCode: code,
            errorCode: errorCode,
            isContextExpired: isContextExpired,
            elapsed: elapsed,
            phase: phase);
    }

    private static (string Detail, string? ErrorCode) TryReadErrorDetail(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (string.Empty, null);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            return TryReadInteractionError(doc.RootElement);
        }
        catch (JsonException)
        {
            // 非 JSON 错误体直接截断返回。
        }

        string plain = body.Trim();
        return (plain.Length > 200 ? plain[..200] + "…" : plain, null);
    }

    private static (string Detail, string? ErrorCode) TryReadInteractionError(JsonElement root)
    {
        if (!root.TryGetProperty("error", out JsonElement error) || error.ValueKind != JsonValueKind.Object)
            return (string.Empty, null);

        string detail = error.TryGetProperty("message", out JsonElement msg) && msg.ValueKind == JsonValueKind.String
            ? msg.GetString()?.Trim() ?? string.Empty
            : string.Empty;
        string? errorCode = error.TryGetProperty("code", out JsonElement codeElement) && codeElement.ValueKind == JsonValueKind.String
            ? codeElement.GetString()?.Trim()
            : error.TryGetProperty("code", out JsonElement numCode) && numCode.ValueKind == JsonValueKind.Number
                ? numCode.GetInt32().ToString(CultureInfo.InvariantCulture)
                : null;
        return (detail, errorCode);
    }

    private static GeminiModelInfo? TryParseModel(JsonElement element)
    {
        if (!element.TryGetProperty("name", out JsonElement nameElement) || nameElement.ValueKind != JsonValueKind.String)
            return null;

        string id = GeminiModelCapabilities.NormalizeModelId(nameElement.GetString());
        if (id.Length == 0 || !GeminiModelCapabilities.IsListedChatModel(id)) return null;

        if (element.TryGetProperty("supportedGenerationMethods", out JsonElement methods) && methods.ValueKind == JsonValueKind.Array)
        {
            bool supportsGenerate = methods.EnumerateArray()
                                           .Any(method => method.ValueKind == JsonValueKind.String
                                                          && string.Equals(method.GetString(), GENERATE_METHOD, StringComparison.OrdinalIgnoreCase));
            if (!supportsGenerate) return null;
        }

        string displayName = element.TryGetProperty("displayName", out JsonElement displayElement) && displayElement.ValueKind == JsonValueKind.String
            ? displayElement.GetString() ?? id
            : id;
        string description = element.TryGetProperty("description", out JsonElement descElement) && descElement.ValueKind == JsonValueKind.String
            ? descElement.GetString() ?? string.Empty
            : string.Empty;
        bool? thinking = element.TryGetProperty("thinking", out JsonElement thinkingElement)
                         && thinkingElement.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? thinkingElement.GetBoolean()
            : null;

        return new GeminiModelInfo
        {
            Id             = id,
            DisplayName    = displayName,
            Description    = description,
            Thinking       = thinking,
            AllowedEfforts = GeminiModelCapabilities.GetAllowedEfforts(id, thinking)
        };
    }

    private static string ExtractDomain(string uri, string title)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed)
            && !string.IsNullOrEmpty(parsed.Host)
            && !parsed.Host.Equals("vertexaisearch.cloud.google.com", StringComparison.OrdinalIgnoreCase))
            return parsed.Host;

        // Google Grounding 跳转链接常将真实域名直接写在 title 中。
        if (title.Contains('.', StringComparison.Ordinal) && !title.Contains(' ', StringComparison.Ordinal))
            return title;

        return string.Empty;
    }
}
