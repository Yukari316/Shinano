using System.Text;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Mathematics;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Parsers.Inlines;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Shinano.Host.Rendering;

/// <summary>
/// 文档卡片中识别出的顶层裸 <c>&lt;svg&gt;...&lt;/svg&gt;</c> 块；其余任意 HTML 仍保持禁用。
/// </summary>
internal sealed class RawSvgBlock : LeafBlock
{
    public RawSvgBlock(BlockParser? parser) : base(parser) => ProcessInlines = false;

    /// <summary>该 SVG 块闭合标签所在的 0 基行号。</summary>
    public int EndLineIndex { get; init; }
}

/// <summary>
/// 文档卡片专用的 Markdown 解析管线。
/// 在 CommonMark、GFM（表格、删除线、任务列表）与数学公式扩展的基础上，面向中文及中英混排的 LLM/开发者消息
/// 采用两层定界符规则：双定界符与无歧义 LaTeX 定界符全面放宽外侧边界，单定界符在支持中文紧贴的同时屏蔽乘号、
/// 标识符与货币误判；同时在禁用任意 HTML 的前提下识别顶层完整闭合的裸 <c>&lt;svg&gt;</c> 块。
/// </summary>
internal static class DocumentMarkdownPipeline
{
    private static readonly MarkdownPipeline                             Pipeline         = CreatePipeline();
    private static readonly AsyncLocal<IReadOnlyDictionary<int, int>?>   CurrentSvgRanges = new();

    /// <summary>解析文档卡片的 Markdown 文本，自动先归一化多行块级 <c>\[...\]</c> 公式并识别顶层闭合的裸 SVG 块。</summary>
    public static MarkdownDocument Parse(string markdown)
    {
        string normalized = LatexMathRenderer.NormalizeDelimiters(markdown);
        IReadOnlyDictionary<int, int>? svgRanges = null;
        if (normalized.Contains("<svg", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            svgRanges  = FindClosedSvgBlockLines(normalized);
        }

        IReadOnlyDictionary<int, int>? previous = CurrentSvgRanges.Value;
        CurrentSvgRanges.Value = svgRanges;
        try
        {
            return Markdown.Parse(normalized, Pipeline);
        }
        finally
        {
            CurrentSvgRanges.Value = previous;
        }
    }

    // 预扫描所有完整闭合的顶层裸 <svg ...>...</svg> 行区间：
    // 跳过围栏代码块且仅记录确实配对闭合的块，避免未闭合的孤立 <svg> 吞掉后续正常 Markdown。
    private static IReadOnlyDictionary<int, int>? FindClosedSvgBlockLines(string normalized)
    {
        string[] lines = normalized.Split('\n');
        Dictionary<int, int>? ranges = null;
        char fenceChar = '\0';
        int fenceLength = 0;

        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            string line = lines[lineIndex];
            if (fenceChar == '\0')
            {
                if (TryOpenTopLevelFence(line, out char ch, out int len))
                {
                    fenceChar   = ch;
                    fenceLength = len;
                    continue;
                }
            }
            else
            {
                if (IsCloseTopLevelFence(line, fenceChar, fenceLength))
                {
                    fenceChar   = '\0';
                    fenceLength = 0;
                }

                continue;
            }

            if (!IsTopLevelSvgStart(line)) continue;

            int endLine = FindMatchingSvgEndLine(lines, lineIndex);
            if (endLine < 0) continue;

            ranges ??= [];
            ranges[lineIndex] = endLine;
            lineIndex         = endLine;
        }

        return ranges;
    }

    private static bool TryOpenTopLevelFence(string line, out char fenceChar, out int fenceLength)
    {
        fenceChar   = '\0';
        fenceLength = 0;
        ReadOnlySpan<char> span = TrimUpToThreeSpaces(line.AsSpan());
        if (span.Length < 3 || span[0] is not ('`' or '~')) return false;

        char ch = span[0];
        int count = 0;
        while (count < span.Length && span[count] == ch) count++;
        if (count < 3) return false;
        if (ch == '`' && span[count..].Contains('`')) return false;

        fenceChar   = ch;
        fenceLength = count;
        return true;
    }

    private static bool IsCloseTopLevelFence(string line, char fenceChar, int fenceLength)
    {
        ReadOnlySpan<char> span = TrimUpToThreeSpaces(line.AsSpan());
        int count = 0;
        while (count < span.Length && span[count] == fenceChar) count++;
        return count >= fenceLength && span[count..].Trim().IsEmpty;
    }

    private static bool IsTopLevelSvgStart(string line)
    {
        ReadOnlySpan<char> raw = line.AsSpan();
        int spaces = 0;
        while (spaces < raw.Length && raw[spaces] == ' ') spaces++;
        if (spaces > 3 || spaces >= raw.Length || raw[spaces] == '\t') return false;

        ReadOnlySpan<char> rest = raw[spaces..];
        if (rest.Length < 4 || !rest.StartsWith("<svg", StringComparison.OrdinalIgnoreCase))
            return false;
        return rest.Length == 4 || char.IsWhiteSpace(rest[4]) || rest[4] is '>' or '/';
    }

    private static int FindMatchingSvgEndLine(string[] lines, int startLine)
    {
        int depth = 0;
        bool opened = false;
        bool inSvgOpenTag = false;
        char quote = '\0';

        for (int lineIndex = startLine; lineIndex < lines.Length; lineIndex++)
        {
            ReadOnlySpan<char> line = lines[lineIndex].AsSpan();
            int cursor = 0;
            while (cursor < line.Length)
            {
                if (inSvgOpenTag)
                {
                    char c = line[cursor];
                    if (quote != '\0')
                    {
                        if (c == quote) quote = '\0';
                        cursor++;
                        continue;
                    }

                    if (c is '"' or '\'')
                    {
                        quote = c;
                        cursor++;
                        continue;
                    }

                    if (c == '/' && cursor + 1 < line.Length && line[cursor + 1] == '>')
                    {
                        // 自闭合 <svg .../>：打开后立刻关闭。
                        inSvgOpenTag = false;
                        opened       = true;
                        cursor      += 2;
                        if (depth == 0)
                            return line[cursor..].Trim().IsEmpty ? lineIndex : -1;
                        continue;
                    }

                    if (c == '>')
                    {
                        inSvgOpenTag = false;
                        opened       = true;
                        depth++;
                        cursor++;
                        continue;
                    }

                    cursor++;
                    continue;
                }

                if (line[cursor] != '<')
                {
                    cursor++;
                    continue;
                }

                ReadOnlySpan<char> slice = line[cursor..];
                if (slice.Length >= 4
                    && slice.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
                    && (slice.Length == 4 || char.IsWhiteSpace(slice[4]) || slice[4] is '>' or '/'))
                {
                    inSvgOpenTag = true;
                    cursor      += 4;
                    continue;
                }

                if (slice.StartsWith("</svg", StringComparison.OrdinalIgnoreCase))
                {
                    int closePos = 5;
                    while (closePos < slice.Length && char.IsWhiteSpace(slice[closePos])) closePos++;
                    if (closePos < slice.Length && slice[closePos] == '>')
                    {
                        depth--;
                        cursor += closePos + 1;
                        if (opened && depth <= 0)
                            return line[cursor..].Trim().IsEmpty ? lineIndex : -1;
                        continue;
                    }
                }

                cursor++;
            }
        }

        return -1;
    }

    private static ReadOnlySpan<char> TrimUpToThreeSpaces(ReadOnlySpan<char> span)
    {
        int removed = 0;
        while (removed < 3 && removed < span.Length && span[removed] == ' ') removed++;
        return span[removed..];
    }

    private static MarkdownPipeline CreatePipeline()
    {
        MarkdownPipelineBuilder builder = new MarkdownPipelineBuilder()
                                          .UsePipeTables()
                                          .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
                                          .UseCjkFriendlyEmphasis()
                                          .UseTaskLists()
                                          .UseMathematics()
                                          .DisableHtml();
        builder.Extensions.Add(new DocumentMarkdownExtension());
        return builder.Build();
    }

    /// <summary>
    /// 在内置扩展完成注册后，将强调与行内数学解析器替换为支持中英混排与中文紧贴公式的实现。
    /// 必须晚于 <c>UseEmphasisExtras</c> 与 <c>UseMathematics</c> 执行，避免它们按精确类型查找默认解析器时失效。
    /// </summary>
    private sealed class DocumentMarkdownExtension : IMarkdownExtension
    {
        public void Setup(MarkdownPipelineBuilder pipeline)
        {
            pipeline.BlockParsers.Insert(0, new RawSvgBlockParser());

            if (pipeline.InlineParsers.FindExact<EmphasisInlineParser>() is { } originalEmphasis)
            {
                DocumentEmphasisInlineParser emphasis = new(originalEmphasis);
                pipeline.InlineParsers.Replace<EmphasisInlineParser>(emphasis);
            }

            if (pipeline.InlineParsers.FindExact<MathInlineParser>() is { } originalMath)
            {
                DocumentMathInlineParser math = new()
                {
                    DefaultClass = originalMath.DefaultClass
                };
                pipeline.InlineParsers.Replace<MathInlineParser>(math);
            }
        }

        public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
        {
        }
    }

    /// <summary>仅识别经预扫描确认完整闭合的顶层裸 <c>&lt;svg&gt;...&lt;/svg&gt;</c> 块。</summary>
    private sealed class RawSvgBlockParser : BlockParser
    {
        public RawSvgBlockParser() => OpeningCharacters = ['<'];

        public override BlockState TryOpen(BlockProcessor processor)
        {
            if (processor.IsCodeIndent || processor.CurrentContainer is not MarkdownDocument)
                return BlockState.None;
            if (CurrentSvgRanges.Value is not { } ranges || !ranges.TryGetValue(processor.LineIndex, out int endLine))
                return BlockState.None;

            RawSvgBlock block = new(this)
            {
                EndLineIndex = endLine,
                Column       = processor.Column,
                Span         = new SourceSpan(processor.Start, processor.Line.End)
            };
            processor.NewBlocks.Push(block);
            return processor.LineIndex >= endLine ? BlockState.Break : BlockState.Continue;
        }

        public override BlockState TryContinue(BlockProcessor processor, Block block)
        {
            RawSvgBlock svg = (RawSvgBlock)block;
            if (processor.LineIndex < svg.EndLineIndex)
                return BlockState.Continue;
            return processor.LineIndex == svg.EndLineIndex
                ? BlockState.Break
                : BlockState.BreakDiscard;
        }
    }

    /// <summary>
    /// 强调与删除线解析器：
    /// <list type="bullet">
    /// <item>双定界符 <c>**</c>、<c>__</c>、<c>~~</c>（含 <c>***</c>、<c>___</c>）：内侧不紧贴空白即可开合，彻底消除中英/数字+标点混排串位；</item>
    /// <item>单 <c>*</c>：同样支持中英与标点混排，但屏蔽纯 ASCII 乘号写法（<c>A*B</c>、<c>2*3*4</c>、<c>2*(a+b)*3</c>）；</item>
    /// <item>单 <c>_</c>：保持 CommonMark 词内禁用，避免误伤 <c>snake_case</c> 与下划线文件名；</item>
    /// <item>单 <c>~</c>：不触发删除线，避免误伤范围表达（如 <c>10~20</c>）。</item>
    /// </list>
    /// </summary>
    private sealed class DocumentEmphasisInlineParser : EmphasisInlineParser
    {
        private const char STAR       = '*';
        private const char UNDERSCORE = '_';
        private const char TILDE      = '~';
        private const int  MIN_DOUBLE = 2;

        public DocumentEmphasisInlineParser(EmphasisInlineParser source)
        {
            CjkFriendlyEmphasis = true;
            EmphasisDescriptors.Clear();
            foreach (EmphasisDescriptor descriptor in source.EmphasisDescriptors)
            {
                // 对下划线统一开启 EnableWithinWord 以便基类为双下划线 __ 生成定界符节点；
                // 单下划线 _ 在 Match 中显式按非词内规则拦截，避免破坏 snake_case。
                bool enableWithinWord = descriptor.Character == UNDERSCORE || descriptor.EnableWithinWord;
                EmphasisDescriptors.Add(
                    new EmphasisDescriptor(
                        descriptor.Character,
                        descriptor.MinimumCount,
                        descriptor.MaximumCount,
                        enableWithinWord));
            }

            foreach (TryCreateEmphasisInlineDelegate creator in source.TryCreateEmphasisInlineList)
                TryCreateEmphasisInlineList.Add(creator);
        }

        public override bool Match(InlineProcessor processor, ref StringSlice slice)
        {
            char delimiterChar = slice.CurrentChar;
            int count = CountRun(slice, delimiterChar);

            if (delimiterChar == TILDE && count < MIN_DOUBLE) return false;

            char beforeChar = slice.PeekCharExtra(-1);
            char afterChar = slice.PeekCharExtra(count);
            Rune beforeRune = slice.PeekRuneExtra(-1);
            Rune afterRune = slice.PeekRuneExtra(count);

            if (delimiterChar == UNDERSCORE && count == 1)
            {
                CharHelper.CheckOpenCloseDelimiter(beforeRune, afterRune, enableWithinWord: false, out bool singleCanOpen, out bool singleCanClose);
                if (!singleCanOpen && !singleCanClose) return false;
                return MatchAndAdjust(processor, ref slice, singleCanOpen, singleCanClose);
            }

            if (delimiterChar == STAR && count == 1 && IsAsciiMultiplication(beforeChar, afterChar))
                return false;

            bool canOpen = !IsBoundaryOrWhitespace(afterRune);
            bool canClose = !IsBoundaryOrWhitespace(beforeRune);
            if (!canOpen && !canClose) return false;

            return MatchAndAdjust(processor, ref slice, canOpen, canClose);
        }

        private bool MatchAndAdjust(InlineProcessor processor, ref StringSlice slice, bool canOpen, bool canClose)
        {
            bool matched = base.Match(processor, ref slice);
            if (matched && processor.Inline is EmphasisDelimiterInline delimiter)
            {
                DelimiterType type = DelimiterType.Undefined;
                if (canOpen) type |= DelimiterType.Open;
                if (canClose) type |= DelimiterType.Close;
                delimiter.Type = type;
            }

            return matched;
        }

        private static bool IsBoundaryOrWhitespace(Rune rune) => rune.Value == 0 || CharHelper.IsWhitespace(rune);

        private static bool IsAsciiMultiplication(char before, char after) =>
            (char.IsAsciiLetterOrDigit(before) && char.IsAsciiLetterOrDigit(after))
            || (char.IsAsciiLetterOrDigit(before) && after == '(')
            || (before == ')' && char.IsAsciiLetterOrDigit(after));
    }

    /// <summary>
    /// 行内数学公式解析器：
    /// <list type="bullet">
    /// <item>无歧义定界符 <c>\(...\)</c>、<c>\[...\]</c> 与双定界符 <c>$$...$$</c>：完全放宽外侧字符限制；</item>
    /// <item>单 <c>$...$</c>：仅单行匹配，内侧禁止空白，外侧允许中文与标点但禁止紧贴 ASCII 字母或数字，防止货币与变量误判。</item>
    /// </list>
    /// </summary>
    private sealed class DocumentMathInlineParser : MathInlineParser
    {
        private const char DOLLAR         = '$';
        private const char BACKSLASH      = '\\';
        private const int  MAX_DOLLAR_RUN = 2;

        public DocumentMathInlineParser() => OpeningCharacters = [DOLLAR, BACKSLASH];

        public override bool Match(InlineProcessor processor, ref StringSlice slice) =>
            slice.CurrentChar == BACKSLASH
                ? MatchLatexDelimiter(processor, ref slice)
                : MatchDollarDelimiter(processor, ref slice);

        private static bool MatchLatexDelimiter(InlineProcessor processor, ref StringSlice slice)
        {
            char opener = slice.PeekChar(1);
            if (opener is not ('(' or '[')) return false;

            bool isDisplay = opener == '[';
            char closer = isDisplay ? ']' : ')';
            int startPosition = slice.Start;
            int contentStart = startPosition + 2;
            int closePosition = FindUnescapedLatexClose(slice.Text, contentStart, slice.End, closer);
            if (closePosition < 0) return false;

            StringSlice content = new(slice.Text, contentStart, closePosition - 1);
            content.Trim();
            if (content.IsEmpty) return false;

            processor.Inline = CreateMathInline(processor, startPosition, closePosition + 1, isDisplay, content);
            slice.Start = closePosition + 2;
            return true;
        }

        private static bool MatchDollarDelimiter(InlineProcessor processor, ref StringSlice slice)
        {
            int startPosition = slice.Start;
            char beforeChar = slice.PeekCharExtra(-1);
            int openCount = CountRun(slice, DOLLAR);
            if (beforeChar == DOLLAR || openCount is < 1 or > MAX_DOLLAR_RUN) return false;

            bool isDisplay = openCount == MAX_DOLLAR_RUN;
            char firstInner = slice.PeekCharExtra(openCount);
            if (firstInner == '\0') return false;

            if (!isDisplay && (char.IsAsciiLetterOrDigit(beforeChar) || char.IsWhiteSpace(firstInner)))
                return false;

            int contentStart = startPosition + openCount;
            int closePosition = isDisplay
                ? FindDoubleDollarClose(slice.Text, contentStart, slice.End)
                : FindSingleDollarClose(slice.Text, contentStart, slice.End);
            if (closePosition < 0) return false;

            StringSlice content = new(slice.Text, contentStart, closePosition - 1);
            if (isDisplay) content.Trim();
            if (content.IsEmpty) return false;
            if (!isDisplay && IsBareCjkProse(content)) return false;

            int closeEnd = closePosition + openCount - 1;
            processor.Inline = CreateMathInline(processor, startPosition, closeEnd, isDisplay, content);
            slice.Start = closePosition + openCount;
            return true;
        }

        // 单 $ 内部不允许未转义的 $：遇到第一个未转义 $ 即决定本次配对成功或立即放弃，
        // 避免前方的货币金额（如 价格$5和$10，公式$x$）跨过多个 $ 吞掉后续合法公式。
        private static int FindSingleDollarClose(string text, int start, int end)
        {
            for (int cursor = start; cursor <= end; cursor++)
            {
                char current = text[cursor];
                if (current is '\n' or '\r') return -1;
                if (current == BACKSLASH && cursor + 1 <= end)
                {
                    cursor++;
                    continue;
                }

                if (current != DOLLAR) continue;

                int closeCount = CountRun(text, cursor, end, DOLLAR);
                if (closeCount != 1) return -1;

                char prevChar = text[cursor - 1];
                char nextChar = cursor + 1 <= end ? text[cursor + 1] : '\0';
                char nextNextChar = cursor + 2 <= end ? text[cursor + 2] : '\0';
                if (char.IsWhiteSpace(prevChar)) return -1;
                if (char.IsAsciiLetterOrDigit(nextChar)) return -1;
                // 紧随 \alpha 等 TeX 命令时多为下一条公式的起始（如 价格$5，公式$\alpha$），不把此处当成闭合 $。
                if (nextChar == BACKSLASH && char.IsAsciiLetter(nextNextChar)) return -1;
                return cursor;
            }

            return -1;
        }

        private static int FindDoubleDollarClose(string text, int start, int end)
        {
            for (int cursor = start; cursor <= end; cursor++)
            {
                char current = text[cursor];
                if (current == BACKSLASH && cursor + 1 <= end)
                {
                    cursor++;
                    continue;
                }

                if (current != DOLLAR) continue;

                int closeCount = CountRun(text, cursor, end, DOLLAR);
                if (closeCount == MAX_DOLLAR_RUN) return cursor;
                cursor += closeCount - 1;
            }

            return -1;
        }

        // 单 $ 内容若包含裸露汉字/全角标点且不含任何 TeX 命令或数学运算符，多为跨货币符号误配（如 "$10，花费5$"）。
        private static bool IsBareCjkProse(StringSlice content)
        {
            const int CJK_START = 0x3000;
            bool hasCjk = false;
            foreach (char ch in content.AsSpan())
            {
                if (ch is BACKSLASH or '=' or '+' or '-' or '*' or '/' or '^' or '_' or '<' or '>' or '!' or '%' or '|' or '&' or '~' or '(' or ')' or '[' or ']' or '{' or '}')
                    return false;
                if (ch >= CJK_START) hasCjk = true;
            }

            return hasCjk;
        }

        private static int FindUnescapedLatexClose(string text, int start, int end, char closer)
        {
            for (int cursor = start; cursor < end; cursor++)
            {
                if (text[cursor] != BACKSLASH || text[cursor + 1] != closer) continue;

                int backslashes = 0;
                for (int lookback = cursor - 1; lookback >= start && text[lookback] == BACKSLASH; lookback--)
                    backslashes++;
                if (backslashes % 2 == 0) return cursor;
            }

            return -1;
        }

        private static MathInline CreateMathInline(
            InlineProcessor processor,
            int             startPosition,
            int             endPosition,
            bool            isDisplay,
            StringSlice     content) =>
            new()
            {
                Span           = new SourceSpan(processor.GetSourcePosition(startPosition, out int line, out int column), processor.GetSourcePosition(endPosition)),
                Line           = line,
                Column         = column,
                Delimiter      = DOLLAR,
                DelimiterCount = isDisplay ? MAX_DOLLAR_RUN : 1,
                Content        = content,
                IsClosed       = true
            };
    }

    private static int CountRun(StringSlice slice, char target)
    {
        int count = 0;
        while (slice.PeekChar(count) == target) count++;
        return count;
    }

    private static int CountRun(string text, int start, int end, char target)
    {
        int count = 0;
        while (start + count <= end && text[start + count] == target) count++;
        return count;
    }
}
