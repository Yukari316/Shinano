using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shinano.Framework.Plugins;
using Shinano.Framework.Rendering;
using Shinano.Host.Bot;
using Shinano.Host.Rendering;
using Shinano.Host.Tools;
using Shinano.Tests.Support;
using SkiaSharp;

namespace Shinano.Tests.Host.Tools;

/// <summary>
/// 以真实下载的 Chrome for Testing 验证浏览器服务：页面看到的 UA、品牌与自动化标记已覆盖为正式版 Chrome 的值，
/// 且与插件 HTTP 请求使用的身份一致；启动浏览器的测试不访问外部页面，只在设置 <c>SHINANO_TEST_BROWSER_DIR</c> 时运行。
/// </summary>
public sealed class BrowserServiceTests
{
    private const string PLUGIN_ID = "browser-test";

    private const string PROBE_SCRIPT = """
        () => ({
            userAgent: navigator.userAgent,
            brands: navigator.userAgentData.brands.map(b => b.brand),
            webdriver: navigator.webdriver
        })
        """;

    [Fact]
    public async Task OpenAsync_PresentsBrandedChromeWithoutAutomationMarkers()
    {
        TestEnvironment.RequireBrowser();
        // SAFE: RequireBrowser 在未设置时已跳过测试。
        await using BrowserService service = new(new BrowserOptions(), TestEnvironment.BrowserDirectory!, TimeProvider.System, NullLogger<BrowserService>.Instance);

        await using IBrowserSession session = await service.OpenAsync(PLUGIN_ID, TestContext.Current.CancellationToken);
        JsonElement probe = await session.Page.EvaluateFunctionAsync<JsonElement>(PROBE_SCRIPT);

        string userAgent = probe.GetProperty("userAgent").GetString() ?? "";
        Assert.DoesNotContain("Headless", userAgent);
        Assert.Equal(session.Identity.UserAgent, userAgent);
        Assert.Contains("Google Chrome", probe.GetProperty("brands").EnumerateArray().Select(brand => brand.GetString()));
        Assert.False(probe.GetProperty("webdriver").GetBoolean());
        Assert.True(Directory.Exists(service.ProfileDirectory(PLUGIN_ID)));
    }

    [Fact]
    public async Task BrowserDiagramRenderer_RendersMermaidAndSvgOfflineAndClosesIdleBrowser()
    {
        TestEnvironment.RequireBrowser();
        // SAFE: RequireBrowser 在未设置时已跳过测试。
        await using BrowserService browser = new(
            new BrowserOptions(),
            TestEnvironment.BrowserDirectory!,
            TimeProvider.System,
            NullLogger<BrowserService>.Instance,
            renderIdleDelay: TimeSpan.FromMilliseconds(800));

        BrowserDiagramRenderer diagramRenderer = new(browser, AppContext.BaseDirectory, NullLogger<BrowserDiagramRenderer>.Instance);
        CardRenderer cardRenderer = new(TestRendering.Fonts, new RenderingOptions { Width = TestRendering.WIDTH }, diagramRenderer);

        byte[] svgBadge = Encoding.UTF8.GetBytes(
            """
            <svg viewBox="0 0 220 60" xmlns="http://www.w3.org/2000/svg">
              <image href="https://blocked.example.invalid/never.png" width="20" height="20"/>
              <rect x="0" y="0" width="220" height="60" fill="#191919"/>
              <rect x="0" y="0" width="14" height="60" fill="#FFFA00"/>
              <text x="28" y="37" font-family="Noto Sans SC, sans-serif" font-size="18" fill="#FFFFFF">附件 SVG</text>
            </svg>
            """);

        RenderedDocument rendered = await cardRenderer.RenderDocumentAsync(
            new DocumentCard
            {
                Markdown = HostCommands.ExtractMarkdownSample("渲染测试") + "\n\n![SVG 附件](badge)",
                Images   = new Dictionary<string, byte[]> { ["badge"] = svgBadge },
                Note     = "LIVE BROWSER TEST"
            },
            TestContext.Current.CancellationToken);

        Assert.True(browser.IsRenderBrowserAlive);
        using SKBitmap cardBitmap = SKBitmap.Decode(rendered.Image);
        Assert.Equal(TestRendering.WIDTH, cardBitmap.Width);
        Assert.True(cardBitmap.Height > 1400);

        // 验证包含暗色代码块（含损坏 Mermaid 的降级代码块）与信号黄元素。
        Assert.True(HasPixelCloseTo(cardBitmap, CodeHighlighter.Background));
        Assert.True(HasPixelCloseTo(cardBitmap, CardPalette.Signal));

        // 单独验证 Mermaid 序列图与终末地主题渲染为非空白高清 PNG。
        IReadOnlyDictionary<string, DiagramRenderResult> batch = await diagramRenderer.RenderBatchAsync(
            [
                new DiagramRenderItem
                {
                    Id         = "seq-1",
                    Kind       = DiagramSourceKind.Mermaid,
                    Source     = """
                        sequenceDiagram
                            participant U as 群友
                            participant B as Shinano
                            U->>B: 发送 Markdown + Mermaid
                            Note over B: 离网渲染终末地主题
                            B-->>U: 返回高清卡片
                        """,
                    MaxWidthPx = 624
                }
            ],
            deviceScale: 1.67f,
            TestContext.Current.CancellationToken);

        DiagramRenderResult seqResult = batch["seq-1"];
        Assert.Null(seqResult.Error);
        Assert.NotNull(seqResult.PngBytes);
        using SKBitmap seqBitmap = SKBitmap.Decode(seqResult.PngBytes);
        Assert.True(seqBitmap.Width >= 200 && seqBitmap.Height >= 150);
        Assert.True(HasPixelCloseTo(seqBitmap, CardPalette.Ink));
        Assert.True(HasPixelCloseTo(seqBitmap, CardPalette.Signal));

        // 空闲超时后渲染浏览器自动关闭回收。
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (browser.IsRenderBrowserAlive && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(browser.IsRenderBrowserAlive);
    }

    private static bool HasPixelCloseTo(SKBitmap bitmap, SKColor expected)
    {
        for (int y = 0; y < bitmap.Height; y += 3)
        {
            for (int x = 0; x < bitmap.Width; x += 3)
            {
                SKColor pixel = bitmap.GetPixel(x, y);
                if (Math.Abs(pixel.Red - expected.Red) <= 10
                    && Math.Abs(pixel.Green - expected.Green) <= 10
                    && Math.Abs(pixel.Blue - expected.Blue) <= 10)
                    return true;
            }
        }

        return false;
    }

    [Fact]
    public async Task ClearProfileAsync_DeletesOnlyThePluginProfile()
    {
        string data = Directory.CreateTempSubdirectory("shinano-browser-").FullName;
        try
        {
            await using BrowserService service = new(new BrowserOptions(), data, TimeProvider.System, NullLogger<BrowserService>.Instance);
            Directory.CreateDirectory(Path.Combine(service.ProfileDirectory(PLUGIN_ID), "Default"));
            Directory.CreateDirectory(service.ProfileDirectory("other"));

            await service.ClearProfileAsync(PLUGIN_ID, TestContext.Current.CancellationToken);
            await service.ClearProfileAsync(PLUGIN_ID, TestContext.Current.CancellationToken);

            Assert.False(Directory.Exists(service.ProfileDirectory(PLUGIN_ID)));
            Assert.True(Directory.Exists(service.ProfileDirectory("other")));
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }
}
