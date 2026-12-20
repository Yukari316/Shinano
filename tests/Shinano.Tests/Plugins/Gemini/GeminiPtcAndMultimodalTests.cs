using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shinano.Framework.Plugins;
using Shinano.Framework.Rendering;
using Shinano.Plugin.Gemini;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Chat;
using Shinano.Plugin.Gemini.Media;
using Shinano.Plugin.Gemini.Persistence;
using Shinano.Plugin.Gemini.Sandbox;
using SilkCodec.NET;
using Sora.Core.Enums;
using Sora.Core.Types;
using Sora.Entities.Interfaces;
using Sora.Entities.Message;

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
    public void SilkDecoder_RejectsOversizedFrameBombAndClassifiesUtf16M4aHeic()
    {
        // 构造超过 15,000 帧的畸形 SILK 压缩炸弹载荷，必须在调用解码器前被直接拒绝。
        const int BOMB_FRAMES = 15_001;
        using MemoryStream bomb = new();
        bomb.Write("#!SILK_V3"u8);
        for (int i = 0; i < BOMB_FRAMES; i++)
        {
            bomb.WriteByte(0x01);
            bomb.WriteByte(0x00);
            bomb.WriteByte(0xAA);
        }
        bomb.WriteByte(0xFF);
        bomb.WriteByte(0xFF);
        byte[] bombBytes = bomb.ToArray();
        Assert.True(GeminiSilkDecoder.IsSilkAudio(bombBytes));
        Assert.Null(GeminiSilkDecoder.NormalizeIncomingAudio(bombBytes, "audio/silk", "bomb.silk"));

        // UTF-16 LE BOM (FF FE) 的纯文本文件绝不能被误判为 MP3 原始帧。
        byte[] utf16Text = [0xFF, 0xFE, 0x48, 0x00, 0x69, 0x00];
        Assert.Null(GeminiSilkDecoder.TryNormalizeNativeMedia(utf16Text, null, "notes.txt"));
        Assert.Null(GeminiSilkDecoder.TryNormalizeNativeMedia(utf16Text, null, null));

        // M4A 音频容器（ftypM4A ）应判为 Audio（audio/mp4），而非 Video。
        byte[] m4a = [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'M', (byte)'4', (byte)'A', (byte)' '];
        GeminiMediaPart? m4aPart = GeminiSilkDecoder.TryNormalizeNativeMedia(m4a, null, "voice.m4a");
        Assert.NotNull(m4aPart);
        Assert.Equal(GeminiMediaKind.Audio, m4aPart.Kind);
        Assert.Equal("audio/mp4", m4aPart.MediaType);

        // HEIC 图片容器（ftypheic）绝不能因通用 ftyp 兜底被误判为 video/mp4。
        byte[] heic = [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c'];
        Assert.Null(GeminiSilkDecoder.TryNormalizeNativeMedia(heic, null, "photo.heic"));
    }

    [Fact]
    public async Task FilesClient_NormalizesTrailingV1BetaAndRejectsInvalidProxy()
    {
        List<string> paths = [];
        using StubHttpMessageHandler handler = new(request =>
        {
            paths.Add(request.RequestUri?.AbsolutePath ?? string.Empty);
            if (request.RequestUri?.AbsolutePath == "/upload/v1beta/files")
            {
                HttpResponseMessage startResp = new(HttpStatusCode.OK);
                startResp.Headers.TryAddWithoutValidation("X-Goog-Upload-URL", "https://example.test/upload/session/norm");
                return Task.FromResult(startResp);
            }

            if (request.RequestUri?.AbsolutePath == "/upload/session/norm")
            {
                return Task.FromResult(JsonResponse(
                    """{"file":{"name":"files/norm1","uri":"https://example.test/v1beta/files/norm1","state":"ACTIVE"}}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using GeminiFilesClient filesClient = new(
            NullLogger<GeminiFilesClient>.Instance,
            TimeProvider.System,
            _ => handler,
            (_, _) => Task.CompletedTask);

        GeminiSessionKey key = GeminiSessionKey.Normalize(GeminiSessionKind.Private, default, USER_A);
        GeminiMediaPart? uploaded = await filesClient.UploadOrFallbackAsync(
            key,
            "https://example.test/v1beta/",
            string.Empty,
            "test-key",
            new GeminiMediaPart { Kind = GeminiMediaKind.Image, MediaType = "image/png", Data = [0x89, 0x50, 0x4E, 0x47] },
            TestContext.Current.CancellationToken);

        Assert.NotNull(uploaded);
        Assert.Equal("https://example.test/v1beta/files/norm1", uploaded.FileUri);
        Assert.Contains("/upload/v1beta/files", paths);
        Assert.DoesNotContain(paths, p => p.Contains("/v1beta/upload/", StringComparison.Ordinal));

        // 非法代理地址必须显式抛错，禁止静默直连绕过代理策略。
        Assert.Throws<GeminiApiException>(() => GeminiHttpHelpers.CreateProxyHandler("not-a-valid-proxy", "test"));
        Assert.Throws<GeminiApiException>(() => GeminiHttpHelpers.CreateProxyHandler("ftp://proxy.example.invalid:21", "test"));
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

        // 4. 进行中的轮次遭遇中途 #新对话 后，CommitTurn 版本不匹配时同样移除并触发销毁事件，防止中途创建的沙箱/远端文件泄漏。
        Assert.True(store.TryBeginTurn(GeminiSessionKind.Private, default, USER_B, maxTurns: 5, TimeSpan.FromMinutes(10), out GeminiTurnLease midLease));
        store.Clear(GeminiSessionKind.Private, default, USER_B);
        Assert.Equal(4, disposed.Count);
        store.CommitTurn(midLease, "stale-inter");
        Assert.Equal(5, disposed.Count);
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
    public async Task MediaTools_AuthorizesReplyNestedAndTurnHistoryMedia_AndBlocksOtherUsersPersonalTrigger()
    {
        const long BOT_ID = 900001;
        byte[] validPng = CreateTinyPng(seed: 1);
        ScopedFakeChatArchive archive = new();
        // 1. 嵌套在 reply.s 里的归档图片 media:910
        archive.AddGroupMessage(GROUP_A, 4001, USER_A, """[{"t":"reply","mid":4000,"s":[{"t":"img","m":910}]},{"t":"text","v":"看看这张图"}]""");
        archive.AddMedia(910, "image/png", validPng);
        // 2. 其他用户（USER_B）在同群发起的 @Bot #... 个人会话触发消息中的私密图片 media:911
        archive.AddGroupMessage(
            GROUP_A,
            4002,
            USER_B,
            $$"""[{"t":"at","u":{{BOT_ID}}},{"t":"text","v":" #悄悄问一下"},{"t":"img","m":911}]""");
        archive.AddMedia(911, "image/png", validPng);
        // 3. 超过近期归档窗口、但通过本轮自动历史已注册到 TurnHistoryTracker 的 media:912
        archive.AddMedia(912, "application/pdf", "%PDF-1.7\n"u8.ToArray());

        GeminiTurnHistoryTracker tracker = new();
        using NanocellSessionManager dummySandbox = new(
            new GeminiSandboxSettingsRecord { Enabled = false },
            new GeminiStagedMediaTools(tools: null, browser: null, NullLogger<GeminiStagedMediaTools>.Instance),
            NullLogger<NanocellSessionManager>.Instance);

        using GeminiMediaTools tools = new(
            archive,
            new NullBotAccessor(),
            dummySandbox,
            outboundSettings: null,
            NullLogger<GeminiMediaTools>.Instance,
            turnTracker: tracker,
            config: new FixedPluginConfig<GeminiConfig>(new GeminiConfig { TriggerPrefix = "#" }));

        PluginChatMessage autoMsg = new()
        {
            RowId          = 99,
            ConversationId = GROUP_A,
            MessageId      = 3999,
            SenderId       = USER_A,
            SentAt         = DateTimeOffset.UtcNow.AddDays(-30),
            SegmentsJson   = """[{"t":"file","n":"old.pdf","z":9,"m":912}]"""
        };
        using IDisposable turnScope = tracker.BeginTurn("turn-nested", null, [], new Dictionary<long, string>(), [autoMsg]);

        AgentToolInvocationContext ctxA = new()
        {
            SessionKind = AgentSessionKind.Group,
            GroupId     = GROUP_A,
            SenderId    = USER_A,
            TurnId      = "turn-nested"
        };

        // reply.s 嵌套媒体归属校验通过
        using JsonDocument reqReply = JsonDocument.Parse("""{"media_id":910,"target":"model"}""");
        AgentToolResult resReply = await tools.ExecuteFetchChatMediaAsync(ctxA, reqReply.RootElement, TestContext.Current.CancellationToken);
        Assert.False(resReply.IsError, resReply.Text);
        Assert.Single(resReply.Media);

        // 本轮历史已曝光的早期 media:912 无需全表扫描直接放行
        using JsonDocument reqTracked = JsonDocument.Parse("""{"media_id":912,"target":"model"}""");
        AgentToolResult resTracked = await tools.ExecuteFetchChatMediaAsync(ctxA, reqTracked.RootElement, TestContext.Current.CancellationToken);
        Assert.False(resTracked.IsError, resTracked.Text);
        Assert.Single(resTracked.Media);

        // USER_A 试图拉取 USER_B 在同群 @Bot #... 个人触发消息里的 media:911 -> 必须拒绝！
        using JsonDocument reqPersonalLeak = JsonDocument.Parse("""{"media_id":911,"target":"model"}""");
        AgentToolResult resBlocked = await tools.ExecuteFetchChatMediaAsync(ctxA, reqPersonalLeak.RootElement, TestContext.Current.CancellationToken);
        Assert.True(resBlocked.IsError);
        Assert.Contains("拒绝跨会话访问", resBlocked.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutboundSender_RejectsEndedTurnRollsBackQuotaAndReportsPartialDelivery()
    {
        IBotApi api = ScriptedOutboundBotApi.Create([true, false, true]);
        using NanocellSessionManager dummySandbox = new(
            new GeminiSandboxSettingsRecord { Enabled = false },
            new GeminiStagedMediaTools(tools: null, browser: null, NullLogger<GeminiStagedMediaTools>.Instance),
            NullLogger<NanocellSessionManager>.Instance);

        GeminiOutboundSender sender = new(
            new ApiBotAccessor(api),
            new DummyPluginImages(),
            artifactsBucket: null,
            dummySandbox,
            settingsStore: null,
            TimeProvider.System,
            NullLogger<GeminiOutboundSender>.Instance);

        AgentToolInvocationContext ctx = new()
        {
            SessionKind = AgentSessionKind.Group,
            GroupId     = GROUP_A,
            SenderId    = USER_A,
            TurnId      = "turn-ended"
        };

        // 未登记或已结束的 TurnId 必须被直接拒绝，避免迟到调用泄漏字典条目或发到过期轮次。
        using JsonDocument oneText = JsonDocument.Parse("""{"items":[{"type":"text","text":"hello"}]}""");
        AgentToolResult late = await sender.ExecuteAsync(ctx, oneText.RootElement, TestContext.Current.CancellationToken);
        Assert.True(late.IsError);
        Assert.Contains("已结束", late.Text, StringComparison.Ordinal);

        // 部分发送失败：第 1 条成功、第 2 条失败，必须告知前 1 项已发出并回滚第 2 条的配额。
        using TurnOutboundScope scope = sender.BeginTurn("turn-active");
        AgentToolInvocationContext activeCtx = new()
        {
            SessionKind = AgentSessionKind.Group,
            GroupId     = GROUP_A,
            SenderId    = USER_A,
            TurnId      = "turn-active"
        };
        using JsonDocument twoItems = JsonDocument.Parse(
            """{"items":[{"type":"text","text":"first"},{"type":"text","text":"second"}]}""");
        AgentToolResult partial = await sender.ExecuteAsync(activeCtx, twoItems.RootElement, TestContext.Current.CancellationToken);
        Assert.True(partial.IsError);
        Assert.Contains("前 1 项已成功发出", partial.Text, StringComparison.Ordinal);
        Assert.Equal(1, scope.State.DeliveredCount);

        // 失败项的配额已回滚，后续继续发送第 3 项应成功且总投递计数为 2。
        AgentToolResult retryOk = await sender.ExecuteAsync(activeCtx, oneText.RootElement, TestContext.Current.CancellationToken);
        Assert.False(retryOk.IsError, retryOk.Text);
        Assert.Equal(2, scope.State.DeliveredCount);

        // 文件名清洗剥离路径穿越与控制字符。
        string safe = GeminiHttpHelpers.SanitizeFileName("../../evil\r\nname?.pdf", fallback: "artifact.bin");
        Assert.DoesNotContain("..", safe, StringComparison.Ordinal);
        Assert.DoesNotContain('/', safe);
        Assert.DoesNotContain('\r', safe);
        Assert.EndsWith(".pdf", safe, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SpeechClient_ChecksSandboxBeforeCallingHttpEndpoint()
    {
        int httpCalls = 0;
        using StubHttpMessageHandler handler = new(_ =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using NanocellSessionManager disabledSandbox = new(
            new GeminiSandboxSettingsRecord { Enabled = false },
            new GeminiStagedMediaTools(tools: null, browser: null, NullLogger<GeminiStagedMediaTools>.Instance),
            NullLogger<NanocellSessionManager>.Instance);

        using GeminiSpeechClient client = new(
            settingsStore: null,
            disabledSandbox,
            TimeProvider.System,
            NullLogger<GeminiSpeechClient>.Instance,
            handler);

        AgentToolDefinition synthDef = client.CreateDefinitions().Single(d => d.Name == GeminiSpeechClient.TOOL_TTS_SYNTHESIZE);
        using JsonDocument args = JsonDocument.Parse("""{"text":"测试跳过合成"}""");
        AgentToolResult res = await synthDef.ExecuteAsync(
            new AgentToolInvocationContext { SessionKind = AgentSessionKind.Private, SenderId = USER_A, TurnId = "t-tts" },
            args.RootElement,
            TestContext.Current.CancellationToken);

        Assert.True(res.IsError);
        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task ToolExecutor_PreservesImageOrderAcrossFilesApiAndInlineFallback()
    {
        int uploadCall = 0;
        using StubHttpMessageHandler filesHandler = new(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/upload/v1beta/files")
            {
                uploadCall++;
                // 第 2 张图片故意失败，验证回退内联后仍严格保持 [图1(uri), 图2(inline), 图3(uri)] 顺序。
                if (uploadCall == 2)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

                HttpResponseMessage startResp = new(HttpStatusCode.OK);
                startResp.Headers.TryAddWithoutValidation("X-Goog-Upload-URL", $"https://example.test/upload/s/{uploadCall}");
                return Task.FromResult(startResp);
            }

            if (request.RequestUri?.AbsolutePath.StartsWith("/upload/s/", StringComparison.Ordinal) == true)
            {
                string id = request.RequestUri.AbsolutePath["/upload/s/".Length..];
                return Task.FromResult(JsonResponse(
                    $$$"""{"file":{"name":"files/img{{{id}}}","uri":"https://example.test/v1beta/files/img{{{id}}}","state":"ACTIVE"}}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        string? secondCreateBody = null;
        int createCall = 0;
        using StubHttpMessageHandler apiHandler = new(async request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1beta/interactions")
            {
                createCall++;
                string body = await request.Content!.ReadAsStringAsync(); // SAFE: POST 请求体非空。
                if (createCall == 1)
                    return JsonResponse("""{"id":"int-1","status":"in_progress"}""");

                secondCreateBody = body;
                return JsonResponse("""{"id":"int-2","status":"in_progress"}""");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1beta/interactions/int-1")
            {
                return JsonResponse(
                    """
                    {
                      "id": "int-1",
                      "status": "requires_action",
                      "steps": [
                        { "type": "function_call", "id": "call-1", "name": "multi_img", "arguments": {} }
                      ]
                    }
                    """);
            }

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/v1beta/interactions/int-2")
            {
                return JsonResponse(
                    """
                    {
                      "id": "int-2",
                      "status": "completed",
                      "steps": [
                        { "type": "model_output", "content": [{ "type": "text", "text": "done" }] }
                      ]
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using GeminiFilesClient filesClient = new(
            NullLogger<GeminiFilesClient>.Instance,
            TimeProvider.System,
            _ => filesHandler,
            (_, _) => Task.CompletedTask);

        using GeminiApiClient apiClient = new(
            NullLogger<GeminiApiClient>.Instance,
            TimeProvider.System,
            _ => apiHandler,
            (_, _) => Task.CompletedTask);

        GeminiToolExecutor executor = new(apiClient, TimeProvider.System, NullLogger<GeminiToolExecutor>.Instance, filesClient);

        RegisteredAgentTool tool = new()
        {
            PluginId      = "test",
            PluginName    = "Test",
            Version       = "1.0.0",
            PluginEnabled = true,
            HostEnabled   = true,
            Definition = new AgentToolDefinition
            {
                Name             = "multi_img",
                DisplayName      = "多图",
                Description      = "返回 3 张不同内容图片",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                IsReadOnly       = true,
                ExecuteAsync     = (_, _, _) => Task.FromResult(
                    new AgentToolResult
                    {
                        Text = "3 images",
                        Images =
                        [
                            new AgentToolImage { MediaType = "image/png", Data = CreateTinyPng(seed: 10) },
                            new AgentToolImage { MediaType = "image/png", Data = CreateTinyPng(seed: 20) },
                            new AgentToolImage { MediaType = "image/png", Data = CreateTinyPng(seed: 30) }
                        ]
                    })
            }
        };

        GeminiTurnExecutionResult turnResult = await executor.ExecuteAsync(
            new GeminiGenerateRequest
            {
                BaseUrl        = "https://example.test",
                ApiKey         = "k",
                Model          = "gemini-4-hydrogen",
                Prompt         = "看图",
                TimeoutSeconds = 30
            },
            [tool],
            new AgentToolInvocationContext { SessionKind = AgentSessionKind.Private, SenderId = USER_A, TurnId = "t-order" },
            maxToolSteps: 3,
            TestContext.Current.CancellationToken,
            sessionKey: GeminiSessionKey.Normalize(GeminiSessionKind.Private, default, USER_A));

        Assert.Equal("done", turnResult.Response.AnswerText);
        Assert.NotNull(secondCreateBody);

        using JsonDocument doc = JsonDocument.Parse(secondCreateBody);
        JsonElement resultArr = doc.RootElement.GetProperty("input")[0].GetProperty("result");
        // result = [text, img1(uri), img2(inline data), img3(uri)]
        Assert.Equal(4, resultArr.GetArrayLength());
        Assert.Equal("text", resultArr[0].GetProperty("type").GetString());
        Assert.Equal("https://example.test/v1beta/files/img1", resultArr[1].GetProperty("uri").GetString());
        Assert.False(resultArr[2].TryGetProperty("uri", out _));
        Assert.True(resultArr[2].TryGetProperty("data", out _));
        Assert.Equal("https://example.test/v1beta/files/img3", resultArr[3].GetProperty("uri").GetString());
    }

    [Fact]
    public async Task StagedMediaTools_RejectsOversizedRenderInput()
    {
        string stageDir = Directory.CreateTempSubdirectory("shinano-stage-test-").FullName;
        try
        {
            string bigPath = Path.Combine(stageDir, "huge.svg");
            await File.WriteAllBytesAsync(bigPath, new byte[(2 * 1024 * 1024) + 128], TestContext.Current.CancellationToken);

            GeminiStagedMediaTools staged = new(tools: null, browser: new ThrowingBrowser(), NullLogger<GeminiStagedMediaTools>.Instance);
            using JsonDocument args = JsonDocument.Parse(JsonSerializer.Serialize(new { inputPath = bigPath, outputDir = stageDir }));
            NanocellHostToolReply reply = await staged.ExecuteAsync(
                new NanocellStagedInvocation
                {
                    Tool       = GeminiStagedMediaTools.TOOL_RENDER_SVG_OR_HTML,
                    StagingDir = stageDir,
                    StagedArgs = args.RootElement
                },
                TestContext.Current.CancellationToken);

            Assert.NotNull(reply.Error);
            Assert.Contains("超过上限", reply.Error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(stageDir, recursive: true);
        }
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

        RegisteredAgentTool failEmptyTool = new()
        {
            PluginId      = "test",
            PluginName    = "Test",
            Version       = "1.0.0",
            PluginEnabled = true,
            HostEnabled   = true,
            Definition = new AgentToolDefinition
            {
                Name             = "fail_empty",
                DisplayName      = "空错误",
                Description      = "Return failure with empty text",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                IsReadOnly       = true,
                AllowedSessions  = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync     = (_, _, _) => Task.FromResult(AgentToolResult.Failure(string.Empty))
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
            [echoTool, failEmptyTool],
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

        // 1. 验证自动生成的 TypeScript & Python PTC 存根与原生库构建元数据
        SandboxAvailabilityStatus status = manager.ProbeAvailability();
        Assert.True(status.NativeLibraryFound);
        Assert.False(string.IsNullOrWhiteSpace(status.NativeVersion));
        Assert.False(string.IsNullOrWhiteSpace(status.NativeTarget));
        Assert.NotEqual("unknown", status.NativeTarget);

        string tsStubs = session.GenerateStubs("ts");
        Assert.Contains("echo_double", tsStubs, StringComparison.Ordinal);
        Assert.Contains("fail_empty", tsStubs, StringComparison.Ordinal);
        Assert.Contains("render_svg_or_html", tsStubs, StringComparison.Ordinal);
        string pyStubs = session.GenerateStubs("py");
        Assert.Contains("async def echo_double", pyStubs, StringComparison.Ordinal);

        // 2. 验证 0 字节空文件、大中文 UTF-8 池化写入、原生范围读与强 GC 后的静态回调稳定性
        session.WriteFile("/work/empty.bin", []);
        Assert.Empty(session.ReadFile("/work/empty.bin"));
        string largeCjk = string.Concat(Enumerable.Repeat("终末地沙箱零拷贝测试", 256));
        session.WriteFile("/work/cjk.txt", Encoding.UTF8.GetBytes(largeCjk));
        Assert.Equal(largeCjk, Encoding.UTF8.GetString(session.ReadFile("/work/cjk.txt")));

        session.WriteFile("/work/range.txt", Encoding.UTF8.GetBytes("你好世界123456"));
        // "你好" 占 6 字节，"世界" 占 6 字节，从 offset=6 读取 6 字节应精准命中 "世界"。
        Assert.Equal("世界", Encoding.UTF8.GetString(session.ReadFileRange("/work/range.txt", offset: 6, maxLen: 6)));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // 3. TypeScript (L1 QuickJS-NG + Oxc) 读取 /inbox 并调用 C# PTC 工具写回 /work；
        // 同时验证空错误信息失败结果返回 ok: false，且向 maxBinaryInputBytes=0 工具传入二进制入参会被 Rust 层直接拦截。
        NanocellExecResult tsRes = await session.ExecAsync(
            new NanocellExecRequest
            {
                Tier = "ts",
                Code = """
                    const inbox: string = fs.readFile('/inbox/hello.txt');
                    const r = await ptc.echo_double({ x: 21 });
                    if (!r.ok) throw new Error(r.error);
                    const failRes = await ptc.fail_empty({});
                    if (failRes.ok) throw new Error('fail_empty should return ok:false');
                    const binRes = await ptc.call('echo_double', { x: 1 }, new Uint8Array([1, 2, 3, 4]));
                    if (binRes.ok) throw new Error('binary input should be rejected by Rust maxBinaryInputBytes=0');
                    fs.writeFile('/work/out.txt', `${inbox}:${r.data.doubled}`);
                    return r.data.doubled;
                """
            },
            stdin: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, tsRes.ExitCode);
        Assert.Equal("42", tsRes.ValueJson);
        Assert.Equal("from-inbox:42", Encoding.UTF8.GetString(session.ReadFile("/work/out.txt")));

        // 3.5 第 2 轮同名附件必须覆盖 /inbox/hello.txt，同时原子替换 PTC 工具表移除 fail_empty 后存根与 ptc.list() 立即消失。
        AgentToolInvocationContext invCtxTurn2 = new()
        {
            SessionKind = AgentSessionKind.Group,
            GroupId     = GROUP_A,
            SenderId    = USER_A,
            TurnId      = "turn-ffi-2"
        };
        ManagedSandboxSession sameSession = manager.GetOrCreateSession(
            key,
            [echoTool],
            [
                new GeminiIncomingAttachment
                {
                    FileName      = "hello.txt",
                    MediaType     = "text/plain",
                    RawBytes      = "from-turn-2"u8.ToArray(),
                    IsNativeMedia = false
                }
            ],
            invCtxTurn2);
        Assert.Same(session, sameSession);
        Assert.Equal("from-turn-2", Encoding.UTF8.GetString(session.ReadFile("/inbox/hello.txt")));
        Assert.DoesNotContain("fail_empty", session.GenerateStubs("ts"), StringComparison.Ordinal);

        // 3.6 通过 gemini_sandbox_files 验证范围读取与多字节 UTF-8 截断尾清理。
        GeminiSandboxTools sandboxTools = new(manager);
        AgentToolDefinition filesDef = sandboxTools.CreateDefinitions().Single(d => d.Name == GeminiSandboxTools.TOOL_SANDBOX_FILES);
        using (manager.BindTurn("turn-ffi-2", key, invCtxTurn2, [echoTool], []))
        {
            // "你好世界123456" 从 offset=0 读取 7 字节会截断在第 3 个汉字（"世"）第 1 字节处，应干净输出 "你好"。
            using JsonDocument rangeArgs = JsonDocument.Parse("""{"action":"read","path":"/work/range.txt","offset":0,"max_bytes":7}""");
            AgentToolResult rangeRes = await filesDef.ExecuteAsync(invCtxTurn2, rangeArgs.RootElement, TestContext.Current.CancellationToken);
            Assert.False(rangeRes.IsError, rangeRes.Text);
            using JsonDocument parsed = JsonDocument.Parse(rangeRes.Text);
            Assert.True(parsed.RootElement.GetProperty("truncated").GetBoolean());
            Assert.Equal("你好", parsed.RootElement.GetProperty("content").GetString());
        }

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

            // 默认 blockPrivateNetworks=true 拦截 loopback，并返回结构化拦截诊断。
            NanocellExecResult blocked = await session.ExecAsync(
                new NanocellExecRequest { Tier = "bash", Code = $"curl -sS {url}" },
                stdin: null,
                TestContext.Current.CancellationToken);
            Assert.NotEqual(0, blocked.ExitCode);
            Assert.True(blocked.NetworkBlockedCount >= 1);
            Assert.NotEmpty(blocked.NetworkBlockedTargets);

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

        // 幂等重复 Dispose 不抛异常。
        session.Dispose();
        session.Dispose();
    }

    [Fact]
    public async Task NanocellFfi_QueuesPtcConcurrencyInRustAndPropagatesNativeCancelTokenOnDestroy()
    {
        string? libPath = NanocellNative.DiscoverLibraryPath(null);
        Assert.SkipWhen(libPath is null, "当前环境未构建 nanocell_ffi 原生动态库，跳过真实 P/Invoke 测试");

        GeminiSandboxSettingsRecord settings = new()
        {
            Enabled                = true,
            MaxConcurrentSandboxes = 4,
            MemoryLimitMb          = 128,
            VfsQuotaMb             = 64,
            ExecTimeoutSeconds     = 30,
            NativeLibraryPath      = libPath
        };

        GeminiStagedMediaTools staged = new(tools: null, browser: null, NullLogger<GeminiStagedMediaTools>.Instance);
        using NanocellSessionManager manager = new(settings, staged, NullLogger<NanocellSessionManager>.Instance);

        int inFlight = 0;
        int maxObserved = 0;
        RegisteredAgentTool queuedTool = new()
        {
            PluginId      = "test",
            PluginName    = "Test",
            Version       = "1.0.0",
            PluginEnabled = true,
            HostEnabled   = true,
            Definition = new AgentToolDefinition
            {
                Name             = "slow_echo",
                DisplayName      = "慢回显",
                Description      = "Sleep briefly and return n",
                ParametersSchema = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["n"] = new JsonObject { ["type"] = "integer" }
                    }
                },
                IsReadOnly      = true,
                AllowedSessions = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync    = async (_, args, ct) =>
                {
                    int current = Interlocked.Increment(ref inFlight);
                    int snapshot;
                    do
                    {
                        snapshot = Volatile.Read(ref maxObserved);
                        if (current <= snapshot) break;
                    }
                    while (Interlocked.CompareExchange(ref maxObserved, current, snapshot) != snapshot);

                    try
                    {
                        await Task.Delay(60, ct);
                        int n = args.TryGetProperty("n", out JsonElement el) && el.TryGetInt32(out int v) ? v : 0;
                        return AgentToolResult.Success(string.Create(CultureInfo.InvariantCulture, $"{{\"n\":{n}}}"));
                    }
                    finally
                    {
                        Interlocked.Decrement(ref inFlight);
                    }
                }
            }
        };

        TaskCompletionSource<bool> enteredWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> observedCancel = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RegisteredAgentTool waitCancelTool = new()
        {
            PluginId      = "test",
            PluginName    = "Test",
            Version       = "1.0.0",
            PluginEnabled = true,
            HostEnabled   = true,
            Definition = new AgentToolDefinition
            {
                Name             = "wait_cancel",
                DisplayName      = "等待取消",
                Description      = "Wait until cancelled",
                ParametersSchema = new JsonObject { ["type"] = "object" },
                IsReadOnly       = true,
                AllowedSessions  = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync     = async (_, _, ct) =>
                {
                    enteredWait.TrySetResult(true);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(15), ct);
                        return AgentToolResult.Success("completed");
                    }
                    catch (OperationCanceledException)
                    {
                        observedCancel.TrySetResult(true);
                        throw;
                    }
                }
            }
        };

        GeminiSessionKey key = GeminiSessionKey.Normalize(GeminiSessionKind.Private, default, USER_B);
        AgentToolInvocationContext ctx = new()
        {
            SessionKind = AgentSessionKind.Private,
            GroupId     = 0,
            SenderId    = USER_B,
            TurnId      = "turn-cancel"
        };

        ManagedSandboxSession session = manager.GetOrCreateSession(key, [queuedTool, waitCancelTool], [], ctx);

        // 1. 并发发起 6 路 PTC 调用：Rust 侧按 maxConcurrentPtc=4 排队执行，6 路全部成功且并发峰值不超过 4。
        NanocellExecResult queueRes = await session.ExecAsync(
            new NanocellExecRequest
            {
                Tier = "ts",
                Code = """
                    const results = await Promise.all([1, 2, 3, 4, 5, 6].map((n) => ptc.slow_echo({ n })));
                    if (results.some((r) => !r.ok)) throw new Error('queued PTC call failed');
                    return results.reduce((sum, r) => sum + r.data.n, 0);
                """
            },
            stdin: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, queueRes.ExitCode);
        Assert.Equal("21", queueRes.ValueJson);
        Assert.InRange(maxObserved, 1, ManagedSandboxSession.MAX_CONCURRENT_PTC_CALLS);

        // 2. 销毁会话触发 Rust abort_all + *_ex 原生取消令牌传播，阻塞中的宿主 PTC 工具须迅速收到 CancellationToken 取消。
        Task<NanocellExecResult> running = session.ExecAsync(
            new NanocellExecRequest
            {
                Tier = "ts",
                Code = "await ptc.wait_cancel({});"
            },
            stdin: null,
            TestContext.Current.CancellationToken);

        await enteredWait.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Task destroyTask = Task.Run(() => manager.DestroySession(key), TestContext.Current.CancellationToken);

        Assert.True(await observedCancel.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await destroyTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    private sealed class FixedPluginConfig<T> : IPluginConfig<T> where T : class
    {
        public FixedPluginConfig(T value) => Value = value;
        public T Value { get; }
    }

    private sealed class ApiBotAccessor : IBotAccessor
    {
        public ApiBotAccessor(IBotApi api) => Api = api;
        public IBotApi? Api { get; }
        public long SelfId => 900001;
        public IReadOnlyList<long> SuperUsers { get; } = [];
        public Task<MilkyCallResult> CallMilkyAsync(string action, JsonObject parameters, CancellationToken cancellationToken) =>
            Task.FromResult(new MilkyCallResult { StatusCode = 503, Body = "{}" });
    }

    private sealed class DummyPluginImages : IPluginImages
    {
        public byte[] RenderNotice(NoticeCard card) => throw new NotSupportedException();
        public byte[] RenderList(ListCard card) => throw new NotSupportedException();
        public byte[] RenderRanking(RankingCard card) => throw new NotSupportedException();
        public byte[] RenderInfo(InfoCard card) => throw new NotSupportedException();
        public byte[] RenderStatus(StatusCard card) => throw new NotSupportedException();
        public byte[] RenderDocument(DocumentCard card) => throw new NotSupportedException();
        public Task<RenderedDocument> RenderDocumentAsync(DocumentCard card, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public byte[] RenderFramed(FramedCard card) => throw new NotSupportedException();
    }

    private sealed class ThrowingBrowser : IPluginBrowser
    {
        public Task<IBrowserSession> OpenAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("不应在体积校验前启动浏览器");

        public Task<T> RunOfflineRenderAsync<T>(Func<PuppeteerSharp.IPage, Task<T>> action, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("不应在体积校验前启动浏览器");

        public Task ClearProfileAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public class ScriptedOutboundBotApi : DispatchProxy
    {
        private Queue<bool> _results = new();

        public static IBotApi Create(IEnumerable<bool> results)
        {
            IBotApi proxy = Create<IBotApi, ScriptedOutboundBotApi>();
            ScriptedOutboundBotApi instance = (ScriptedOutboundBotApi)proxy;
            instance._results = new Queue<bool>(results);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            // SAFE: DispatchProxy 调用接口方法时总会给出方法元数据。
            MethodInfo method = targetMethod!;
            if (method.ReturnType == typeof(ValueTask<SendMessageResult>))
            {
                bool ok = _results.Count > 0 && _results.Dequeue();
                return ValueTask.FromResult(
                    ok ? SendMessageResult.Ok(1) : SendMessageResult.Fail(ApiStatusCode.ProtocolError, "simulated send failure"));
            }

            throw new NotSupportedException($"Unexpected call: {method.Name}");
        }
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static byte[] CreateTinyPng(int seed)
    {
        using SkiaSharp.SKBitmap bmp = new(4, 4);
        bmp.Erase(new SkiaSharp.SKColor((byte)(seed * 17), (byte)(seed * 31), (byte)(seed * 47)));
        using SkiaSharp.SKImage img = SkiaSharp.SKImage.FromBitmap(bmp);
        using SkiaSharp.SKData data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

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
