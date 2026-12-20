using Markdig.Extensions.Mathematics;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Shinano.Framework.Rendering;
using Shinano.Host.Bot;
using Shinano.Host.Rendering;
using SkiaSharp;

namespace Shinano.Tests.Host;

/// <summary>公共字体、文字换行与消息图片绘制。不做像素比对，只核对尺寸与关键行为。</summary>
public sealed class CardRendererTests
{
    private const string FAMILY_EMOJI = "\U0001F468‍\U0001F469‍\U0001F467";

    [Fact]
    public void HostFonts_LoadFromResourceDirectory() => Assert.Null(TestRendering.Fonts.LoadError);

    [Fact]
    public void Wrap_BreaksAtWordsAndKeepsEmojiSequencesWhole()
    {
        TextPainter painter = TestRendering.Fonts.Painter;
        SKTypeface regular = TestRendering.Fonts.Regular;
        float width = painter.Measure("hello world", regular, 18) - 1;

        Assert.Equal(["hello", "world"], painter.Wrap("hello world", regular, 18, width));
        Assert.Equal(["第一行", "第二行"], painter.Wrap("第一行\n第二行", regular, 18, 1000));
        // ZWJ 组合是一个字素，换行不会把它拆开。
        Assert.All(painter.Wrap(string.Concat(Enumerable.Repeat(FAMILY_EMOJI, 20)), regular, 18, 60), line => Assert.Equal(0, line.Length % FAMILY_EMOJI.Length));
    }

    [Fact]
    public void Wrap_TruncatesWithEllipsis()
    {
        IReadOnlyList<string> lines = TestRendering.Fonts.Painter.Wrap(new string('长', 200), TestRendering.Fonts.Regular, 18, 200, maxLines: 2);

        Assert.Equal(2, lines.Count);
        Assert.EndsWith("…", lines[^1]);
    }

    [Fact]
    public void Measure_FallsBackFromLatinToChineseFont()
    {
        TextPainter painter = TestRendering.Fonts.Painter;

        // Saira Expanded 没有汉字，回退到 Noto Sans SC 后宽度与直接使用中文字体相同。
        Assert.Equal(painter.Measure("相似度", TestRendering.Fonts.Regular, 18), painter.Measure("相似度", TestRendering.Fonts.Latin, 18), 0.01f);
    }

    [Fact]
    public void RenderList_UsesConfiguredWidthAndGrowsWithItems()
    {
        using SKBitmap shortImage = Decode(TestRendering.Images.RenderList(List(items: 1)));
        using SKBitmap longImage = Decode(TestRendering.Images.RenderList(List(items: 30)));

        Assert.Equal(TestRendering.WIDTH, shortImage.Width);
        Assert.Equal(TestRendering.WIDTH, longImage.Width);
        Assert.True(longImage.Height > shortImage.Height * 4);
    }

    [Fact]
    public void RenderStatus_MovesOverflowingDetailToItsOwnLines()
    {
        using SKBitmap fits = Decode(TestRendering.Images.RenderStatus(Status("nb2ping", "v2.7.2")));
        using SKBitmap overflows = Decode(TestRendering.Images.RenderStatus(Status("链接分享自动解析插件（视频、图文与直播）", string.Join('/', Enumerable.Repeat("very-long-directory-name", 12)))));

        Assert.Equal(TestRendering.WIDTH, overflows.Width);
        Assert.True(overflows.Height > fits.Height);
    }

    private static StatusCard Status(string name, string detail) =>
        new()
        {
            Title = "状态",
            Time  = DateTimeOffset.UnixEpoch,
            Items =
            [
                new StatusItem
                {
                    Level  = CardLevel.Normal,
                    Name   = name,
                    Value  = "启用",
                    Detail = detail
                }
            ]
        };

    [Fact]
    public void RenderInfo_ItemsRowWrapsAcrossLines()
    {
        using SKBitmap few = Decode(TestRendering.Images.RenderInfo(InfoWithItems(2)));
        using SKBitmap many = Decode(TestRendering.Images.RenderInfo(InfoWithItems(40)));

        Assert.Equal(TestRendering.WIDTH, many.Width);
        Assert.True(many.Height > few.Height);
    }

    [Fact]
    public async Task RenderDocument_SeparateModeReturnsEachImageOnceInOrder()
    {
        byte[] first = Png(20, 10);
        byte[] second = Png(10, 20);
        RenderedDocument rendered = await TestRendering.Images.RenderDocumentAsync(new DocumentCard
        {
            Markdown  = "![甲](a) 与 ![乙](b)，再看 ![甲](a) 和 ![坏图](broken) ![缺失](missing)",
            Images    = new Dictionary<string, byte[]> { ["a"] = first, ["b"] = second, ["broken"] = [1, 2, 3] },
            ImageMode = DocumentImageMode.Separate
        }, TestContext.Current.CancellationToken);

        Assert.Equal([first, second], rendered.Attachments);
        using SKBitmap image = Decode(rendered.Image);
        Assert.Equal(TestRendering.WIDTH, image.Width);
    }

    [Fact]
    public async Task RenderDocument_InlineModeDrawsImagesIntoDocument()
    {
        string markdown = "正文\n\n![图](a)\n\n结尾";
        DocumentCard withImage = new()
        {
            Markdown = markdown,
            Images   = new Dictionary<string, byte[]> { ["a"] = Png(400, 400) }
        };

        RenderedDocument rendered = await TestRendering.Images.RenderDocumentAsync(withImage, TestContext.Current.CancellationToken);
        RenderedDocument withoutImage = await TestRendering.Images.RenderDocumentAsync(new DocumentCard { Markdown = markdown }, TestContext.Current.CancellationToken);

        Assert.Empty(rendered.Attachments);
        using SKBitmap large = Decode(rendered.Image);
        using SKBitmap small = Decode(withoutImage.Image);
        Assert.True(large.Height > small.Height + 300);
    }

    [Fact]
    public async Task RenderDocument_HighlightsDarkEndfieldCodeBlockWithMultipleColors()
    {
        IReadOnlyList<IReadOnlyList<CodeToken>> tokens = CodeHighlighter.Highlight(
            "public sealed class Demo\n{\n    // 注释\n    public string Value = \"hello\";\n}\n",
            "csharp");

        HashSet<SKColor> distinctColors = [.. tokens.SelectMany(line => line).Select(token => token.Color)];
        Assert.True(distinctColors.Count >= 3);

        RenderedDocument rendered = await TestRendering.Images.RenderDocumentAsync(new DocumentCard
        {
            Markdown = """
                ```csharp
                public sealed class Demo
                {
                    // 注释
                    public int Count => 42;
                }
                ```
                """,
            Note        = "gemini-4-hydrogen · medium",
            FooterRight = "[1/2]"
        }, TestContext.Current.CancellationToken);

        using SKBitmap bitmap = Decode(rendered.Image);
        Assert.Equal(TestRendering.WIDTH, bitmap.Width);
        Assert.True(HasPixelCloseTo(bitmap, CodeHighlighter.Background));
    }

    [Fact]
    public void CodeHighlighter_PrefersMoreSpecificScopePrefix()
    {
        SKColor keywordColor = CodeHighlighter.MapColor(["keyword.control.cs"]);
        SKColor operatorColor = CodeHighlighter.MapColor(["keyword.operator.assignment.cs"]);
        SKColor newOperatorColor = CodeHighlighter.MapColor(["keyword.operator.new.cs"]);
        Assert.Equal(keywordColor, newOperatorColor);
        Assert.NotEqual(operatorColor, newOperatorColor);

        SKColor typeColor = CodeHighlighter.MapColor(["support.type.cs"]);
        SKColor propertyColor = CodeHighlighter.MapColor(["variable.other.property.cs"]);
        SKColor jsonKeyColor = CodeHighlighter.MapColor(["support.type.property-name.json"]);
        Assert.Equal(propertyColor, jsonKeyColor);
        Assert.NotEqual(typeColor, jsonKeyColor);
    }

    [Fact]
    public async Task RenderDocument_RendersLatexFormulasAndFallsBackOnInvalidLatex()
    {
        string normalized = LatexMathRenderer.NormalizeDelimiters(
            "代码块跳过\n\n```\n\\[\nskip\n\\]\n```\n\n\\[\n\\frac{1}{2}\n\\]\n\n> \\[\n> x^2\n> \\]");
        Assert.Contains("```\n\\[\nskip\n\\]\n```", normalized);
        Assert.Contains("$$\n\\frac{1}{2}\n$$", normalized);
        Assert.Contains("> $$\n> x^2\n> $$", normalized);

        using RenderedMathFormula? valid = LatexMathRenderer.TryRender(@"\frac{-b \pm \sqrt{b^2 - 4ac}}{2a}", 18, CardPalette.Ink, displayStyle: true);
        Assert.NotNull(valid);
        Assert.True(valid.Width > 20 && valid.Height > 15);

        using RenderedMathFormula? invalid = LatexMathRenderer.TryRender(@"\notarealmacro{\frac{1}", 18, CardPalette.Ink, displayStyle: false);
        Assert.Null(invalid);

        RenderedDocument rendered = await TestRendering.Images.RenderDocumentAsync(new DocumentCard
        {
            Markdown = HostCommands.ExtractMarkdownSample("渲染测试")
        }, TestContext.Current.CancellationToken);
        using SKBitmap bitmap = Decode(rendered.Image);
        Assert.Equal(TestRendering.WIDTH, bitmap.Width);
        Assert.True(bitmap.Height > 900);
    }

    [Fact]
    public void DocumentMarkdownPipeline_ParsesCjkAndMixedEmphasisWithoutShifting()
    {
        // 原缺陷复现：中文标点与一行多处 ** 不再退化为字面量或错位加粗中间正文。
        AssertEmphasis(
            "这是一张仿照微信语音通话界面的**《英雄联盟》玩家恶搞梗图（P图）**，里面的很多细节都藏着笑点：",
            expectedStrong: ["《英雄联盟》玩家恶搞梗图（P图）"]);
        AssertEmphasis(
            "头像和昵称**“魂锁典狱长”**出自游戏《英雄联盟》（LoL）里的英雄**锤石**。",
            expectedStrong: ["“魂锁典狱长”", "锤石"]);
        AssertEmphasis(
            "同时，在游戏圈黑话里，**“坐牢”**指的是打一局大逆风",
            expectedStrong: ["“坐牢”"]);
        AssertEmphasis(
            "意思是**“没有拒绝的选项，必须接听上线开黑（坐牢）”**。",
            expectedStrong: ["“没有拒绝的选项，必须接听上线开黑（坐牢）”"]);

        // 双定界符 **、__、~~ 在中英/数字+标点、代码、链接、公式混排下均正常开合。
        AssertEmphasis("LoL**“魂锁典狱长”**和**锤石**", expectedStrong: ["“魂锁典狱长”", "锤石"]);
        AssertEmphasis("2026**“坐牢”**和**锤石**", expectedStrong: ["“坐牢”", "锤石"]);
        AssertEmphasis("中文**“A”**English和**B**", expectedStrong: ["“A”", "B"]);
        AssertEmphasis("中文**C++**English和**B**", expectedStrong: ["C++", "B"]);
        AssertEmphasis("中文**100%**English和**B**", expectedStrong: ["100%", "B"]);
        AssertEmphasis("中文**`code`**A和**C**", expectedStrong: ["code", "C"]);
        AssertEmphasis("中文**[链接](https://example.com)**A和**C**", expectedStrong: ["链接", "C"]);
        AssertEmphasis("A**(B)**中文和**C**", expectedStrong: ["(B)", "C"]);
        AssertEmphasis("中文__粗体__中文与LoL__“魂锁典狱长”__和__锤石__", expectedStrong: ["粗体", "“魂锁典狱长”", "锤石"]);
        AssertEmphasis("中文~~“A”~~和~~“B”~~与LoL~~“坐牢”~~", expectedStrike: ["“A”", "“B”", "“坐牢”"]);
        AssertEmphasis("中文**“A”**与~~“B”~~和*“C”*。", expectedStrong: ["“A”"], expectedEmphasis: ["“C”"], expectedStrike: ["“B”"]);
        AssertEmphasis("中文***“粗斜体”***与___“双粗斜体”___中文", expectedStrong: ["“粗斜体”", "“双粗斜体”"], expectedEmphasis: ["“粗斜体”", "“双粗斜体”"]);

        // 内侧紧贴空白保持不触发强调。
        AssertEmphasis("中文** 空格加粗 **中文");
        AssertEmphasis("中文**\u3000全角空格内\u3000**中文");
        AssertEmphasis("中文__ 空格 __中文");
    }

    [Fact]
    public void DocumentMarkdownPipeline_ProtectsSingleDelimiterEdgeCases()
    {
        // 单 * 支持中文与混排标点，同时屏蔽纯 ASCII 乘号写法。
        AssertEmphasis("*公式*：A*B", expectedEmphasis: ["公式"]);
        AssertEmphasis("\"*公式*：A*B\"", expectedEmphasis: ["公式"]);
        AssertEmphasis("比如*“公式”*：A*B", expectedEmphasis: ["“公式”"]);
        AssertEmphasis("A*B和*公式*", expectedEmphasis: ["公式"]);
        AssertEmphasis("LoL*“坐牢”*和*锤石*", expectedEmphasis: ["“坐牢”", "锤石"]);
        AssertEmphasis("中文*English*中文与中文*(说明)*中文", expectedEmphasis: ["English", "(说明)"]);
        AssertEmphasis("A*B*C 与 2*3*4 与 2*(a+b)*3 与 x*(y+1)*z 与 foo*bar*baz");
        AssertEmphasis("**2*3*4=24**", expectedStrong: ["2*3*4=24"]);

        // 单 _ 维持词内禁用，仅外侧为空白或标点时触发；单 ~ 不触发删除线；转义字符原样保留。
        AssertEmphasis("foo_bar_baz 与 测试_v1_正式.png 与 中文_斜体_中文 与 中文_“引用”_中文");
        AssertEmphasis("中文 _强调_ 中文 与 中文 _“引用”_ 中文", expectedEmphasis: ["强调", "“引用”"]);
        AssertEmphasis("范围 10~20，大约~5分钟~");
        AssertEmphasis(@"中文\*\*不是粗体\*\*与\*不是斜体\*");
    }

    [Fact]
    public void DocumentMarkdownPipeline_ParsesCjkMathAndProtectsCurrencyAndVariables()
    {
        // 单 $ 允许外侧紧贴中文与标点，且支持公式内转义 \$ 与含中文的合法公式。
        AssertMath("当$x>0$时", expectedInline: ["x>0"]);
        AssertMath("设$x=1$，则$y=2$。", expectedInline: ["x=1", "y=2"]);
        AssertMath("$a+b$和$c+d$与中文**$E=mc^2$**中文", expectedInline: ["a+b", "c+d", "E=mc^2"]);
        AssertMath(@"金额$\text{\$5}+1$元与$\text{中文}$与$速度 = 路程 / 时间$", expectedInline: [@"\text{\$5}+1", @"\text{中文}", "速度 = 路程 / 时间"]);

        // 货币、变量与标识符不误判，且不吞掉同行后续合法公式。
        AssertMath("价格$5和$10，售价 $5，原价 $10，花费5$和10$");
        AssertMath("售价 $5，运费 10$ 左右；价格是$5，另送$优惠券");
        AssertMath("变量$a和$b，还有foo$bar$baz与$$$");
        AssertMath("价格$5和$10，公式$x$", expectedInline: ["x"]);
        AssertMath(@"价格$5，公式$\alpha$", expectedInline: [@"\alpha"]);
        AssertMath("变量$a和$b，满足$a+b=1$", expectedInline: ["a+b=1"]);

        // 双 $$ 与无歧义 \(...\)、\[...\] 完全放宽外侧限制，同时跳过行内代码、代码块与转义。
        AssertMath("中文$$x^2$$中文与a$$y^2$$b", expectedDisplayInline: ["x^2", "y^2"]);
        AssertMath(@"当\(x>0\)时与a\(y>0\)b", expectedInline: ["x>0", "y>0"]);
        AssertMath(@"中文\[x^2\]中文与a\[y^2\]b", expectedDisplayInline: ["x^2", "y^2"]);
        AssertMath(@"跳过 `\(skip\)`、`\[skip\]`、`$skip$`、\$x\$ 与 \\(skip\\)");

        MarkdownDocument quotedMath = DocumentMarkdownPipeline.Parse("> \\[\n> \\frac{1}{2}\n> \\]");
        QuoteBlock quote = Assert.Single(quotedMath.Descendants<QuoteBlock>());
        MathBlock block = Assert.Single(quote.Descendants<MathBlock>());
        Assert.Equal(@"\frac{1}{2}", block.Lines.ToString().Trim());
    }

    [Fact]
    public void RichTextBlock_KeepsClosingPunctuationAttachedAcrossSpans()
    {
        float widthOfThreeBoldChars = TestRendering.Fonts.Painter.Measure("甲乙丙", TestRendering.Fonts.Bold, 17);
        float maxWidth = widthOfThreeBoldChars + 0.5f;
        RichTextStyle style = new()
        {
            Typeface       = TestRendering.Fonts.Regular,
            StrongTypeface = TestRendering.Fonts.Bold,
            Size           = 17,
            Leading        = 1.75f,
            Color          = CardPalette.Ink
        };

        RichTextBlock? laidOut = null;
        (SKPicture picture, _) = CardCanvas.Record(
            TestRendering.Fonts,
            canvas =>
            {
                laidOut = RichTextBlock.Layout(
                    canvas,
                    [
                        new RichSpan
                        {
                            Text  = "甲乙丙",
                            Style = SpanStyle.Strong
                        },
                        new RichSpan
                        {
                            Text  = "。",
                            Style = SpanStyle.None
                        }
                    ],
                    style,
                    maxWidth);
                return laidOut.Height;
            });
        picture.Dispose();

        Assert.NotNull(laidOut);
        Assert.Equal(laidOut.LineHeight * 2, laidOut.Height, 0.1f);
        // 句号与“丙”绑定一起换到第二行，因此第一行只剩“甲乙”，整体最大行宽必然小于“甲乙丙”三字宽度。
        Assert.True(laidOut.Width < widthOfThreeBoldChars - 1f);
    }

    [Fact]
    public async Task RenderDocument_SoftBreakAfterInlineMarkupPreservesAsciiSpace()
    {
        // 行内样式后的软换行应对齐英文空格行为，而不是把两词粘成 helloworld。
        Assert.Equal(await RenderMarkdownAsync("**hello** world"), await RenderMarkdownAsync("**hello**\nworld"));
        Assert.Equal(await RenderMarkdownAsync("`foo` bar"), await RenderMarkdownAsync("`foo`\nbar"));
        Assert.Equal(await RenderMarkdownAsync("**中文**测试"), await RenderMarkdownAsync("**中文**\n测试"));
    }

    private static void AssertEmphasis(
        string    markdown,
        string[]? expectedStrong   = null,
        string[]? expectedEmphasis = null,
        string[]? expectedStrike   = null)
    {
        MarkdownDocument document = DocumentMarkdownPipeline.Parse(markdown);
        List<string> strong = [];
        List<string> emphasis = [];
        List<string> strike = [];

        foreach (EmphasisInline node in document.Descendants<EmphasisInline>())
        {
            string text = ExtractInlineText(node);
            if (node.DelimiterChar == '~') strike.Add(text);
            else if (node.DelimiterCount >= 2) strong.Add(text);
            else emphasis.Add(text);
        }

        Assert.Equal(expectedStrong ?? [], strong);
        Assert.Equal(expectedEmphasis ?? [], emphasis);
        Assert.Equal(expectedStrike ?? [], strike);
    }

    private static void AssertMath(
        string    markdown,
        string[]? expectedInline        = null,
        string[]? expectedDisplayInline = null)
    {
        MarkdownDocument document = DocumentMarkdownPipeline.Parse(markdown);
        List<string> inline = [];
        List<string> displayInline = [];

        foreach (MathInline node in document.Descendants<MathInline>())
        {
            string latex = node.Content.ToString();
            if (node.DelimiterCount >= 2) displayInline.Add(latex);
            else inline.Add(latex);
        }

        Assert.Equal(expectedInline ?? [], inline);
        Assert.Equal(expectedDisplayInline ?? [], displayInline);
    }

    private static string ExtractInlineText(ContainerInline container)
    {
        List<string> parts = [];
        foreach (Inline child in container)
        {
            switch (child)
            {
                case LiteralInline literal:
                    parts.Add(literal.Content.ToString());
                    break;
                case CodeInline code:
                    parts.Add(code.Content);
                    break;
                case MathInline math:
                    parts.Add(math.Content.ToString());
                    break;
                case ContainerInline nested:
                    parts.Add(ExtractInlineText(nested));
                    break;
            }
        }

        return string.Concat(parts);
    }

    [Fact]
    public void LatexMathRenderer_RendersChineseWithFallbackFontAndRejectsUncoveredCharacters()
    {
        // 中文后备字体随宿主输出；CSharpMath 自带字体没有中文字形，只有加载了后备字体才能通过覆盖检查。
        Assert.True(File.Exists(HostFonts.FontPath(AppContext.BaseDirectory, HostFonts.MATH_CJK_FILE)));
        using RenderedMathFormula? chinese = LatexMathRenderer.TryRender(@"\text{速度} = \frac{\text{路程}}{\text{时间}}，", 18, CardPalette.Ink, displayStyle: false);
        Assert.NotNull(chinese);

        // 没有任何字体覆盖的字符不画成方框，交给调用方按原文显示。
        Assert.Null(LatexMathRenderer.TryRender(@"\text{😀} + 1", 18, CardPalette.Ink, displayStyle: false));
    }

    [Fact]
    public async Task RenderDocument_PaginatesLongMarkdownWithCompleteEndfieldFrameOnEveryPage()
    {
        // 短文档开启分页上限时保持单页，Pages 仅 1 张且与 Image 相同。
        RenderedDocument single = await TestRendering.Images.RenderDocumentAsync(new DocumentCard
        {
            Markdown      = "# 短文档\n\n只有一小段内容。",
            Note          = "gemini-4-hydrogen · high",
            FooterRight   = "[1/10]",
            MaxPageHeight = 1600,
            MaxPageBytes  = 3 * 1024 * 1024
        }, TestContext.Current.CancellationToken);
        Assert.Single(single.Pages);
        Assert.Same(single.Image, single.Pages[0]);

        // 构造足够长的多章节 Markdown（含代码块），触发 3 页以上分页。
        string section = "## 章节标题\n\n这是一段用于测试终末地卡片分页渲染的正文内容，需要确保每一页都独立拥有顶部墨条、信号黄斜楔、四角取景角白色面板和页脚。\n\n```csharp\npublic static int Add(int a, int b) => a + b;\n```\n\n";
        string longMarkdown = string.Concat(Enumerable.Repeat(section, 10));
        const int MAX_PAGE_HEIGHT = 1600;
        RenderedDocument paginated = await TestRendering.Images.RenderDocumentAsync(new DocumentCard
        {
            Markdown      = longMarkdown,
            Note          = "gemini-4-hydrogen · high",
            FooterRight   = "[2/10]",
            MaxPageHeight = MAX_PAGE_HEIGHT,
            MaxPageBytes  = 3 * 1024 * 1024
        }, TestContext.Current.CancellationToken);

        Assert.True(paginated.Pages.Count >= 3);
        Assert.Same(paginated.Image, paginated.Pages[0]);

        float scale = TestRendering.WIDTH / CardCanvas.WIDTH;
        int topBarY = (int)(DocumentRenderer.TOP_BAR * scale / 2f);
        int edgeY = (int)((DocumentRenderer.TOP_BAR + 3f) * scale);
        int panelCenterX = TestRendering.WIDTH / 2;
        int panelTopY = (int)((DocumentRenderer.TOP_BAR + DocumentRenderer.PANEL_GAP + 6f) * scale);

        foreach (byte[] page in paginated.Pages)
        {
            using SKBitmap bitmap = Decode(page);
            Assert.Equal(TestRendering.WIDTH, bitmap.Width);
            Assert.True(bitmap.Height <= MAX_PAGE_HEIGHT);
            Assert.True(page.Length <= 3 * 1024 * 1024);

            // 每页顶部必须有完整终末地墨条、左侧信号黄斜楔以及白色面板顶边与底部凹陷留白。
            AssertColorClose(CardPalette.Ink, bitmap.GetPixel(panelCenterX, topBarY));
            AssertColorClose(CardPalette.Signal, bitmap.GetPixel(40, edgeY));
            AssertColorClose(CardPalette.Paper, bitmap.GetPixel(panelCenterX, panelTopY));
            AssertColorClose(CardPalette.Sunken, bitmap.GetPixel(10, bitmap.Height - 4));
        }
    }

    private static void AssertColorClose(SKColor expected, SKColor actual)
    {
        Assert.True(
            Math.Abs(expected.Red - actual.Red) <= 8
            && Math.Abs(expected.Green - actual.Green) <= 8
            && Math.Abs(expected.Blue - actual.Blue) <= 8,
            $"预期颜色 {expected}，实际像素 {actual}");
    }

    [Fact]
    public async Task RenderDocument_KeepsDisplayFormulasInHeadingsAndTableCells()
    {
        // 标题与表格单元格无法单独成块，其中的 $$...$$ 就地按行内公式排版，不能被丢弃。
        Assert.NotEqual(await RenderMarkdownAsync("## 勾股定理"), await RenderMarkdownAsync("## 勾股定理 $$a^2+b^2=c^2$$"));
        Assert.NotEqual(await RenderMarkdownAsync("| 公式 |\n| --- |\n|  |"), await RenderMarkdownAsync("| 公式 |\n| --- |\n| $$x^2$$ |"));
    }

    [Fact]
    public void DocumentMarkdownPipeline_ParsesClosedRawSvgBlocksWhileKeepingOtherHtmlDisabled()
    {
        string markdown = """
            前文 <b>非 SVG 标签应原样显示</b>

            <svg width="100" height="40"><rect width="100" height="40"/></svg>

            <svg viewBox="0 0 80 80">

              <text>*不要被当成斜体* $x+1$</text>
            </svg>

            ```xml
            <svg><circle r="5"/></svg>
            ```

            <svg> 这是一个未闭合的孤立标签

            ## 后续标题不能被未闭合标签吞掉
            """;

        MarkdownDocument document = DocumentMarkdownPipeline.Parse(markdown);

        List<RawSvgBlock> rawSvgs = [.. document.Descendants<RawSvgBlock>()];
        Assert.Equal(2, rawSvgs.Count);
        Assert.Contains("<rect width=\"100\" height=\"40\"/>", rawSvgs[0].Lines.ToString());
        Assert.Contains("*不要被当成斜体*", rawSvgs[1].Lines.ToString());

        // 围栏代码块内的 <svg> 保持为 FencedCodeBlock；任意其他 HTML 不生成 HtmlBlock。
        Assert.Single(document.Descendants<FencedCodeBlock>());
        Assert.Empty(document.Descendants<HtmlBlock>());

        // 未闭合 <svg> 不得吞掉后面的标题块。
        HeadingBlock heading = Assert.Single(document.Descendants<HeadingBlock>());
        Assert.Equal(2, heading.Level);
    }

    [Fact]
    public void SvgMarkupHelper_DetectsSvgBytesAndShellHtmlEnforcesStrictCsp()
    {
        byte[] rawSvg = System.Text.Encoding.UTF8.GetBytes("<svg width=\"20\" height=\"20\"><rect width=\"20\" height=\"20\"/></svg>");
        byte[] bomXmlSvg = [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?>\n<svg viewBox=\"0 0 10 10\"></svg>")];
        byte[] png = Png(16, 16);
        byte[] incomplete = System.Text.Encoding.UTF8.GetBytes("<svg><rect/>");

        Assert.True(SvgMarkupHelper.TryExtractSvgText(rawSvg, out string extracted1));
        Assert.StartsWith("<svg", extracted1);
        Assert.True(SvgMarkupHelper.TryExtractSvgText(bomXmlSvg, out string extracted2));
        Assert.Contains("<svg", extracted2);
        Assert.False(SvgMarkupHelper.TryExtractSvgText(png, out _));
        Assert.False(SvgMarkupHelper.TryExtractSvgText(incomplete, out _));

        string svgOnlyShell = BrowserDiagramRenderer.BuildShellHtml(includeMermaid: false);
        Assert.Contains("Content-Security-Policy", svgOnlyShell, StringComparison.Ordinal);
        Assert.Contains("script-src 'none'", svgOnlyShell, StringComparison.Ordinal);
        Assert.Contains("frame-src 'none'", svgOnlyShell, StringComparison.Ordinal);
        Assert.Contains("connect-src 'none'", svgOnlyShell, StringComparison.Ordinal);

        string mermaidShell = BrowserDiagramRenderer.BuildShellHtml(includeMermaid: true);
        Assert.Contains("script-src https://render.shinano.invalid/mermaid.min.js", mermaidShell, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenderDocumentAsync_SkipsDiagramRendererForPlainMarkdownAndBatchesAllFourForms()
    {
        FakeDiagramRenderer fake = new(item => new DiagramRenderResult
        {
            Id        = item.Id,
            PngBytes  = Png(320, 180, SKColors.MediumSeaGreen),
            CssWidth  = 320,
            CssHeight = 180
        });
        CardRenderer renderer = new(TestRendering.Fonts, new RenderingOptions { Width = TestRendering.WIDTH }, fake);

        // 1. 普通文档绝不触发图表渲染器。
        await renderer.RenderDocumentAsync(new DocumentCard
        {
            Markdown = "# 普通文档\n\n只含 **正文**、代码与公式 $x^2$。"
        }, TestContext.Current.CancellationToken);
        Assert.Equal(0, fake.BatchCalls);

        // 2. 四种语法形式一次性批量送入 RenderBatchAsync。
        byte[] svgAttachment = System.Text.Encoding.UTF8.GetBytes("<svg width=\"40\" height=\"40\"><circle cx=\"20\" cy=\"20\" r=\"18\"/></svg>");
        string markdown = """
            ```mermaid
            flowchart LR
                A --> B
            ```

            ```svg
            <svg width="60" height="30"><rect width="60" height="30"/></svg>
            ```

            <svg width="60" height="30"><line x1="0" y1="0" x2="60" y2="30"/></svg>

            ![矢量图标](icon)
            """;

        RenderedDocument rendered = await renderer.RenderDocumentAsync(new DocumentCard
        {
            Markdown = markdown,
            Images   = new Dictionary<string, byte[]> { ["icon"] = svgAttachment }
        }, TestContext.Current.CancellationToken);

        Assert.Equal(1, fake.BatchCalls);
        Assert.Equal(4, fake.LastBatchItems.Count);
        Assert.Equal(DiagramSourceKind.Mermaid, fake.LastBatchItems[0].Kind);
        Assert.Equal(DiagramSourceKind.Svg, fake.LastBatchItems[1].Kind);
        Assert.Equal(DiagramSourceKind.Svg, fake.LastBatchItems[2].Kind);
        Assert.Equal(DiagramSourceKind.Svg, fake.LastBatchItems[3].Kind);

        using SKBitmap bitmap = Decode(rendered.Image);
        Assert.Equal(TestRendering.WIDTH, bitmap.Width);
        Assert.True(HasPixelCloseTo(bitmap, SKColors.MediumSeaGreen));

        // 3. Separate 模式下四种图形渲染为 PNG 按序进入 Attachments。
        RenderedDocument separate = await renderer.RenderDocumentAsync(new DocumentCard
        {
            Markdown  = markdown,
            Images    = new Dictionary<string, byte[]> { ["icon"] = svgAttachment },
            ImageMode = DocumentImageMode.Separate
        }, TestContext.Current.CancellationToken);
        Assert.Equal(4, separate.Attachments.Count);
    }

    [Fact]
    public async Task RenderDocumentAsync_FallsBackPerBlockWithoutBreakingSiblingDiagrams()
    {
        FakeDiagramRenderer partial = new(item => item.Source.Contains("BROKEN", StringComparison.Ordinal)
            ? new DiagramRenderResult { Id = item.Id, Error = "语法错误" }
            : new DiagramRenderResult
            {
                Id        = item.Id,
                PngBytes  = Png(240, 120, SKColors.OrangeRed),
                CssWidth  = 240,
                CssHeight = 120
            });
        CardRenderer renderer = new(TestRendering.Fonts, new RenderingOptions { Width = TestRendering.WIDTH }, partial);

        byte[] brokenSvg = System.Text.Encoding.UTF8.GetBytes("<svg>BROKEN</svg>");
        RenderedDocument rendered = await renderer.RenderDocumentAsync(new DocumentCard
        {
            Markdown = """
                ```mermaid
                flowchart LR
                    A --> B
                ```

                ```mermaid
                BROKEN syntax
                ```

                ```svg
                <svg>BROKEN</svg>
                ```

                <svg width="20" height="20">BROKEN</svg>

                ![降级说明](bad)
                """,
            Images = new Dictionary<string, byte[]> { ["bad"] = brokenSvg }
        }, TestContext.Current.CancellationToken);

        using SKBitmap bitmap = Decode(rendered.Image);
        Assert.Equal(TestRendering.WIDTH, bitmap.Width);
        // 正常块已渲染为图片（橙红色），坏 mermaid/svg 块降级为终末地暗色代码块（含暗色代码块背景）。
        Assert.True(HasPixelCloseTo(bitmap, SKColors.OrangeRed));
        Assert.True(HasPixelCloseTo(bitmap, CodeHighlighter.Background));
    }

    [Fact]
    public async Task RenderDocumentAsync_SplitsMarkdownAtImagesOnlyWhenPaginationIsNeeded()
    {
        byte[] smallPhoto = Png(200, 120, SKColors.CornflowerBlue);
        byte[] tallPhoto = Png(900, 1500, SKColors.Crimson);
        byte[] diagramPng = Png(1200, 1500, SKColors.Teal);

        FakeDiagramRenderer fake = new(item => new DiagramRenderResult
        {
            Id        = item.Id,
            PngBytes  = diagramPng,
            CssWidth  = 600,
            CssHeight = 1200
        });
        CardRenderer renderer = new(TestRendering.Fonts, new RenderingOptions { Width = TestRendering.WIDTH }, fake);

        // 1. 开启分页但单页装得下：仍保持单张图文一体终末地卡片，不拆页。
        RenderedDocument fitsSingle = await renderer.RenderDocumentAsync(new DocumentCard
        {
            Markdown      = "前文说明。\n\n![小图](small)\n\n后文总结。",
            Images        = new Dictionary<string, byte[]> { ["small"] = smallPhoto },
            MaxPageHeight = 1600,
            MaxPageBytes  = 3 * 1024 * 1024
        }, TestContext.Current.CancellationToken);
        Assert.Single(fitsSingle.Pages);
        using (SKBitmap singleBitmap = Decode(fitsSingle.Image))
        {
            Assert.Equal(TestRendering.WIDTH, singleBitmap.Width);
            Assert.True(HasPixelCloseTo(singleBitmap, SKColors.CornflowerBlue));
        }

        // 2. 整篇超出单页上限且含普通位图：按图片位置截断为 [前文卡片, 原始位图, 后文卡片]。
        RenderedDocument splitPhoto = await renderer.RenderDocumentAsync(new DocumentCard
        {
            Markdown      = "# 第一部分\n\n图片前的说明文字。\n\n![高清原图](tall)\n\n## 第二部分\n\n图片后的分析文字。",
            Images        = new Dictionary<string, byte[]> { ["tall"] = tallPhoto },
            Note          = "测试",
            FooterRight   = "[1/5]",
            MaxPageHeight = 1400,
            MaxPageBytes  = 3 * 1024 * 1024
        }, TestContext.Current.CancellationToken);

        Assert.Equal(3, splitPhoto.Pages.Count);
        Assert.Same(splitPhoto.Image, splitPhoto.Pages[0]);
        Assert.Equal(tallPhoto, splitPhoto.Pages[1]);
        AssertEndfieldCardFrame(splitPhoto.Pages[0]);
        AssertEndfieldCardFrame(splitPhoto.Pages[2]);

        // 3. 含超高 Mermaid 图表且超单页：按图表位置截断，中间直接输出白底高清图表 PNG，不套终末地外框。
        RenderedDocument splitDiagram = await renderer.RenderDocumentAsync(new DocumentCard
        {
            Markdown = """
                图前正文。

                ```mermaid
                flowchart TD
                    A --> B
                ```

                图后正文。
                """,
            MaxPageHeight = 1400,
            MaxPageBytes  = 3 * 1024 * 1024
        }, TestContext.Current.CancellationToken);

        Assert.Equal(3, splitDiagram.Pages.Count);
        Assert.Equal(diagramPng, splitDiagram.Pages[1]);
        AssertEndfieldCardFrame(splitDiagram.Pages[0]);
        AssertEndfieldCardFrame(splitDiagram.Pages[2]);

        // 4. 同一段落中「前文 ![图](tall) 后文」也能在图片位置准确截断。
        RenderedDocument inlineParagraphSplit = await renderer.RenderDocumentAsync(new DocumentCard
        {
            Markdown      = "同一段前文 ![高清图](tall) 同一段后文",
            Images        = new Dictionary<string, byte[]> { ["tall"] = tallPhoto },
            MaxPageHeight = 1400,
            MaxPageBytes  = 3 * 1024 * 1024
        }, TestContext.Current.CancellationToken);

        Assert.Equal(3, inlineParagraphSplit.Pages.Count);
        Assert.Equal(tallPhoto, inlineParagraphSplit.Pages[1]);

        // 5. 整篇仅有一张超高 Mermaid 图且无文字：直接输出该高清图，不生成空白卡片页。
        RenderedDocument diagramOnly = await renderer.RenderDocumentAsync(new DocumentCard
        {
            Markdown = """
                ```mermaid
                flowchart TD
                    A --> B
                ```
                """,
            MaxPageHeight = 1400,
            MaxPageBytes  = 3 * 1024 * 1024
        }, TestContext.Current.CancellationToken);

        Assert.Single(diagramOnly.Pages);
        Assert.Equal(diagramPng, diagramOnly.Pages[0]);
    }

    [Fact]
    public async Task RenderDocumentAsync_HandlesEmptyPaginationZeroMaxBytesAndTransparentJpegFallback()
    {
        CardRenderer renderer = new(TestRendering.Fonts, new RenderingOptions { Width = TestRendering.WIDTH });

        // 1. 空白或仅含引用链接定义的 Markdown 触发分页时不抛出越界异常。
        RenderedDocument emptyPaged = await renderer.RenderDocumentAsync(
            new DocumentCard
            {
                Markdown      = "[ref]: https://example.com",
                MaxPageHeight = 150,
                MaxPageBytes  = 128
            },
            TestContext.Current.CancellationToken);
        Assert.Single(emptyPaged.Pages);
        Assert.NotEmpty(emptyPaged.Image);

        // 2. MaxPageBytes = 0 表示不限体积，分页后每页仍保持 PNG 而非降级 JPEG。
        string longText = string.Join("\n\n", Enumerable.Range(1, 30).Select(i => $"第 {i} 段正文内容用于触发多页切分验证。"));
        RenderedDocument zeroMaxBytes = await renderer.RenderDocumentAsync(
            new DocumentCard
            {
                Markdown      = longText,
                MaxPageHeight = 900,
                MaxPageBytes  = 0
            },
            TestContext.Current.CancellationToken);
        Assert.True(zeroMaxBytes.Pages.Count >= 2);
        foreach (byte[] page in zeroMaxBytes.Pages)
        {
            Assert.True(page.Length >= 4);
            Assert.Equal([0x89, 0x50, 0x4E, 0x47], page[..4]);
        }

        // 3. 含透明通道的独立 PNG 超出 MaxPageBytes 降级为 JPEG 时必须铺白底，不得变纯黑底。
        byte[] noisyTransparentPng = CreateNoisyTransparentPng(600, 900);
        int byteCap = Math.Max(10_000, noisyTransparentPng.Length / 2);
        RenderedDocument splitTransparent = await renderer.RenderDocumentAsync(
            new DocumentCard
            {
                Markdown      = "前文说明。\n\n![透明底图](alpha)\n\n后文说明。",
                Images        = new Dictionary<string, byte[]> { ["alpha"] = noisyTransparentPng },
                MaxPageHeight = 900,
                MaxPageBytes  = byteCap
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(3, splitTransparent.Pages.Count);
        byte[] standalone = splitTransparent.Pages[1];
        Assert.True(standalone.Length >= 2 && standalone[0] == 0xFF && standalone[1] == 0xD8);
        using SKBitmap decoded = Decode(standalone);
        // 左上角原为全透明区域，转 JPEG 后必须呈现接近纸白（>240）而非纯黑。
        SKColor corner = decoded.GetPixel(10, 10);
        Assert.True(corner.Red > 240 && corner.Green > 240 && corner.Blue > 240, $"意外背景色：{corner}");
    }

    private static byte[] CreateNoisyTransparentPng(int width, int height)
    {
        SKImageInfo info = new(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using SKSurface surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        Random rng = new(42);
        using SKPaint paint = new();
        // 下半部分铺高熵噪点拉高 PNG 体积，上半部分保持全透明用于验证白底合成。
        for (int y = height / 2; y < height; y += 2)
        {
            for (int x = 0; x < width; x += 2)
            {
                paint.Color = new SKColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), 255);
                surface.Canvas.DrawRect(x, y, 2, 2, paint);
            }
        }

        using SKImage snapshot = surface.Snapshot();
        using SKData data = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static void AssertEndfieldCardFrame(byte[] pageBytes)
    {
        using SKBitmap bitmap = Decode(pageBytes);
        Assert.Equal(TestRendering.WIDTH, bitmap.Width);
        float scale = TestRendering.WIDTH / CardCanvas.WIDTH;
        int topBarY = (int)(DocumentRenderer.TOP_BAR * scale / 2f);
        int edgeY = (int)((DocumentRenderer.TOP_BAR + 3f) * scale);
        int panelCenterX = TestRendering.WIDTH / 2;
        int panelTopY = (int)((DocumentRenderer.TOP_BAR + DocumentRenderer.PANEL_GAP + 6f) * scale);

        AssertColorClose(CardPalette.Ink, bitmap.GetPixel(panelCenterX, topBarY));
        AssertColorClose(CardPalette.Signal, bitmap.GetPixel(40, edgeY));
        AssertColorClose(CardPalette.Paper, bitmap.GetPixel(panelCenterX, panelTopY));
    }

    [Fact]
    public void HostCommands_ExtractMarkdownSampleSupportsDefaultAndCustomBody()
    {
        string defaultSample = HostCommands.ExtractMarkdownSample("渲染测试");
        Assert.Contains("# Markdown 渲染测试", defaultSample);
        Assert.Contains("```mermaid", defaultSample);
        Assert.Contains("```svg", defaultSample);
        Assert.Equal(defaultSample, HostCommands.ExtractMarkdownSample("md测试   "));

        string custom = HostCommands.ExtractMarkdownSample("md测试\n# 自定义标题\n$x+1$");
        Assert.Equal("# 自定义标题\n$x+1$", custom);
    }

    private static async Task<byte[]> RenderMarkdownAsync(string markdown) =>
        (await TestRendering.Images.RenderDocumentAsync(new DocumentCard { Markdown = markdown }, TestContext.Current.CancellationToken)).Image;

    private static bool HasPixelCloseTo(SKBitmap bitmap, SKColor expected)
    {
        for (int y = 0; y < bitmap.Height; y += 4)
        {
            for (int x = 0; x < bitmap.Width; x += 4)
            {
                SKColor pixel = bitmap.GetPixel(x, y);
                if (Math.Abs(pixel.Red - expected.Red) <= 2
                    && Math.Abs(pixel.Green - expected.Green) <= 2
                    && Math.Abs(pixel.Blue - expected.Blue) <= 2)
                    return true;
            }
        }

        return false;
    }

    private static ListCard List(int items) =>
        new()
        {
            Title = "有人问",
            Page  = 1,
            Pages = 1,
            Items = [.. Enumerable.Range(1, items).Select(index => new ListCardItem
            {
                Index = index,
                Tag   = index % 2 == 0 ? "RG" : null,
                Text  = $"问题 {index} 😀"
            })],
            Hint = "发送 看看有人问 页码 翻页"
        };

    private static byte[] Png(int width, int height) => Png(width, height, SKColors.SteelBlue);

    private static byte[] Png(int width, int height, SKColor fill)
    {
        using SKBitmap bitmap = new(width, height);
        bitmap.Erase(fill);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class FakeDiagramRenderer : IDiagramRenderer
    {
        private readonly Func<DiagramRenderItem, DiagramRenderResult> _handler;

        public FakeDiagramRenderer(Func<DiagramRenderItem, DiagramRenderResult> handler) => _handler = handler;

        public int BatchCalls { get; private set; }

        public IReadOnlyList<DiagramRenderItem> LastBatchItems { get; private set; } = [];

        public Task<IReadOnlyDictionary<string, DiagramRenderResult>> RenderBatchAsync(
            IReadOnlyList<DiagramRenderItem> items,
            float                            deviceScale,
            CancellationToken                cancellationToken)
        {
            BatchCalls++;
            LastBatchItems = [.. items];
            Dictionary<string, DiagramRenderResult> results = new(StringComparer.Ordinal);
            foreach (DiagramRenderItem item in items)
                results[item.Id] = _handler(item);
            return Task.FromResult<IReadOnlyDictionary<string, DiagramRenderResult>>(results);
        }
    }

    private static SKBitmap Decode(byte[] png) => SKBitmap.Decode(png);

    private static InfoCard InfoWithItems(int count) =>
        new()
        {
            Label = "HSO",
            Title = "标签",
            Rows =
            [
                new CardRow
                {
                    Label      = "TAG",
                    Style      = CardRowStyle.Items,
                    Items      = [.. Enumerable.Range(1, count).Select(index => $"标签{index}")],
                    ItemBorder = true
                }
            ]
        };
}
