using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Chat;
using Sora.Core.Types;
using Sora.Entities.Message;

namespace Shinano.Tests.Plugins.Gemini;

/// <summary>Gemini 对话插件核心契约单元测试：模型能力表、Interactions API 协议构造/解析/轮询/超时取消、服务端会话引用、冷却与回复拼装。</summary>
public sealed class GeminiPluginTests
{
    private static readonly TimeSpan ConversationTimeout = TimeSpan.FromMinutes(30);

    [Fact]
    public void ModelCapabilities_MapsEffortsPerModelFamilyAndFiltersNonChatModels()
    {
        Assert.Equal(["default", "low", "medium", "high", "xhigh"], GeminiModelCapabilities.GetAllowedEfforts("gemini-4-hydrogen"));
        Assert.Equal(["default", "low", "medium", "high", "xhigh"], GeminiModelCapabilities.GetAllowedEfforts("models/gemini-4-neon"));
        Assert.Equal(["default", "low", "medium", "high"], GeminiModelCapabilities.GetAllowedEfforts("gemini-4-carbon"));
        // 3.8 Flash 与 3.1 Pro 不支持 minimal，3.1 Flash-Lite Image 只有 minimal 与 high。
        Assert.Equal(["default", "low", "medium", "high"], GeminiModelCapabilities.GetAllowedEfforts("gemini-3.8-flash"));
        Assert.Equal(["default", "low", "medium", "high"], GeminiModelCapabilities.GetAllowedEfforts("gemini-3.1-pro-preview"));
        Assert.Equal(["default", "minimal", "high"], GeminiModelCapabilities.GetAllowedEfforts("gemini-3.1-flash-lite-image"));
        Assert.Equal(["default", "minimal", "low", "medium", "high"], GeminiModelCapabilities.GetAllowedEfforts("gemini-3.6-flash"));
        Assert.Equal(["default", "minimal", "low", "medium", "high"], GeminiModelCapabilities.GetAllowedEfforts("gemini-3.1-flash-lite"));
        Assert.Equal(["default"], GeminiModelCapabilities.GetAllowedEfforts("gemini-2.5-pro"));
        Assert.Empty(GeminiModelCapabilities.GetAllowedEfforts("gemini-4-hydrogen", thinking: false));
        Assert.Equal(["default", "minimal", "low", "medium", "high", "xhigh"], GeminiModelCapabilities.GetAllowedEfforts("gemini-9-future", thinking: true));

        Assert.Equal("medium", GeminiModelCapabilities.NormalizeEffort("gemini-4-carbon", "xhigh"));
        Assert.Equal("default", GeminiModelCapabilities.NormalizeEffort("gemini-2.5-flash", "high"));
        Assert.Equal(["default", "minimal", "low", "medium", "high", "xhigh"], GeminiModelCapabilities.GetAllowedEfforts("gemma-4-31b-it", thinking: true));
        Assert.True(GeminiModelCapabilities.IsExplicitThinkingLevel("MEDIUM"));
        Assert.False(GeminiModelCapabilities.IsExplicitThinkingLevel("default"));
        Assert.False(GeminiModelCapabilities.IsExplicitThinkingLevel(null));

        Assert.True(GeminiModelCapabilities.IsListedChatModel("gemini-4-hydrogen"));
        Assert.True(GeminiModelCapabilities.IsListedChatModel("gemma-4-31b-it"));
        Assert.False(GeminiModelCapabilities.IsListedChatModel("deep-research-preview-04-2026"));
        Assert.False(GeminiModelCapabilities.IsListedChatModel("antigravity-preview-latest"));
        Assert.False(GeminiModelCapabilities.IsListedChatModel("lyria-3.5"));
        Assert.False(GeminiModelCapabilities.IsListedChatModel("gemini-3.8-flash-tts"));
        Assert.False(GeminiModelCapabilities.IsListedChatModel("gemini-3.5-transcribe"));
    }

    [Fact]
    public void Pricing_MatchesLongestPrefixLongContextTierAndPriceChanges()
    {
        DateOnly today = new(2026, 11, 22);

        // 具体前缀优先于泛化前缀，不依赖规则排列顺序。
        Assert.True(GeminiPricing.TryGetRates("gemini-2.5-flash-lite-preview", 1_000, today, out GeminiPricing.ModelRates flashLite25));
        Assert.Equal(0.10m, flashLite25.InputPerMillion);
        Assert.True(GeminiPricing.TryGetRates("gemini-2.5-flash", 1_000, today, out GeminiPricing.ModelRates flash25));
        Assert.Equal(0.30m, flash25.InputPerMillion);
        Assert.True(GeminiPricing.TryGetRates("gemini-3.1-flash-lite", 1_000, today, out GeminiPricing.ModelRates flashLite31));
        Assert.Equal(0.25m, flashLite31.InputPerMillion);
        Assert.True(GeminiPricing.TryGetRates("gemini-3.6-flash", 1_000, today, out GeminiPricing.ModelRates flash36));
        Assert.Equal(0.75m, flash36.InputPerMillion);
        Assert.Equal(3.75m, flash36.OutputPerMillion);

        // 官方定价页未列出的模型不猜价格。
        Assert.False(GeminiPricing.TryGetRates("gemini-3.0-preview", 1_000, today, out _));

        // 已公布的调价自生效日（含）起使用新单价。
        Assert.True(GeminiPricing.TryGetRates("gemini-4-carbon", 1_000, new DateOnly(2026, 11, 30), out GeminiPricing.ModelRates carbonBefore));
        Assert.Equal(2.00m, carbonBefore.InputPerMillion);
        Assert.True(GeminiPricing.TryGetRates("gemini-4-argon", 1_000, new DateOnly(2026, 12, 1), out GeminiPricing.ModelRates argonAfter));
        Assert.Equal(4.00m, argonAfter.InputPerMillion);
        Assert.Equal(20.00m, argonAfter.OutputPerMillion);
        Assert.True(GeminiPricing.TryGetRates("gemini-3.8-flash", 1_000, new DateOnly(2027, 1, 1), out GeminiPricing.ModelRates flash38After));
        Assert.Equal(1.50m, flash38After.InputPerMillion);

        // 超过 200K 上下文自动切换至长上下文阶梯价。
        Assert.True(GeminiPricing.TryGetRates("gemini-3.1-pro-preview", 200_000, today, out GeminiPricing.ModelRates pro31Standard));
        Assert.Equal(2.00m, pro31Standard.InputPerMillion);
        Assert.True(GeminiPricing.TryGetRates("gemini-3.1-pro-preview", 200_001, today, out GeminiPricing.ModelRates pro31Long));
        Assert.Equal(4.00m, pro31Long.InputPerMillion);
        Assert.Equal(18.00m, pro31Long.OutputPerMillion);
    }

    [Fact]
    public void ApiClient_BuildsInteractionsCreatePayloadWithMultimodalThinkingSearchAndPreviousId()
    {
        GeminiGenerateRequest request = new()
        {
            BaseUrl               = "https://example.invalid",
            ApiKey                = "test-key",
            Model                 = "gemini-4-hydrogen",
            Effort                = "medium",
            SystemPrompt          = "你是简洁助手",
            PreviousInteractionId = "v1_prev_turn",
            Prompt                = "看图",
            Images =
            [
                new GeminiMediaPart
                {
                    MediaType = "image/png",
                    Data      = [1, 2, 3, 4]
                }
            ],
            IncludeThoughts    = true,
            EnableGoogleSearch = true,
            MaxSearchSources   = 3
        };

        JsonObject payload = GeminiApiClient.BuildCreatePayload(request, "gemini-4-hydrogen");

        Assert.Equal("gemini-4-hydrogen", payload["model"]?.GetValue<string>());
        Assert.True(payload["background"]?.GetValue<bool>());
        Assert.True(payload["store"]?.GetValue<bool>());
        Assert.Equal("v1_prev_turn", payload["previous_interaction_id"]?.GetValue<string>());
        Assert.Equal("你是简洁助手", payload["system_instruction"]?.GetValue<string>());
        Assert.Equal("text", payload["input"]?[0]?["type"]?.GetValue<string>());
        Assert.Equal("看图", payload["input"]?[0]?["text"]?.GetValue<string>());
        Assert.Equal("image", payload["input"]?[1]?["type"]?.GetValue<string>());
        Assert.Equal("image/png", payload["input"]?[1]?["mime_type"]?.GetValue<string>());
        Assert.Equal(Convert.ToBase64String([1, 2, 3, 4]), payload["input"]?[1]?["data"]?.GetValue<string>());
        Assert.Equal("medium", payload["generation_config"]?["thinking_level"]?.GetValue<string>());
        Assert.Equal("auto", payload["generation_config"]?["thinking_summaries"]?.GetValue<string>());
        Assert.Equal("google_search", payload["tools"]?[0]?["type"]?.GetValue<string>());

        // 关闭思考摘要时显式传 none。
        GeminiGenerateRequest noSummary = new()
        {
            BaseUrl         = "https://example.invalid",
            ApiKey          = "test-key",
            Model           = "gemini-4-hydrogen",
            Effort          = "high",
            Prompt          = "你好",
            IncludeThoughts = false
        };
        JsonObject noSummaryPayload = GeminiApiClient.BuildCreatePayload(noSummary, "gemini-4-hydrogen");
        Assert.Equal("none", noSummaryPayload["generation_config"]?["thinking_summaries"]?.GetValue<string>());
        Assert.Null(noSummaryPayload["previous_interaction_id"]);
    }

    [Fact]
    public void ApiClient_OmitsGenerationConfigWhenEffortIsDisabled()
    {
        // 模型列表标记 thinking=false 的模型保存为空 effort；即使开启了思考摘要也不发送 generation_config。
        GeminiGenerateRequest request = new()
        {
            BaseUrl         = "https://example.invalid",
            ApiKey          = "test-key",
            Model           = "gemma-test-model",
            Effort          = string.Empty,
            IncludeThoughts = true,
            Prompt          = "你好"
        };

        JsonObject payload = GeminiApiClient.BuildCreatePayload(request, "gemma-test-model");

        Assert.Null(payload["generation_config"]);
    }

    [Fact]
    public void ApiClient_ParsesInteractionsStepsThoughtsSourcesUsageAndTerminalStates()
    {
        const string RESPONSE_JSON = """
            {
              "id": "v1_interaction_01",
              "status": "completed",
              "steps": [
                {
                  "type": "user_input",
                  "content": [{ "type": "text", "text": "用户提问不应混入回答" }]
                },
                {
                  "type": "thought",
                  "signature": "sig-01",
                  "summary": [
                    { "type": "text", "text": "第一步分析" },
                    { "type": "text", "text": "第二步归纳" }
                  ]
                },
                {
                  "type": "google_search_call",
                  "arguments": { "queries": ["测试检索"] }
                },
                {
                  "type": "model_output",
                  "content": [
                    {
                      "type": "text",
                      "text": "最终回答内容",
                      "annotations": [
                        { "type": "url_citation", "url": "https://docs.example.com/a", "title": "文档 A" },
                        { "type": "url_citation", "url": "https://docs.example.com/a", "title": "重复文档 A" },
                        { "type": "url_citation", "url": "https://vertexaisearch.cloud.google.com/grounding-api-redirect/xyz", "title": "news.example.org" },
                        { "type": "url_citation", "url": "https://blog.example.net/c", "title": "博客 C" }
                      ]
                    }
                  ]
                }
              ],
              "usage": {
                "total_input_tokens": 1000,
                "total_cached_tokens": 400,
                "total_output_tokens": 300,
                "total_thought_tokens": 200,
                "total_tokens": 1500
              }
            }
            """;

        TimeSpan elapsed = TimeSpan.FromSeconds(10);
        GeminiGenerateResponse parsed = GeminiApiClient.ParseInteractionResponse(
            RESPONSE_JSON,
            expectedInteractionId: "v1_fallback",
            maxSearchSources: 2,
            elapsed,
            pollCount: 3);

        Assert.Equal("v1_interaction_01", parsed.InteractionId);
        Assert.False(parsed.IsIncomplete);
        Assert.Equal(3, parsed.PollCount);
        Assert.Equal("最终回答内容", parsed.AnswerText);
        Assert.Equal("第一步分析\n\n第二步归纳", parsed.ThoughtSummary);
        Assert.Equal(2, parsed.Sources.Count);
        Assert.Equal("docs.example.com", parsed.Sources[0].Domain);
        Assert.Equal("news.example.org", parsed.Sources[1].Domain);

        Assert.NotNull(parsed.Usage);
        Assert.Equal(1000, parsed.Usage.PromptTokens);
        Assert.Equal(400, parsed.Usage.CachedTokens);
        Assert.Equal(300, parsed.Usage.CandidatesTokens);
        Assert.Equal(200, parsed.Usage.ThoughtsTokens);
        Assert.Equal(1500, parsed.Usage.TotalTokens);
        Assert.Equal(500, parsed.Usage.OutputTokens);
        Assert.Equal(50.0, parsed.Usage.TokensPerSecond(elapsed), 1);

        // gemini-4-hydrogen: 未缓存输入 600 * 1.5 + 缓存输入 400 * 0.075 + 输出(含思考) 500 * 7.5 = 4680 / 1,000,000 = $0.00468
        DateOnly billingDate = new(2026, 11, 22);
        decimal cost = GeminiPricing.EstimateCostUsd("gemini-4-hydrogen", parsed.Usage, billingDate);
        Assert.Equal(0.00468m, cost);
        Assert.Equal(0m, GeminiPricing.EstimateCostUsd("unknown-custom-model", parsed.Usage, billingDate));
        Assert.Equal("输入 1000（缓存 400） / 输出 300 / 思考 200 / 总计 1500 tokens，速度 50.0 tok/s，费用 $0.0047", parsed.Usage.FormatSummary(elapsed, cost));

        // incomplete 状态保留截断前正文并标记 IsIncomplete。
        const string INCOMPLETE_JSON = """
            {
              "id": "v1_inc",
              "status": "incomplete",
              "steps": [{ "type": "model_output", "content": [{ "type": "text", "text": "截断正文" }] }],
              "usage": { "total_input_tokens": 100, "total_output_tokens": 50, "total_tokens": 150 }
            }
            """;
        GeminiGenerateResponse incomplete = GeminiApiClient.ParseInteractionResponse(INCOMPLETE_JSON, "v1_inc", maxSearchSources: 5);
        Assert.True(incomplete.IsIncomplete);
        Assert.Equal("截断正文", incomplete.AnswerText);
        Assert.Equal(150, incomplete.Usage?.TotalTokens);

        // failed 状态抛出异常但携带已消费 usage。
        const string FAILED_JSON = """
            {
              "id": "v1_fail",
              "status": "failed",
              "error": { "code": "internal", "message": "上游推理中断" },
              "usage": { "total_input_tokens": 50, "total_thought_tokens": 100, "total_tokens": 150 }
            }
            """;
        GeminiApiException failed = Assert.Throws<GeminiApiException>(() => GeminiApiClient.ParseInteractionResponse(FAILED_JSON, "v1_fail", 5));
        Assert.Contains("上游推理中断", failed.Message);
        Assert.Equal("internal", failed.ErrorCode);
        Assert.Equal(150, failed.Usage?.TotalTokens);
    }

    [Fact]
    public async Task ApiClient_PollsBackgroundInteractionWithProgressiveIntervalTransientToleranceAndRateLimitBackoff()
    {
        FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        List<TimeSpan> recordedDelays = [];
        int pollAttempt = 0;

        using GeminiApiClient client = new(
            NullLogger<GeminiApiClient>.Instance,
            time,
            handlerFactory: _ => new StubHttpMessageHandler(request =>
            {
                if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1beta/interactions")
                {
                    return JsonResponse(HttpStatusCode.OK, """{"id":"v1_job_1","status":"in_progress"}""");
                }

                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/v1beta/interactions/v1_job_1", request.RequestUri?.AbsolutePath);
                pollAttempt++;
                return pollAttempt switch
                {
                    1 => JsonResponse(HttpStatusCode.OK, """{"id":"v1_job_1","status":"in_progress"}"""),
                    2 => JsonResponse(HttpStatusCode.ServiceUnavailable, """{"error":{"message":"backend busy"}}"""),
                    3 => JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"message":"rate limit"}}"""),
                    4 => JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"message":"rate limit"}}"""),
                    5 => JsonResponse(HttpStatusCode.OK, """{"id":"v1_job_1","status":"in_progress"}"""),
                    6 => JsonResponse(HttpStatusCode.OK, """{"id":"v1_job_1","status":"in_progress"}"""),
                    _ => JsonResponse(
                        HttpStatusCode.OK,
                        """
                        {
                          "id": "v1_job_1",
                          "status": "completed",
                          "steps": [{ "type": "model_output", "content": [{ "type": "text", "text": "完成回答" }] }],
                          "usage": { "total_input_tokens": 10, "total_output_tokens": 20, "total_tokens": 30 }
                        }
                        """)
                };
            }),
            delayAsync: (delay, _) =>
            {
                recordedDelays.Add(delay);
                time.Advance(delay);
                return Task.CompletedTask;
            });

        GeminiGenerateResponse response = await client.GenerateAsync(
            new GeminiGenerateRequest
            {
                BaseUrl        = "https://api.example.test",
                ApiKey         = "secret-token",
                Model          = "gemini-4-hydrogen",
                Effort         = "high",
                Prompt         = "测试轮询",
                TimeoutSeconds = 120
            },
            CancellationToken.None);

        Assert.Equal("v1_job_1", response.InteractionId);
        Assert.Equal("完成回答", response.AnswerText);
        Assert.Equal(7, response.PollCount);
        // 前 15 秒为 2s，遇到两次 429 分别退避 5s、10s，15 秒后恒定维持 5s 不拉长到 10s。
        Assert.Equal(
            [
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5)
            ],
            recordedDelays);
    }

    [Fact]
    public async Task ApiClient_CancelsBackgroundInteractionWhenTotalTimeoutExpires()
    {
        FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        int cancelCalls = 0;

        using GeminiApiClient client = new(
            NullLogger<GeminiApiClient>.Instance,
            time,
            handlerFactory: _ => new StubHttpMessageHandler(request =>
            {
                if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1beta/interactions")
                    return JsonResponse(HttpStatusCode.OK, """{"id":"v1_slow_job","status":"in_progress"}""");

                if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1beta/interactions/v1_slow_job/cancel")
                {
                    cancelCalls++;
                    return JsonResponse(HttpStatusCode.OK, """{"id":"v1_slow_job","status":"cancelled"}""");
                }

                return JsonResponse(HttpStatusCode.OK, """{"id":"v1_slow_job","status":"in_progress"}""");
            }),
            delayAsync: (delay, _) =>
            {
                time.Advance(delay);
                return Task.CompletedTask;
            });

        GeminiApiTimeoutException timeout = await Assert.ThrowsAsync<GeminiApiTimeoutException>(() =>
            client.GenerateAsync(
                new GeminiGenerateRequest
                {
                    BaseUrl        = "https://api.example.test",
                    ApiKey         = "secret-token",
                    Model          = "gemini-4-hydrogen",
                    Prompt         = "超时测试",
                    TimeoutSeconds = 10
                },
                CancellationToken.None));

        Assert.Equal("v1_slow_job", timeout.InteractionId);
        Assert.Equal("poll", timeout.Phase);
        Assert.Equal(1, cancelCalls);
    }

    [Fact]
    public async Task ApiClient_DistinguishesContextExpired404FromModelNotFoundAndFormatsInnerExceptions()
    {
        // 续聊携带 previous_interaction_id 且 404 非模型错误 -> 标记 IsContextExpired。
        using GeminiApiClient expiredClient = new(
            NullLogger<GeminiApiClient>.Instance,
            handlerFactory: _ => new StubHttpMessageHandler(_ =>
                JsonResponse(HttpStatusCode.NotFound, """{"error":{"message":"Requested entity was not found.","code":"not_found"}}""")));

        GeminiApiException expired = await Assert.ThrowsAsync<GeminiApiException>(() =>
            expiredClient.GenerateAsync(
                new GeminiGenerateRequest
                {
                    BaseUrl               = "https://api.example.test",
                    ApiKey                = "secret-token",
                    Model                 = "gemini-4-hydrogen",
                    PreviousInteractionId = "v1_expired_id",
                    Prompt                = "继续聊"
                },
                CancellationToken.None));

        Assert.True(expired.IsContextExpired);
        Assert.Equal(404, expired.StatusCode);
        Assert.Equal("not_found", expired.ErrorCode);

        // 模型不存在返回的 404 不应误判为上下文失效。
        using GeminiApiClient missingModelClient = new(
            NullLogger<GeminiApiClient>.Instance,
            handlerFactory: _ => new StubHttpMessageHandler(_ =>
                JsonResponse(
                    HttpStatusCode.NotFound,
                    """{"error":{"message":"This model models/gemini-2.5-flash is no longer available to new users.","code":"not_found"}}""")));

        GeminiApiException modelError = await Assert.ThrowsAsync<GeminiApiException>(() =>
            missingModelClient.GenerateAsync(
                new GeminiGenerateRequest
                {
                    BaseUrl               = "https://api.example.test",
                    ApiKey                = "secret-token",
                    Model                 = "gemini-2.5-flash",
                    PreviousInteractionId = "v1_valid_id",
                    Prompt                = "继续聊"
                },
                CancellationToken.None));

        Assert.False(modelError.IsContextExpired);

        // 网络异常保留完整 InnerException 链与阶段信息。
        using GeminiApiClient brokenClient = new(
            NullLogger<GeminiApiClient>.Instance,
            handlerFactory: _ => new StubHttpMessageHandler(_ =>
                throw new HttpRequestException(
                    HttpRequestError.ResponseEnded,
                    "An error occurred while sending the request.",
                    new IOException("The response ended prematurely.", new SocketException((int)SocketError.ConnectionReset)))));

        GeminiApiException networkError = await Assert.ThrowsAsync<GeminiApiException>(() =>
            brokenClient.GenerateAsync(
                new GeminiGenerateRequest
                {
                    BaseUrl = "https://api.example.test",
                    ApiKey  = "secret-token",
                    Model   = "gemini-4-hydrogen",
                    Prompt  = "断连测试"
                },
                CancellationToken.None));

        Assert.Equal("create", networkError.Phase);
        Assert.Contains("HttpRequestException(ResponseEnded)", networkError.Message);
        Assert.Contains("The response ended prematurely.", networkError.Message);
        Assert.Contains("SocketException(ConnectionReset)", networkError.Message);
    }

    [Fact]
    public async Task ApiClient_ListModelsFiltersChatModelsAndUsesHeaderKey()
    {
        string? capturedHeader = null;
        string? capturedUrl = null;
        using GeminiApiClient client = new(
            NullLogger<GeminiApiClient>.Instance,
            handlerFactory: _ => new StubHttpMessageHandler(request =>
            {
                capturedUrl = request.RequestUri?.ToString();
                capturedHeader = request.Headers.TryGetValues("x-goog-api-key", out IEnumerable<string>? values)
                    ? string.Join(",", values)
                    : null;
                return JsonResponse(
                    HttpStatusCode.OK,
                    """
                    {
                      "models": [
                        {
                          "name": "models/gemini-4-hydrogen",
                          "displayName": "Gemini 4 Hydrogen",
                          "thinking": true,
                          "supportedGenerationMethods": ["generateContent", "countTokens"]
                        },
                        {
                          "name": "models/deep-research-preview-04-2026",
                          "displayName": "Deep Research Agent",
                          "thinking": true,
                          "supportedGenerationMethods": ["generateContent"]
                        },
                        {
                          "name": "models/gemini-3.8-flash-tts",
                          "displayName": "TTS",
                          "supportedGenerationMethods": ["generateContent"]
                        },
                        {
                          "name": "models/lyria-3.5",
                          "displayName": "Lyria",
                          "supportedGenerationMethods": ["generateContent"]
                        },
                        {
                          "name": "models/text-embedding-004",
                          "displayName": "Embedding",
                          "supportedGenerationMethods": ["embedContent"]
                        }
                      ]
                    }
                    """);
            }));

        IReadOnlyList<GeminiModelInfo> models = await client.ListModelsAsync(
            "https://api.example.test/v1beta/",
            string.Empty,
            "secret-token",
            CancellationToken.None);

        Assert.Equal("secret-token", capturedHeader);
        Assert.DoesNotContain("secret-token", capturedUrl ?? string.Empty);
        Assert.Single(models);
        Assert.Equal("gemini-4-hydrogen", models[0].Id);
        Assert.Contains("xhigh", models[0].AllowedEfforts);
    }

    [Fact]
    public void ConversationStore_TracksInteractionIdHandlesClearMidFlightAndInvalidatesExpiredContext()
    {
        GeminiConversationStore store = new(new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z")));
        GroupId groupA = 10001;
        UserId user1 = 20001;
        UserId user2 = 20002;

        // 群内个人会话发言者 A 第 1 轮
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, groupA, user1, maxTurns: 2, ConversationTimeout, out GeminiTurnLease turn1));
        Assert.Equal(1, turn1.TurnNumber);
        Assert.Null(turn1.PreviousInteractionId);
        // 并发请求被拒绝
        Assert.False(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, groupA, user1, maxTurns: 2, ConversationTimeout, out _));
        // 同群不同发言者 B 互不干扰
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, groupA, user2, maxTurns: 2, ConversationTimeout, out GeminiTurnLease otherUser));
        store.AbortTurn(otherUser);

        store.CommitTurn(turn1, "v1_turn_1", turnTotalTokens: 1_200);
        Assert.Equal(1, store.GetCompletedTurns(GeminiSessionKind.GroupPersonal, groupA, user1));
        Assert.Equal("v1_turn_1", store.GetLastInteractionId(GeminiSessionKind.GroupPersonal, groupA, user1));
        Assert.Equal(1_200, store.GetCumulativeTotalTokens(GeminiSessionKind.GroupPersonal, groupA, user1));

        // 普通失败不破坏已有引用、轮数与累计 token
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, groupA, user1, maxTurns: 2, ConversationTimeout, out GeminiTurnLease failed));
        Assert.Equal("v1_turn_1", failed.PreviousInteractionId);
        Assert.Equal(1_200, failed.PreviousTotalTokens);
        store.AbortTurn(failed);
        Assert.Equal(1, store.GetCompletedTurns(GeminiSessionKind.GroupPersonal, groupA, user1));
        Assert.Equal("v1_turn_1", store.GetLastInteractionId(GeminiSessionKind.GroupPersonal, groupA, user1));
        Assert.Equal(1_200, store.GetCumulativeTotalTokens(GeminiSessionKind.GroupPersonal, groupA, user1));

        // 上游上下文失效（404）清除本地引用并重置轮数与累计 token
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, groupA, user1, maxTurns: 2, ConversationTimeout, out GeminiTurnLease expired));
        store.AbortTurn(expired, invalidateContext: true);
        Assert.Equal(0, store.GetCompletedTurns(GeminiSessionKind.GroupPersonal, groupA, user1));
        Assert.Null(store.GetLastInteractionId(GeminiSessionKind.GroupPersonal, groupA, user1));
        Assert.Equal(0, store.GetCumulativeTotalTokens(GeminiSessionKind.GroupPersonal, groupA, user1));

        // 重新走完 2 轮上限：第 2 轮继承第 1 轮累计 token，提交达上限后会话随即释放
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, groupA, user1, maxTurns: 2, ConversationTimeout, out GeminiTurnLease fresh1));
        Assert.Equal(1, fresh1.TurnNumber);
        Assert.Null(fresh1.PreviousInteractionId);
        Assert.Equal(0, fresh1.PreviousTotalTokens);
        store.CommitTurn(fresh1, "v1_fresh_1", turnTotalTokens: 3_500);

        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, groupA, user1, maxTurns: 2, ConversationTimeout, out GeminiTurnLease fresh2));
        Assert.Equal(2, fresh2.TurnNumber);
        Assert.Equal("v1_fresh_1", fresh2.PreviousInteractionId);
        Assert.Equal(3_500, fresh2.PreviousTotalTokens);
        store.CommitTurn(fresh2, "v1_fresh_2", turnTotalTokens: 4_500);
        Assert.Equal(0, store.GetCompletedTurns(GeminiSessionKind.GroupPersonal, groupA, user1));
        Assert.Null(store.GetLastInteractionId(GeminiSessionKind.GroupPersonal, groupA, user1));
        Assert.Equal(0, store.GetCumulativeTotalTokens(GeminiSessionKind.GroupPersonal, groupA, user1));

        // 执行中途收到 #新对话 清空时，完成提交不会把旧上下文与累计 token 回写进来
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, groupA, user1, maxTurns: 4, ConversationTimeout, out GeminiTurnLease inFlight));
        store.Clear(GeminiSessionKind.GroupPersonal, groupA, user1);
        store.CommitTurn(inFlight, "v1_stale_after_clear", turnTotalTokens: 999);
        Assert.Equal(0, store.GetCompletedTurns(GeminiSessionKind.GroupPersonal, groupA, user1));
        Assert.Null(store.GetLastInteractionId(GeminiSessionKind.GroupPersonal, groupA, user1));
        Assert.Equal(0, store.GetCumulativeTotalTokens(GeminiSessionKind.GroupPersonal, groupA, user1));
    }

    [Fact]
    public void ConversationStore_ExpiresIdleSessionsAndRefreshesOnEachReply()
    {
        FakeTimeProvider time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        GeminiConversationStore store = new(time);
        GroupId group = 10002;
        UserId user = 20003;

        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, group, user, maxTurns: 8, ConversationTimeout, out GeminiTurnLease turn1));
        store.CommitTurn(turn1, "v1_idle_1", turnTotalTokens: 2_000);

        // 闲置 29 分钟后继续提问仍带引用与累计 token，成功回复后累加并重新计时
        time.Advance(TimeSpan.FromMinutes(29));
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, group, user, maxTurns: 8, ConversationTimeout, out GeminiTurnLease turn2));
        Assert.Equal(2, turn2.TurnNumber);
        Assert.Equal("v1_idle_1", turn2.PreviousInteractionId);
        Assert.Equal(2_000, turn2.PreviousTotalTokens);
        store.CommitTurn(turn2, "v1_idle_2", turnTotalTokens: 3_000);
        Assert.Equal(5_000, store.GetCumulativeTotalTokens(GeminiSessionKind.GroupPersonal, group, user));

        time.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(0, store.PurgeExpired(ConversationTimeout));
        Assert.Equal(2, store.GetCompletedTurns(GeminiSessionKind.GroupPersonal, group, user));

        // 自上一次回复起闲置满 30 分钟：下一次提问重置上下文与累计 token，后台清理也会释放该会话
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupPersonal, group, user, maxTurns: 8, ConversationTimeout, out GeminiTurnLease expired));
        Assert.True(expired.ResetPrevious);
        Assert.Equal(1, expired.TurnNumber);
        Assert.Null(expired.PreviousInteractionId);
        Assert.Equal(0, expired.PreviousTotalTokens);
        // 生成中的会话不被后台清理
        Assert.Equal(0, store.PurgeExpired(ConversationTimeout));
        store.AbortTurn(expired);
        Assert.Equal(1, store.PurgeExpired(ConversationTimeout));
        Assert.Equal(0, store.GetCompletedTurns(GeminiSessionKind.GroupPersonal, group, user));
    }

    [Fact]
    public void CooldownTracker_StartsAfterReplyIsGlobalPerUserAndReleasesOnFailure()
    {
        FakeTimeProvider time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        GeminiCooldownTracker tracker = new(time);
        UserId user = 40001;
        TimeSpan window = TimeSpan.FromSeconds(30);

        Assert.Equal(CooldownResult.Acquired, tracker.TryAcquire(user, window, out CooldownTicket generating, out _));
        // 生成中时其他会话的触发被拒绝，避免同时发起多个请求绕过冷却
        Assert.Equal(CooldownResult.Busy, tracker.TryAcquire(user, window, out _, out _));

        // 生成耗时 60 秒，冷却从回复发出后才开始计时
        time.Advance(TimeSpan.FromSeconds(60));
        tracker.Complete(generating);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(CooldownResult.CoolingDown, tracker.TryAcquire(user, window, out _, out int remaining));
        Assert.Equal(20, remaining);

        // 冷却内重试不重置计时，再过 20 秒（共 30 秒）恢复可用
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(CooldownResult.Acquired, tracker.TryAcquire(user, window, out CooldownTicket failing, out _));

        // 调用失败释放占用且不开始冷却，可立即再次尝试
        tracker.Release(failing);
        Assert.Equal(CooldownResult.Acquired, tracker.TryAcquire(user, window, out CooldownTicket next, out _));
        tracker.Release(next);

        // 冷却为 0 时不限制，也不占用
        Assert.Equal(CooldownResult.Acquired, tracker.TryAcquire(user, TimeSpan.Zero, out CooldownTicket unlimited, out _));
        Assert.False(unlimited.Active);
        Assert.Equal(CooldownResult.Acquired, tracker.TryAcquire(user, TimeSpan.Zero, out _, out _));
    }

    [Fact]
    public void InputReader_ConvertsUnsupportedImageFormatsToPng()
    {
        // 1×1 透明 GIF：Gemini 不接受 GIF，取首帧转为 PNG。
        byte[] gif = Convert.FromHexString("47494638396101000100800000FFFFFF00000021F90401000000002C00000000010001000002024401003B");
        GeminiMediaPart? converted = GeminiInputReader.ToSupportedImage(gif, "image/gif");
        Assert.NotNull(converted);
        Assert.Equal("image/png", converted.MediaType);
        Assert.Equal(Convert.FromHexString("89504E470D0A1A0A"), converted.Data[..8]);

        // 支持的格式按内容识别并原样返回，不信任响应头。
        GeminiMediaPart? png = GeminiInputReader.ToSupportedImage(converted.Data, "application/octet-stream");
        Assert.Equal("image/png", png?.MediaType);
        Assert.Same(converted.Data, png?.Data);

        // SkiaSharp 无法识别时只信任声明为 HEIC/HEIF 的内容，其余无法识别的内容拒绝。
        byte[] unknown = [1, 2, 3, 4];
        Assert.Equal("image/heic", GeminiInputReader.ToSupportedImage(unknown, "image/HEIC")?.MediaType);
        Assert.Null(GeminiInputReader.ToSupportedImage(unknown, "image/gif"));
    }

    [Fact]
    public void ReplyFormatterAndPrefixMatching_FollowDesignContract()
    {
        GeminiTriggerMatch? parsedPrompt = GeminiTriggerParser.TryParse(new MessageBody("# 你好"), isGroup: true, selfId: 90001, "#");
        Assert.NotNull(parsedPrompt);
        Assert.Equal(GeminiSessionKind.GroupShared, parsedPrompt.SessionKind);
        Assert.Equal("你好", parsedPrompt.AfterPrefix);

        GeminiTriggerMatch? parsedReset = GeminiTriggerParser.TryParse(new MessageBody("#reset"), isGroup: true, selfId: 90001, "#");
        Assert.NotNull(parsedReset);
        Assert.True(parsedReset.IsResetCommand);
        Assert.True(GeminiTriggerParser.IsResetCommand("新对话"));
        Assert.False(GeminiTriggerParser.IsResetCommand("新对话 帮我写代码"));

        GeminiGenerateResponse response = new()
        {
            InteractionId  = "v1_fmt",
            AnswerText     = "答案正文",
            ThoughtSummary = "思考一步\n思考二步",
            Sources        = [new GeminiSearchSource { Title = "示例站点", Domain = "example.com" }]
        };

        string markdownWithAll = GeminiReplyFormatter.BuildMarkdown(response, includeThoughts: true, enableGoogleSearch: true);
        Assert.Contains("> **思考摘要**", markdownWithAll);
        Assert.Contains("### 参考来源", markdownWithAll);
        Assert.Contains("示例站点（example.com）", markdownWithAll);

        string markdownMinimal = GeminiReplyFormatter.BuildMarkdown(response, includeThoughts: false, enableGoogleSearch: false);
        Assert.Equal("答案正文", markdownMinimal);

        Assert.Equal("gemini-4-hydrogen · medium", GeminiReplyFormatter.BuildFooterLeft("gemini-4-hydrogen", "medium"));
        Assert.Equal("gemini-2.5-pro", GeminiReplyFormatter.BuildFooterLeft("gemini-2.5-pro", "default"));
        Assert.Equal("[1/2]", GeminiReplyFormatter.BuildFooterRight(1, 2));
        Assert.Equal("[500 tokens] [1/2]", GeminiReplyFormatter.BuildFooterRight(1, 2, tokensPerSecond: 0, conversationTotalTokens: 500));
        Assert.Equal("[143.5 t/s|1K tokens] [1/2]", GeminiReplyFormatter.BuildFooterRight(1, 2, tokensPerSecond: 143.52, conversationTotalTokens: 1_000));
        Assert.Equal("[143.5 t/s|55.5K tokens] [1/2]", GeminiReplyFormatter.BuildFooterRight(1, 2, tokensPerSecond: 143.5, conversationTotalTokens: 55_544));
        Assert.Equal("[99.9 t/s|999.9K tokens] [1/2]", GeminiReplyFormatter.BuildFooterRight(1, 2, tokensPerSecond: 99.9, conversationTotalTokens: 999_949));
        Assert.Equal("[120.0 t/s|1M tokens] [1/2]", GeminiReplyFormatter.BuildFooterRight(1, 2, tokensPerSecond: 120.0, conversationTotalTokens: 999_950));
        Assert.Equal("[88.4 t/s|1.3M tokens] [2/8]", GeminiReplyFormatter.BuildFooterRight(2, 8, tokensPerSecond: 88.4, conversationTotalTokens: 1_250_000));
        Assert.Equal(
            1_500,
            GeminiReplyFormatter.ResolveTurnTotalTokens(
                new GeminiUsageMetadata
                {
                    PromptTokens     = 1_000,
                    CandidatesTokens = 300,
                    ThoughtsTokens   = 200
                }));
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
}
