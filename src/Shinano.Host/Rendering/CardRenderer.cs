using System.Globalization;
using Markdig.Syntax;
using Shinano.Framework.Plugins;
using Shinano.Framework.Rendering;
using SkiaSharp;

namespace Shinano.Host.Rendering;

/// <summary>
/// 宿主统一风格的消息图片（方案 C「反转终端」，参考《终末地》的工业编辑风）：凹陷底色加淡点阵的外框，墨色反转标题块，
/// 带取景角的白色面板，左右两段可选的页脚。按 720 宽的逻辑版面绘制，输出时整体缩放到配置宽度。线程安全：每次绘制使用独立的画布。
/// </summary>
public sealed class CardRenderer : IPluginImages
{
    private const string TIME_FORMAT       = "yyyy.MM.dd HH:mm:ss";
    private const string PAGE_FORMAT       = "00";
    private const string PERCENT_FORMAT    = "0.##";
    private const string LABEL_NOTICE      = "NOTICE";
    private const string LABEL_LIST        = "LIST";
    private const string LABEL_RANKING     = "RANKING";
    private const string LABEL_STATUS      = "STATUS";
    private const int    PNG_QUALITY                = 100;
    private const int    JPEG_HIGH_QUALITY          = 92;
    private const int    JPEG_MEDIUM_QUALITY        = 80;
    private const float  DOCUMENT_CHROME_HEIGHT     = 130f;
    private const float  MIN_PAGE_CONTENT_LOGICAL   = 360f;
    private const float  CUT_SEARCH_WINDOW_LOGICAL  = 260f;
    private const float  ORPHAN_TAIL_LOGICAL        = 220f;
    private const float  TARGET_HEIGHT_FILL_RATIO   = 0.90f;
    private const double TARGET_BYTES_FILL_RATIO    = 0.75;
    private const int    CUT_COLOR_TOLERANCE        = 18;
    private const int    MIN_PAPER_BLANK_LOGICAL    = 4;
    private const int    INNER_CUT_LEFT_INSET       = 24;
    private const int    INNER_CUT_RIGHT_INSET      = 12;
    private const float  DOT_SPACING                = 6;
    private const float  DOT_RADIUS        = 1;
    private const float  INDEX_WIDTH       = 36;
    private const float  INDEX_GAP         = 12;
    private const float  INDEX_SIZE        = 14;
    private const float  ITEM_SIZE         = 18;
    private const float  ITEM_LEADING      = 1.45f;
    private const float  ITEM_PADDING      = 12;
    private const float  TAG_SIZE          = 12;
    private const float  TAG_PADDING_X     = 6;
    private const float  TAG_HEIGHT        = 19;
    private const float  TAG_STROKE        = 1.5f;
    private const float  TAG_GAP           = 8;
    private const int    ITEM_MAX_LINES    = 6;
    private const float  PODIUM_GAP        = 10;
    private const float  PODIUM_TOP_GAP    = 26;
    private const float  PODIUM_PADDING_X  = 18;
    private const float  PODIUM_PADDING_Y  = 16;
    private const float  PODIUM_FIRST      = 1.3f;
    private const float  PODIUM_RANK_SIZE  = 15;
    private const float  PODIUM_COUNT_SIZE = 44;
    private const float  PODIUM_NAME_SIZE  = 17;
    private const float  PODIUM_LINE       = 1.2f;
    private const float  PODIUM_COUNT_GAP  = 6;
    private const float  PODIUM_NAME_GAP   = 10;
    private const int    PODIUM_SLOTS      = 3;
    private const float  RANK_PADDING      = 11;
    private const float  RANK_SIZE         = 17;
    private const float  METER_PADDING     = 16;
    private const float  METER_LABEL_SIZE  = 14;
    private const float  METER_VALUE_SIZE  = 40;
    private const float  METER_UNIT_SIZE   = 18;
    private const float  METER_GAP         = 10;
    private const float  RULER_HEIGHT      = 22;
    private const float  RULER_TICK        = 8;
    private const float  RULER_BAR         = 8;
    private const int    RULER_DIVISIONS   = 10;
    private const float  THRESHOLD_WIDTH   = 2;
    private const float  THRESHOLD_DASH    = 4;
    private const float  STATUS_PADDING    = 14;
    private const float  STATUS_DIAMOND    = 10;
    private const float  STATUS_NAME_X     = 30;
    private const float  STATUS_VALUE_X    = 150;
    private const float  STATUS_SIZE       = 18;
    private const float  STATUS_DETAIL     = 15;
    private const float  STATUS_GAP        = 16;
    private const float  LINE_LEADING      = 1.5f;
    private const double PERCENT_MAX       = 100;

    private readonly IPluginFonts      _fonts;
    private readonly IDiagramRenderer? _diagramRenderer;
    private readonly float             _scale;
    private readonly int               _width;

    /// <summary>创建绘制器（无浏览器图表渲染器时，Mermaid 与 SVG 自动逐块降级）。</summary>
    /// <param name="fonts">公共字体。</param>
    /// <param name="options">输出宽度配置。</param>
    public CardRenderer(IPluginFonts fonts, RenderingOptions options)
        : this(fonts, options, diagramRenderer: null)
    {
    }

    /// <summary>创建绘制器。</summary>
    /// <param name="fonts">公共字体。</param>
    /// <param name="options">输出宽度配置。</param>
    /// <param name="diagramRenderer">可选的 Mermaid/SVG 批量渲染器；为 null 时仅使用纯 Skia 渲染并逐块降级图表。</param>
    internal CardRenderer(IPluginFonts fonts, RenderingOptions options, IDiagramRenderer? diagramRenderer)
    {
        _fonts           = fonts;
        _diagramRenderer = diagramRenderer;
        _width           = Math.Clamp(options.Width, RenderingOptions.MIN_WIDTH, RenderingOptions.MAX_WIDTH);
        _scale           = _width / CardCanvas.WIDTH;
    }

    /// <inheritdoc />
    public byte[] RenderNotice(NoticeCard card) =>
        Render(canvas =>
        {
            float bottom = canvas.Header($"{LABEL_NOTICE} / {LevelName(card.Level)}", LevelColor(card.Level), card.Time.ToString(TIME_FORMAT, CultureInfo.InvariantCulture), card.Title, null);
            bottom = canvas.Panel(bottom, panel => Rows(panel, card.Rows, 0));
            return canvas.Footer(bottom, card.Code, card.FooterRight);
        });

    /// <inheritdoc />
    public byte[] RenderList(ListCard card) =>
        Render(canvas =>
        {
            string pages = $"{card.Page.ToString(PAGE_FORMAT, CultureInfo.InvariantCulture)} / {card.Pages.ToString(PAGE_FORMAT, CultureInfo.InvariantCulture)}";
            float bottom = canvas.Header(LABEL_LIST, CardPalette.Signal, pages, card.Title, card.Subtitle);
            bottom = canvas.Panel(bottom, panel => Items(panel, card.Items));
            return canvas.Footer(bottom, card.Hint, card.FooterRight);
        });

    /// <inheritdoc />
    public byte[] RenderRanking(RankingCard card) =>
        Render(canvas =>
        {
            float bottom = canvas.Header(LABEL_RANKING, CardPalette.Signal, $"TOP {card.Entries.Count}", card.Title, card.Subtitle);
            if (card.Entries.Count > 0) bottom = Podium(canvas, bottom, card.Entries);
            if (card.Entries.Count > PODIUM_SLOTS) bottom = canvas.Panel(bottom, panel => Ranks(panel, card.Entries));
            return canvas.Footer(bottom, null, card.FooterRight);
        });

    /// <inheritdoc />
    public byte[] RenderInfo(InfoCard card) =>
        Render(canvas =>
        {
            SKColor labelColor = card.Level == CardLevel.Normal ? CardPalette.Signal : LevelColor(card.Level);
            float bottom = canvas.Header(card.Label, labelColor, card.Meta, card.Title, null);
            if (card.Similarity is not null || card.Rows.Count > 0)
                bottom = canvas.Panel(bottom, panel =>
                {
                    float y = card.Similarity is { } similarity ? Meter(panel, similarity, card.Threshold, card.Level, card.Rows.Count > 0) : 0;
                    return Rows(panel, card.Rows, y);
                });
            return canvas.Footer(bottom, card.Note, card.FooterRight);
        });

    /// <inheritdoc />
    public byte[] RenderStatus(StatusCard card) =>
        Render(canvas =>
        {
            float bottom = canvas.Header(LABEL_STATUS, CardPalette.Signal, card.Time.ToString(TIME_FORMAT, CultureInfo.InvariantCulture), card.Title, null);
            bottom = canvas.Panel(bottom, panel => Statuses(panel, card.Items));
            return canvas.Footer(bottom, null, card.FooterRight);
        });

    /// <inheritdoc />
    public async Task<RenderedDocument> RenderDocumentAsync(DocumentCard card, CancellationToken cancellationToken = default)
    {
        MarkdownDocument document = DocumentMarkdownPipeline.Parse(card.Markdown);
        DocumentDiagramPlan diagramPlan = DocumentRenderer.CollectDiagrams(document, card);
        IReadOnlyDictionary<string, DiagramRenderResult> diagramResults =
            diagramPlan.Items.Count > 0 && _diagramRenderer is not null
                ? await _diagramRenderer.RenderBatchAsync(diagramPlan.Items, _scale, cancellationToken)
                : new Dictionary<string, DiagramRenderResult>(StringComparer.Ordinal);

        List<byte[]> attachments = [];
        using DocumentRenderer renderer = new(card, document, diagramPlan, diagramResults, attachments, _scale);
        (SKPicture content, float contentHeight) = renderer.RecordContent(_fonts);
        using (content)
        {
            bool paginate = card.MaxPageHeight is > 0 || card.MaxPageBytes is > 0;
            int maxPageHeight = card.MaxPageHeight is > 0 ? card.MaxPageHeight.Value : int.MaxValue;
            int maxPageBytes = card.MaxPageBytes is > 0 ? card.MaxPageBytes.Value : int.MaxValue;

            // 先评估单页高度；未超高度上限时直接渲染整图，且仅当体积也达标时直接返回单片（图文一体不拆页）。
            float estimatedSinglePixels = (contentHeight + DOCUMENT_CHROME_HEIGHT) * _scale;
            byte[]? singleImage = null;
            if (!paginate || estimatedSinglePixels <= maxPageHeight)
            {
                singleImage = Render(canvas => DocumentRenderer.DrawPage(canvas, content, 0, contentHeight, card.Note, card.FooterRight));
                if (!paginate || singleImage.Length <= maxPageBytes)
                {
                    return new RenderedDocument
                    {
                        Image       = singleImage,
                        Pages       = [singleImage],
                        Attachments = attachments
                    };
                }
            }

            // 需要分页且为内嵌图模式：若顶层存在内嵌图片或图表，按图片位置截断 Markdown 并将对应图片按序独立发出。
            if (card.ImageMode == DocumentImageMode.Inline)
            {
                IReadOnlyList<DocumentFlowSegment> flowSegments = renderer.SplitByInlineImages();
                if (flowSegments.Any(segment => segment is StandaloneImageFlowSegment))
                {
                    IReadOnlyList<byte[]> splitPages = RenderImageSplitPages(renderer, flowSegments, card, maxPageHeight, maxPageBytes);
                    if (splitPages.Count > 0)
                    {
                        return new RenderedDocument
                        {
                            Image       = splitPages[0],
                            Pages       = splitPages,
                            Attachments = attachments
                        };
                    }
                }
            }

            // 纯文字/代码块/公式超限或 Separate 模式：按正文行间空白带切为多页，每页独立绘制完整终末地边框与页码页脚。
            (IReadOnlyList<(float Top, float Bottom)> ranges, byte[]? reusedSingle) =
                PlanPictureSlices(content, contentHeight, card, maxPageHeight, maxPageBytes, singleImage);
            List<byte[]> pages = new(ranges.Count);
            if (ranges.Count == 1 && reusedSingle is not null)
            {
                pages.Add(reusedSingle);
            }
            else
            {
                for (int i = 0; i < ranges.Count; i++)
                {
                    (float sliceTop, float sliceBottom) = ranges[i];
                    string? pageFooterRight = ranges.Count > 1
                        ? FormatPageFooterRight(card.FooterRight, i + 1, ranges.Count)
                        : card.FooterRight;
                    byte[] pageBytes = Render(
                        canvas => DocumentRenderer.DrawPage(canvas, content, sliceTop, sliceBottom, card.Note, pageFooterRight),
                        card.MaxPageBytes);
                    pages.Add(pageBytes);
                }
            }

            return new RenderedDocument
            {
                Image       = pages[0],
                Pages       = pages,
                Attachments = attachments
            };
        }
    }

    private IReadOnlyList<byte[]> RenderImageSplitPages(
        DocumentRenderer                   renderer,
        IReadOnlyList<DocumentFlowSegment> flowSegments,
        DocumentCard                       card,
        int                                maxPageHeight,
        int                                maxPageBytes)
    {
        List<SKPicture> ownedPictures = [];
        List<object> plannedEntries = [];
        int totalCardPages = 0;

        try
        {
            foreach (DocumentFlowSegment segment in flowSegments)
            {
                switch (segment)
                {
                    case StandaloneImageFlowSegment standalone:
                        plannedEntries.Add(new PlannedStandaloneImage
                        {
                            Bytes = FitStandaloneImageBytes(standalone.Bytes, card.MaxPageBytes)
                        });
                        break;
                    case MarkdownFlowSegment markdownSegment:
                    {
                        (SKPicture picture, float height) = renderer.RecordFlowItems(_fonts, markdownSegment.Items);
                        ownedPictures.Add(picture);
                        if (height <= 0.5f) break;

                        (IReadOnlyList<(float Top, float Bottom)> slices, byte[]? cachedSingle) =
                            PlanPictureSlices(picture, height, card, maxPageHeight, maxPageBytes, preRenderedSingle: null);
                        for (int i = 0; i < slices.Count; i++)
                        {
                            (float top, float bottom) = slices[i];
                            plannedEntries.Add(new PlannedCardSlice
                            {
                                Picture          = picture,
                                SliceTop         = top,
                                SliceBottom      = bottom,
                                PreRenderedBytes = slices.Count == 1 ? cachedSingle : null
                            });
                            totalCardPages++;
                        }

                        break;
                    }
                }
            }

            List<byte[]> pages = new(plannedEntries.Count);
            int cardPageIndex = 0;
            foreach (object entry in plannedEntries)
            {
                switch (entry)
                {
                    case PlannedStandaloneImage standalone:
                        pages.Add(standalone.Bytes);
                        break;
                    case PlannedCardSlice slice:
                    {
                        cardPageIndex++;
                        if (totalCardPages == 1 && slice.PreRenderedBytes is not null)
                        {
                            pages.Add(slice.PreRenderedBytes);
                            break;
                        }

                        string? footerRight = totalCardPages > 1
                            ? FormatPageFooterRight(card.FooterRight, cardPageIndex, totalCardPages)
                            : card.FooterRight;
                        byte[] cardBytes = Render(
                            canvas => DocumentRenderer.DrawPage(canvas, slice.Picture, slice.SliceTop, slice.SliceBottom, card.Note, footerRight),
                            card.MaxPageBytes);
                        pages.Add(cardBytes);
                        break;
                    }
                }
            }

            return pages;
        }
        finally
        {
            foreach (SKPicture picture in ownedPictures) picture.Dispose();
        }
    }

    private (IReadOnlyList<(float Top, float Bottom)> Ranges, byte[]? CachedSingle) PlanPictureSlices(
        SKPicture    content,
        float        contentHeight,
        DocumentCard card,
        int          maxPageHeight,
        int          maxPageBytes,
        byte[]?      preRenderedSingle)
    {
        float estimatedSinglePixels = (contentHeight + DOCUMENT_CHROME_HEIGHT) * _scale;
        byte[]? singleImage = preRenderedSingle;
        if (estimatedSinglePixels <= maxPageHeight)
        {
            singleImage ??= Render(canvas => DocumentRenderer.DrawPage(canvas, content, 0, contentHeight, card.Note, card.FooterRight));
            if (singleImage.Length <= maxPageBytes)
                return ([(0f, contentHeight)], singleImage);
        }

        float maxContentLogical = card.MaxPageHeight is > 0
            ? Math.Max(MIN_PAGE_CONTENT_LOGICAL, card.MaxPageHeight.Value / _scale - DOCUMENT_CHROME_HEIGHT)
            : Math.Max(MIN_PAGE_CONTENT_LOGICAL, contentHeight / 2f);
        float targetContentLogical = Math.Max(MIN_PAGE_CONTENT_LOGICAL, maxContentLogical * TARGET_HEIGHT_FILL_RATIO);
        if (singleImage is not null && singleImage.Length > maxPageBytes)
        {
            int estimatedPages = Math.Max(2, (int)Math.Ceiling(singleImage.Length / (maxPageBytes * TARGET_BYTES_FILL_RATIO)));
            targetContentLogical = Math.Min(targetContentLogical, Math.Max(MIN_PAGE_CONTENT_LOGICAL, contentHeight / estimatedPages));
        }

        return (ComputeDocumentPageRanges(content, contentHeight, maxContentLogical, targetContentLogical), null);
    }

    private static string FormatPageFooterRight(string? baseFooterRight, int pageIndex, int totalPages)
    {
        // 保持页码标记纯 ASCII，使页脚延续终末地英文字体小字样式。
        string pageTag = string.Create(CultureInfo.InvariantCulture, $"[P{pageIndex}/{totalPages}]");
        return string.IsNullOrWhiteSpace(baseFooterRight)
            ? pageTag
            : $"{baseFooterRight} {pageTag}";
    }

    private static byte[] FitStandaloneImageBytes(byte[] bytes, int? maxPageBytes)
    {
        if (maxPageBytes is not > 0 || bytes.Length <= maxPageBytes.Value)
            return bytes;

        using SKData data = SKData.CreateCopy(bytes);
        using SKImage? image = SKImage.FromEncodedData(data);
        if (image is null) return bytes;

        // 含透明通道的位图（如透明底 PNG）转 JPEG 前必须先铺纸白底，避免透明区域压成纯黑。
        if (image.AlphaType != SKAlphaType.Opaque)
        {
            SKImageInfo info = new(image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using SKSurface surface = SKSurface.Create(info);
            surface.Canvas.Clear(CardPalette.Paper);
            surface.Canvas.DrawImage(image, new SKRect(0, 0, image.Width, image.Height), SKSamplingOptions.Default);
            using SKImage flattened = surface.Snapshot();
            return EncodeJpegFallback(flattened, bytes, maxPageBytes.Value);
        }

        return EncodeJpegFallback(image, bytes, maxPageBytes.Value);
    }

    private static byte[] EncodeJpegFallback(SKImage image, byte[] fallback, int maxBytes)
    {
        using SKData? highJpeg = image.Encode(SKEncodedImageFormat.Jpeg, JPEG_HIGH_QUALITY);
        byte[] highBytes = highJpeg?.ToArray() ?? [];
        if (highBytes.Length > 0 && highBytes.Length <= maxBytes)
            return highBytes;

        using SKData? medJpeg = image.Encode(SKEncodedImageFormat.Jpeg, JPEG_MEDIUM_QUALITY);
        byte[] medBytes = medJpeg?.ToArray() ?? [];
        return medBytes.Length > 0 ? medBytes : (highBytes.Length > 0 ? highBytes : fallback);
    }

    private sealed class PlannedCardSlice
    {
        public required SKPicture Picture          { get; init; }
        public required float     SliceTop         { get; init; }
        public required float     SliceBottom      { get; init; }
        public          byte[]?   PreRenderedBytes { get; init; }
    }

    private sealed class PlannedStandaloneImage
    {
        public required byte[] Bytes { get; init; }
    }

    /// <inheritdoc />
    public byte[] RenderFramed(FramedCard card)
    {
        using SKImage? avatar = card.Avatar is { } bytes ? SKImage.FromEncodedData(bytes) : null;
        return Render(canvas =>
        {
            float bottom = canvas.Header(card.Label, CardPalette.Signal, card.Meta, card.Title, card.Subtitle, avatar);
            bottom = canvas.Panel(bottom, panel =>
            {
                panel.Canvas.Save();
                panel.Canvas.Translate(CardCanvas.CONTENT_LEFT, 0);
                float height = card.DrawContent(panel.Canvas, CardCanvas.CONTENT_RIGHT - CardCanvas.CONTENT_LEFT);
                panel.Canvas.Restore();
                return height;
            });
            return canvas.Footer(bottom, card.FooterLeft, card.FooterRight);
        });
    }

    // 先在 720 宽的逻辑版面上录制以得到高度，再铺底色与点阵并按输出宽度缩放回放。
    private byte[] Render(Func<CardCanvas, float> draw, int? maxBytes = null)
    {
        (SKPicture picture, float height) = CardCanvas.Record(_fonts, draw);
        using (picture)
        {
            SKImageInfo info = new(_width, (int)Math.Ceiling(height * _scale), SKColorType.Rgba8888, SKAlphaType.Premul);
            using SKSurface surface = SKSurface.Create(info);
            SKCanvas canvas = surface.Canvas;
            canvas.Clear(CardPalette.Sunken);
            canvas.Scale(_scale);
            using (SKPaint dots = DotPaint()) canvas.DrawRect(0, 0, CardCanvas.WIDTH, height, dots);
            canvas.DrawPicture(picture);
            using SKImage image = surface.Snapshot();
            using SKData data = image.Encode(SKEncodedImageFormat.Png, PNG_QUALITY);
            byte[] pngBytes = data.ToArray();
            if (maxBytes is not > 0 || pngBytes.Length <= maxBytes.Value)
                return pngBytes;

            return EncodeJpegFallback(image, pngBytes, maxBytes.Value);
        }
    }

    private static IReadOnlyList<(float Top, float Bottom)> ComputeDocumentPageRanges(
        SKPicture content,
        float     contentHeight,
        float     maxContentLogical,
        float     targetContentLogical)
    {
        if (contentHeight <= 0f)
            return [(0f, 0f)];

        List<(float Top, float Bottom)> ranges = [];
        float top = 0f;
        while (top < contentHeight)
        {
            float remaining = contentHeight - top;
            if (remaining <= maxContentLogical && remaining <= targetContentLogical + ORPHAN_TAIL_LOGICAL)
            {
                ranges.Add((top, contentHeight));
                break;
            }

            float desiredBottom = Math.Min(contentHeight, top + targetContentLogical);
            float cutY = FindLogicalCutY(content, top, desiredBottom, contentHeight);
            if (cutY <= top + 1f) cutY = desiredBottom;
            ranges.Add((top, cutY));
            top = cutY;
        }

        return ranges;
    }

    // 仅光栅化目标切点上方窄带（720 × ~260 逻辑像素）：优先在完整纸白块间留白处切页（避免劈开代码块/引用块），
    // 仅当单个大块跨满整个搜索窗口时退回该块内部行间空白带。
    private static float FindLogicalCutY(SKPicture content, float top, float desiredBottom, float contentHeight)
    {
        int minY = (int)MathF.Floor(Math.Max(top + MIN_PAGE_CONTENT_LOGICAL * 0.5f, desiredBottom - CUT_SEARCH_WINDOW_LOGICAL));
        int maxY = (int)MathF.Ceiling(Math.Min(contentHeight - 1f, desiredBottom));
        int windowHeight = maxY - minY + 1;
        if (windowHeight <= 2) return desiredBottom;

        int width = (int)CardCanvas.WIDTH;
        using SKBitmap strip = new(width, windowHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (SKCanvas stripCanvas = new(strip))
        {
            stripCanvas.Clear(CardPalette.Paper);
            stripCanvas.Translate(0, -minY);
            stripCanvas.DrawPicture(content);
        }

        int fullLeft = Math.Clamp((int)DocumentRenderer.ContentLeft, 0, width - 2);
        int fullRight = Math.Clamp((int)DocumentRenderer.ContentRight, fullLeft + 1, width);
        int innerLeft = Math.Clamp((int)DocumentRenderer.ContentLeft + INNER_CUT_LEFT_INSET, 0, width - 2);
        int innerRight = Math.Clamp((int)DocumentRenderer.ContentRight - INNER_CUT_RIGHT_INSET, innerLeft + 1, width);

        int bestPaperMid = -1;
        int bestPaperLen = 0;
        int paperRunStart = -1;

        int bestInnerMid = -1;
        int bestInnerLen = 0;
        int innerRunStart = -1;

        int minInk = int.MaxValue;
        int minInkRow = windowHeight - 1;
        ReadOnlySpan<byte> pixels = strip.GetPixelSpan();
        int rowBytes = strip.RowBytes;

        for (int row = 0; row < windowHeight; row++)
        {
            ReadOnlySpan<byte> rowSpan = pixels.Slice(row * rowBytes, rowBytes);
            bool isPaperRow = IsUniformColorRow(rowSpan, fullLeft, fullRight, CardPalette.Paper);
            if (isPaperRow)
            {
                if (paperRunStart < 0) paperRunStart = row;
            }
            else if (paperRunStart >= 0)
            {
                UpdateBestRun(paperRunStart, row, ref bestPaperLen, ref bestPaperMid);
                paperRunStart = -1;
            }

            int innerInk = CountStripRowInk(rowSpan, innerLeft, innerRight);
            if (innerInk == 0)
            {
                if (innerRunStart < 0) innerRunStart = row;
            }
            else if (innerRunStart >= 0)
            {
                UpdateBestRun(innerRunStart, row, ref bestInnerLen, ref bestInnerMid);
                innerRunStart = -1;
            }

            if (innerInk <= minInk)
            {
                minInk    = innerInk;
                minInkRow = row;
            }
        }

        if (paperRunStart >= 0) UpdateBestRun(paperRunStart, windowHeight, ref bestPaperLen, ref bestPaperMid);
        if (innerRunStart >= 0) UpdateBestRun(innerRunStart, windowHeight, ref bestInnerLen, ref bestInnerMid);

        int chosenRow = bestPaperMid >= 0 && bestPaperLen >= MIN_PAPER_BLANK_LOGICAL
            ? bestPaperMid
            : bestInnerMid >= 0
                ? bestInnerMid
                : minInkRow;
        return Math.Clamp(minY + chosenRow, top + 1f, contentHeight);
    }

    private static void UpdateBestRun(int runStart, int runEnd, ref int bestLen, ref int bestMid)
    {
        int len = runEnd - runStart;
        if (len >= bestLen)
        {
            bestLen = len;
            bestMid = runStart + len / 2;
        }
    }

    private static bool IsUniformColorRow(ReadOnlySpan<byte> rowSpan, int xStart, int xEnd, SKColor expected)
    {
        for (int x = xStart; x < xEnd; x += 2)
        {
            int offset = x * 4;
            if (Math.Abs(rowSpan[offset] - expected.Red) > CUT_COLOR_TOLERANCE
                || Math.Abs(rowSpan[offset + 1] - expected.Green) > CUT_COLOR_TOLERANCE
                || Math.Abs(rowSpan[offset + 2] - expected.Blue) > CUT_COLOR_TOLERANCE)
            {
                return false;
            }
        }

        return true;
    }

    private static int CountStripRowInk(ReadOnlySpan<byte> rowSpan, int xStart, int xEnd)
    {
        int baseOffset = xStart * 4;
        byte baseR = rowSpan[baseOffset];
        byte baseG = rowSpan[baseOffset + 1];
        byte baseB = rowSpan[baseOffset + 2];
        int ink = 0;
        for (int x = xStart + 2; x < xEnd; x += 2)
        {
            int offset = x * 4;
            if (Math.Abs(rowSpan[offset] - baseR) > CUT_COLOR_TOLERANCE
                || Math.Abs(rowSpan[offset + 1] - baseG) > CUT_COLOR_TOLERANCE
                || Math.Abs(rowSpan[offset + 2] - baseB) > CUT_COLOR_TOLERANCE)
            {
                ink++;
            }
        }

        return ink;
    }

    private static SKPaint DotPaint()
    {
        using SKPictureRecorder recorder = new();
        SKCanvas tile = recorder.BeginRecording(new SKRect(0, 0, DOT_SPACING, DOT_SPACING));
        using (SKPaint dot = new() { Color = CardPalette.Dot, IsAntialias = true })
            tile.DrawCircle(DOT_SPACING / 2, DOT_SPACING / 2, DOT_RADIUS, dot);
        using SKPicture pattern = recorder.EndRecording();
        return new SKPaint { Shader = SKShader.CreatePicture(pattern, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat) };
    }

    private static float Rows(CardCanvas panel, IReadOnlyList<CardRow> rows, float top)
    {
        float y = top;
        for (int index = 0; index < rows.Count; index++)
        {
            CardRow row = rows[index];
            bool last = index == rows.Count - 1;
            y = row.Style switch
            {
                CardRowStyle.Items => panel.ItemsRow(y, row.Label, row.Items, row.ItemBorder, last),
                _                  => panel.KeyValue(y, row.Label, row.Text, last)
            };
        }

        return y;
    }

    // 有标签的条目整体右移，续行与首行对齐（悬挂缩进）。
    private static float Items(CardCanvas panel, IReadOnlyList<ListCardItem> items)
    {
        float y = 0;
        for (int index = 0; index < items.Count; index++)
        {
            ListCardItem item = items[index];
            float top = y + ITEM_PADDING;
            float baseline = CardCanvas.Baseline(top, ITEM_SIZE, ITEM_LEADING);
            panel.Text(item.Index.ToString(PAGE_FORMAT, CultureInfo.InvariantCulture), panel.Fonts.Latin, INDEX_SIZE, CardPalette.InkTertiary, CardCanvas.CONTENT_LEFT, baseline);
            float left = CardCanvas.CONTENT_LEFT + INDEX_WIDTH + INDEX_GAP;
            if (item.Tag is { } tag) left = Tag(panel, tag, left, baseline) + TAG_GAP;
            float height = panel.Paragraph(item.Text, panel.Fonts.Regular, ITEM_SIZE, ITEM_LEADING, CardPalette.Ink, left, CardCanvas.CONTENT_RIGHT, top, ITEM_MAX_LINES);
            y = top + height + ITEM_PADDING;
            if (index < items.Count - 1) panel.Rule(CardCanvas.CONTENT_LEFT, CardCanvas.CONTENT_RIGHT, y - 1, CardPalette.Line);
        }

        return y;
    }

    private static float Tag(CardCanvas panel, string tag, float left, float baseline)
    {
        float width = panel.Painter.Measure(tag, panel.Fonts.LatinBold, TAG_SIZE) + TAG_PADDING_X * 2;
        float top = baseline - ITEM_SIZE * 0.82f;
        using SKPaint stroke = new()
        {
            Color       = CardPalette.Ink,
            IsStroke    = true,
            StrokeWidth = TAG_STROKE,
            IsAntialias = true
        };
        panel.Canvas.DrawRect(new SKRect(left, top, left + width, top + TAG_HEIGHT), stroke);
        panel.Text(tag, panel.Fonts.LatinBold, TAG_SIZE, CardPalette.Ink, left + TAG_PADDING_X, top + TAG_HEIGHT / 2 + TAG_SIZE * 0.36f);
        return left + width;
    }

    // 前三名为并列的三格（第一名更宽、信号黄底），每格为名次、计数与名称。
    private static float Podium(CardCanvas canvas, float top, IReadOnlyList<RankingEntry> entries)
    {
        float left = CardCanvas.PANEL_MARGIN;
        float available = CardCanvas.WIDTH - CardCanvas.PANEL_MARGIN * 2 - PODIUM_GAP * (PODIUM_SLOTS - 1);
        float unit = available / (PODIUM_FIRST + PODIUM_SLOTS - 1);
        float cellTop = top + PODIUM_TOP_GAP;
        float height = PODIUM_PADDING_Y * 2 + PODIUM_RANK_SIZE * PODIUM_LINE + PODIUM_COUNT_GAP + PODIUM_COUNT_SIZE + PODIUM_NAME_GAP + PODIUM_NAME_SIZE * LINE_LEADING;
        for (int index = 0; index < Math.Min(PODIUM_SLOTS, entries.Count); index++)
        {
            float width = unit * (index == 0 ? PODIUM_FIRST : 1);
            bool first = index == 0;
            canvas.Fill(new SKRect(left, cellTop, left + width, cellTop + height), first ? CardPalette.Signal : CardPalette.Paper);
            float x = left + PODIUM_PADDING_X;
            float y = cellTop + PODIUM_PADDING_Y;
            canvas.Text($"NO.{index + 1}", canvas.Fonts.LatinBold, PODIUM_RANK_SIZE, first ? CardPalette.SignalInk : CardPalette.InkSecondary, x, CardCanvas.Baseline(y, PODIUM_RANK_SIZE, PODIUM_LINE));
            y += PODIUM_RANK_SIZE * PODIUM_LINE + PODIUM_COUNT_GAP;
            canvas.Text(entries[index].Count.ToString(CultureInfo.InvariantCulture), canvas.Fonts.LatinBold, PODIUM_COUNT_SIZE, CardPalette.Ink, x, y + PODIUM_COUNT_SIZE * 0.86f);
            y += PODIUM_COUNT_SIZE + PODIUM_NAME_GAP;
            string name = canvas.Painter.Wrap(entries[index].Name, canvas.Fonts.Bold, PODIUM_NAME_SIZE, width - PODIUM_PADDING_X * 2, 1)[0];
            canvas.Text(name, canvas.Fonts.Bold, PODIUM_NAME_SIZE, CardPalette.Ink, x, CardCanvas.Baseline(y, PODIUM_NAME_SIZE, LINE_LEADING));
            left += width + PODIUM_GAP;
        }

        return cellTop + height;
    }

    private static float Ranks(CardCanvas panel, IReadOnlyList<RankingEntry> entries)
    {
        float y = 0;
        for (int index = PODIUM_SLOTS; index < entries.Count; index++)
        {
            float top = y + RANK_PADDING;
            float baseline = CardCanvas.Baseline(top, RANK_SIZE, LINE_LEADING);
            panel.Text((index + 1).ToString(PAGE_FORMAT, CultureInfo.InvariantCulture), panel.Fonts.Latin, INDEX_SIZE, CardPalette.InkTertiary, CardCanvas.CONTENT_LEFT, baseline);
            string count = entries[index].Count.ToString(CultureInfo.InvariantCulture);
            float countWidth = panel.Painter.Measure(count, panel.Fonts.LatinBold, RANK_SIZE);
            float nameLeft = CardCanvas.CONTENT_LEFT + INDEX_WIDTH + INDEX_GAP;
            string name = panel.Painter.Wrap(entries[index].Name, panel.Fonts.Regular, RANK_SIZE, CardCanvas.CONTENT_RIGHT - countWidth - INDEX_GAP - nameLeft, 1)[0];
            panel.Text(name, panel.Fonts.Regular, RANK_SIZE, CardPalette.Ink, nameLeft, baseline);
            panel.TextRight(count, panel.Fonts.LatinBold, RANK_SIZE, CardPalette.Ink, CardCanvas.CONTENT_RIGHT, baseline);
            y = top + RANK_SIZE * LINE_LEADING + RANK_PADDING;
            if (index < entries.Count - 1) panel.Rule(CardCanvas.CONTENT_LEFT, CardCanvas.CONTENT_RIGHT, y - 1, CardPalette.Line);
        }

        return y;
    }

    // 相似度：左上说明，右上大号百分比，下方 10 等分刻度尺、填充条与阈值虚线。
    private static float Meter(CardCanvas panel, double similarity, double? threshold, CardLevel level, bool hasRows)
    {
        float left = CardCanvas.CONTENT_LEFT;
        float right = CardCanvas.CONTENT_RIGHT;
        float top = METER_PADDING;
        string caption = threshold is { } line ? $"相似度　阈值 {line.ToString(PERCENT_FORMAT, CultureInfo.InvariantCulture)}%" : "相似度";
        float valueBaseline = top + METER_VALUE_SIZE * 0.86f;
        panel.Text(caption, panel.Fonts.Regular, METER_LABEL_SIZE, CardPalette.InkSecondary, left, valueBaseline);
        float unitWidth = panel.Painter.Measure("%", panel.Fonts.LatinBold, METER_UNIT_SIZE);
        panel.TextRight("%", panel.Fonts.LatinBold, METER_UNIT_SIZE, CardPalette.Ink, right, valueBaseline);
        panel.TextRight(similarity.ToString(PERCENT_FORMAT, CultureInfo.InvariantCulture), panel.Fonts.LatinBold, METER_VALUE_SIZE, CardPalette.Ink, right - unitWidth, valueBaseline);

        float rulerTop = top + METER_VALUE_SIZE + METER_GAP;
        float rulerBottom = rulerTop + RULER_HEIGHT;
        float width = right - left;
        for (int tick = 0; tick < RULER_DIVISIONS; tick++)
        {
            float x = left + width * tick / RULER_DIVISIONS;
            panel.Fill(new SKRect(x, rulerBottom - RULER_TICK, x + 1, rulerBottom), CardPalette.LineStrong);
        }

        float fill = (float)(Math.Clamp(similarity, 0, PERCENT_MAX) / PERCENT_MAX) * width;
        panel.Fill(new SKRect(left, rulerBottom - RULER_TICK - RULER_BAR, left + fill, rulerBottom - RULER_TICK), level == CardLevel.Normal ? CardPalette.Ink : LevelColor(level));
        if (threshold is { } mark)
        {
            float x = left + (float)(Math.Clamp(mark, 0, PERCENT_MAX) / PERCENT_MAX) * width;
            for (float y = rulerTop; y < rulerBottom; y += THRESHOLD_DASH * 2)
                panel.Fill(new SKRect(x, y, x + THRESHOLD_WIDTH, Math.Min(y + THRESHOLD_DASH, rulerBottom)), CardPalette.Ink);
        }

        float bottom = rulerBottom + METER_PADDING;
        if (hasRows) panel.Rule(left, right, bottom - 1, CardPalette.Line);
        return bottom;
    }

    private static float Statuses(CardCanvas panel, IReadOnlyList<StatusItem> items)
    {
        float y = 0;
        for (int index = 0; index < items.Count; index++)
        {
            StatusItem item = items[index];
            float top = y + STATUS_PADDING;
            float baseline = CardCanvas.Baseline(top, STATUS_SIZE, LINE_LEADING);
            panel.Diamond(CardCanvas.CONTENT_LEFT + STATUS_DIAMOND / 2 + 2, top + STATUS_SIZE * LINE_LEADING / 2, STATUS_DIAMOND, LevelColor(item.Level));
            float nameLeft = CardCanvas.CONTENT_LEFT + STATUS_NAME_X;
            panel.Text(item.Name, panel.Fonts.Regular, STATUS_SIZE, CardPalette.Ink, nameLeft, baseline);

            // 名称超出值列时值顺延；值过长时换行；值与详情放不进同一行时，详情从名称列另起一行并换行，避免叠字与超出卡片。
            float valueLeft = Math.Max(CardCanvas.CONTENT_LEFT + STATUS_VALUE_X, nameLeft + panel.Painter.Measure(item.Name, panel.Fonts.Regular, STATUS_SIZE) + STATUS_GAP);
            float valueWidth = panel.Painter.Measure(item.Value, panel.Fonts.Regular, STATUS_SIZE);
            float detailWidth = item.Detail is { } inlineDetail ? panel.Painter.Measure(inlineDetail, panel.Fonts.Latin, STATUS_DETAIL) : 0;
            bool detailInline = item.Detail is null || valueLeft + valueWidth + STATUS_GAP + detailWidth <= CardCanvas.CONTENT_RIGHT;
            float bottom = top + panel.Paragraph(item.Value, panel.Fonts.Regular, STATUS_SIZE, LINE_LEADING, CardPalette.Ink, valueLeft, CardCanvas.CONTENT_RIGHT, top);
            if (item.Detail is { } detail)
            {
                if (detailInline)
                    panel.TextRight(detail, panel.Fonts.Latin, STATUS_DETAIL, CardPalette.InkSecondary, CardCanvas.CONTENT_RIGHT, baseline);
                else
                    bottom += panel.Paragraph(detail, panel.Fonts.Latin, STATUS_DETAIL, LINE_LEADING, CardPalette.InkSecondary, nameLeft, CardCanvas.CONTENT_RIGHT, bottom);
            }

            y = bottom + STATUS_PADDING;
            if (index < items.Count - 1) panel.Rule(CardCanvas.CONTENT_LEFT, CardCanvas.CONTENT_RIGHT, y - 1, CardPalette.Line);
        }

        return y;
    }

    private static string LevelName(CardLevel level) =>
        level switch
        {
            CardLevel.Error   => "错误",
            CardLevel.Warning => "警告",
            _                 => "正常"
        };

    // 等级色：正常为绿色，用于通知（与故障通知形成对照）和状态项；信息卡正常时改用信号黄。
    private static SKColor LevelColor(CardLevel level) =>
        level switch
        {
            CardLevel.Error   => CardPalette.Error,
            CardLevel.Warning => CardPalette.Warning,
            _                 => CardPalette.Normal
        };
}
