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
    public void RenderDocument_SeparateModeReturnsEachImageOnceInOrder()
    {
        byte[] first = Png(20, 10);
        byte[] second = Png(10, 20);
        RenderedDocument rendered = TestRendering.Images.RenderDocument(new DocumentCard
        {
            Markdown  = "![甲](a) 与 ![乙](b)，再看 ![甲](a) 和 ![坏图](broken) ![缺失](missing)",
            Images    = new Dictionary<string, byte[]> { ["a"] = first, ["b"] = second, ["broken"] = [1, 2, 3] },
            ImageMode = DocumentImageMode.Separate
        });

        Assert.Equal([first, second], rendered.Attachments);
        using SKBitmap image = Decode(rendered.Image);
        Assert.Equal(TestRendering.WIDTH, image.Width);
    }

    [Fact]
    public void RenderDocument_InlineModeDrawsImagesIntoDocument()
    {
        string markdown = "正文\n\n![图](a)\n\n结尾";
        DocumentCard withImage = new()
        {
            Markdown = markdown,
            Images   = new Dictionary<string, byte[]> { ["a"] = Png(400, 400) }
        };

        RenderedDocument rendered = TestRendering.Images.RenderDocument(withImage);
        RenderedDocument withoutImage = TestRendering.Images.RenderDocument(new DocumentCard { Markdown = markdown });

        Assert.Empty(rendered.Attachments);
        using SKBitmap large = Decode(rendered.Image);
        using SKBitmap small = Decode(withoutImage.Image);
        Assert.True(large.Height > small.Height + 300);
    }

    [Fact]
    public void RenderDocument_HighlightsDarkEndfieldCodeBlockWithMultipleColors()
    {
        IReadOnlyList<IReadOnlyList<CodeToken>> tokens = CodeHighlighter.Highlight(
            "public sealed class Demo\n{\n    // 注释\n    public string Value = \"hello\";\n}\n",
            "csharp");

        HashSet<SKColor> distinctColors = [.. tokens.SelectMany(line => line).Select(token => token.Color)];
        Assert.True(distinctColors.Count >= 3);

        RenderedDocument rendered = TestRendering.Images.RenderDocument(new DocumentCard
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
        });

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
    public void RenderDocument_RendersLatexFormulasAndFallsBackOnInvalidLatex()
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

        RenderedDocument rendered = TestRendering.Images.RenderDocument(new DocumentCard
        {
            Markdown = HostCommands.ExtractMarkdownSample("渲染测试")
        });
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
    public void RenderDocument_SoftBreakAfterInlineMarkupPreservesAsciiSpace()
    {
        // 行内样式后的软换行应对齐英文空格行为，而不是把两词粘成 helloworld。
        Assert.Equal(RenderMarkdown("**hello** world"), RenderMarkdown("**hello**\nworld"));
        Assert.Equal(RenderMarkdown("`foo` bar"), RenderMarkdown("`foo`\nbar"));
        Assert.Equal(RenderMarkdown("**中文**测试"), RenderMarkdown("**中文**\n测试"));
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
    public void RenderDocument_PaginatesLongMarkdownWithCompleteEndfieldFrameOnEveryPage()
    {
        // 短文档开启分页上限时保持单页，Pages 仅 1 张且与 Image 相同。
        RenderedDocument single = TestRendering.Images.RenderDocument(new DocumentCard
        {
            Markdown      = "# 短文档\n\n只有一小段内容。",
            Note          = "gemini-4-hydrogen · high",
            FooterRight   = "[1/10]",
            MaxPageHeight = 1600,
            MaxPageBytes  = 3 * 1024 * 1024
        });
        Assert.Single(single.Pages);
        Assert.Same(single.Image, single.Pages[0]);

        // 构造足够长的多章节 Markdown（含代码块），触发 3 页以上分页。
        string section = "## 章节标题\n\n这是一段用于测试终末地卡片分页渲染的正文内容，需要确保每一页都独立拥有顶部墨条、信号黄斜楔、四角取景角白色面板和页脚。\n\n```csharp\npublic static int Add(int a, int b) => a + b;\n```\n\n";
        string longMarkdown = string.Concat(Enumerable.Repeat(section, 10));
        const int MAX_PAGE_HEIGHT = 1600;
        RenderedDocument paginated = TestRendering.Images.RenderDocument(new DocumentCard
        {
            Markdown      = longMarkdown,
            Note          = "gemini-4-hydrogen · high",
            FooterRight   = "[2/10]",
            MaxPageHeight = MAX_PAGE_HEIGHT,
            MaxPageBytes  = 3 * 1024 * 1024
        });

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
    public void RenderDocument_KeepsDisplayFormulasInHeadingsAndTableCells()
    {
        // 标题与表格单元格无法单独成块，其中的 $$...$$ 就地按行内公式排版，不能被丢弃。
        Assert.NotEqual(RenderMarkdown("## 勾股定理"), RenderMarkdown("## 勾股定理 $$a^2+b^2=c^2$$"));
        Assert.NotEqual(RenderMarkdown("| 公式 |\n| --- |\n|  |"), RenderMarkdown("| 公式 |\n| --- |\n| $$x^2$$ |"));
    }

    [Fact]
    public void HostCommands_ExtractMarkdownSampleSupportsDefaultAndCustomBody()
    {
        string defaultSample = HostCommands.ExtractMarkdownSample("渲染测试");
        Assert.Contains("# Markdown 渲染测试", defaultSample);
        Assert.Equal(defaultSample, HostCommands.ExtractMarkdownSample("md测试   "));

        string custom = HostCommands.ExtractMarkdownSample("md测试\n# 自定义标题\n$x+1$");
        Assert.Equal("# 自定义标题\n$x+1$", custom);
    }

    private static byte[] RenderMarkdown(string markdown) => TestRendering.Images.RenderDocument(new DocumentCard { Markdown = markdown }).Image;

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

    private static byte[] Png(int width, int height)
    {
        using SKBitmap bitmap = new(width, height);
        bitmap.Erase(SKColors.SteelBlue);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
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
