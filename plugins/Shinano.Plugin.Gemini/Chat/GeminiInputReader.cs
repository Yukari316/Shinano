using System.Globalization;
using Microsoft.Extensions.Logging;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Media;
using Sora.Core.Enums;
using Sora.Core.Types;
using Sora.Entities.Events;
using Sora.Entities.Message;
using Sora.Entities.Segments;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// 读取一条 Gemini 提问消息的文本与多媒体附件输入（含引用消息中的文字、发送者标识、图片、语音、视频与文件，
/// 引用体未内嵌时经 <c>get_message</c> 拉取）。
/// 自动通过 <see cref="GeminiSilkDecoder" /> 将 QQ 语音 SILK v3 解码为 WAV，并将音频/视频/PDF 归类为
/// Gemini 原生多模态输入，同时保留全部附件原始字节以供沙箱按需挂载到 <c>/inbox/</c>。
/// </summary>
public sealed class GeminiInputReader : IDisposable
{
    /// <summary>单次对话最多附带的提问图片数。</summary>
    public const int MAX_IMAGES = 5;

    /// <summary>单次对话最多附带的各类媒体附件总数（图片 + 语音 + 视频 + 文件）。</summary>
    public const int MAX_ATTACHMENTS = 10;

    /// <summary>单个附件允许下载的原始字节安全上限（50 MiB）。</summary>
    public const long MAX_DOWNLOAD_BYTES = 50L * 1024 * 1024;

    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(45);

    private readonly ILogger<GeminiInputReader> _logger;
    private readonly HttpClient                 _http = GeminiHttpHelpers.CreatePooledHttpClient(DownloadTimeout);

    /// <summary>创建输入读取器。</summary>
    public GeminiInputReader(ILogger<GeminiInputReader> logger) => _logger = logger;

    /// <summary>
    /// 解析当前消息与可选引用消息中的文字与多媒体附件，下载并解码/分类。
    /// </summary>
    public async Task<GeminiInputReadResult> ReadAsync(
        MessageReceivedEvent e,
        string               promptAfterPrefix,
        CancellationToken    cancellationToken,
        Func<long, string?>? resolveMemberName = null)
    {
        List<ImageSegment> imageSegments = [.. e.Message.Body.OfType<ImageSegment>()];
        List<AudioSegment> audioSegments = [.. e.Message.Body.OfType<AudioSegment>()];
        List<VideoSegment> videoSegments = [.. e.Message.Body.OfType<VideoSegment>()];
        List<FileSegment> fileSegments = [.. e.Message.Body.OfType<FileSegment>()];
        string quotedBlock = string.Empty;

        if (e.Message.Body.OfType<ReplySegment>().FirstOrDefault() is { } reply)
        {
            QuotedMessageInfo? quoted = await ResolveQuotedAsync(e, reply, resolveMemberName);
            if (quoted is not null)
            {
                quotedBlock = quoted.FormattedText;
                imageSegments.AddRange(quoted.Images);
                audioSegments.AddRange(quoted.Audios);
                videoSegments.AddRange(quoted.Videos);
                fileSegments.AddRange(quoted.Files);
            }
        }

        int totalAttachments = imageSegments.Count + audioSegments.Count + videoSegments.Count + fileSegments.Count;
        string prompt = BuildPromptText(promptAfterPrefix, quotedBlock);
        if (prompt.Length == 0 && totalAttachments == 0)
        {
            return new GeminiInputReadResult
            {
                Status = GeminiInputReadStatus.Empty
            };
        }

        if (imageSegments.Count > MAX_IMAGES && audioSegments.Count == 0 && videoSegments.Count == 0 && fileSegments.Count == 0)
        {
            return new GeminiInputReadResult
            {
                Status       = GeminiInputReadStatus.Failed,
                ErrorMessage = ReplyTexts.TOO_MANY_IMAGES
            };
        }

        if (totalAttachments > MAX_ATTACHMENTS)
        {
            return new GeminiInputReadResult
            {
                Status       = GeminiInputReadStatus.Failed,
                ErrorMessage = ReplyTexts.TOO_MANY_ATTACHMENTS
            };
        }

        List<GeminiMediaPart> downloadedImages = new(imageSegments.Count);
        List<GeminiMediaPart> downloadedNativeMedia = [];
        List<GeminiIncomingAttachment> rawAttachments = [];
        HashSet<string> usedInboxNames = new(StringComparer.OrdinalIgnoreCase);
        int attachmentIndex = 0;

        foreach (ImageSegment segment in imageSegments)
        {
            string url = await GeminiHttpHelpers.ResolveTempUrlAsync(e.Api, segment.Url, segment.ResourceId, cancellationToken);
            (byte[]? raw, string? contentType, string? error) = await GeminiHttpHelpers.DownloadBoundedAsync(
                _http,
                url,
                MAX_DOWNLOAD_BYTES,
                ReplyTexts.IMAGE_TOO_LARGE,
                ReplyTexts.IMAGE_DOWNLOAD_FAILED,
                cancellationToken,
                _logger);
            if (raw is null)
            {
                return new GeminiInputReadResult
                {
                    Status       = GeminiInputReadStatus.Failed,
                    ErrorMessage = error ?? ReplyTexts.IMAGE_DOWNLOAD_FAILED
                };
            }

            GeminiMediaPart? media = GeminiImageCompressor.NormalizeImage(raw, contentType);
            if (media is null)
            {
                _logger.LogWarning("Gemini 输入图片无法识别或解码：Content-Type {ContentType}", contentType);
                return new GeminiInputReadResult
                {
                    Status       = GeminiInputReadStatus.Failed,
                    ErrorMessage = ReplyTexts.IMAGE_DOWNLOAD_FAILED
                };
            }

            attachmentIndex++;
            string ext = GeminiSilkDecoder.InferExtension(contentType ?? media.MediaType, fileName: null, raw);
            string inboxName = MakeUniqueFileName(
                string.Create(CultureInfo.InvariantCulture, $"image_{attachmentIndex}{ext}"),
                usedInboxNames);
            downloadedImages.Add(media);
            rawAttachments.Add(
                new GeminiIncomingAttachment
                {
                    FileName      = inboxName,
                    MediaType     = contentType ?? media.MediaType,
                    RawBytes      = raw,
                    IsNativeMedia = true
                });
        }

        foreach (AudioSegment segment in audioSegments)
        {
            string url = await GeminiHttpHelpers.ResolveTempUrlAsync(e.Api, segment.Url, segment.ResourceId, cancellationToken);
            (byte[]? raw, string? contentType, string? error) = await GeminiHttpHelpers.DownloadBoundedAsync(
                _http,
                url,
                MAX_DOWNLOAD_BYTES,
                ReplyTexts.MEDIA_TOO_LARGE,
                ReplyTexts.MEDIA_DOWNLOAD_FAILED,
                cancellationToken,
                _logger);
            if (raw is null)
            {
                return new GeminiInputReadResult
                {
                    Status       = GeminiInputReadStatus.Failed,
                    ErrorMessage = error ?? ReplyTexts.MEDIA_DOWNLOAD_FAILED
                };
            }

            attachmentIndex++;
            GeminiMediaPart? normalized = GeminiSilkDecoder.NormalizeIncomingAudio(raw, contentType, $"voice_{attachmentIndex}");
            if (normalized is null)
            {
                _logger.LogWarning("Gemini 输入语音无法识别或解码：Content-Type {ContentType}", contentType);
                return new GeminiInputReadResult
                {
                    Status       = GeminiInputReadStatus.Failed,
                    ErrorMessage = ReplyTexts.MEDIA_DOWNLOAD_FAILED
                };
            }

            string inboxName = MakeUniqueFileName(
                normalized.DisplayName ?? string.Create(CultureInfo.InvariantCulture, $"voice_{attachmentIndex}.wav"),
                usedInboxNames);
            downloadedNativeMedia.Add(normalized);
            rawAttachments.Add(
                new GeminiIncomingAttachment
                {
                    FileName      = inboxName,
                    MediaType     = normalized.MediaType,
                    RawBytes      = normalized.Data,
                    IsNativeMedia = true
                });
        }

        foreach (VideoSegment segment in videoSegments)
        {
            string url = await GeminiHttpHelpers.ResolveTempUrlAsync(e.Api, segment.Url, segment.ResourceId, cancellationToken);
            (byte[]? raw, string? contentType, string? error) = await GeminiHttpHelpers.DownloadBoundedAsync(
                _http,
                url,
                MAX_DOWNLOAD_BYTES,
                ReplyTexts.MEDIA_TOO_LARGE,
                ReplyTexts.MEDIA_DOWNLOAD_FAILED,
                cancellationToken,
                _logger);
            if (raw is null)
            {
                return new GeminiInputReadResult
                {
                    Status       = GeminiInputReadStatus.Failed,
                    ErrorMessage = error ?? ReplyTexts.MEDIA_DOWNLOAD_FAILED
                };
            }

            attachmentIndex++;
            string ext = GeminiSilkDecoder.InferExtension(contentType ?? "video/mp4", fileName: null, raw);
            string inboxName = MakeUniqueFileName(
                string.Create(CultureInfo.InvariantCulture, $"video_{attachmentIndex}{ext}"),
                usedInboxNames);
            GeminiMediaPart? normalized = GeminiSilkDecoder.TryNormalizeNativeMedia(raw, contentType ?? "video/mp4", inboxName);
            if (normalized is not null)
                downloadedNativeMedia.Add(normalized);

            rawAttachments.Add(
                new GeminiIncomingAttachment
                {
                    FileName      = inboxName,
                    MediaType     = normalized?.MediaType ?? (contentType ?? "video/mp4"),
                    RawBytes      = raw,
                    IsNativeMedia = normalized is not null
                });
        }

        foreach (FileSegment segment in fileSegments)
        {
            if (segment.FileSize > MAX_DOWNLOAD_BYTES)
            {
                return new GeminiInputReadResult
                {
                    Status       = GeminiInputReadStatus.Failed,
                    ErrorMessage = ReplyTexts.MEDIA_TOO_LARGE
                };
            }

            string url = await ResolveFileDownloadUrlAsync(e, segment, cancellationToken);
            (byte[]? raw, string? contentType, string? error) = await GeminiHttpHelpers.DownloadBoundedAsync(
                _http,
                url,
                MAX_DOWNLOAD_BYTES,
                ReplyTexts.MEDIA_TOO_LARGE,
                ReplyTexts.MEDIA_DOWNLOAD_FAILED,
                cancellationToken,
                _logger);
            if (raw is null)
            {
                return new GeminiInputReadResult
                {
                    Status       = GeminiInputReadStatus.Failed,
                    ErrorMessage = error ?? ReplyTexts.MEDIA_DOWNLOAD_FAILED
                };
            }

            attachmentIndex++;
            string safeName = MakeUniqueFileName(
                SanitizeAttachmentName(segment.FileName, attachmentIndex, contentType, raw),
                usedInboxNames);
            GeminiMediaPart? native = GeminiSilkDecoder.TryNormalizeNativeMedia(raw, contentType, safeName);
            if (native is not null)
            {
                if (native.Kind == GeminiMediaKind.Image)
                    downloadedImages.Add(native);
                else
                    downloadedNativeMedia.Add(native);
            }

            rawAttachments.Add(
                new GeminiIncomingAttachment
                {
                    FileName      = safeName,
                    MediaType     = native?.MediaType ?? (contentType ?? "application/octet-stream"),
                    RawBytes      = native?.Kind == GeminiMediaKind.Audio && GeminiSilkDecoder.IsSilkAudio(raw) ? native.Data : raw,
                    IsNativeMedia = native is not null
                });
        }

        return new GeminiInputReadResult
        {
            Status         = GeminiInputReadStatus.Ready,
            Prompt         = prompt,
            Images         = downloadedImages,
            NativeMedia    = downloadedNativeMedia,
            RawAttachments = rawAttachments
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
        List<AudioSegment> audios = [.. quotedBody.OfType<AudioSegment>()];
        List<VideoSegment> videos = [.. quotedBody.OfType<VideoSegment>()];
        List<FileSegment> files = [.. quotedBody.OfType<FileSegment>()];
        if (text.Length == 0 && images.Count == 0 && audios.Count == 0 && videos.Count == 0 && files.Count == 0)
            return null;

        if (string.IsNullOrWhiteSpace(senderName) && senderId > 0)
            senderName = resolveMemberName?.Invoke(senderId);

        string header = BuildQuoteHeader(targetId, senderId, senderName);
        string formattedText = text.Length > 0 ? $"{header}\n{text}" : header;
        return new QuotedMessageInfo
        {
            FormattedText = formattedText,
            Images        = images,
            Audios        = audios,
            Videos        = videos,
            Files         = files
        };
    }

    private static async Task<string> ResolveFileDownloadUrlAsync(MessageReceivedEvent e, FileSegment file, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(file.FileId))
            return string.Empty;

        ApiResult<string> res = e.Message.SourceType == MessageSourceType.Group
            ? await e.Api.GetGroupFileDownloadUrlAsync(e.Message.GroupId, file.FileId, ct)
            : await e.Api.GetPrivateFileDownloadUrlAsync(e.Message.SenderId, file.FileId, file.FileHash, isSelfSend: false, ct);
        return res is { IsSuccess: true, Data: { Length: > 0 } url } ? url : string.Empty;
    }

    private static string SanitizeAttachmentName(string rawName, int index, string? contentType, ReadOnlySpan<byte> bytes)
    {
        string ext = GeminiSilkDecoder.InferExtension(contentType, rawName, bytes);
        string fallback = string.Create(CultureInfo.InvariantCulture, $"file_{index}{ext}");
        return GeminiHttpHelpers.SanitizeFileName(rawName, fallback);
    }

    // 防止同轮正文与引用消息携带同名文件时在沙箱 /inbox/ 互相覆盖。
    private static string MakeUniqueFileName(string desiredName, HashSet<string> usedNames)
    {
        if (usedNames.Add(desiredName))
            return desiredName;

        string stem = Path.GetFileNameWithoutExtension(desiredName);
        string ext = Path.GetExtension(desiredName);
        for (int suffix = 2; suffix < 1000; suffix++)
        {
            string candidate = string.Create(CultureInfo.InvariantCulture, $"{stem}_{suffix}{ext}");
            if (usedNames.Add(candidate))
                return candidate;
        }

        string unique = string.Create(CultureInfo.InvariantCulture, $"{stem}_{Guid.NewGuid():N}{ext}");
        usedNames.Add(unique);
        return unique;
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

    private sealed class QuotedMessageInfo
    {
        public required string             FormattedText { get; init; }
        public required List<ImageSegment> Images        { get; init; }
        public required List<AudioSegment> Audios        { get; init; }
        public required List<VideoSegment> Videos        { get; init; }
        public required List<FileSegment>  Files         { get; init; }
    }
}

/// <summary>用户当前消息或引用消息中携带的一条原始附件，可供沙箱按需写入 <c>/inbox/</c>。</summary>
public sealed class GeminiIncomingAttachment
{
    /// <summary>规范化后的安全文件名。</summary>
    public required string FileName { get; init; }

    /// <summary>MIME 类型。</summary>
    public required string MediaType { get; init; }

    /// <summary>原始或已解码字节。</summary>
    public required byte[] RawBytes { get; init; }

    /// <summary>是否已作为 Gemini 原生多模态内容提交给模型。</summary>
    public bool IsNativeMedia { get; init; }
}

/// <summary>输入读取状态。</summary>
public enum GeminiInputReadStatus
{
    /// <summary>无有效文字与媒体附件（纯前缀静默忽略）。</summary>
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

    /// <summary>拼装后的用户提问文本（可为空，当仅发送媒体时）。</summary>
    public string Prompt { get; init; } = string.Empty;

    /// <summary>下载成功的图片列表。</summary>
    public IReadOnlyList<GeminiMediaPart> Images { get; init; } = [];

    /// <summary>下载成功的非图片 Gemini 原生多模态列表（音频、视频、PDF 文档）。</summary>
    public IReadOnlyList<GeminiMediaPart> NativeMedia { get; init; } = [];

    /// <summary>本轮附带的所有原始附件（含非原生文件如 ZIP/CSV/XLSX 与原始动图），供沙箱按需写入 <c>/inbox/</c>。</summary>
    public IReadOnlyList<GeminiIncomingAttachment> RawAttachments { get; init; } = [];

    /// <summary>失败时面向用户的提示文案。</summary>
    public string ErrorMessage { get; init; } = string.Empty;
}
