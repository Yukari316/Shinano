using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Persistence;
using Shinano.Plugin.Gemini.Sandbox;

namespace Shinano.Plugin.Gemini.Media;

/// <summary>
/// Neiroha GPT-SoVITS 语音合成 HTTP 客户端与 Agent 工具集：
/// 直接对接 <c>/health</c>、<c>/v1/models</c>、<c>/v1/audio/voices</c>、<c>/v1/audio/speech</c>
/// 与可选的 <c>/api/gpt-sovits/clone/upload</c>（默认关闭，须在管理面板显式开启），
/// 并在内存中短期缓存音色目录以支持大规模音色列表的快速关键字检索与分页。
/// </summary>
public sealed class GeminiSpeechClient : IDisposable
{
    /// <summary>检索与分页查询可用音色列表的工具名。</summary>
    public const string TOOL_TTS_LIST_VOICES = "gemini_tts_list_voices";

    /// <summary>文本转语音并写入沙箱 VFS 的工具名。</summary>
    public const string TOOL_TTS_SYNTHESIZE = "gemini_tts_synthesize";

    /// <summary>上传参考音频即时克隆音色合成的工具名（受面板开关控制）。</summary>
    public const string TOOL_TTS_CLONE = "gemini_tts_clone";

    private const int DEFAULT_VOICE_LIMIT = 20;
    private const int MAX_VOICE_LIMIT     = 100;
    private static readonly TimeSpan VoiceCacheTtl = TimeSpan.FromSeconds(60);

    private readonly GeminiSpeechSettingsStore?     _settingsStore;
    private readonly NanocellSessionManager         _sandbox;
    private readonly TimeProvider                   _time;
    private readonly ILogger<GeminiSpeechClient>    _logger;
    private readonly HttpClient                     _http;
    private readonly Lock                           _cacheLock = new();
    private          VoiceCatalogCache?             _voiceCache;
    private          int                            _fileSequence;

    /// <summary>创建默认 GPT-SoVITS 客户端。</summary>
    public GeminiSpeechClient(
        GeminiSpeechSettingsStore   settingsStore,
        NanocellSessionManager      sandbox,
        TimeProvider                time,
        ILogger<GeminiSpeechClient> logger)
        : this(settingsStore, sandbox, time, logger, handler: null)
    {
    }

    /// <summary>创建可注入自定义 HTTP 处理器的客户端（供单元测试使用）。</summary>
    internal GeminiSpeechClient(
        GeminiSpeechSettingsStore?  settingsStore,
        NanocellSessionManager      sandbox,
        TimeProvider                time,
        ILogger<GeminiSpeechClient> logger,
        HttpMessageHandler?         handler)
    {
        _settingsStore = settingsStore;
        _sandbox       = sandbox;
        _time          = time;
        _logger        = logger;
        _http          = handler is not null
            ? new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>构造向宿主登记的全部 GPT-SoVITS Agent 工具定义。</summary>
    public IReadOnlyList<AgentToolDefinition> CreateDefinitions() =>
        [
            new AgentToolDefinition
            {
                Name             = TOOL_TTS_LIST_VOICES,
                DisplayName      = "搜索语音合成音色列表",
                Description      = "从 GPT-SoVITS 服务器按关键字搜索并分页列举可用音色（音色库可能较大，请传入 query 或 model 过滤）。",
                ParametersSchema = BuildListVoicesSchema(),
                IsReadOnly       = true,
                AllowedSessions  = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync     = ExecuteListVoicesToolAsync
            },
            new AgentToolDefinition
            {
                Name             = TOOL_TTS_SYNTHESIZE,
                DisplayName      = "语音合成（GPT-SoVITS）",
                Description      = "调用 GPT-SoVITS 将文本合成为语音文件并保存到沙箱 VFS（默认 /work/tts_*.mp3），随后可用 gemini_send_message 的 audio 类型发送到聊天。",
                ParametersSchema = BuildSynthesizeSchema(),
                IsReadOnly       = false,
                AllowedSessions  = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync     = ExecuteSynthesizeToolAsync
            },
            new AgentToolDefinition
            {
                Name             = TOOL_TTS_CLONE,
                DisplayName      = "参考音频即时音色克隆（GPT-SoVITS）",
                Description      = "使用沙箱中已有的参考音频与参考文本，通过 GPT-SoVITS 即时克隆音色并合成目标语音写入沙箱（仅当管理面板显式开启音色克隆时可用）。",
                ParametersSchema = BuildCloneSchema(),
                IsReadOnly       = false,
                AllowedSessions  = AgentSessionKind.Group | AgentSessionKind.Private,
                ExecuteAsync     = ExecuteCloneToolAsync
            }
        ];

    /// <summary>测试 GPT-SoVITS 服务端 <c>GET /health</c> 连通性。</summary>
    public async Task<SpeechHealthResult> CheckHealthAsync(string baseUrl, int timeoutSeconds, CancellationToken ct)
    {
        string root = NormalizeBaseUrl(baseUrl);
        if (root.Length == 0)
            return new SpeechHealthResult { Healthy = false, Message = "未配置 GPT-SoVITS 服务地址" };

        using CancellationTokenSource cts = CreateTimeoutCts(timeoutSeconds, ct);
        try
        {
            using HttpResponseMessage resp = await _http.GetAsync($"{root}/health", cts.Token);
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return new SpeechHealthResult
                {
                    Healthy = false,
                    Message = $"服务返回 HTTP {(int)resp.StatusCode}：{TrimSnippet(body)}"
                };
            }

            return new SpeechHealthResult
            {
                Healthy = true,
                Message = "连接正常",
                Detail  = TrimSnippet(body)
            };
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            return new SpeechHealthResult
            {
                Healthy = false,
                Message = $"连接失败：{exception.Message}"
            };
        }
    }

    /// <summary>拉取 GPT-SoVITS 可用音色集合（<c>GET /v1/models</c>）。</summary>
    public async Task<IReadOnlyList<string>> ListModelsAsync(string baseUrl, int timeoutSeconds, CancellationToken ct)
    {
        string root = NormalizeBaseUrl(baseUrl);
        if (root.Length == 0) return [];

        using CancellationTokenSource cts = CreateTimeoutCts(timeoutSeconds, ct);
        using HttpResponseMessage resp = await _http.GetAsync($"{root}/v1/models", cts.Token);
        string body = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"拉取音色集合失败（HTTP {(int)resp.StatusCode}）：{TrimSnippet(body)}");

        List<string> models = [];
        using JsonDocument doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("data", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in arr.EnumerateArray())
            {
                string id = ReadString(item, "id");
                if (id.Length > 0 && !models.Contains(id, StringComparer.OrdinalIgnoreCase))
                    models.Add(id);
            }
        }

        return models;
    }

    /// <summary>查询并按关键字过滤、分页返回 GPT-SoVITS 音色目录（<c>GET /v1/audio/voices</c>，带 60 秒内存缓存）。</summary>
    public async Task<SpeechVoicesPage> SearchVoicesAsync(
        string            baseUrl,
        string?           query,
        string?           modelFilter,
        int               offset,
        int               limit,
        int               timeoutSeconds,
        bool              forceRefresh,
        CancellationToken ct)
    {
        string root = NormalizeBaseUrl(baseUrl);
        if (root.Length == 0)
            throw new InvalidOperationException("尚未配置 GPT-SoVITS 服务地址");

        IReadOnlyList<SpeechVoiceInfo> catalog = await GetOrFetchVoiceCatalogAsync(root, timeoutSeconds, forceRefresh, ct);
        IEnumerable<SpeechVoiceInfo> filtered = catalog;
        string cleanModel = (modelFilter ?? string.Empty).Trim();
        if (cleanModel.Length > 0)
            filtered = filtered.Where(v => string.Equals(v.Model, cleanModel, StringComparison.OrdinalIgnoreCase));

        string cleanQuery = (query ?? string.Empty).Trim();
        if (cleanQuery.Length > 0)
        {
            filtered = filtered.Where(v =>
                v.Id.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase)
                || v.Name.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase)
                || v.Model.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase)
                || v.Description.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase));
        }

        SpeechVoiceInfo[] all = [.. filtered];
        int safeOffset = Math.Max(0, offset);
        int safeLimit = Math.Clamp(limit, 1, MAX_VOICE_LIMIT);
        SpeechVoiceInfo[] page = [.. all.Skip(safeOffset).Take(safeLimit)];
        string[] models =
        [
            .. catalog.Select(v => v.Model)
                      .Where(m => m.Length > 0)
                      .Distinct(StringComparer.OrdinalIgnoreCase)
                      .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
        ];

        return new SpeechVoicesPage
        {
            Total  = all.Length,
            Offset = safeOffset,
            Limit  = safeLimit,
            Models = models,
            Items  = page
        };
    }

    /// <summary>调用 <c>POST /v1/audio/speech</c> 合成语音并返回音频字节与 MIME 类型。</summary>
    public async Task<SpeechAudioResult> SynthesizeAsync(
        string            baseUrl,
        string            text,
        string            model,
        string            voice,
        string            responseFormat,
        double            speed,
        string?           textLang,
        int               timeoutSeconds,
        CancellationToken ct)
    {
        string root = NormalizeBaseUrl(baseUrl);
        if (root.Length == 0)
            throw new InvalidOperationException("尚未配置 GPT-SoVITS 服务地址");

        JsonObject payload = new()
        {
            ["model"]           = string.IsNullOrWhiteSpace(model) ? "default" : model.Trim(),
            ["voice"]           = voice.Trim(),
            ["input"]           = text,
            ["response_format"] = responseFormat,
            ["speed"]           = Math.Clamp(speed, 0.5, 2.0)
        };
        if (!string.IsNullOrWhiteSpace(textLang))
            payload["text_lang"] = textLang.Trim();

        using CancellationTokenSource cts = CreateTimeoutCts(timeoutSeconds, ct);
        using HttpRequestMessage req = new(HttpMethod.Post, $"{root}/v1/audio/speech")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };

        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            string err = await resp.Content.ReadAsStringAsync(cts.Token);
            throw new InvalidOperationException($"GPT-SoVITS 合成失败（HTTP {(int)resp.StatusCode}）：{TrimSnippet(err)}");
        }

        byte[] audio = await resp.Content.ReadAsByteArrayAsync(cts.Token);
        if (audio.Length == 0)
            throw new InvalidOperationException("GPT-SoVITS 返回了空音频");

        string mime = resp.Content.Headers.ContentType?.MediaType ?? MimeForFormat(responseFormat);
        return new SpeechAudioResult
        {
            AudioBytes = audio,
            MediaType  = mime,
            Format     = responseFormat
        };
    }

    /// <summary>调用 <c>POST /api/gpt-sovits/clone/upload</c> 执行即时参考音频克隆合成。</summary>
    public async Task<SpeechAudioResult> CloneVoiceAsync(
        string            baseUrl,
        string            text,
        string            textLang,
        string            promptText,
        string            promptLang,
        byte[]            refAudioBytes,
        string            refAudioFileName,
        string            responseFormat,
        double            speed,
        string?           speaker,
        int               timeoutSeconds,
        CancellationToken ct)
    {
        string root = NormalizeBaseUrl(baseUrl);
        if (root.Length == 0)
            throw new InvalidOperationException("尚未配置 GPT-SoVITS 服务地址");

        using MultipartFormDataContent form = new();
        form.Add(new StringContent(text), "text");
        form.Add(new StringContent(textLang), "text_lang");
        form.Add(new StringContent(promptText), "prompt_text");
        form.Add(new StringContent(promptLang), "prompt_lang");
        form.Add(new StringContent(responseFormat), "response_format");
        form.Add(new StringContent(Math.Clamp(speed, 0.5, 2.0).ToString("0.##", CultureInfo.InvariantCulture)), "speed");
        if (!string.IsNullOrWhiteSpace(speaker))
            form.Add(new StringContent(speaker.Trim()), "speaker");

        ByteArrayContent fileContent = new(refAudioBytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/octet-stream");
        form.Add(fileContent, "ref_audio", Path.GetFileName(refAudioFileName));

        using CancellationTokenSource cts = CreateTimeoutCts(timeoutSeconds, ct);
        using HttpResponseMessage resp = await _http.PostAsync($"{root}/api/gpt-sovits/clone/upload", form, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            string err = await resp.Content.ReadAsStringAsync(cts.Token);
            throw new InvalidOperationException($"GPT-SoVITS 音色克隆合成失败（HTTP {(int)resp.StatusCode}）：{TrimSnippet(err)}");
        }

        byte[] audio = await resp.Content.ReadAsByteArrayAsync(cts.Token);
        if (audio.Length == 0)
            throw new InvalidOperationException("GPT-SoVITS 音色克隆返回了空音频");

        string mime = resp.Content.Headers.ContentType?.MediaType ?? MimeForFormat(responseFormat);
        return new SpeechAudioResult
        {
            AudioBytes = audio,
            MediaType  = mime,
            Format     = responseFormat
        };
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    private async Task<AgentToolResult> ExecuteListVoicesToolAsync(
        AgentToolInvocationContext context,
        JsonElement                arguments,
        CancellationToken          cancellationToken)
    {
        GeminiSpeechSettingsRecord settings = _settingsStore?.Current ?? new GeminiSpeechSettingsRecord();
        if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.BaseUrl))
            return AgentToolResult.Failure("语音合成（GPT-SoVITS）当前未启用或未配置服务地址。");

        string query = ReadString(arguments, "query");
        string model = ReadString(arguments, "model");
        int offset = Math.Max(0, TryReadInt(arguments, "offset") ?? 0);
        int limit = Math.Clamp(TryReadInt(arguments, "limit") ?? DEFAULT_VOICE_LIMIT, 1, 50);

        try
        {
            SpeechVoicesPage page = await SearchVoicesAsync(
                settings.BaseUrl,
                query,
                model,
                offset,
                limit,
                settings.TimeoutSeconds,
                forceRefresh: false,
                cancellationToken);
            return AgentToolResult.Success(
                JsonSerializer.Serialize(
                    new
                    {
                        defaultModel = settings.DefaultModel,
                        defaultVoice = settings.DefaultVoice,
                        total        = page.Total,
                        offset       = page.Offset,
                        limit        = page.Limit,
                        models       = page.Models,
                        voices       = page.Items
                    }));
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "查询 GPT-SoVITS 音色列表失败");
            return AgentToolResult.Failure($"查询音色列表失败：{exception.Message}");
        }
    }

    private async Task<AgentToolResult> ExecuteSynthesizeToolAsync(
        AgentToolInvocationContext context,
        JsonElement                arguments,
        CancellationToken          cancellationToken)
    {
        GeminiSpeechSettingsRecord settings = _settingsStore?.Current ?? new GeminiSpeechSettingsRecord();
        if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.BaseUrl))
            return AgentToolResult.Failure("语音合成（GPT-SoVITS）当前未启用或未配置服务地址。");

        string text = ReadString(arguments, "text");
        if (text.Length == 0)
            return AgentToolResult.Failure("缺少必填参数 text");
        if (text.Length > settings.MaxCharacters)
            return AgentToolResult.Failure($"待合成文本长度（{text.Length} 字）超出单次上限（{settings.MaxCharacters} 字）");

        string model = ReadString(arguments, "model");
        if (model.Length == 0) model = settings.DefaultModel ?? "default";
        string voice = ReadString(arguments, "voice");
        if (voice.Length == 0) voice = settings.DefaultVoice ?? string.Empty;
        if (voice.Length == 0)
            return AgentToolResult.Failure("未指定音色且未在面板配置默认音色，请先调用 gemini_tts_list_voices 选择音色");

        string format = ReadString(arguments, "format").ToLowerInvariant();
        if (format.Length == 0) format = settings.ResponseFormat ?? "mp3";
        double speed = TryReadDouble(arguments, "speed") ?? settings.Speed;
        string textLang = ReadString(arguments, "text_lang");

        try
        {
            SpeechAudioResult audio = await SynthesizeAsync(
                settings.BaseUrl,
                text,
                model,
                voice,
                format,
                speed,
                textLang.Length > 0 ? textLang : null,
                settings.TimeoutSeconds,
                cancellationToken);

            string outputPath = ResolveOutputPath(ReadString(arguments, "output_path"), format);
            WriteAudioToSandbox(context, outputPath, audio.AudioBytes);

            return AgentToolResult.Success(
                JsonSerializer.Serialize(
                    new
                    {
                        path      = outputPath,
                        bytes     = audio.AudioBytes.Length,
                        mediaType = audio.MediaType,
                        model,
                        voice
                    }));
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "GPT-SoVITS 语音合成失败");
            return AgentToolResult.Failure($"语音合成失败：{exception.Message}");
        }
    }

    private async Task<AgentToolResult> ExecuteCloneToolAsync(
        AgentToolInvocationContext context,
        JsonElement                arguments,
        CancellationToken          cancellationToken)
    {
        GeminiSpeechSettingsRecord settings = _settingsStore?.Current ?? new GeminiSpeechSettingsRecord();
        if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.BaseUrl))
            return AgentToolResult.Failure("语音合成（GPT-SoVITS）当前未启用或未配置服务地址。");
        if (!settings.AllowVoiceClone)
            return AgentToolResult.Failure("即时参考音频克隆功能已关闭，如需使用请由管理员在 Gemini 面板中显式开启。");

        string text = ReadString(arguments, "text");
        string promptText = ReadString(arguments, "prompt_text");
        string refAudioPath = ReadString(arguments, "ref_audio_path");
        if (text.Length == 0 || promptText.Length == 0 || refAudioPath.Length == 0)
            return AgentToolResult.Failure("必须提供 text、prompt_text 与 ref_audio_path（沙箱内参考音频路径）");
        if (text.Length > settings.MaxCharacters)
            return AgentToolResult.Failure($"待合成文本长度超出单次上限（{settings.MaxCharacters} 字）");

        string textLang = ReadString(arguments, "text_lang");
        if (textLang.Length == 0) textLang = "auto";
        string promptLang = ReadString(arguments, "prompt_lang");
        if (promptLang.Length == 0) promptLang = "auto";
        string format = ReadString(arguments, "format").ToLowerInvariant();
        if (format.Length == 0) format = settings.ResponseFormat ?? "mp3";
        double speed = TryReadDouble(arguments, "speed") ?? settings.Speed;
        string speaker = ReadString(arguments, "speaker");

        TurnSandboxBinding? binding = _sandbox.TryGetTurnBinding(context.TurnId);
        if (binding is null)
            return AgentToolResult.Failure("当前对话轮未绑定沙箱工作区");

        ManagedSandboxSession? session = _sandbox.TryGetExistingSession(binding.SessionKey);
        if (session is null)
            return AgentToolResult.Failure($"找不到参考音频 {refAudioPath}（沙箱工作区尚未初始化）");

        byte[] refBytes;
        try
        {
            refBytes = session.ReadFile(refAudioPath);
        }
        catch (Exception exception)
        {
            return AgentToolResult.Failure($"读取沙箱参考音频 {refAudioPath} 失败：{exception.Message}");
        }

        try
        {
            SpeechAudioResult audio = await CloneVoiceAsync(
                settings.BaseUrl,
                text,
                textLang,
                promptText,
                promptLang,
                refBytes,
                Path.GetFileName(refAudioPath),
                format,
                speed,
                speaker.Length > 0 ? speaker : null,
                settings.TimeoutSeconds,
                cancellationToken);

            string outputPath = ResolveOutputPath(ReadString(arguments, "output_path"), format);
            session.WriteFile(outputPath, audio.AudioBytes, recursive: true);

            return AgentToolResult.Success(
                JsonSerializer.Serialize(
                    new
                    {
                        path      = outputPath,
                        bytes     = audio.AudioBytes.Length,
                        mediaType = audio.MediaType
                    }));
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "GPT-SoVITS 即时音色克隆失败");
            return AgentToolResult.Failure($"音色克隆合成失败：{exception.Message}");
        }
    }

    private void WriteAudioToSandbox(AgentToolInvocationContext context, string outputPath, byte[] bytes)
    {
        TurnSandboxBinding binding = _sandbox.TryGetTurnBinding(context.TurnId)
            ?? throw new InvalidOperationException("当前对话轮未绑定沙箱上下文，无法保存合成语音");
        ManagedSandboxSession session = _sandbox.GetOrCreateSession(
            binding.SessionKey,
            binding.ActiveTools,
            binding.IncomingAttachments,
            binding.InvocationContext);
        session.WriteFile(outputPath, bytes, recursive: true);
    }

    private string ResolveOutputPath(string requested, string format)
    {
        if (requested.Length > 0 && requested.StartsWith('/'))
            return requested;

        int seq = Interlocked.Increment(ref _fileSequence);
        string ext = format is "wav" or "ogg" or "opus" or "aac" or "flac" ? format : "mp3";
        return string.Create(CultureInfo.InvariantCulture, $"/work/tts_{seq}.{ext}");
    }

    private async Task<IReadOnlyList<SpeechVoiceInfo>> GetOrFetchVoiceCatalogAsync(
        string            root,
        int               timeoutSeconds,
        bool              forceRefresh,
        CancellationToken ct)
    {
        DateTimeOffset now = _time.GetUtcNow();
        if (!forceRefresh)
        {
            lock (_cacheLock)
            {
                if (_voiceCache is not null
                    && string.Equals(_voiceCache.BaseUrl, root, StringComparison.OrdinalIgnoreCase)
                    && now < _voiceCache.ExpiresAt)
                {
                    return _voiceCache.Items;
                }
            }
        }

        using CancellationTokenSource cts = CreateTimeoutCts(timeoutSeconds, ct);
        using HttpResponseMessage resp = await _http.GetAsync($"{root}/v1/audio/voices", cts.Token);
        string body = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"拉取 GPT-SoVITS 音色列表失败（HTTP {(int)resp.StatusCode}）：{TrimSnippet(body)}");

        List<SpeechVoiceInfo> items = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement listEl = doc.RootElement.TryGetProperty("data", out JsonElement dataArr) && dataArr.ValueKind == JsonValueKind.Array
            ? dataArr
            : doc.RootElement.TryGetProperty("voices", out JsonElement voicesArr) && voicesArr.ValueKind == JsonValueKind.Array
                ? voicesArr
                : default;

        if (listEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in listEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string s = item.GetString()?.Trim() ?? string.Empty;
                    if (s.Length > 0 && seen.Add(s))
                        items.Add(new SpeechVoiceInfo { Id = s, Name = s, Model = "default" });
                    continue;
                }

                if (item.ValueKind != JsonValueKind.Object) continue;
                string id = ReadString(item, "voice_id");
                if (id.Length == 0) id = ReadString(item, "id");
                if (id.Length == 0) id = ReadString(item, "name");
                if (id.Length == 0) continue;

                string model = ReadString(item, "model");
                if (model.Length == 0) model = "default";
                string dedupKey = $"{model}|{id}";
                if (!seen.Add(dedupKey)) continue;

                string name = ReadString(item, "name");
                if (name.Length == 0) name = id;
                items.Add(
                    new SpeechVoiceInfo
                    {
                        Id          = id,
                        Name        = name,
                        Model       = model,
                        TaskMode    = ReadString(item, "task_mode"),
                        Description = ReadString(item, "description")
                    });
            }
        }

        items.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        lock (_cacheLock)
        {
            _voiceCache = new VoiceCatalogCache
            {
                BaseUrl   = root,
                ExpiresAt = now + VoiceCacheTtl,
                Items     = items
            };
        }

        return items;
    }

    private static CancellationTokenSource CreateTimeoutCts(int timeoutSeconds, CancellationToken ct)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 300)));
        return cts;
    }

    private static string NormalizeBaseUrl(string? raw) => (raw ?? string.Empty).Trim().TrimEnd('/');

    private static string MimeForFormat(string format) =>
        format.ToLowerInvariant() switch
        {
            "wav"  => "audio/wav",
            "ogg"  => "audio/ogg",
            "opus" => "audio/opus",
            "flac" => "audio/flac",
            "aac"  => "audio/aac",
            _      => "audio/mpeg"
        };

    private static string TrimSnippet(string text)
    {
        string compact = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length > 240 ? compact[..240] + "…" : compact;
    }

    private static JsonObject BuildListVoicesSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["query"]  = new JsonObject { ["type"] = "string", ["description"] = "按音色 ID、名称或描述过滤的关键字。" },
                ["model"]  = new JsonObject { ["type"] = "string", ["description"] = "可选：按音色集合（model）过滤。" },
                ["offset"] = new JsonObject { ["type"] = "integer", ["description"] = "分页起始位置（默认 0）。", ["minimum"] = 0 },
                ["limit"]  = new JsonObject { ["type"] = "integer", ["description"] = "每页返回条数（1-50，默认 20）。", ["minimum"] = 1, ["maximum"] = 50 }
            }
        };

    private static JsonObject BuildSynthesizeSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["text"]        = new JsonObject { ["type"] = "string", ["description"] = "待合成为语音的文本内容。" },
                ["voice"]       = new JsonObject { ["type"] = "string", ["description"] = "音色 ID（省略时使用面板默认音色）。" },
                ["model"]       = new JsonObject { ["type"] = "string", ["description"] = "音色集合名称（省略时使用面板默认集合）。" },
                ["format"]      = new JsonObject { ["type"] = "string", ["description"] = "音频格式（mp3/wav/ogg/opus/flac）。" },
                ["speed"]       = new JsonObject { ["type"] = "number", ["description"] = "语速倍率（0.5-2.0）。" },
                ["text_lang"]   = new JsonObject { ["type"] = "string", ["description"] = "可选语言提示（如 zh、en、ja、auto）。" },
                ["output_path"] = new JsonObject { ["type"] = "string", ["description"] = "写入沙箱 VFS 的路径（省略则自动生成 /work/tts_*.mp3）。" }
            },
            ["required"] = new JsonArray("text")
        };

    private static JsonObject BuildCloneSchema() =>
        new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["text"]           = new JsonObject { ["type"] = "string", ["description"] = "待合成目标文本。" },
                ["prompt_text"]    = new JsonObject { ["type"] = "string", ["description"] = "参考音频对应的准确台词文本。" },
                ["ref_audio_path"] = new JsonObject { ["type"] = "string", ["description"] = "沙箱 VFS 中的参考音频路径（如 /inbox/voice_1.wav）。" },
                ["text_lang"]      = new JsonObject { ["type"] = "string", ["description"] = "目标文本语言（默认 auto）。" },
                ["prompt_lang"]    = new JsonObject { ["type"] = "string", ["description"] = "参考文本语言（默认 auto）。" },
                ["format"]         = new JsonObject { ["type"] = "string", ["description"] = "输出格式（默认 mp3）。" },
                ["speed"]          = new JsonObject { ["type"] = "number", ["description"] = "语速倍率（0.5-2.0）。" },
                ["speaker"]        = new JsonObject { ["type"] = "string", ["description"] = "可选说话人标识。" },
                ["output_path"]    = new JsonObject { ["type"] = "string", ["description"] = "写入沙箱 VFS 的目标路径。" }
            },
            ["required"] = new JsonArray("text", "prompt_text", "ref_audio_path")
        };

    private static string ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static int? TryReadInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v))
            return v;
        return null;
    }

    private static double? TryReadDouble(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double v))
            return v;
        return null;
    }

    private sealed class VoiceCatalogCache
    {
        public required string                        BaseUrl   { get; init; }
        public required DateTimeOffset                ExpiresAt { get; init; }
        public required IReadOnlyList<SpeechVoiceInfo> Items    { get; init; }
    }
}

/// <summary>GPT-SoVITS 健康检查结果。</summary>
public sealed class SpeechHealthResult
{
    /// <summary>是否健康可用。</summary>
    public bool Healthy { get; init; }

    /// <summary>状态摘要。</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>服务返回的附加信息。</summary>
    public string Detail { get; init; } = string.Empty;
}

/// <summary>单个 GPT-SoVITS 音色条目。</summary>
public sealed class SpeechVoiceInfo
{
    /// <summary>音色 ID。</summary>
    public required string Id { get; init; }

    /// <summary>音色展示名。</summary>
    public required string Name { get; init; }

    /// <summary>所属音色集合。</summary>
    public string Model { get; init; } = "default";

    /// <summary>任务模式（可选）。</summary>
    public string TaskMode { get; init; } = string.Empty;

    /// <summary>描述说明（可选）。</summary>
    public string Description { get; init; } = string.Empty;
}

/// <summary>音色分页搜索结果。</summary>
public sealed class SpeechVoicesPage
{
    /// <summary>匹配总条数。</summary>
    public int Total { get; init; }

    /// <summary>当前分页偏移。</summary>
    public int Offset { get; init; }

    /// <summary>每页上限。</summary>
    public int Limit { get; init; }

    /// <summary>目录中存在的全部音色集合名。</summary>
    public IReadOnlyList<string> Models { get; init; } = [];

    /// <summary>当前页音色列表。</summary>
    public IReadOnlyList<SpeechVoiceInfo> Items { get; init; } = [];
}

/// <summary>语音合成输出结果。</summary>
public sealed class SpeechAudioResult
{
    /// <summary>音频原始字节。</summary>
    public required byte[] AudioBytes { get; init; }

    /// <summary>MIME 类型。</summary>
    public required string MediaType { get; init; }

    /// <summary>音频格式标识。</summary>
    public required string Format { get; init; }
}
