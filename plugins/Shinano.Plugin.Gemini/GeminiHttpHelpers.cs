using System.Net;
using Microsoft.Extensions.Logging;
using Shinano.Plugin.Gemini.Api;
using Sora.Core.Types;
using Sora.Entities.Interfaces;

namespace Shinano.Plugin.Gemini;

/// <summary>Gemini 插件共用的 HTTP 客户端工厂、Base URL 规范化、有界安全下载与文件名清洗辅助。</summary>
internal static class GeminiHttpHelpers
{
    private const string API_VERSION_PATH                   = "v1beta";
    private const int    POOLED_CONNECTION_LIFETIME_MIN     = 10;
    private const int    POOLED_CONNECTION_IDLE_TIMEOUT_SEC = 90;
    private const int    DOWNLOAD_BUFFER_BYTES              = 81920;

    /// <summary>创建配置了连接池生命周期的长期存活 <see cref="HttpClient" />，避免长运行后 DNS 轮换失效。</summary>
    public static HttpClient CreatePooledHttpClient(TimeSpan? timeout = null)
    {
        SocketsHttpHandler handler = new()
        {
            PooledConnectionLifetime    = TimeSpan.FromMinutes(POOLED_CONNECTION_LIFETIME_MIN),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(POOLED_CONNECTION_IDLE_TIMEOUT_SEC),
            AutomaticDecompression      = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout ?? Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>创建支持可选 HTTP/HTTPS 代理的 <see cref="SocketsHttpHandler" />；代理格式非法时抛出 <see cref="GeminiApiException" />。</summary>
    public static SocketsHttpHandler CreateProxyHandler(string proxyUrl, string phase)
    {
        SocketsHttpHandler handler = new()
        {
            PooledConnectionLifetime    = TimeSpan.FromMinutes(POOLED_CONNECTION_LIFETIME_MIN),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(POOLED_CONNECTION_IDLE_TIMEOUT_SEC),
            AutomaticDecompression      = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        string trimmed = proxyUrl.Trim();
        if (trimmed.Length > 0)
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? proxyUri)
                || proxyUri.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5" or "socks5h"))
            {
                throw new GeminiApiException($"代理地址格式无效：{proxyUrl}", phase: phase);
            }

            handler.UseProxy = true;
            handler.Proxy    = new WebProxy(proxyUri);
        }

        return handler;
    }

    /// <summary>规范化 Gemini API 根地址：去除末尾斜杠与多余的 <c>/v1beta</c> 后缀，并校验 <c>http</c>/<c>https</c> 协议。</summary>
    public static string NormalizeGeminiBaseUrl(string baseUrl, string phase)
    {
        string trimmed = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.EndsWith("/" + API_VERSION_PATH, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^(API_VERSION_PATH.Length + 1)];

        if (!IsHttpUrl(trimmed))
            throw new GeminiApiException($"API Base URL 格式无效：{baseUrl}", phase: phase);

        return trimmed;
    }

    /// <summary>判断地址是否为合法的 <c>http://</c> 或 <c>https://</c> 绝对 URL。</summary>
    public static bool IsHttpUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>解析协议端媒体临时下载地址：优先使用段内直链，缺失时经 <c>resource_id</c> 换取临时 URL。</summary>
    public static async Task<string> ResolveTempUrlAsync(
        IBotApi           api,
        string?           url,
        string?           resourceId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(url))
            return url;

        if (!string.IsNullOrWhiteSpace(resourceId))
        {
            ApiResult<string> res = await api.GetResourceTempUrlAsync(resourceId, cancellationToken);
            if (res is { IsSuccess: true, Data: { Length: > 0 } resolved })
                return resolved;
        }

        return string.Empty;
    }

    /// <summary>校验 HTTP(S) 协议并按字节上限流式下载远端附件，防止非 HTTP URI 越界或大响应体打爆内存。</summary>
    public static async Task<(byte[]? Bytes, string? ContentType, string? Error)> DownloadBoundedAsync(
        HttpClient        http,
        string?           url,
        long              maxBytes,
        string            tooLargeError,
        string            downloadFailedError,
        CancellationToken cancellationToken,
        ILogger?          logger = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            logger?.LogWarning("Gemini 输入附件缺少下载地址");
            return (null, null, downloadFailedError);
        }

        if (!IsHttpUrl(url))
        {
            logger?.LogWarning("拒绝下载非 HTTP(S) 附件地址");
            return (null, null, downloadFailedError);
        }

        try
        {
            using HttpResponseMessage response = await http.GetAsync(url.Trim(), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("下载 Gemini 附件失败：HTTP {StatusCode}", (int)response.StatusCode);
                return (null, null, downloadFailedError);
            }

            if (response.Content.Headers.ContentLength > maxBytes)
                return (null, null, tooLargeError);

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using MemoryStream buffer = new();
            byte[] chunk = new byte[DOWNLOAD_BUFFER_BYTES];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                    return (null, null, tooLargeError);

                buffer.Write(chunk, 0, read);
            }

            if (buffer.Length == 0)
                return (null, null, downloadFailedError);

            return (buffer.ToArray(), response.Content.Headers.ContentType?.MediaType, null);
        }
        // 读响应体时连接中断抛出的 HttpIOException 继承 IOException。
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning("下载 Gemini 附件异常：{Message}", exception.Message);
            return (null, null, downloadFailedError);
        }
    }

    /// <summary>清洗路径分隔符、非法字符与相对路径标记，生成适合沙箱落盘或 IM 上传的安全文件名。</summary>
    public static string SanitizeFileName(string? rawName, string fallback = "attachment.bin")
    {
        string normalized = (rawName ?? string.Empty).Replace('\\', '/');
        string baseName = Path.GetFileName(normalized).Trim();
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new([.. baseName.Select(c => invalid.Contains(c) || c is '/' or '\\' ? '_' : c)]);
        if (cleaned.Length == 0 || cleaned == "." || cleaned == "..")
            return fallback;
        return cleaned.Length > 96 ? cleaned[^96..] : cleaned;
    }
}
