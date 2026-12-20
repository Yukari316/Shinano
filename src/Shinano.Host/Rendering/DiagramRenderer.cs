using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using Shinano.Host.Tools;

namespace Shinano.Host.Rendering;

/// <summary>文档内嵌图形的源码种类。</summary>
internal enum DiagramSourceKind
{
    /// <summary>Mermaid 图表源码。</summary>
    Mermaid,

    /// <summary>原始 SVG 矢量源码。</summary>
    Svg
}

/// <summary>待浏览器批量渲染的单个文档内嵌图形请求。</summary>
internal sealed class DiagramRenderItem
{
    /// <summary>本次文档内的唯一标识。</summary>
    public required string Id { get; init; }

    /// <summary>源码种类。</summary>
    public required DiagramSourceKind Kind { get; init; }

    /// <summary>图形源码文本。</summary>
    public required string Source { get; init; }

    /// <summary>建议最大逻辑宽度（CSS 像素）。</summary>
    public required int MaxWidthPx { get; init; }
}

/// <summary>单个文档内嵌图形的渲染结果。</summary>
internal sealed class DiagramRenderResult
{
    /// <summary>对应的请求标识。</summary>
    public required string Id { get; init; }

    /// <summary>铺纸白底并带留白的高清 PNG 字节；失败时为 null。</summary>
    public byte[]? PngBytes { get; init; }

    /// <summary>图形的逻辑宽度（CSS 像素），供文档版面按真实字号比例排版。</summary>
    public int CssWidth { get; init; }

    /// <summary>图形的逻辑高度（CSS 像素）。</summary>
    public int CssHeight { get; init; }

    /// <summary>失败原因；成功时为 null。</summary>
    public string? Error { get; init; }
}

/// <summary>文档内嵌图形（Mermaid / SVG）批量光栅化契约。</summary>
internal interface IDiagramRenderer
{
    /// <summary>批量渲染文档中的全部 Mermaid 与 SVG 图形，逐项隔离失败，不因单项错误中断其余图形。</summary>
    Task<IReadOnlyDictionary<string, DiagramRenderResult>> RenderBatchAsync(
        IReadOnlyList<DiagramRenderItem> items,
        float                            deviceScale,
        CancellationToken                cancellationToken);
}

/// <summary>SVG 字节识别辅助（DOM 级安全清理在浏览器端配合严格 CSP 执行）。</summary>
internal static class SvgMarkupHelper
{
    private const int MAX_SVG_BYTES     = 2 * 1024 * 1024;
    private const int PROBE_CHAR_WINDOW = 2048;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>判断原始字节是否为有效的 UTF-8 SVG 文档，并在命中时返回解码后的文本。</summary>
    public static bool TryExtractSvgText(byte[] bytes, out string svgText)
    {
        svgText = string.Empty;
        if (bytes.Length == 0 || bytes.Length > MAX_SVG_BYTES) return false;

        int offset = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            offset = 3;

        while (offset < bytes.Length && bytes[offset] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            offset++;

        // SVG 文本首非空白字节必然是 '<'，可立即排除 PNG/JPEG/GIF/WebP 等二进制位图。
        if (offset >= bytes.Length || bytes[offset] != (byte)'<') return false;

        string decoded;
        try
        {
            decoded = StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        if (!LooksLikeSvgMarkup(decoded)) return false;

        svgText = decoded;
        return true;
    }

    /// <summary>判断一段文本是否像完整 SVG 文档（含起始 <c>&lt;svg</c> 与闭合 <c>&lt;/svg&gt;</c>）。</summary>
    public static bool LooksLikeSvgMarkup(string text)
    {
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.Length < 11) return false;

        bool validPrologue = StartsWithSvgOpenTag(span)
                             || span.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)
                             || span.StartsWith("<!--", StringComparison.Ordinal)
                             || span.StartsWith("<!DOCTYPE svg", StringComparison.OrdinalIgnoreCase);
        if (!validPrologue) return false;

        int probeLength = Math.Min(span.Length, PROBE_CHAR_WINDOW);
        ReadOnlySpan<char> head = span[..probeLength];
        if (!ContainsSvgOpenTag(head)) return false;

        return span.IndexOf("</svg>", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool StartsWithSvgOpenTag(ReadOnlySpan<char> span)
    {
        if (span.Length < 5 || !span.StartsWith("<svg", StringComparison.OrdinalIgnoreCase))
            return false;
        char next = span[4];
        return char.IsWhiteSpace(next) || next is '>' or '/';
    }

    private static bool ContainsSvgOpenTag(ReadOnlySpan<char> span)
    {
        int index = 0;
        while (index < span.Length)
        {
            int found = span[index..].IndexOf("<svg", StringComparison.OrdinalIgnoreCase);
            if (found < 0) return false;
            int pos = index + found;
            if (pos + 4 < span.Length)
            {
                char next = span[pos + 4];
                if (char.IsWhiteSpace(next) || next is '>' or '/')
                    return true;
            }

            index = pos + 4;
        }

        return false;
    }
}

/// <summary>
/// 基于宿主 <see cref="BrowserService" /> 内部渲染通道的 Mermaid 与 SVG 离网批量渲染器。
/// 离线脚本来自随宿主交付的 <c>Resource/Mermaid/mermaid.min.js</c>（官方 Mermaid 13.0.0 UMD，MIT 许可），
/// 字体由本地虚拟域名 <c>https://render.shinano.invalid/</c> 拦截提供，外部网络请求一律阻断。
/// </summary>
internal sealed class BrowserDiagramRenderer : IDiagramRenderer
{
    /// <summary>单篇文档允许渲染的最大图表数量（宽松上限，超出部分逐块降级）。</summary>
    internal const int MAX_DIAGRAMS_PER_DOCUMENT = 48;

    /// <summary>单个图表源码的最大字符数。</summary>
    internal const int MAX_DIAGRAM_SOURCE_CHARS = 512 * 1024;

    private const string MERMAID_DIRECTORY   = "Mermaid";
    private const string MERMAID_SCRIPT_FILE = "mermaid.min.js";
    private const string RENDER_ORIGIN       = "https://render.shinano.invalid";
    private const string RENDER_PAGE_URL     = RENDER_ORIGIN + "/";
    private const string MERMAID_SCRIPT_URL  = RENDER_ORIGIN + "/mermaid.min.js";
    private const string FONTS_URL_PREFIX    = RENDER_ORIGIN + "/fonts/";
    private const int    INITIAL_VIEWPORT_W  = 1680;
    private const int    INITIAL_VIEWPORT_H  = 1200;
    private const int    MAX_CSS_WIDTH       = 1600;
    private const int    MAX_CSS_HEIGHT      = 4000;
    private const int    BASE_TIMEOUT_SEC    = 30;
    private const int    PER_ITEM_TIMEOUT_SEC = 5;
    private const int    MAX_TIMEOUT_SEC     = 90;

    private static readonly IReadOnlyDictionary<string, string> AllowedFonts = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["NotoSansSC-Regular.otf"]   = "font/otf",
        ["NotoSansSC-Bold.otf"]      = "font/otf",
        ["SairaExpanded-Medium.ttf"] = "font/ttf",
        ["SairaExpanded-Bold.ttf"]   = "font/ttf",
        ["JetBrainsMono-Regular.ttf"] = "font/ttf",
        ["TwemojiMozilla.ttf"]       = "font/ttf"
    };

    // 对齐 CardPalette 的终末地浅色工业风 Mermaid 默认配置；单图仍可通过 %%{init:...}%% 局部覆盖。
    private const string MERMAID_BASE_CONFIG_JSON = """
        {
          "startOnLoad": false,
          "securityLevel": "strict",
          "theme": "base",
          "fontFamily": "'Noto Sans SC', 'Saira Expanded', 'JetBrains Mono', 'Twemoji Mozilla', sans-serif",
          "flowchart": {
            "htmlLabels": true,
            "curve": "linear",
            "padding": 14,
            "nodeSpacing": 40,
            "rankSpacing": 46,
            "useMaxWidth": false
          },
          "sequence": {
            "useMaxWidth": false,
            "diagramMarginX": 18,
            "diagramMarginY": 16,
            "boxMargin": 10,
            "actorFontFamily": "'Noto Sans SC', 'Saira Expanded', sans-serif",
            "noteFontFamily": "'Noto Sans SC', sans-serif",
            "messageFontFamily": "'Noto Sans SC', 'JetBrains Mono', sans-serif"
          },
          "gantt": {
            "useMaxWidth": false,
            "fontSize": 13
          },
          "themeVariables": {
            "background": "#FFFFFF",
            "fontFamily": "'Noto Sans SC', 'JetBrains Mono', 'Twemoji Mozilla', sans-serif",
            "fontSize": "15px",
            "primaryColor": "#F2F2F2",
            "primaryTextColor": "#191919",
            "primaryBorderColor": "#191919",
            "secondaryColor": "#FFFDE0",
            "secondaryTextColor": "#191919",
            "secondaryBorderColor": "#191919",
            "tertiaryColor": "#E6E6E6",
            "tertiaryTextColor": "#191919",
            "tertiaryBorderColor": "#626262",
            "lineColor": "#191919",
            "textColor": "#191919",
            "mainBkg": "#F2F2F2",
            "nodeBorder": "#191919",
            "clusterBkg": "#FFFFFF",
            "clusterBorder": "#B3B3B3",
            "edgeLabelBackground": "#FFFFFF",
            "actorBkg": "#191919",
            "actorBorder": "#191919",
            "actorTextColor": "#FFFFFF",
            "actorLineColor": "#626262",
            "signalColor": "#191919",
            "signalTextColor": "#191919",
            "labelBoxBkgColor": "#F2F2F2",
            "labelBoxBorderColor": "#191919",
            "labelTextColor": "#191919",
            "loopTextColor": "#191919",
            "noteBkgColor": "#FFFA00",
            "noteBorderColor": "#191919",
            "noteTextColor": "#141414",
            "activationBkgColor": "#FFFDE0",
            "activationBorderColor": "#191919",
            "pie1": "#191919",
            "pie2": "#FFFA00",
            "pie3": "#626262",
            "pie4": "#00D872",
            "pie5": "#FC6C00",
            "pie6": "#B3B3B3",
            "pie7": "#F62A2A",
            "pieStrokeColor": "#191919",
            "pieOuterStrokeColor": "#191919",
            "pieTitleTextColor": "#141414",
            "git0": "#191919",
            "git1": "#6B5D00",
            "git2": "#00D872",
            "git3": "#FC6C00",
            "cScale0": "#F2F2F2",
            "cScale1": "#FFFDE0",
            "cScale2": "#E6E6E6"
          }
        }
        """;

    private const string RENDER_ITEM_SCRIPT = """
        async (payload) => {
          const card = document.getElementById('card');
          card.innerHTML = '';

          const maxCssW = payload.maxCssWidth;
          const maxCssH = payload.maxCssHeight;

          const parseLength = (value) => {
            if (!value) return null;
            const trimmed = String(value).trim();
            if (!trimmed || trimmed.endsWith('%')) return null;
            const match = /^([0-9]+(?:\.[0-9]+)?)(px)?$/i.exec(trimmed);
            if (!match) return null;
            const n = Number(match[1]);
            return Number.isFinite(n) && n > 0 ? n : null;
          };

          const parseViewBox = (svg) => {
            const vb = svg.getAttribute('viewBox');
            if (!vb) return null;
            const parts = vb.trim().split(/[\s,]+/).map(Number);
            if (parts.length !== 4 || parts.some((v) => !Number.isFinite(v))) return null;
            if (parts[2] <= 0 || parts[3] <= 0) return null;
            return { x: parts[0], y: parts[1], w: parts[2], h: parts[3] };
          };

          const clampSize = (w, h) => {
            let outW = Math.max(16, w);
            let outH = Math.max(16, h);
            if (outW > maxCssW) {
              const s = maxCssW / outW;
              outW = maxCssW;
              outH = Math.max(16, outH * s);
            }
            if (outH > maxCssH) {
              const s = maxCssH / outH;
              outH = maxCssH;
              outW = Math.max(16, outW * s);
            }
            return { w: Math.ceil(outW), h: Math.ceil(outH) };
          };

          try {
            let svgEl = null;

            if (payload.kind === 'mermaid') {
              if (!window.mermaid || typeof window.mermaid.render !== 'function') {
                return { ok: false, error: 'Mermaid 运行时未加载' };
              }

              const baseConfig = JSON.parse(payload.mermaidConfigJson);
              window.mermaid.initialize(baseConfig);

              const renderId = 'shinano_mmd_' + payload.seq;
              try {
                const result = await window.mermaid.render(renderId, payload.source);
                card.innerHTML = result.svg;
                svgEl = card.querySelector('svg');
                if (!svgEl) {
                  return { ok: false, error: 'Mermaid 未输出 SVG 节点' };
                }
              } catch (err) {
                const leftover = document.getElementById('d' + renderId);
                if (leftover) leftover.remove();
                return { ok: false, error: String(err && err.message ? err.message : err) };
              }

              const vb = parseViewBox(svgEl);
              const rect = svgEl.getBoundingClientRect();
              const attrW = parseLength(svgEl.getAttribute('width'));
              const attrH = parseLength(svgEl.getAttribute('height'));
              const styleMaxW = parseLength(svgEl.style ? svgEl.style.maxWidth : '');

              let naturalW = (vb && vb.w) || attrW || styleMaxW || rect.width || Math.min(payload.suggestedMaxWidth, 640);
              let naturalH = (vb && vb.h) || attrH || rect.height || 360;
              const clamped = clampSize(naturalW, naturalH);
              svgEl.removeAttribute('width');
              svgEl.removeAttribute('height');
              svgEl.style.maxWidth = 'none';
              svgEl.style.display = 'block';
              svgEl.style.width = clamped.w + 'px';
              svgEl.style.height = clamped.h + 'px';
            } else {
              const parser = new DOMParser();
              const parsed = parser.parseFromString(payload.source, 'image/svg+xml');
              if (parsed.querySelector('parsererror')) {
                return { ok: false, error: 'SVG XML 解析失败' };
              }
              const root = parsed.documentElement;
              if (!root || root.localName.toLowerCase() !== 'svg') {
                return { ok: false, error: '根节点不是 svg' };
              }

              const blockedTags = new Set([
                'script', 'iframe', 'frame', 'frameset', 'object', 'embed',
                'applet', 'base', 'meta', 'link', 'form', 'input', 'audio', 'video', 'source'
              ]);
              const urlAttrs = new Set(['href', 'xlink:href', 'src', 'srcdoc', 'action', 'formaction']);

              const sanitizeDom = (el) => {
                const descendants = Array.from(el.querySelectorAll('*'));
                for (const node of descendants) {
                  const tag = (node.localName || node.tagName || '').toLowerCase();
                  if (blockedTags.has(tag)) {
                    node.remove();
                  }
                }
                const remaining = [el, ...Array.from(el.querySelectorAll('*'))];
                for (const node of remaining) {
                  for (const attr of Array.from(node.attributes || [])) {
                    const name = (attr.name || '').toLowerCase();
                    const local = (attr.localName || '').toLowerCase();
                    if (name.startsWith('on') || local.startsWith('on')) {
                      node.removeAttributeNode(attr);
                      continue;
                    }
                    if (urlAttrs.has(name) || urlAttrs.has(local)) {
                      const val = (attr.value || '').trim().toLowerCase();
                      if (name === 'srcdoc' || local === 'srcdoc'
                          || (val.length > 0 && !val.startsWith('#') && !val.startsWith('data:image/'))) {
                        node.removeAttributeNode(attr);
                      }
                    }
                  }
                }
              };

              sanitizeDom(root);
              svgEl = document.importNode(root, true);
              svgEl.style.display = 'block';
              card.appendChild(svgEl);

              const vb = parseViewBox(svgEl);
              const attrW = parseLength(svgEl.getAttribute('width'));
              const attrH = parseLength(svgEl.getAttribute('height'));
              let naturalW = attrW;
              let naturalH = attrH;

              if (!vb && attrW && attrH) {
                svgEl.setAttribute('viewBox', `0 0 ${attrW} ${attrH}`);
              }

              if (naturalW && !naturalH && vb) {
                naturalH = naturalW * (vb.h / vb.w);
              } else if (!naturalW && naturalH && vb) {
                naturalW = naturalH * (vb.w / vb.h);
              } else if (!naturalW && !naturalH && vb) {
                naturalW = vb.w;
                naturalH = vb.h;
              } else if (!naturalW || !naturalH) {
                try {
                  const bbox = svgEl.getBBox();
                  if (bbox && bbox.width > 0 && bbox.height > 0) {
                    const pad = 4;
                    if (!vb) {
                      svgEl.setAttribute('viewBox', `${bbox.x - pad} ${bbox.y - pad} ${bbox.width + pad * 2} ${bbox.height + pad * 2}`);
                    }
                    naturalW = naturalW || (bbox.width + pad * 2);
                    naturalH = naturalH || (bbox.height + pad * 2);
                  }
                } catch (_) {
                }
              }

              if (!naturalW || !naturalH) {
                naturalW = Math.min(payload.suggestedMaxWidth, 640);
                naturalH = 360;
              }

              const clamped = clampSize(naturalW, naturalH);
              svgEl.removeAttribute('width');
              svgEl.removeAttribute('height');
              svgEl.style.maxWidth = 'none';
              svgEl.style.width = clamped.w + 'px';
              svgEl.style.height = clamped.h + 'px';
            }

            await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
            const cardRect = card.getBoundingClientRect();
            const width = Math.ceil(cardRect.width);
            const height = Math.ceil(cardRect.height);
            if (width <= 0 || height <= 0) {
              return { ok: false, error: '渲染结果尺寸为空' };
            }
            return { ok: true, width, height };
          } catch (err) {
            return { ok: false, error: String(err && err.message ? err.message : err) };
          }
        }
        """;

    private const string PRELOAD_FONTS_SCRIPT = """
        async () => {
          const loads = [
            document.fonts.load('400 16px "Noto Sans SC"', '文档图表测试ABC123'),
            document.fonts.load('700 16px "Noto Sans SC"', '文档图表标题ABC123'),
            document.fonts.load('400 14px "JetBrains Mono"', 'code_0123456789'),
            document.fonts.load('500 14px "Saira Expanded"', 'ENDFIELD')
          ];
          await Promise.allSettled(loads);
          await document.fonts.ready;
        }
        """;

    private readonly BrowserService                       _browser;
    private readonly string                               _baseDirectory;
    private readonly ILogger<BrowserDiagramRenderer>      _logger;
    private readonly ConcurrentDictionary<string, byte[]?> _resourceCache = new(StringComparer.Ordinal);

    /// <summary>创建基于宿主浏览器的离线图表渲染器。</summary>
    public BrowserDiagramRenderer(BrowserService browser, string baseDirectory, ILogger<BrowserDiagramRenderer> logger)
    {
        _browser       = browser;
        _baseDirectory = baseDirectory;
        _logger        = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, DiagramRenderResult>> RenderBatchAsync(
        IReadOnlyList<DiagramRenderItem> items,
        float                            deviceScale,
        CancellationToken                cancellationToken)
    {
        Dictionary<string, DiagramRenderResult> results = new(StringComparer.Ordinal);
        if (items.Count == 0) return results;

        List<DiagramRenderItem> runnable = [];
        for (int index = 0; index < items.Count; index++)
        {
            DiagramRenderItem item = items[index];
            if (index >= MAX_DIAGRAMS_PER_DOCUMENT)
            {
                results[item.Id] = Failed(item.Id, $"单篇文档图表数量超过上限 {MAX_DIAGRAMS_PER_DOCUMENT}");
                continue;
            }

            if (item.Source.Length > MAX_DIAGRAM_SOURCE_CHARS)
            {
                results[item.Id] = Failed(item.Id, $"图表源码超过大小上限 {MAX_DIAGRAM_SOURCE_CHARS} 字符");
                continue;
            }

            runnable.Add(item);
        }

        if (runnable.Count == 0) return results;

        bool needsMermaid = runnable.Any(item => item.Kind == DiagramSourceKind.Mermaid);
        if (needsMermaid && LoadMermaidScript() is null)
        {
            _logger.LogWarning("缺少离线 Mermaid 脚本（Resource/Mermaid/mermaid.min.js），Mermaid 图表将降级为代码块");
            foreach (DiagramRenderItem item in runnable.Where(i => i.Kind == DiagramSourceKind.Mermaid))
                results[item.Id] = Failed(item.Id, "缺少离线 Mermaid 脚本");
            runnable = [.. runnable.Where(i => i.Kind != DiagramSourceKind.Mermaid)];
            if (runnable.Count == 0) return results;
            needsMermaid = false;
        }

        double dpr = Math.Max(2.0, Math.Clamp(deviceScale, 1.5, 2.5));
        int timeoutSeconds = Math.Clamp(BASE_TIMEOUT_SEC + runnable.Count * PER_ITEM_TIMEOUT_SEC, BASE_TIMEOUT_SEC, MAX_TIMEOUT_SEC);
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            await _browser.RunRenderPageAsync(
                async page =>
                {
                    await RenderItemsOnPageAsync(page, runnable, needsMermaid, dpr, results, timeoutCts.Token);
                    return true;
                },
                timeoutCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "文档图表批量渲染未完成（共 {Count} 项），未完成项将按规则降级", runnable.Count);
            foreach (DiagramRenderItem item in runnable)
            {
                if (!results.ContainsKey(item.Id))
                    results[item.Id] = Failed(item.Id, exception.Message);
            }
        }

        return results;
    }

    private async Task RenderItemsOnPageAsync(
        IPage                                   page,
        IReadOnlyList<DiagramRenderItem>        items,
        bool                                    needsMermaid,
        double                                  dpr,
        Dictionary<string, DiagramRenderResult> results,
        CancellationToken                       cancellationToken)
    {
        int viewportWidth = INITIAL_VIEWPORT_W;
        int viewportHeight = INITIAL_VIEWPORT_H;

        await page.SetViewportAsync(
            new ViewPortOptions
            {
                Width             = viewportWidth,
                Height            = viewportHeight,
                DeviceScaleFactor = dpr
            });

        await page.SetRequestInterceptionAsync(true);
        string shellHtml = BuildShellHtml(needsMermaid);
        void OnRequest(object? sender, RequestEventArgs args) => _ = HandleInterceptedRequestAsync(args, shellHtml);
        page.Request += OnRequest;

        try
        {
            await page.GoToAsync(
                RENDER_PAGE_URL,
                new NavigationOptions
                {
                    WaitUntil = [WaitUntilNavigation.Load]
                });
            await page.EvaluateFunctionAsync(PRELOAD_FONTS_SCRIPT);

            for (int index = 0; index < items.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DiagramRenderItem item = items[index];

                JsonElement outcome = await page.EvaluateFunctionAsync<JsonElement>(
                    RENDER_ITEM_SCRIPT,
                    new
                    {
                        seq               = index + 1,
                        kind              = item.Kind == DiagramSourceKind.Mermaid ? "mermaid" : "svg",
                        source            = item.Source,
                        suggestedMaxWidth = Math.Clamp(item.MaxWidthPx, 240, MAX_CSS_WIDTH),
                        maxCssWidth       = MAX_CSS_WIDTH,
                        maxCssHeight      = MAX_CSS_HEIGHT,
                        mermaidConfigJson = MERMAID_BASE_CONFIG_JSON
                    });

                if (!outcome.TryGetProperty("ok", out JsonElement okProp) || !okProp.GetBoolean())
                {
                    string reason = outcome.TryGetProperty("error", out JsonElement errProp)
                        ? errProp.GetString() ?? "未知渲染错误"
                        : "未知渲染错误";
                    _logger.LogWarning("渲染文档内嵌图形 {Id}（{Kind}）失败：{Reason}", item.Id, item.Kind, reason);
                    results[item.Id] = Failed(item.Id, reason);
                    continue;
                }

                int cssWidth = outcome.GetProperty("width").GetInt32();
                int cssHeight = outcome.GetProperty("height").GetInt32();

                int requiredWidth = Math.Min(MAX_CSS_WIDTH + 64, Math.Max(viewportWidth, cssWidth + 32));
                int requiredHeight = Math.Min(MAX_CSS_HEIGHT + 64, Math.Max(viewportHeight, cssHeight + 32));
                if (requiredWidth > viewportWidth || requiredHeight > viewportHeight)
                {
                    viewportWidth  = requiredWidth;
                    viewportHeight = requiredHeight;
                    await page.SetViewportAsync(
                        new ViewPortOptions
                        {
                            Width             = viewportWidth,
                            Height            = viewportHeight,
                            DeviceScaleFactor = dpr
                        });
                }

                await using IElementHandle? cardElement = await page.QuerySelectorAsync("#card");
                if (cardElement is null)
                {
                    results[item.Id] = Failed(item.Id, "渲染容器不存在");
                    continue;
                }

                byte[] pngBytes = await cardElement.ScreenshotDataAsync(
                    new ElementScreenshotOptions
                    {
                        Type = ScreenshotType.Png
                    });
                results[item.Id] = new DiagramRenderResult
                {
                    Id        = item.Id,
                    PngBytes  = pngBytes,
                    CssWidth  = cssWidth,
                    CssHeight = cssHeight
                };
            }
        }
        finally
        {
            page.Request -= OnRequest;
            try
            {
                await page.SetRequestInterceptionAsync(false);
            }
            catch
            {
                // 页面关闭或超时取消时忽略。
            }
        }
    }

    private async Task HandleInterceptedRequestAsync(RequestEventArgs args, string shellHtml)
    {
        try
        {
            string url = args.Request.Url ?? string.Empty;
            if (url.Equals(RENDER_PAGE_URL, StringComparison.OrdinalIgnoreCase))
            {
                await args.Request.RespondAsync(
                    new ResponseData
                    {
                        Status      = HttpStatusCode.OK,
                        ContentType = "text/html; charset=utf-8",
                        Body        = shellHtml
                    });
                return;
            }

            if (url.Equals(MERMAID_SCRIPT_URL, StringComparison.OrdinalIgnoreCase))
            {
                byte[]? scriptBytes = LoadMermaidScript();
                if (scriptBytes is not null)
                {
                    await args.Request.RespondAsync(
                        new ResponseData
                        {
                            Status      = HttpStatusCode.OK,
                            ContentType = "application/javascript; charset=utf-8",
                            BodyData    = scriptBytes
                        });
                    return;
                }
            }

            if (url.StartsWith(FONTS_URL_PREFIX, StringComparison.OrdinalIgnoreCase))
            {
                string fileName = url[FONTS_URL_PREFIX.Length..];
                if (AllowedFonts.TryGetValue(fileName, out string? mime))
                {
                    byte[]? fontBytes = LoadFontBytes(fileName);
                    if (fontBytes is not null)
                    {
                        await args.Request.RespondAsync(
                            new ResponseData
                            {
                                Status      = HttpStatusCode.OK,
                                ContentType = mime,
                                BodyData    = fontBytes
                            });
                        return;
                    }
                }
            }

            if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                || url.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
            {
                await args.Request.ContinueAsync();
                return;
            }

            // 严格阻断一切外部网络请求，保证离网渲染安全与耗时可控。
            await args.Request.AbortAsync();
        }
        catch
        {
            // 页面关闭后拦截回调可能抛异常，静默忽略。
        }
    }

    private byte[]? LoadMermaidScript()
    {
        string path = Path.Combine(_baseDirectory, HostFonts.RESOURCE_DIRECTORY, MERMAID_DIRECTORY, MERMAID_SCRIPT_FILE);
        return ReadCachedFile(path);
    }

    private byte[]? LoadFontBytes(string fileName)
    {
        string path = HostFonts.FontPath(_baseDirectory, fileName);
        return ReadCachedFile(path);
    }

    private byte[]? ReadCachedFile(string path) =>
        _resourceCache.GetOrAdd(path, static filePath => File.Exists(filePath) ? File.ReadAllBytes(filePath) : null);

    internal static string BuildShellHtml(bool includeMermaid)
    {
        string scriptTag = includeMermaid
            ? $"<script src=\"{MERMAID_SCRIPT_URL}\"></script>"
            : string.Empty;
        string scriptSrcPolicy = includeMermaid ? MERMAID_SCRIPT_URL : "'none'";
        string csp =
            $"default-src 'none'; script-src {scriptSrcPolicy}; style-src 'unsafe-inline'; "
            + $"font-src {FONTS_URL_PREFIX}; img-src data:; connect-src 'none'; "
            + "frame-src 'none'; child-src 'none'; worker-src 'none'; object-src 'none'; base-uri 'none'";
        return string.Create(
            CultureInfo.InvariantCulture,
            $$"""
              <!doctype html>
              <html lang="zh-CN">
              <head>
                <meta charset="utf-8" />
                <meta http-equiv="Content-Security-Policy" content="{{csp}}" />
                <style>
                  @font-face {
                    font-family: 'Noto Sans SC';
                    font-weight: 400;
                    font-style: normal;
                    src: url('{{FONTS_URL_PREFIX}}NotoSansSC-Regular.otf') format('opentype');
                  }
                  @font-face {
                    font-family: 'Noto Sans SC';
                    font-weight: 700;
                    font-style: normal;
                    src: url('{{FONTS_URL_PREFIX}}NotoSansSC-Bold.otf') format('opentype');
                  }
                  @font-face {
                    font-family: 'Saira Expanded';
                    font-weight: 500;
                    font-style: normal;
                    src: url('{{FONTS_URL_PREFIX}}SairaExpanded-Medium.ttf') format('truetype');
                  }
                  @font-face {
                    font-family: 'Saira Expanded';
                    font-weight: 700;
                    font-style: normal;
                    src: url('{{FONTS_URL_PREFIX}}SairaExpanded-Bold.ttf') format('truetype');
                  }
                  @font-face {
                    font-family: 'JetBrains Mono';
                    font-weight: 400;
                    font-style: normal;
                    src: url('{{FONTS_URL_PREFIX}}JetBrainsMono-Regular.ttf') format('truetype');
                  }
                  @font-face {
                    font-family: 'Twemoji Mozilla';
                    font-weight: 400;
                    font-style: normal;
                    src: url('{{FONTS_URL_PREFIX}}TwemojiMozilla.ttf') format('truetype');
                  }
                  html, body {
                    margin: 0;
                    padding: 0;
                    background: #FFFFFF;
                    color: #191919;
                    font-family: 'Noto Sans SC', 'Saira Expanded', 'JetBrains Mono', 'Twemoji Mozilla', sans-serif;
                    -webkit-font-smoothing: antialiased;
                  }
                  #stage {
                    display: inline-block;
                    padding: 0;
                    margin: 0;
                  }
                  #card {
                    display: inline-block;
                    background: #FFFFFF;
                    padding: 14px;
                    box-sizing: border-box;
                  }
                  #card svg {
                    display: block;
                    font-family: 'Noto Sans SC', 'JetBrains Mono', 'Twemoji Mozilla', sans-serif;
                  }
                </style>
                {{scriptTag}}
              </head>
              <body>
                <div id="stage"><div id="card"></div></div>
              </body>
              </html>
              """);
    }

    private static DiagramRenderResult Failed(string id, string error) =>
        new()
        {
            Id    = id,
            Error = error
        };
}
