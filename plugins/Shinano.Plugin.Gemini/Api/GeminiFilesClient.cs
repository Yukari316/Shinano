using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Shinano.Plugin.Gemini.Chat;

namespace Shinano.Plugin.Gemini.Api;

/// <summary>
/// Gemini Files API 客户端：优先将所有入站与工具返回的多模态内容（图片、音频、视频、PDF）以可续传协议上传至
/// <c>/upload/v1beta/files</c>，等待远端处理进入 <c>ACTIVE</c> 状态后返回轻量 URI 引用，避免 Interactions API
/// 因大体积内联 base64 负载在轮询期间超时；按对话会话对 SHA-256 哈希去重，并在会话结束时 best-effort 删除远端文件。
/// 若远端不支持 Files API 或瞬时失败，且媒体不超过 14 MiB，自动回退为内联字节。
/// </summary>
public sealed class GeminiFilesClient : IDisposable
{
    /// <summary>Files API 允许单文件上传的安全上限（100 MiB）。</summary>
    public const long MAX_UPLOAD_BYTES = 100L * 1024 * 1024;

    private const string API_KEY_HEADER                     = "x-goog-api-key";
    private const string UPLOAD_URL_HEADER                  = "X-Goog-Upload-URL";
    private const int    UPLOAD_TIMEOUT_SEC                 = 90;
    private const int    POLL_ACTIVE_MAX_WAIT_SEC           = 60;
    private const int    DELETE_TIMEOUT_SEC                 = 15;
    private const int    POOLED_CONNECTION_LIFETIME_MIN     = 10;
    private const int    POOLED_CONNECTION_IDLE_TIMEOUT_SEC = 90;

    private readonly ILogger<GeminiFilesClient>                                   _logger;
    private readonly TimeProvider                                                 _time;
    private readonly Func<string, HttpMessageHandler>?                            _handlerFactory;
    private readonly Func<TimeSpan, CancellationToken, Task>                      _delayAsync;
    private readonly ConcurrentDictionary<string, HttpClient>                     _clients      = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<GeminiSessionKey, SessionUploadedFiles> _sessionFiles = new();

    /// <summary>创建默认 Files API 客户端。</summary>
    public GeminiFilesClient(ILogger<GeminiFilesClient> logger, TimeProvider time)
        : this(logger, time, handlerFactory: null, delayAsync: null)
    {
    }

    /// <summary>创建可注入自定义消息处理器与等待委托的客户端（供单元测试使用）。</summary>
    internal GeminiFilesClient(
        ILogger<GeminiFilesClient>                logger,
        TimeProvider?                             time           = null,
        Func<string, HttpMessageHandler>?         handlerFactory = null,
        Func<TimeSpan, CancellationToken, Task>?  delayAsync     = null)
    {
        _logger         = logger;
        _time           = time ?? TimeProvider.System;
        _handlerFactory = handlerFactory;
        _delayAsync     = delayAsync ?? ((delay, ct) => Task.Delay(delay, _time, ct));
    }

    /// <summary>
    /// 优先通过 Gemini Files API 上传单个媒体并返回仅含 URI 的 <see cref="GeminiMediaPart" />；
    /// 同会话相同内容（SHA-256 + MIME）自动复用已有 URI；
    /// 上传失败时若原始字节不超过 14 MiB，回退返回内联字节部件，否则返回 null。
    /// </summary>
    public async Task<GeminiMediaPart?> UploadOrFallbackAsync(
        GeminiSessionKey  sessionKey,
        string            baseUrl,
        string            proxyUrl,
        string            apiKey,
        GeminiMediaPart   media,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(media.FileUri))
            return media;

        if (media.Data.Length == 0)
            return null;

        if (media.Data.Length > MAX_UPLOAD_BYTES)
        {
            _logger.LogWarning("媒体体积超出 Gemini Files API 安全上限（{Bytes} 字节），放弃上传", media.Data.Length);
            return null;
        }

        string digest = Convert.ToHexString(SHA256.HashData(media.Data));
        string cacheKey = $"{media.MediaType}|{digest}";
        SessionUploadedFiles bucket = _sessionFiles.GetOrAdd(sessionKey, static _ => new SessionUploadedFiles());

        if (bucket.TryGet(cacheKey, out UploadedFileRecord? cached))
        {
            return new GeminiMediaPart
            {
                Kind           = media.Kind,
                MediaType      = media.MediaType,
                FileUri        = cached.Uri,
                RemoteFileName = cached.Name,
                DisplayName    = media.DisplayName
            };
        }

        try
        {
            UploadedFileRecord uploaded = await UploadResumableAsync(
                baseUrl,
                proxyUrl,
                apiKey,
                media.Data,
                media.MediaType,
                media.DisplayName,
                cancellationToken);
            bucket.Record(cacheKey, uploaded, baseUrl, proxyUrl, apiKey);
            return new GeminiMediaPart
            {
                Kind           = media.Kind,
                MediaType      = media.MediaType,
                FileUri        = uploaded.Uri,
                RemoteFileName = uploaded.Name,
                DisplayName    = media.DisplayName
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (media.Data.Length <= GeminiApiClient.MAX_INLINE_MEDIA_BYTES)
            {
                _logger.LogWarning(
                    "Gemini Files API 上传失败，回退为内联 base64 发送（{MediaType}，{Bytes} 字节）：{Reason}",
                    media.MediaType,
                    media.Data.Length,
                    exception.Message);
                return media;
            }

            _logger.LogWarning(
                "Gemini Files API 上传失败且媒体超过内联上限（{MediaType}，{Bytes} 字节）：{Reason}",
                media.MediaType,
                media.Data.Length,
                exception.Message);
            return null;
        }
    }

    /// <summary>批量上传媒体列表并保留原始顺序，自动跳过上传失败且超出内联上限的条目。</summary>
    public async Task<IReadOnlyList<GeminiMediaPart>> UploadBatchOrFallbackAsync(
        GeminiSessionKey               sessionKey,
        string                         baseUrl,
        string                         proxyUrl,
        string                         apiKey,
        IReadOnlyList<GeminiMediaPart> items,
        CancellationToken              cancellationToken)
    {
        if (items.Count == 0)
            return [];

        List<GeminiMediaPart> result = new(items.Count);
        foreach (GeminiMediaPart item in items)
        {
            GeminiMediaPart? prepared = await UploadOrFallbackAsync(
                sessionKey,
                baseUrl,
                proxyUrl,
                apiKey,
                item,
                cancellationToken);
            if (prepared is not null)
                result.Add(prepared);
        }

        return result;
    }

    /// <summary>安排在后台 best-effort 删除指定会话上传到 Gemini Files API 的全部远端文件。</summary>
    public void ScheduleDeleteSessionFiles(GeminiSessionKey sessionKey)
    {
        if (!_sessionFiles.TryRemove(sessionKey, out SessionUploadedFiles? bucket))
            return;

        IReadOnlyList<(string BaseUrl, string ProxyUrl, string ApiKey, string RemoteName)> targets = bucket.SnapshotTargets();
        if (targets.Count == 0)
            return;

        _ = Task.Run(() => DeleteTargetsBestEffortAsync(targets));
    }

    /// <summary>同步等待 best-effort 删除指定会话的全部远端文件（供关闭与单元测试使用）。</summary>
    public async Task DeleteSessionFilesAsync(GeminiSessionKey sessionKey)
    {
        if (!_sessionFiles.TryRemove(sessionKey, out SessionUploadedFiles? bucket))
            return;

        IReadOnlyList<(string BaseUrl, string ProxyUrl, string ApiKey, string RemoteName)> targets = bucket.SnapshotTargets();
        if (targets.Count == 0)
            return;

        await DeleteTargetsBestEffortAsync(targets);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (HttpClient client in _clients.Values)
            client.Dispose();
        _clients.Clear();
        _sessionFiles.Clear();
    }

    private async Task<UploadedFileRecord> UploadResumableAsync(
        string            baseUrl,
        string            proxyUrl,
        string            apiKey,
        byte[]            data,
        string            mediaType,
        string?           displayName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("尚未配置 Gemini API Key");

        string root = NormalizeBaseUrl(baseUrl);
        HttpClient client = GetClient(proxyUrl);
        using CancellationTokenSource uploadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        uploadCts.CancelAfter(TimeSpan.FromSeconds(UPLOAD_TIMEOUT_SEC));

        // 第一步：发起 resumable 会话，获取上传目标 URL。
        string startUrl = $"{root}/upload/v1beta/files";
        JsonObject metadata = new()
        {
            ["file"] = new JsonObject
            {
                ["display_name"] = string.IsNullOrWhiteSpace(displayName) ? "shinano-media" : displayName.Trim()
            }
        };

        string uploadUrl;
        using (HttpRequestMessage startReq = new(HttpMethod.Post, startUrl)
        {
            Content = new StringContent(metadata.ToJsonString(), Encoding.UTF8, "application/json")
        })
        {
            startReq.Headers.TryAddWithoutValidation(API_KEY_HEADER, apiKey.Trim());
            startReq.Headers.TryAddWithoutValidation("X-Goog-Upload-Protocol", "resumable");
            startReq.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "start");
            startReq.Headers.TryAddWithoutValidation("X-Goog-Upload-Header-Content-Length", data.Length.ToString(CultureInfo.InvariantCulture));
            startReq.Headers.TryAddWithoutValidation("X-Goog-Upload-Header-Content-Type", mediaType);

            using HttpResponseMessage startResp = await client.SendAsync(startReq, HttpCompletionOption.ResponseHeadersRead, uploadCts.Token);
            if (!startResp.IsSuccessStatusCode)
            {
                string errBody = await startResp.Content.ReadAsStringAsync(uploadCts.Token);
                throw new InvalidOperationException($"Files API 发起上传失败（HTTP {(int)startResp.StatusCode}）：{TrimSnippet(errBody)}");
            }

            if (!TryGetHeader(startResp.Headers, UPLOAD_URL_HEADER, out uploadUrl))
                throw new InvalidOperationException("Files API 响应缺少 X-Goog-Upload-URL 请求头");
        }

        // 第二步：一次性提交原始字节并结束上传。
        string finalizeBody;
        using (HttpRequestMessage uploadReq = new(HttpMethod.Post, uploadUrl)
        {
            Content = new ByteArrayContent(data)
        })
        {
            uploadReq.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
            uploadReq.Headers.TryAddWithoutValidation("X-Goog-Upload-Offset", "0");
            uploadReq.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "upload, finalize");

            using HttpResponseMessage uploadResp = await client.SendAsync(uploadReq, HttpCompletionOption.ResponseHeadersRead, uploadCts.Token);
            finalizeBody = await uploadResp.Content.ReadAsStringAsync(uploadCts.Token);
            if (!uploadResp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Files API 传输字节失败（HTTP {(int)uploadResp.StatusCode}）：{TrimSnippet(finalizeBody)}");
        }

        UploadedFileRecord record = ParseFileRecord(finalizeBody);
        if (string.Equals(record.State, "ACTIVE", StringComparison.OrdinalIgnoreCase) || record.State.Length == 0)
            return record;

        if (string.Equals(record.State, "FAILED", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Files API 处理文件失败（{record.Name}）");

        // 第三步：视频或大型音频可能处于 PROCESSING，轮询至 ACTIVE。
        return await WaitUntilActiveAsync(client, root, apiKey, record, cancellationToken);
    }

    private async Task<UploadedFileRecord> WaitUntilActiveAsync(
        HttpClient         client,
        string             root,
        string             apiKey,
        UploadedFileRecord initial,
        CancellationToken  cancellationToken)
    {
        DateTimeOffset deadline = _time.GetUtcNow() + TimeSpan.FromSeconds(POLL_ACTIVE_MAX_WAIT_SEC);
        string statusPath = initial.Name.StartsWith("files/", StringComparison.OrdinalIgnoreCase)
            ? initial.Name
            : $"files/{initial.Name}";
        string pollUrl = $"{root}/v1beta/{statusPath}";

        int attempt = 0;
        while (true)
        {
            TimeSpan remaining = deadline - _time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                throw new InvalidOperationException($"等待 Files API 文件 {initial.Name} 就绪超时");

            TimeSpan delay = TimeSpan.FromSeconds(Math.Min(3, 1 + attempt));
            if (delay > remaining) delay = remaining;
            await _delayAsync(delay, cancellationToken);
            attempt++;

            using CancellationTokenSource reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            reqCts.CancelAfter(TimeSpan.FromSeconds(15));

            using HttpRequestMessage req = new(HttpMethod.Get, pollUrl);
            req.Headers.TryAddWithoutValidation(API_KEY_HEADER, apiKey.Trim());
            using HttpResponseMessage resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            string body = await resp.Content.ReadAsStringAsync(reqCts.Token);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"查询 Files API 状态失败（HTTP {(int)resp.StatusCode}）：{TrimSnippet(body)}");

            UploadedFileRecord latest = ParseFileRecord(body);
            if (string.Equals(latest.State, "ACTIVE", StringComparison.OrdinalIgnoreCase))
                return latest;
            if (string.Equals(latest.State, "FAILED", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Files API 远端处理文件失败（{initial.Name}）");
        }
    }

    private async Task DeleteTargetsBestEffortAsync(
        IReadOnlyList<(string BaseUrl, string ProxyUrl, string ApiKey, string RemoteName)> targets)
    {
        foreach ((string baseUrl, string proxyUrl, string apiKey, string remoteName) in targets)
        {
            if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(remoteName))
                continue;

            try
            {
                string root = NormalizeBaseUrl(baseUrl);
                string path = remoteName.StartsWith("files/", StringComparison.OrdinalIgnoreCase)
                    ? remoteName
                    : $"files/{remoteName}";
                string deleteUrl = $"{root}/v1beta/{path}";

                HttpClient client = GetClient(proxyUrl);
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(DELETE_TIMEOUT_SEC));
                using HttpRequestMessage req = new(HttpMethod.Delete, deleteUrl);
                req.Headers.TryAddWithoutValidation(API_KEY_HEADER, apiKey.Trim());
                using HttpResponseMessage resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                _logger.LogDebug(
                    "清理 Gemini Files API 文件：{RemoteName} -> HTTP {StatusCode}",
                    remoteName,
                    (int)resp.StatusCode);
            }
            catch (Exception exception)
            {
                _logger.LogDebug("清理 Gemini Files API 文件 {RemoteName} 失败（已忽略）：{Reason}", remoteName, exception.Message);
            }
        }
    }

    private static UploadedFileRecord ParseFileRecord(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement fileElem = doc.RootElement.TryGetProperty("file", out JsonElement wrapped) && wrapped.ValueKind == JsonValueKind.Object
            ? wrapped
            : doc.RootElement;

        string name = fileElem.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? nameEl.GetString()?.Trim() ?? string.Empty
            : string.Empty;
        string uri = fileElem.TryGetProperty("uri", out JsonElement uriEl) && uriEl.ValueKind == JsonValueKind.String
            ? uriEl.GetString()?.Trim() ?? string.Empty
            : string.Empty;
        string state = fileElem.TryGetProperty("state", out JsonElement stateEl) && stateEl.ValueKind == JsonValueKind.String
            ? stateEl.GetString()?.Trim() ?? string.Empty
            : string.Empty;

        if (uri.Length == 0 || name.Length == 0)
            throw new InvalidOperationException("Files API 响应缺少有效 name 或 uri 字段");

        return new UploadedFileRecord(name, uri, state);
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
        if (proxyUrl.Length > 0 && Uri.TryCreate(proxyUrl, UriKind.Absolute, out Uri? proxyUri))
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(proxyUri);
        }

        return handler;
    }

    private static string NormalizeBaseUrl(string baseUrl) => baseUrl.Trim().TrimEnd('/');

    private static bool TryGetHeader(HttpResponseHeaders headers, string name, out string value)
    {
        if (headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            string? first = values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            if (first is not null)
            {
                value = first.Trim();
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static string TrimSnippet(string body)
    {
        string compact = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length > 200 ? compact[..200] + "…" : compact;
    }

    private sealed record UploadedFileRecord(string Name, string Uri, string State);

    private sealed class SessionUploadedFiles
    {
        private readonly Lock                                                                   _sync    = new();
        private readonly Dictionary<string, UploadedFileRecord>                                 _byHash  = new(StringComparer.Ordinal);
        private readonly List<(string BaseUrl, string ProxyUrl, string ApiKey, string RemoteName)> _targets = [];

        public bool TryGet(string key, out UploadedFileRecord record)
        {
            lock (_sync)
            {
                if (_byHash.TryGetValue(key, out UploadedFileRecord? found))
                {
                    record = found;
                    return true;
                }
            }

            record = null!;
            return false;
        }

        public void Record(string key, UploadedFileRecord record, string baseUrl, string proxyUrl, string apiKey)
        {
            lock (_sync)
            {
                if (_byHash.TryAdd(key, record))
                    _targets.Add((baseUrl, proxyUrl, apiKey, record.Name));
            }
        }

        public IReadOnlyList<(string BaseUrl, string ProxyUrl, string ApiKey, string RemoteName)> SnapshotTargets()
        {
            lock (_sync)
            {
                return [.. _targets];
            }
        }
    }
}
