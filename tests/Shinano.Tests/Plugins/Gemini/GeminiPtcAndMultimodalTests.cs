using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Chat;
using Shinano.Plugin.Gemini.Media;
using Shinano.Plugin.Gemini.Persistence;
using Shinano.Plugin.Gemini.Sandbox;
using SilkCodec.NET;
using Sora.Core.Types;
using Sora.Entities.Interfaces;

namespace Shinano.Tests.Plugins.Gemini;

/// <summary>
/// Gemini PTC 沙箱、原生多模态（Files API + SILK v3 解码）、独立媒体拉取隔离、
/// GPT-SoVITS 契约、网络策略校验以及真实 C# P/Invoke <c>nanocell-ffi</c> 集成测试。
/// </summary>
public sealed class GeminiPtcAndMultimodalTests
{
    private const long GROUP_A = 500101;
    private const long GROUP_B = 500102;
    private const long USER_A  = 100101;
    private const long USER_B  = 100102;

    [Fact]
    public void SilkDecoder_EncodesTencentSilkAndDecodesBackToValidWav()
    {
        // 生成 200ms 24kHz 正弦波 PCM（s16le 单声道）并用腾讯 SILK v3 编码
        const int SAMPLE_RATE = 24000;
        const int SAMPLE_COUNT = SAMPLE_RATE / 5;
        short[] pcm = new short[SAMPLE_COUNT];
        for (int i = 0; i < SAMPLE_COUNT; i++)
            pcm[i] = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / SAMPLE_RATE) * 12000);

        SilkEncoder encoder = new(
            new SilkEncoderOptions
            {
                SampleRate = SAMPLE_RATE,
                BitRate    = 24000,
                Tencent    = true
            });
        byte[] silk = encoder.Encode(pcm);

        Assert.True(GeminiSilkDecoder.IsSilkAudio(silk));
        Assert.Equal(0x02, silk[0]);

        GeminiMediaPart? normalized = GeminiSilkDecoder.NormalizeIncomingAudio(silk, "audio/silk", "clip.silk");
        Assert.NotNull(normalized);
        Assert.Equal(GeminiMediaKind.Audio, normalized.Kind);
        Assert.Equal("audio/wav", normalized.MediaType);
        Assert.Equal("clip.wav", normalized.DisplayName);
        Assert.True(normalized.Data.Length > 44);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(normalized.Data, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(normalized.Data, 8, 4));
    }

    [Fact]
    public void SilkDecoder_ClassifiesNativeMediaAndRejectsNonNativeArchives()
    {
        byte[] pdf = "%PDF-1.7\n1 0 obj\n<<>>\nendobj\n"u8.ToArray();
        GeminiMediaPart? pdfPart = GeminiSilkDecoder.TryNormalizeNativeMedia(pdf, "application/pdf", "spec.pdf");
        Assert.NotNull(pdfPart);
        Assert.Equal(GeminiMediaKind.Document, pdfPart.Kind);
        Assert.Equal("application/pdf", pdfPart.MediaType);

        byte[] mp4 = [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2'];
        GeminiMediaPart? mp4Part = GeminiSilkDecoder.TryNormalizeNativeMedia(mp4, null, "demo.mp4");
        Assert.NotNull(mp4Part);
        Assert.Equal(GeminiMediaKind.Video, mp4Part.Kind);
        Assert.Equal("video/mp4", mp4Part.MediaType);

        byte[] zip = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00];
        Assert.Null(GeminiSilkDecoder.TryNormalizeNativeMedia(zip, "application/zip", "archive.zip"));
    }

    [Fact]
    public async Task FilesClient_UploadsResumablePollsActiveDeduplicatesAndDeletesOnDispose()
    {
        FakeTimeProvider time = new(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        List<string> requests = [];
        int pollCount = 0;

        using StubHttpMessageHandler handler = new(request =>
        {
            string entry = $"{request.Method} {request.RequestUri?.AbsolutePath}";
            requests.Add(entry);

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/upload/v1beta/files")
            {
                Assert.True(request.Headers.Contains("x-goog-api-key"));
                HttpResponseMessage startResp = new(HttpStatusCode.OK);
                startResp.Headers.TryAddWithoutValidation("X-Goog-Upload-URL", "https://example.test/upload/session/1");
                return Task.FromResult(startResp);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/upload/session/1")
            {
                return Task.FromResult(JsonResponse(
                    """{"file":{"name":"files/test123","uri":"https://example.test/v1beta/files/test123","state":"PROCESSING"}}"""));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1beta/files/test123")
            {
                pollCount++;
                string state = pollCount >= 2 ? "ACTIVE" : "PROCESSING";
                return Task.FromResult(JsonResponse(
                    $$"""{"name":"files/test123","uri":"https://example.test/v1beta/files/test123","state":"{{state}}"}"""));
            }

            if (request.Method == HttpMethod.Delete && request.RequestUri?.AbsolutePath == "/v1beta/files/test123")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using GeminiFilesClient filesClient = new(
            NullLogger<GeminiFilesClient>.Instance,
            time,
            _ => handler,
            (_, _) => Task.CompletedTask);

        GeminiSessionKey sessionKey = GeminiSessionKey.Normalize(GeminiSessionKind.GroupShared, GROUP_A, default);
        GeminiMediaPart audio = new()
        {
            Kind        = GeminiMediaKind.Audio,
            MediaType   = "audio/wav",
            Data        = [1, 2, 3, 4, 5, 6],
            DisplayName = "voice.wav"
        };

        // 首次上传：start -> upload -> poll(PROCESSING) -> poll(ACTIVE)
        GeminiMediaPart? first = await filesClient.UploadOrFallbackAsync(
            sessionKey,
            "https://example.test",
            string.Empty,
            "test-api-key",
            audio,
            TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.Equal("https://example.test/v1beta/files/test123", first.FileUri);
        Assert.Empty(first.Data);
        Assert.Equal(4, requests.Count);

        // 同会话同内容二次上传应命中 SHA-256 缓存，不发任何新请求
        GeminiMediaPart? second = await filesClient.UploadOrFallbackAsync(
            sessionKey,
            "https://example.test",
            string.Empty,
            "test-api-key",
            audio,
            TestContext.Current.CancellationToken);
        Assert.NotNull(second);
        Assert.Equal(first.FileUri, second.FileUri);
        Assert.Equal(4, requests.Count);

        // 会话销毁触发 DELETE /v1beta/files/test123
        await filesClient.DeleteSessionFilesAsync(sessionKey);
        Assert.Contains("DELETE /v1beta/files/test123", requests);
    }

    [Fact]
    public async Task FilesClient_FallsBackToInlineWhenUploadFailsForSmallMedia()
    {
        using StubHttpMessageHandler handler = new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        using GeminiFilesClient filesClient = new(
            NullLogger<GeminiFilesClient>.Instance,
            TimeProvider.System,
            _ => handler,
            (_, _) => Task.CompletedTask);

        GeminiSessionKey sessionKey = GeminiSessionKey.Normalize(GeminiSessionKind.Private, default, USER_A);
        GeminiMediaPart small = new()
        {
            Kind      = GeminiMediaKind.Image,
            MediaType = "image/png",
            Data      = [0x89, 0x50, 0x4E, 0x47]
        };

        GeminiMediaPart? result = await filesClient.UploadOrFallbackAsync(
            sessionKey,
            "https://example.test",
            string.Empty,
            "test-key",
            small,
            TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Null(result.FileUri);
        Assert.Equal(small.Data, result.Data);
    }

    [Fact]
    public void ApiClient_BuildCreatePayload_EmitsUriForFilesApiMediaAndInlineForFallback()
    {
        GeminiGenerateRequest req = new()
        {
            BaseUrl = "https://example.test",
            ApiKey  = "k",
            Model   = "gemini-4-hydrogen",
            Prompt  = "听听这段语音",
            Media =
            [
                new GeminiMediaPart
                {
                    Kind      = GeminiMediaKind.Audio,
                    MediaType = "audio/wav",
                    FileUri   = "https://example.test/v1beta/files/a1"
                },
                new GeminiMediaPart
                {
                    Kind      = GeminiMediaKind.Document,
                    MediaType = "application/pdf",
                    Data      = "%PDF-1.7"u8.ToArray()
                }
            ]
        };

        JsonObject payload = GeminiApiClient.BuildCreatePayload(req, "gemini-4-hydrogen");
        JsonArray input = payload["input"]!.AsArray(); // SAFE: BuildCreatePayload 必然写入 input 数组。
        Assert.Equal(3, input.Count);

        JsonObject audioNode = input[1]!.AsObject(); // SAFE: 第 2 项为音频对象。
        Assert.Equal("audio", audioNode["type"]!.GetValue<string>());
        Assert.Equal("audio/wav", audioNode["mime_type"]!.GetValue<string>());
        Assert.Equal("https://example.test/v1beta/files/a1", audioNode["uri"]!.GetValue<string>());
        Assert.False(audioNode.ContainsKey("data"));

        JsonObject docNode = input[2]!.AsObject(); // SAFE: 第 3 项为文档对象。
        Assert.Equal("document", docNode["type"]!.GetValue<string>());
        Assert.Equal("application/pdf", docNode["mime_type"]!.GetValue<string>());
        Assert.True(docNode.ContainsKey("data"));
    }

    [Fact]
    public void ConversationStore_FiresSessionDisposedOnClearMaxTurnsAndPurge()
    {
        FakeTimeProvider time = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        GeminiConversationStore store = new(time);
        List<GeminiSessionKey> disposed = [];
        store.SessionDisposed += key => disposed.Add(key);

        // 1. 达到最大轮数触发销毁
        Assert.True(store.TryBeginTurn(GeminiSessionKind.Private, default, USER_A, maxTurns: 1, TimeSpan.FromMinutes(30), out GeminiTurnLease lease1));
        store.CommitTurn(lease1, "inter-1");
        Assert.Single(disposed);
        Assert.Equal(GeminiSessionKey.Normalize(GeminiSessionKind.Private, default, USER_A), disposed[0]);

        // 2. 闲置超时清理触发销毁
        Assert.True(store.TryBeginTurn(GeminiSessionKind.GroupShared, GROUP_A, USER_A, maxTurns: 5, TimeSpan.FromMinutes(10), out GeminiTurnLease lease2));
        store.CommitTurn(lease2, "inter-2");
        time.Advance(TimeSpan.FromMinutes(15));
        int purged = store.PurgeExpired(TimeSpan.FromMinutes(10));
        Assert.Equal(1, purged);
        Assert.Equal(2, disposed.Count);

        // 3. 手动 Clear 触发销毁
        store.Clear(GeminiSessionKind.GroupPersonal, GROUP_A, USER_B);
        Assert.Equal(3, disposed.Count);
    }

    [Fact]
    public void SandboxSettingsStore_ValidatesCidrsAndDomainPatterns()
    {
        Assert.True(GeminiSandboxSettingsStore.TryValidateCidr("192.0.2.0/24", out string v4, out _));
        Assert.Equal("192.0.2.0/24", v4);

        Assert.True(GeminiSandboxSettingsStore.TryValidateCidr("198.51.100.5", out string single, out _));
        Assert.Equal("198.51.100.5/32", single);

        Assert.True(GeminiSandboxSettingsStore.TryValidateCidr("2001:db8::/32", out string v6, out _));
        Assert.Equal("2001:db8::/32", v6);

        Assert.False(GeminiSandboxSettingsStore.TryValidateCidr("192.0.2.0/33", out _, out _));
        Assert.False(GeminiSandboxSettingsStore.TryValidateCidr("not-an-ip", out _, out _));

        Assert.True(GeminiSandboxSettingsStore.TryValidateDomainPattern("API.Example.COM.", out string exact, out _));
        Assert.Equal("api.example.com", exact);

        Assert.True(GeminiSandboxSettingsStore.TryValidateDomainPattern("*.internal.example", out string wild, out _));
        Assert.Equal("*.internal.example", wild);

        Assert.False(GeminiSandboxSettingsStore.TryValidateDomainPattern("*.*.example.com", out _, out _));
        Assert.False(GeminiSandboxSettingsStore.TryValidateDomainPattern("https://example.com", out _, out _));
    }

    [Fact]
    public async Task SpeechClient_SupportsHealthSearchPaginationSynthesizeAndCloneContract()
    {
        FakeTimeProvider time = new(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        int voiceFetches = 0;

        using StubHttpMessageHandler handler = new(async request =>
        {
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (request.Method == HttpMethod.Get && path == "/health")
                return JsonResponse("""{"status":"ok"}""");

            if (request.Method == HttpMethod.Get && path == "/v1/audio/voices")
            {
                voiceFetches++;
                JsonArray arr = [];
                for (int i = 1; i <= 40; i++)
                {
                    arr.Add(
                        new JsonObject
                        {
                            ["id"]          = $"voice_{i:D2}",
                            ["name"]        = i % 2 == 0 ? $"雪音_{i:D2}" : $"星野_{i:D2}",
                            ["model"]       = i <= 20 ? "set_a" : "set_b",
                            ["description"] = $"样本音色 {i}"
                        });
                }

                return JsonResponse(new JsonObject { ["object"] = "list", ["data"] = arr }.ToJsonString());
            }

            if (request.Method == HttpMethod.Post && path == "/v1/audio/speech")
            {
                string body = await request.Content!.ReadAsStringAsync(); // SAFE: POST 请求体非空。
                using JsonDocument doc = JsonDocument.Parse(body);
                Assert.Equal("set_a", doc.RootElement.GetProperty("model").GetString());
                Assert.Equal("voice_02", doc.RootElement.GetProperty("voice").GetString());
                Assert.Equal("你好喵", doc.RootElement.GetProperty("input").GetString());
                HttpResponseMessage resp = new(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("ID3FAKEAUDIO"u8.ToArray())
                };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg");
                return resp;
            }

            if (request.Method == HttpMethod.Post && path == "/api/gpt-sovits/clone/upload")
            {
                string body = await request.Content!.ReadAsStringAsync(); // SAFE: multipart 请求体非空。
                Assert.Contains("ref_audio", body, StringComparison.Ordinal);
                Assert.Contains("参考台词", body, StringComparison.Ordinal);
                HttpResponseMessage resp = new(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("ID3CLONED"u8.ToArray())
                };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg");
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using NanocellSessionManager dummySandbox = new(
            new GeminiSandboxSettingsRecord { Enabled = false },
            new GeminiStagedMediaTools(tools: null, browser: null, NullLogger<GeminiStagedMediaTools>.Instance),
            NullLogger<NanocellSessionManager>.Instance);

        using GeminiSpeechClient client = new(
            settingsStore: null,
            dummySandbox,
            time,
            NullLogger<GeminiSpeechClient>.Instance,
            handler);

        SpeechHealthResult health = await client.CheckHealthAsync("http://127.0.0.1:9880", 10, TestContext.Current.CancellationToken);
        Assert.True(health.Healthy);

        // 搜索 + 过滤 + 分页 + 缓存命中
        SpeechVoicesPage page1 = await client.SearchVoicesAsync(
            "http://127.0.0.1:9880",
            query: "雪音",
            modelFilter: "set_a",
            offset: 0,
            limit: 5,
            timeoutSeconds: 10,
            forceRefresh: false,
            TestContext.Current.CancellationToken);
        Assert.Equal(10, page1.Total);
        Assert.Equal(5, page1.Items.Count);
        Assert.Equal(2, page1.Models.Count);
        Assert.Equal(1, voiceFetches);

        SpeechVoicesPage page2 = await client.SearchVoicesAsync(
            "http://127.0.0.1:9880",
            query: "雪音",
            modelFilter: "set_a",
            offset: 5,
            limit: 5,
            timeoutSeconds: 10,
            forceRefresh: false,
            TestContext.Current.CancellationToken);
        Assert.Equal(5, page2.Items.Count);
        Assert.Equal(1, voiceFetches); // 命中 60 秒缓存

        SpeechAudioResult synth = await client.SynthesizeAsync(
            "http://127.0.0.1:9880",
            "你好喵",
            "set_a",
            "voice_02",
            "mp3",
            1.0,
            "zh",
            10,
            TestContext.Current.CancellationToken);
        Assert.Equal("audio/mpeg", synth.MediaType);
        Assert.Equal("ID3FAKEAUDIO"u8.ToArray(), synth.AudioBytes);

        SpeechAudioResult cloned = await client.CloneVoiceAsync(
            "http://127.0.0.1:9880",
            "合成目标",
            "zh",
            "参考台词",
            "zh",
            [1, 2, 3, 4],
            "ref.wav",
            "mp3",
            1.0,
            null,
            10,
            TestContext.Current.CancellationToken);
        Assert.Equal("ID3CLONED"u8.ToArray(), cloned.AudioBytes);
    }

    [Fact]
    public async Task MediaTools_EnforcesConversationOwnershipAndAutoDecodesArchivedSilk()
    {
        // 生成一段有效腾讯 SILK 语音作为群 A 归档媒体 901，另一份作为群 B 归档媒体 902
        short[] pcm = new short[4800];
        for (int i = 0; i < pcm.Length; i++)
            pcm[i] = (short)(Math.Sin(2.0 * Math.PI * 520.0 * i / 24000.0) * 10000);
        byte[] silkBytes = new SilkEncoder(new SilkEncoderOptions { SampleRate = 24000, Tencent = true }).Encode(pcm);

        ScopedFakeChatArchive archive = new();
        archive.AddGroupMessage(GROUP_A, 1001, USER_A, """[{"t":"audio","d":1,"m":901}]""");
        archive.AddGroupMessage(GROUP_B, 2001, USER_B, """[{"t":"audio","d":1,"m":902}]""");
        archive.AddPrivateMessage(USER_A, 3001, """[{"t":"file","n":"memo.pdf","z":10,"m":903}]""");
        archive.AddMedia(901, "audio/silk", silkBytes);
        archive.AddMedia(902, "audio/silk", silkBytes);
        archive.AddMedia(903, "application/pdf", "%PDF-1.7\n"u8.ToArray());

        using NanocellSessionManager dummySandbox = new(
            new GeminiSandboxSettingsRecord { Enabled = false },
            new GeminiStagedMediaTools(tools: null, browser: null, NullLogger<GeminiStagedMediaTools>.Instance),
            NullLogger<NanocellSessionManager>.Instance);

        using GeminiMediaTools tools = new(
            archive,
            new NullBotAccessor(),
            dummySandbox,
            outboundSettings: null,
            NullLogger<GeminiMediaTools>.Instance);

        AgentToolInvocationContext groupACtx = new()
        {
            SessionKind = AgentSessionKind.Group,
            GroupId     = GROUP_A,
            SenderId    = USER_A,
            TurnId      = "turn-a"
        };

        // 群 A 拉取属于群 A 的 media:901 -> 成功并自动从 SILK 解码为 WAV
        using JsonDocument reqOwn = JsonDocument.Parse("""{"media_id":901,"target":"model"}""");
        AgentToolResult ok = await tools.ExecuteFetchChatMediaAsync(groupACtx, reqOwn.RootElement, TestContext.Current.CancellationToken);
        Assert.False(ok.IsError, ok.Text);
        Assert.Single(ok.Media);
        Assert.Equal("audio/wav", ok.Media[0].MediaType);

        // 群 A 试图跨群拉取属于群 B 的 media:902 -> 必须拒绝！
        using JsonDocument reqCross = JsonDocument.Parse("""{"media_id":902,"target":"model"}""");
        AgentToolResult denied = await tools.ExecuteFetchChatMediaAsync(groupACtx, reqCross.RootElement, TestContext.Current.CancellationToken);
        Assert.True(denied.IsError);
        Assert.Contains("拒绝跨会话访问", denied.Text, StringComparison.Ordinal);

        // 私聊用户 A 拉取自己的归档 PDF media:903 -> 成功
        AgentToolInvocationContext privateACtx = new()
        {
            SessionKind = AgentSessionKind.Private,
            GroupId     = 0,
            SenderId    = USER_A,
            TurnId      = "turn-p"
        };
        using JsonDocument reqPrivate = JsonDocument.Parse("""{"media_id":903,"target":"model"}""");
        AgentToolResult okPrivate = await tools.ExecuteFetchChatMediaAsync(privateACtx, reqPrivate.RootElement, TestContext.Current.CancellationToken);
        Assert.False(okPrivate.IsError, okPrivate.Text);
        Assert.Single(okPrivate.Media);
        Assert.Equal("application/pdf", okPrivate.Media[0].MediaType);
    }

    [Fact]
    public async Task NanocellFfi_PInvokeExecutesTsPythonBashPtcAndNetworkPolicyEndToEnd()
    {
        string? libPath = NanocellNative.DiscoverLibraryPath(null);
        Assert.SkipWhen(libPath is null, "当前环境未构建 nanocell_ffi 原生动态库，跳过真实 P/Invoke 测试");

        string? wasmDir = NanocellNative.DiscoverWasmDir(null);
        GeminiSandboxSettingsRecord settings = new()
        {
            Enabled                = true,
            MaxConcurrentSandboxes = 4,
            MemoryLimitMb          = 128,
            VfsQuotaMb             = 64,
            ExecTimeoutSeconds     = 30,
            AllowNetwork           = true,
            BlockPrivateNetworks   = true,
            NativeLibraryPath      = libPath,
            WasmAssetsPath         = wasmDir ?? string.Empty
        };

        GeminiStagedMediaTools staged = new(tools: null, browser: null, NullLogger<GeminiStagedMediaTools>.Instance);
        using NanocellSessionManager manager = new(settings, staged, NullLogger<NanocellSessionManager>.Instance);

        RegisteredAgentTool echoTool = new()
        {
            PluginId      = "test",
            PluginName    = "Test",
            Version       = "1.0.0",
            PluginEnabled = true,
            HostEnabled   = true,
            Definition = new AgentToolDefinition
            {
                Name             = "echo_double",
                DisplayName      = "乘二",
                Description      = "Return x * 2 as JSON",
                ParametersSchema = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["x"] = new JsonObject { ["type"] = "integer" }
                    }
                },
                IsReadOnly      = true,
                AllowedSessions = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync    = (_, args, _) =>
                {
                    int x = args.TryGetProperty("x", out JsonElement el) && el.TryGetInt32(out int v) ? v : 0;
                    return Task.FromResult(AgentToolResult.Success(string.Create(CultureInfo.InvariantCulture, $"{{\"doubled\":{x * 2}}}")));
                }
            }
        };

        GeminiSessionKey key = GeminiSessionKey.Normalize(GeminiSessionKind.GroupPersonal, GROUP_A, USER_A);
        AgentToolInvocationContext invCtx = new()
        {
            SessionKind = AgentSessionKind.Group,
            GroupId     = GROUP_A,
            SenderId    = USER_A,
            TurnId      = "turn-ffi-1"
        };

        ManagedSandboxSession session = manager.GetOrCreateSession(
            key,
            [echoTool],
            [
                new GeminiIncomingAttachment
                {
                    FileName      = "hello.txt",
                    MediaType     = "text/plain",
                    RawBytes      = "from-inbox"u8.ToArray(),
                    IsNativeMedia = false
                }
            ],
            invCtx);

        // 1. 验证自动生成的 TypeScript & Python PTC 存根包含宿主工具与受控外部工具
        string tsStubs = session.GenerateStubs("ts");
        Assert.Contains("echo_double", tsStubs, StringComparison.Ordinal);
        Assert.Contains("render_svg_or_html", tsStubs, StringComparison.Ordinal);
        string pyStubs = session.GenerateStubs("py");
        Assert.Contains("async def echo_double", pyStubs, StringComparison.Ordinal);

        // 2. 验证 0 字节空文件写入/读取、大中文 UTF-8 池化写入与强 GC 后的静态回调稳定性
        session.WriteFile("/work/empty.bin", []);
        Assert.Empty(session.ReadFile("/work/empty.bin"));
        string largeCjk = string.Concat(Enumerable.Repeat("终末地沙箱零拷贝测试", 256));
        session.WriteFile("/work/cjk.txt", Encoding.UTF8.GetBytes(largeCjk));
        Assert.Equal(largeCjk, Encoding.UTF8.GetString(session.ReadFile("/work/cjk.txt")));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // 3. TypeScript (L1 QuickJS-NG + Oxc) 读取 /inbox 并调用 C# PTC 工具写回 /work
        NanocellExecResult tsRes = await session.ExecAsync(
            new NanocellExecRequest
            {
                Tier = "ts",
                Code = """
                    const inbox: string = fs.readFile('/inbox/hello.txt');
                    const r = await ptc.echo_double({ x: 21 });
                    if (!r.ok) throw new Error(r.error);
                    fs.writeFile('/work/out.txt', `${inbox}:${r.data.doubled}`);
                    return r.data.doubled;
                """
            },
            stdin: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, tsRes.ExitCode);
        Assert.Equal("42", tsRes.ValueJson);
        Assert.Equal("from-inbox:42", Encoding.UTF8.GetString(session.ReadFile("/work/out.txt")));

        // 4. Python 3 (L1 Monty) 直接 await echo_double(x=15) 并读取上一步产物
        NanocellExecResult pyRes = await session.ExecAsync(
            new NanocellExecRequest
            {
                Tier = "py",
                Code = """
                    res = await echo_double(x=15)
                    res["data"]["doubled"]
                    """
            },
            stdin: null,
            TestContext.Current.CancellationToken);
        Assert.True(pyRes.ExitCode == 0, $"Python exit={pyRes.ExitCode}, stderr={pyRes.Stderr}, err={pyRes.Error}");
        Assert.Equal("30", pyRes.ValueJson);

        // 4. 若存在 L2 Bash Wasm 工具箱，验证 Bash PTC 与实时网络策略热更新（拦截/放行 127.0.0.1）
        if (wasmDir is not null)
        {
            NanocellExecResult bashPtc = await session.ExecAsync(
                new NanocellExecRequest
                {
                    Tier = "bash",
                    Code = """echo_double '{"x":9}'"""
                },
                stdin: null,
                TestContext.Current.CancellationToken);
            Assert.Equal(0, bashPtc.ExitCode);
            Assert.Contains("18", bashPtc.Stdout, StringComparison.Ordinal);

            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            CancellationToken testCt = TestContext.Current.CancellationToken;
            Task serverTask = Task.Run(async () =>
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(testCt);
                await using NetworkStream stream = client.GetStream();
                byte[] buf = new byte[512];
                _ = await stream.ReadAsync(buf, testCt);
                byte[] resp = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray();
                await stream.WriteAsync(resp, testCt);
            }, testCt);

            string url = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/ping");

            // 默认 blockPrivateNetworks=true 拦截 loopback
            NanocellExecResult blocked = await session.ExecAsync(
                new NanocellExecRequest { Tier = "bash", Code = $"curl -sS {url}" },
                stdin: null,
                TestContext.Current.CancellationToken);
            Assert.NotEqual(0, blocked.ExitCode);

            // 热更新放行 127.0.0.1/32
            session.UpdateNetworkPolicy(
                new NanocellNetworkPolicy
                {
                    AllowNetwork         = true,
                    BlockPrivateNetworks = false,
                    AllowCidrs           = ["127.0.0.1/32"]
                });
            NanocellExecResult allowed = await session.ExecAsync(
                new NanocellExecRequest { Tier = "bash", Code = $"curl -sS {url}" },
                stdin: null,
                TestContext.Current.CancellationToken);
            Assert.Equal(0, allowed.ExitCode);
            Assert.Equal("ok", allowed.Stdout.Trim());

            await serverTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        manager.DestroySession(key);
        Assert.Equal(0, manager.ActiveSessionCount);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) =>
            _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _responder(request);
    }

    private sealed class NullBotAccessor : IBotAccessor
    {
        public IBotApi? Api => null;
        public long SelfId => 900001;
        public IReadOnlyList<long> SuperUsers { get; } = [];

        public Task<MilkyCallResult> CallMilkyAsync(string action, JsonObject parameters, CancellationToken cancellationToken) =>
            Task.FromResult(new MilkyCallResult { StatusCode = 503, Body = "{}" });
    }

    private sealed class ScopedFakeChatArchive : IPluginChatArchive
    {
        private readonly List<(long GroupId, PluginChatMessage Msg)> _group = [];
        private readonly List<(long FriendId, PluginChatMessage Msg)> _private = [];
        private readonly Dictionary<long, (string MediaType, byte[] Data)> _media = [];
        private long _rowSeq;

        public void AddGroupMessage(long groupId, long msgId, long senderId, string segmentsJson)
        {
            _group.Add(
                (groupId, new PluginChatMessage
                {
                    RowId          = ++_rowSeq,
                    ConversationId = groupId,
                    MessageId      = msgId,
                    SenderId       = senderId,
                    SentAt         = DateTimeOffset.UtcNow,
                    SegmentsJson   = segmentsJson
                }));
        }

        public void AddPrivateMessage(long friendId, long msgId, string segmentsJson)
        {
            _private.Add(
                (friendId, new PluginChatMessage
                {
                    RowId          = ++_rowSeq,
                    ConversationId = friendId,
                    MessageId      = msgId,
                    SenderId       = friendId,
                    SentAt         = DateTimeOffset.UtcNow,
                    SegmentsJson   = segmentsJson
                }));
        }

        public void AddMedia(long mediaId, string mediaType, byte[] data) => _media[mediaId] = (mediaType, data);

        public Task<IReadOnlyList<PluginChatMessage>> QueryGroupMessagesAsync(GroupChatQuery query, CancellationToken cancellationToken)
        {
            IReadOnlyList<PluginChatMessage> rows = [.. _group.Where(x => x.GroupId == query.GroupId).Select(x => x.Msg)];
            return Task.FromResult(rows);
        }

        public Task<IReadOnlyList<PluginChatMessage>> GetGroupMessagesAroundAsync(
            long groupId, long anchorMessageId, int beforeCount, int afterCount, bool excludeBotMessages, CancellationToken cancellationToken)
        {
            IReadOnlyList<PluginChatMessage> rows =
                [.. _group.Where(x => x.GroupId == groupId && x.Msg.MessageId == anchorMessageId).Select(x => x.Msg)];
            return Task.FromResult(rows);
        }

        public Task<PluginChatMessage?> FindLatestGroupMessageAsync(
            long groupId, long senderId, long? excludeMessageId, CancellationToken cancellationToken) =>
            Task.FromResult<PluginChatMessage?>(null);

        public Task<IReadOnlyList<PluginChatMessage>> QueryPrivateMessagesAsync(PrivateChatQuery query, CancellationToken cancellationToken)
        {
            IReadOnlyList<PluginChatMessage> rows = [.. _private.Where(x => x.FriendId == query.FriendUserId).Select(x => x.Msg)];
            return Task.FromResult(rows);
        }

        public Task<IReadOnlyList<PluginChatMessage>> GetPrivateMessagesAroundAsync(
            long friendUserId, long anchorMessageId, int beforeCount, int afterCount, bool excludeBotMessages, CancellationToken cancellationToken)
        {
            IReadOnlyList<PluginChatMessage> rows =
                [.. _private.Where(x => x.FriendId == friendUserId && x.Msg.MessageId == anchorMessageId).Select(x => x.Msg)];
            return Task.FromResult(rows);
        }

        public Task<PluginChatMediaStream?> OpenMediaAsync(long mediaId, CancellationToken cancellationToken)
        {
            if (!_media.TryGetValue(mediaId, out (string MediaType, byte[] Data) item))
                return Task.FromResult<PluginChatMediaStream?>(null);

            PluginChatMediaStream stream = new()
            {
                MediaType = item.MediaType,
                Size      = item.Data.Length,
                Content   = new MemoryStream(item.Data, writable: false)
            };
            return Task.FromResult<PluginChatMediaStream?>(stream);
        }
    }
}
