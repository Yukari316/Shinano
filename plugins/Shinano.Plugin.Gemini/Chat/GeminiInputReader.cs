using System.Globalization;
using Microsoft.Extensions.Logging;
using Shinano.Plugin.Gemini.Api;
using Sora.Core.Enums;
using Sora.Core.Types;
using Sora.Entities.Events;
using Sora.Entities.Message;
using Sora.Entities.Segments;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// 读取一条 Gemini 提问消息的文本与图片输入（含引用消息中的文字、发送者标识与图片，未内嵌时经 <c>get_message</c> 拉取）。
/// 单条消息最多 5 张图片；允许下载超出 14 MiB 的单张原始图片并交由 <see cref="GeminiImageCompressor" /> 缩放压缩，
/// 单张下载上限 50 MiB 以防内存滥用。
/// </summary>
public sealed class GeminiInputReader : IDisposable
{
    /// <summary>单次对话最多附带的提问图片数。</summary>
    public const int MAX_IMAGES = 5;

    /// <summary>单张待压缩图片允许下载的原始字节安全上限（50 MiB）。</summary>
    public const long MAX_DOWNLOAD_BYTES = 50L * 1024 * 1024;

    private const int BUFFER_BYTES = 81920;

    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(30);

    private readonly ILogger<GeminiInputReader> _logger;
    private readonly HttpClient                 _http = new() { Timeout = DownloadTimeout };

    /// <summary>创建输入读取器。</summary>
    public GeminiInputReader(ILogger<GeminiInputReader> logger) => _logger = logger;

    /// <summary>
    /// 解析当前消息与可选引用消息中的文字和图片，下载图片并校验张数限制。
    /// 体积超 14 MiB 时由后续的 <see cref="GeminiImageCompressor" /> 执行缩放压缩。
    /// </summary>
    public async Task<GeminiInputReadResult> ReadAsync(
        MessageReceivedEvent e,
        string               promptAfterPrefix,
        CancellationToken    cancellationToken,
        Func<long, string?>? resolveMemberName = null)
    {
        List<ImageSegment> imageSegments = [.. e.Message.Body.OfType<ImageSegment>()];
        string quotedBlock = string.Empty;

        if (e.Message.Body.OfType<ReplySegment>().FirstOrDefault() is { } reply)
        {
            QuotedMessageInfo? quoted = await ResolveQuotedAsync(e, reply, resolveMemberName);
            if (quoted is not null)
            {
                quotedBlock = quoted.FormattedText;
                imageSegments.AddRange(quoted.Images);
            }
        }

        string prompt = BuildPromptText(promptAfterPrefix, quotedBlock);
        if (prompt.Length == 0 && imageSegments.Count == 0)
        {
            return new GeminiInputReadResult
            {
                Status = GeminiInputReadStatus.Empty
            };
        }

        if (imageSegments.Count > MAX_IMAGES)
        {
            return new GeminiInputReadResult
            {
                Status       = GeminiInputReadStatus.Failed,
                ErrorMessage = ReplyTexts.TOO_MANY_IMAGES
            };
        }

        List<GeminiMediaPart> downloaded = new(imageSegments.Count);
        foreach (ImageSegment segment in imageSegments)
        {
            (GeminiMediaPart? media, string? error) = await DownloadImageAsync(segment, MAX_DOWNLOAD_BYTES, cancellationToken);
            if (media is null)
            {
                return new GeminiInputReadResult
                {
                    Status       = GeminiInputReadStatus.Failed,
                    ErrorMessage = error ?? ReplyTexts.IMAGE_DOWNLOAD_FAILED
                };
            }

            downloaded.Add(media);
        }

        return new GeminiInputReadResult
        {
            Status = GeminiInputReadStatus.Ready,
            Prompt = prompt,
            Images = downloaded
        };
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    /// <summary>兼容旧单元测试入口：转调 <see cref="GeminiImageCompressor.NormalizeImage" />。</summary>
    internal static GeminiMediaPart? ToSupportedImage(byte[] content, string? declaredMediaType) =>
        GeminiImageCompressor.NormalizeImage(content, declaredMediaType);

    private async Task<QuotedMessageInfo?> ResolveQuotedAsync(
        MessageReceivedEvent e,
        ReplySegment         reply,
        Func<long, string?>? resolveMemberName)
    {
        MessageBody? quotedBody = reply.Content;
        long senderId = (long)reply.SenderId;
        string? senderName = reply.SenderName;
        long targetId = (long)reply.TargetId;

        if (quotedBody is null)
        {
            long peer = e.Message.SourceType == MessageSourceType.Group ? (long)e.Message.GroupId : (long)e.Message.SenderId;
            ApiResult<MessageContext> result = await e.Api.GetMessageAsync(e.Message.SourceType, peer, reply.TargetId);
            if (result is { IsSuccess: true, Data: { } message })
            {
                quotedBody = message.Body;
                if (senderId == 0) senderId = (long)message.SenderId;
                if (string.IsNullOrWhiteSpace(senderName)) senderName = message.SenderName;
            }
            else
            {
                _logger.LogWarning("无法读取引用的消息 {MessageId}：{Code} {Message}", reply.TargetId, result.Code, result.Message);
                return null;
            }
        }

        string text = GeminiTriggerParser.FormatBodyTextWithMentions(quotedBody, resolveMemberName);
        List<ImageSegment> images = [.. quotedBody.OfType<ImageSegment>()];
        if (text.Length == 0 && images.Count == 0) return null;

        if (string.IsNullOrWhiteSpace(senderName) && senderId > 0)
            senderName = resolveMemberName?.Invoke(senderId);

        string header = BuildQuoteHeader(targetId, senderId, senderName);
        string formattedText = text.Length > 0 ? $"{header}\n{text}" : header;
        return new QuotedMessageInfo
        {
            FormattedText = formattedText,
            Images        = images
        };
    }

    private static string BuildQuoteHeader(long messageId, long senderId, string? senderName)
    {
        List<string> meta = [];
        if (messageId > 0) meta.Add(string.Create(CultureInfo.InvariantCulture, $"msg:{messageId}"));
        if (senderId > 0)
        {
            string speaker = !string.IsNullOrWhiteSpace(senderName)
                ? string.Create(CultureInfo.InvariantCulture, $"{senderName.Trim()}(QQ:{senderId})")
                : string.Create(CultureInfo.InvariantCulture, $"QQ:{senderId}");
            meta.Add(speaker);
        }

        return meta.Count > 0 ? $"[引用消息 {string.Join(" | ", meta)}]" : "[引用消息]";
    }

    private static string BuildPromptText(string promptAfterPrefix, string quotedBlock)
    {
        string userPrompt = promptAfterPrefix.Trim();
        if (quotedBlock.Length == 0) return userPrompt;
        if (userPrompt.Length == 0) return quotedBlock;
        return $"{quotedBlock}\n\n{userPrompt}";
    }

    private async Task<(GeminiMediaPart? Media, string? Error)> DownloadImageAsync(ImageSegment image, long maxBytes, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(image.Url))
        {
            _logger.LogWarning("Gemini 输入图片缺少下载地址");
            return (null, ReplyTexts.IMAGE_DOWNLOAD_FAILED);
        }

        try
        {
            using HttpResponseMessage response = await _http.GetAsync(image.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("下载 Gemini 输入图片失败：HTTP {StatusCode}", (int)response.StatusCode);
                return (null, ReplyTexts.IMAGE_DOWNLOAD_FAILED);
            }

            if (response.Content.Headers.ContentLength > maxBytes)
                return (null, ReplyTexts.IMAGE_TOO_LARGE);

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using MemoryStream buffer = new();
            byte[] chunk = new byte[BUFFER_BYTES];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                    return (null, ReplyTexts.IMAGE_TOO_LARGE);

                buffer.Write(chunk, 0, read);
            }

            if (buffer.Length == 0) return (null, ReplyTexts.IMAGE_DOWNLOAD_FAILED);

            GeminiMediaPart? media = GeminiImageCompressor.NormalizeImage(buffer.ToArray(), response.Content.Headers.ContentType?.MediaType);
            if (media is null)
            {
                _logger.LogWarning("Gemini 输入图片无法识别或解码：Content-Type {ContentType}", response.Content.Headers.ContentType?.MediaType);
                return (null, ReplyTexts.IMAGE_DOWNLOAD_FAILED);
            }

            return (media, null);
        }
        // 读响应体时连接中断抛出的 HttpIOException 继承 IOException。
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("下载 Gemini 输入图片异常：{Message}", exception.Message);
            return (null, ReplyTexts.IMAGE_DOWNLOAD_FAILED);
        }
    }

    private sealed class QuotedMessageInfo
    {
        public required string             FormattedText { get; init; }
        public required List<ImageSegment> Images        { get; init; }
    }
}

/// <summary>输入读取状态。</summary>
public enum GeminiInputReadStatus
{
    /// <summary>无有效文字与图片（纯前缀静默忽略）。</summary>
    Empty,

    /// <summary>读取成功。</summary>
    Ready,

    /// <summary>超限或下载失败。</summary>
    Failed
}

/// <summary>一条消息的输入读取结果。</summary>
public sealed class GeminiInputReadResult
{
    /// <summary>读取状态。</summary>
    public required GeminiInputReadStatus Status { get; init; }

    /// <summary>拼装后的用户提问文本（可为空，当仅发送图片时）。</summary>
    public string Prompt { get; init; } = string.Empty;

    /// <summary>下载成功的图片列表。</summary>
    public IReadOnlyList<GeminiMediaPart> Images { get; init; } = [];

    /// <summary>失败时面向用户的提示文案。</summary>
    public string ErrorMessage { get; init; } = string.Empty;
}
