namespace Shinano.Plugin.Gemini.Api;

/// <summary>从 Gemini API 拉取到的单个可用模型信息。</summary>
public sealed class GeminiModelInfo
{
    /// <summary>模型 ID（不含 <c>models/</c> 前缀）。</summary>
    public required string Id { get; init; }

    /// <summary>显示名称。</summary>
    public required string DisplayName { get; init; }

    /// <summary>模型简介。</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>API 报告是否支持思考；未返回该字段时为 null。</summary>
    public bool? Thinking { get; init; }

    /// <summary>该模型可选的 effort 列表；为空表示不支持思考配置。</summary>
    public required IReadOnlyList<string> AllowedEfforts { get; init; }
}

/// <summary>内联多媒体数据（当前用于图片）。</summary>
public sealed class GeminiMediaPart
{
    /// <summary>MIME 类型（如 <c>image/jpeg</c>）。</summary>
    public required string MediaType { get; init; }

    /// <summary>原始字节。</summary>
    public required byte[] Data { get; init; }
}

/// <summary>调用官方 Gemini Interactions API 的完整请求参数。</summary>
public sealed class GeminiGenerateRequest
{
    /// <summary>API 根地址。</summary>
    public required string BaseUrl { get; init; }

    /// <summary>可选代理地址。</summary>
    public string ProxyUrl { get; init; } = string.Empty;

    /// <summary>API Key。</summary>
    public required string ApiKey { get; init; }

    /// <summary>模型 ID。</summary>
    public required string Model { get; init; }

    /// <summary>思考深度配置值；空字符串表示关闭思考配置，不发送思考参数。</summary>
    public string Effort { get; init; } = string.Empty;

    /// <summary>可选系统提示词。</summary>
    public string SystemPrompt { get; init; } = string.Empty;

    /// <summary>续聊时引用的上一轮交互 ID；新对话第 1 轮为 null。</summary>
    public string? PreviousInteractionId { get; init; }

    /// <summary>本轮提问文本（仅发送图片时可为空）。</summary>
    public string Prompt { get; init; } = string.Empty;

    /// <summary>本轮附带的图片列表。</summary>
    public IReadOnlyList<GeminiMediaPart> Images { get; init; } = [];

    /// <summary>是否请求模型返回思考摘要。</summary>
    public bool IncludeThoughts { get; init; }

    /// <summary>是否开启 Google Search Grounding。</summary>
    public bool EnableGoogleSearch { get; init; }

    /// <summary>参考来源最大返回条数。</summary>
    public int MaxSearchSources { get; init; } = 5;

    /// <summary>整轮交互总等待超时秒数。</summary>
    public int TimeoutSeconds { get; init; } = 120;
}

/// <summary>Google Search Grounding 返回的一条去重参考来源。</summary>
public sealed class GeminiSearchSource
{
    /// <summary>来源标题。</summary>
    public required string Title { get; init; }

    /// <summary>来源域名（无法解析时为空）。</summary>
    public string Domain { get; init; } = string.Empty;

    /// <summary>原始链接。</summary>
    public string Uri { get; init; } = string.Empty;
}

/// <summary>Gemini 响应中的 token 用量统计。</summary>
public sealed class GeminiUsageMetadata
{
    /// <summary>输入（提示词与上下文，含缓存命中部分）token 数。</summary>
    public int? PromptTokens { get; init; }

    /// <summary>命中隐式/显式缓存的输入 token 数（未命中或未返回时为 null）。</summary>
    public int? CachedTokens { get; init; }

    /// <summary>模型可见回答输出 token 数。</summary>
    public int? CandidatesTokens { get; init; }

    /// <summary>模型思考过程消耗 token 数（未返回时为 null）。</summary>
    public int? ThoughtsTokens { get; init; }

    /// <summary>总计 token 数。</summary>
    public int? TotalTokens { get; init; }

    /// <summary>本次实际生成的输出 token 数（含思考 token），用于计算生成速度与输出成本。</summary>
    public int OutputTokens
    {
        get
        {
            if (CandidatesTokens.HasValue || ThoughtsTokens.HasValue)
                return (CandidatesTokens ?? 0) + (ThoughtsTokens ?? 0);
            if (TotalTokens.HasValue && PromptTokens.HasValue)
                return Math.Max(0, TotalTokens.Value - PromptTokens.Value);
            return 0;
        }
    }

    /// <summary>按给定耗时计算输出 token 生成速度（tokens/s）。</summary>
    public double TokensPerSecond(TimeSpan elapsed) =>
        elapsed.TotalSeconds > 0 && OutputTokens > 0 ? OutputTokens / elapsed.TotalSeconds : 0;

    /// <summary>格式化供日志输出的用量、速度与可选估算成本摘要。</summary>
    public string FormatSummary(TimeSpan elapsed, decimal? costUsd = null)
    {
        List<string> items = [];
        if (PromptTokens.HasValue)
        {
            items.Add(CachedTokens is > 0
                ? $"输入 {PromptTokens.Value}（缓存 {CachedTokens.Value}）"
                : $"输入 {PromptTokens.Value}");
        }

        if (CandidatesTokens.HasValue) items.Add($"输出 {CandidatesTokens.Value}");
        if (ThoughtsTokens is > 0) items.Add($"思考 {ThoughtsTokens.Value}");
        if (TotalTokens.HasValue) items.Add($"总计 {TotalTokens.Value}");

        string tokenText = items.Count > 0 ? $"{string.Join(" / ", items)} tokens" : "未返回 token 明细";
        double speed = TokensPerSecond(elapsed);
        string summary = speed > 0
            ? $"{tokenText}，速度 {speed.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)} tok/s"
            : tokenText;
        if (costUsd is > 0m)
            summary += $"，费用 ${costUsd.Value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}";
        return summary;
    }
}

/// <summary>Gemini Interactions API 解析结果。</summary>
public sealed class GeminiGenerateResponse
{
    /// <summary>本轮交互的服务端 ID，供下一轮通过 <c>previous_interaction_id</c> 续聊。</summary>
    public required string InteractionId { get; init; }

    /// <summary>模型最终回答 Markdown 文本。</summary>
    public required string AnswerText { get; init; }

    /// <summary>可选思考摘要文本（未开启或模型未返回时为空）。</summary>
    public string ThoughtSummary { get; init; } = string.Empty;

    /// <summary>联网搜索去重后的参考来源列表。</summary>
    public IReadOnlyList<GeminiSearchSource> Sources { get; init; } = [];

    /// <summary>上游返回的 token 用量统计；未返回时为 null。</summary>
    public GeminiUsageMetadata? Usage { get; init; }

    /// <summary>本次交互从提交到终态的总耗时。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>本次交互执行的轮询次数。</summary>
    public int PollCount { get; init; }

    /// <summary>上游是否以 <c>incomplete</c>（如触及输出上限截断）状态结束。</summary>
    public bool IsIncomplete { get; init; }
}

/// <summary>Gemini API 返回非成功状态、网络异常或响应无效时的异常。</summary>
public sealed class GeminiApiException : Exception
{
    /// <summary>创建异常。</summary>
    public GeminiApiException(
        string               message,
        int?                 statusCode       = null,
        Exception?           innerException   = null,
        string?              errorCode        = null,
        bool                 isContextExpired = false,
        GeminiUsageMetadata? usage            = null,
        TimeSpan             elapsed          = default,
        string               phase            = "")
        : base(message, innerException)
    {
        StatusCode       = statusCode;
        ErrorCode        = errorCode;
        IsContextExpired = isContextExpired;
        Usage            = usage;
        Elapsed          = elapsed;
        Phase            = phase;
    }

    /// <summary>上游 HTTP 状态码；网络或解析错误时为 null。</summary>
    public int? StatusCode { get; }

    /// <summary>上游错误体中的错误码（如 <c>not_found</c>）；不可用时为 null。</summary>
    public string? ErrorCode { get; }

    /// <summary>是否因续聊携带的 <c>previous_interaction_id</c> 在上游已失效（404）而失败。</summary>
    public bool IsContextExpired { get; }

    /// <summary>交互以失败或取消结束时上游仍可能返回的 token 用量。</summary>
    public GeminiUsageMetadata? Usage { get; }

    /// <summary>失败前已等待的耗时。</summary>
    public TimeSpan Elapsed { get; }

    /// <summary>失败所处的请求阶段（如 <c>create</c>、<c>poll</c>、<c>models</c>）。</summary>
    public string Phase { get; }
}

/// <summary>Gemini 交互请求或轮询超出设定超时上限时抛出的异常。</summary>
public sealed class GeminiApiTimeoutException : Exception
{
    /// <summary>创建超时异常。</summary>
    public GeminiApiTimeoutException(
        string     message,
        string?    interactionId,
        TimeSpan   elapsed,
        int        pollCount,
        string     phase,
        Exception? innerException = null)
        : base(message, innerException)
    {
        InteractionId = interactionId;
        Elapsed       = elapsed;
        PollCount     = pollCount;
        Phase         = phase;
    }

    /// <summary>已提交的交互 ID；提交阶段即超时时为 null。</summary>
    public string? InteractionId { get; }

    /// <summary>触发超时前已等待的耗时。</summary>
    public TimeSpan Elapsed { get; }

    /// <summary>触发超时前已执行的轮询次数。</summary>
    public int PollCount { get; }

    /// <summary>触发超时所处的阶段（<c>create</c> 或 <c>poll</c>）。</summary>
    public string Phase { get; }
}
