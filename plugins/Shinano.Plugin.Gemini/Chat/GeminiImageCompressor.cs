using Shinano.Plugin.Gemini.Api;
using SkiaSharp;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>
/// Gemini 输入图片与历史图片的格式规范化与体积预算压缩器：
/// 将 GIF 等非直传格式取首帧转 PNG；当单次请求图片总字节超出 14 MiB 上限时，按「先压历史图、后弃最旧历史图、最后压当前提问图」的顺序
/// 渐进缩放并重编码为 WebP/JPEG，尽量保留当前提问与最新历史图片的清晰度。
/// </summary>
public static class GeminiImageCompressor
{
    private const string PNG_MEDIA_TYPE  = "image/png";
    private const string JPEG_MEDIA_TYPE = "image/jpeg";
    private const string WEBP_MEDIA_TYPE = "image/webp";
    private const string HEIC_MEDIA_TYPE = "image/heic";
    private const string HEIF_MEDIA_TYPE = "image/heif";
    private const int    PNG_QUALITY     = 100;

    private static readonly (int MaxLongSide, int Quality)[] CompressionSteps =
    [
        (1600, 82),
        (1280, 75),
        (960, 68),
        (720, 60),
        (512, 50),
        (384, 42)
    ];

    /// <summary>
    /// 按文件内容识别图片格式：Gemini 支持的格式原样返回，其他可解码格式（如 GIF 表情）取首帧转为 PNG，无法识别时返回 null。
    /// SkiaSharp 通常不带 HEIF 解码器，无法识别时信任响应头声明的 HEIC/HEIF。
    /// </summary>
    public static GeminiMediaPart? NormalizeImage(byte[] content, string? declaredMediaType)
    {
        if (content.Length == 0) return null;

        using SKData data = SKData.CreateCopy(content);
        using SKCodec? codec = SKCodec.Create(data);
        string? declared = declaredMediaType?.ToLowerInvariant();
        string? supported = codec?.EncodedFormat switch
        {
            SKEncodedImageFormat.Png  => PNG_MEDIA_TYPE,
            SKEncodedImageFormat.Jpeg => JPEG_MEDIA_TYPE,
            SKEncodedImageFormat.Webp => WEBP_MEDIA_TYPE,
            SKEncodedImageFormat.Heif => HEIF_MEDIA_TYPE,
            null                      => declared is HEIC_MEDIA_TYPE or HEIF_MEDIA_TYPE ? declared : null,
            _                         => null
        };
        if (supported is not null)
        {
            return new GeminiMediaPart
            {
                MediaType = supported,
                Data      = content
            };
        }

        if (codec is null) return null;

        using SKBitmap? frame = SKBitmap.Decode(codec);
        using SKData? png = frame?.Encode(SKEncodedImageFormat.Png, PNG_QUALITY);
        return png is null
            ? null
            : new GeminiMediaPart
            {
                MediaType = PNG_MEDIA_TYPE,
                Data      = png.ToArray()
            };
    }

    /// <summary>
    /// 在总字节预算 <paramref name="maxTotalBytes" /> 内合并当前提问图片与历史图片（历史图片须按时间从旧到新排列）。
    /// 优先压缩历史图片，压缩到保底仍超限时从最旧历史图片开始舍弃，最后在必要时压缩提问图片；
    /// 若提问图片自身压缩后仍超出上限则返回 <see cref="GeminiImageBudgetResult.PromptExceededBudget" /> = true。
    /// </summary>
    public static GeminiImageBudgetResult FitWithinBudget(
        IReadOnlyList<GeminiMediaPart> promptImages,
        IReadOnlyList<IndexedMedia>    historyImages,
        long                           maxTotalBytes)
    {
        List<GeminiMediaPart> workingPrompt = [.. promptImages];
        List<IndexedMedia> workingHistory = [.. historyImages];
        HashSet<int> droppedKeys = [];

        if (TotalBytes(workingPrompt, workingHistory) <= maxTotalBytes)
        {
            return BuildResult(workingPrompt, workingHistory, droppedKeys, promptExceeded: false);
        }

        // 第一阶段：先压缩历史图片，尽量不降低用户当前提问图片的清晰度（每档均从原图重编码，避免多代有损劣化）。
        if (workingHistory.Count > 0)
        {
            foreach ((int maxLongSide, int quality) in CompressionSteps)
            {
                for (int i = 0; i < workingHistory.Count; i++)
                {
                    if (TotalBytes(workingPrompt, workingHistory) <= maxTotalBytes) break;
                    GeminiMediaPart candidate = CompressIfSmaller(historyImages[i].Media, maxLongSide, quality);
                    if (candidate.Data.Length < workingHistory[i].Media.Data.Length)
                    {
                        workingHistory[i] = new IndexedMedia
                        {
                            Key   = workingHistory[i].Key,
                            Media = candidate
                        };
                    }
                }

                if (TotalBytes(workingPrompt, workingHistory) <= maxTotalBytes)
                    return BuildResult(workingPrompt, workingHistory, droppedKeys, promptExceeded: false);
            }
        }

        // 第二阶段：若压缩历史图片后仍超限，按从旧到新舍弃最旧的历史图片，优先保住最新图片与当前提问。
        while (workingHistory.Count > 0 && TotalBytes(workingPrompt, workingHistory) > maxTotalBytes)
        {
            droppedKeys.Add(workingHistory[0].Key);
            workingHistory.RemoveAt(0);
        }

        if (TotalBytes(workingPrompt, workingHistory) <= maxTotalBytes)
            return BuildResult(workingPrompt, workingHistory, droppedKeys, promptExceeded: false);

        // 第三阶段：当前提问图片自身已超限，逐档从原图缩放压缩。
        foreach ((int maxLongSide, int quality) in CompressionSteps)
        {
            for (int i = 0; i < workingPrompt.Count; i++)
            {
                if (TotalBytes(workingPrompt, workingHistory) <= maxTotalBytes) break;
                GeminiMediaPart candidate = CompressIfSmaller(promptImages[i], maxLongSide, quality);
                if (candidate.Data.Length < workingPrompt[i].Data.Length)
                    workingPrompt[i] = candidate;
            }

            if (TotalBytes(workingPrompt, workingHistory) <= maxTotalBytes)
                return BuildResult(workingPrompt, workingHistory, droppedKeys, promptExceeded: false);
        }

        return BuildResult(
            workingPrompt,
            workingHistory,
            droppedKeys,
            promptExceeded: TotalBytes(workingPrompt, workingHistory) > maxTotalBytes);
    }

    /// <summary>
    /// 仅针对一组按时间从旧到新排列的媒体（如单次 Tool Call 返回的历史图）进行缩放压缩并在必要时舍弃最旧项，保证结果不超过预算。
    /// </summary>
    public static GeminiImageBudgetResult FitHistoryOnlyWithinBudget(
        IReadOnlyList<IndexedMedia> images,
        long                        maxTotalBytes) =>
        FitWithinBudget([], images, maxTotalBytes);

    /// <summary>对单张图片按指定长边上限与质量重编码，只有在确实变小时才替换。</summary>
    internal static GeminiMediaPart CompressIfSmaller(GeminiMediaPart source, int maxLongSide, int quality)
    {
        using SKData data = SKData.CreateCopy(source.Data);
        using SKCodec? codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            return source;

        int originalLongSide = Math.Max(codec.Info.Width, codec.Info.Height);
        float scale = Math.Min(1f, (float)maxLongSide / originalLongSide);
        SKSizeI decodedSize = codec.GetScaledDimensions(scale);
        SKImageInfo decodeInfo = codec.Info
                                      .WithSize(Math.Max(1, decodedSize.Width), Math.Max(1, decodedSize.Height))
                                      .WithColorType(SKColorType.Rgba8888)
                                      .WithAlphaType(SKAlphaType.Premul);
        using SKBitmap? decoded = SKBitmap.Decode(codec, decodeInfo);
        if (decoded is null) return source;

        int width = Math.Max(1, (int)Math.Round(codec.Info.Width * scale));
        int height = Math.Max(1, (int)Math.Round(codec.Info.Height * scale));

        byte[]? bestBytes = null;
        string? bestMediaType = null;

        // 先尝试 WebP（保留透明通道且压缩率高），再尝试铺白底的 JPEG，取体积更小者。
        using (SKSurface alphaSurface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul)))
        {
            alphaSurface.Canvas.Clear(SKColors.Transparent);
            using SKImage image = SKImage.FromBitmap(decoded);
            alphaSurface.Canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKCubicResampler.Mitchell));
            using SKImage snapshot = alphaSurface.Snapshot();
            using SKData? webp = snapshot.Encode(SKEncodedImageFormat.Webp, quality);
            if (webp is not null && webp.Size > 0)
            {
                bestBytes     = webp.ToArray();
                bestMediaType = WEBP_MEDIA_TYPE;
            }
        }

        using (SKSurface opaqueSurface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul)))
        {
            opaqueSurface.Canvas.Clear(SKColors.White);
            using SKImage image = SKImage.FromBitmap(decoded);
            opaqueSurface.Canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKCubicResampler.Mitchell));
            using SKImage snapshot = opaqueSurface.Snapshot();
            using SKData? jpeg = snapshot.Encode(SKEncodedImageFormat.Jpeg, quality);
            if (jpeg is not null && jpeg.Size > 0 && (bestBytes is null || jpeg.Size < bestBytes.Length))
            {
                bestBytes     = jpeg.ToArray();
                bestMediaType = JPEG_MEDIA_TYPE;
            }
        }

        if (bestBytes is null || bestMediaType is null || bestBytes.Length >= source.Data.Length)
            return source;

        return new GeminiMediaPart
        {
            MediaType = bestMediaType,
            Data      = bestBytes
        };
    }

    private static long TotalBytes(IReadOnlyList<GeminiMediaPart> promptImages, IReadOnlyList<IndexedMedia> historyImages)
    {
        long total = 0;
        foreach (GeminiMediaPart media in promptImages) total += media.Data.Length;
        foreach (IndexedMedia item in historyImages) total += item.Media.Data.Length;
        return total;
    }

    private static GeminiImageBudgetResult BuildResult(
        IReadOnlyList<GeminiMediaPart> promptImages,
        IReadOnlyList<IndexedMedia>    historyImages,
        IReadOnlySet<int>              droppedKeys,
        bool                           promptExceeded) =>
        new()
        {
            PromptImages         = promptImages,
            KeptHistoryImages    = historyImages,
            DroppedHistoryKeys   = droppedKeys,
            PromptExceededBudget = promptExceeded
        };
}

/// <summary>带有调用方索引键的历史媒体项，用于跟踪哪些历史图片因超限被舍弃并降级为文字占位。</summary>
public readonly struct IndexedMedia
{
    /// <summary>调用方分配的媒体槽位编号。</summary>
    public required int Key { get; init; }

    /// <summary>规范化后的媒体数据。</summary>
    public required GeminiMediaPart Media { get; init; }
}

/// <summary>图片压缩与预算裁剪结果。</summary>
public sealed class GeminiImageBudgetResult
{
    /// <summary>最终保留的当前提问图片列表。</summary>
    public required IReadOnlyList<GeminiMediaPart> PromptImages { get; init; }

    /// <summary>最终保留的历史图片列表（保持原顺序）。</summary>
    public required IReadOnlyList<IndexedMedia> KeptHistoryImages { get; init; }

    /// <summary>因总字节超限而被舍弃的历史图片槽位编号集合。</summary>
    public required IReadOnlySet<int> DroppedHistoryKeys { get; init; }

    /// <summary>当前提问图片自身经压缩后仍超出体积预算。</summary>
    public required bool PromptExceededBudget { get; init; }
}
