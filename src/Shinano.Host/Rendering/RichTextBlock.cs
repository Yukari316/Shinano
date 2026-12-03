using System.Globalization;
using Shinano.Framework.Rendering;
using SkiaSharp;

namespace Shinano.Host.Rendering;

/// <summary>
/// 混合样式的行内文字排版：把各段文字切成不可再分的词（连续的字母数字为一词，汉字、emoji 等每个字素一词，
/// 句末标点粘在前一词上），按宽度逐行排布；单词宽于整行时按字素断开。排版结果按行绘制。
/// </summary>
internal sealed class RichTextBlock
{
    private const float CODE_SIZE_RATIO      = 0.88f;
    private const float BOX_PADDING          = 6;
    private const float BOX_HEIGHT_RATIO     = 1.3f;
    private const float HIGHLIGHT_TOP        = 0.34f;
    private const float HIGHLIGHT_BOTTOM     = 0.14f;
    private const float STRIKE_OFFSET        = 0.3f;
    private const float STRIKE_WIDTH         = 1.5f;
    private const float UNDERLINE_OFFSET     = 3;
    private const float UNDERLINE_WIDTH      = 1.2f;
    private const string LINE_BREAK          = "\n";

    private readonly CardCanvas        _canvas;
    private readonly RichTextStyle     _style;
    private readonly List<LineLayout>  _lines;

    private RichTextBlock(CardCanvas canvas, RichTextStyle style, List<LineLayout> lines)
    {
        _canvas = canvas;
        _style  = style;
        _lines  = lines;
    }

    /// <summary>基准行高。</summary>
    public float LineHeight => _style.Size * _style.Leading;

    /// <summary>总高度；没有文字时为 0。</summary>
    public float Height => _lines.Sum(line => line.Height);

    /// <summary>最宽一行的宽度。</summary>
    public float Width => _lines.Count == 0 ? 0 : _lines.Max(line => line.Width);

    /// <summary>按 <paramref name="maxWidth" /> 排版。</summary>
    public static RichTextBlock Layout(CardCanvas canvas, IReadOnlyList<RichSpan> spans, RichTextStyle style, float maxWidth)
    {
        List<Token> tokens = Tokenize(canvas, spans, style, maxWidth);
        List<LineLayout> lines = [];
        List<Token> line = [];
        float width = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            Token token = tokens[index];
            if (token.IsBreak)
            {
                lines.Add(BuildLine(Trim(line), style));
                line = [];
                width = 0;
                continue;
            }

            if (token.IsSpace && line.Count == 0) continue;

            // 将紧随其后的跨样式句末标点与当前词绑定为同一换行单元，避免标点孤立落到行首。
            int unitEnd = index;
            float unitWidth = token.Width;
            while (unitEnd + 1 < tokens.Count && tokens[unitEnd + 1].StickToPrevious)
            {
                unitEnd++;
                unitWidth += tokens[unitEnd].Width;
            }

            if (width + unitWidth > maxWidth && line.Any(item => !item.IsSpace))
            {
                lines.Add(BuildLine(Trim(line), style));
                line = [];
                width = 0;
                if (token.IsSpace)
                {
                    index = unitEnd;
                    continue;
                }
            }

            for (int cursor = index; cursor <= unitEnd; cursor++)
                line.Add(tokens[cursor]);
            width += unitWidth;
            index = unitEnd;
        }

        if (line.Count > 0) lines.Add(BuildLine(Trim(line), style));
        return new RichTextBlock(canvas, style, lines);
    }

    /// <summary>从 <paramref name="top" /> 起逐行绘制，返回所占高度。</summary>
    public float Draw(float left, float right, float top, LineAlignment alignment = LineAlignment.Left)
    {
        float y = top;
        foreach (LineLayout line in _lines)
        {
            float x = alignment switch
            {
                LineAlignment.Right  => right - line.Width,
                LineAlignment.Center => left + (right - left - line.Width) / 2,
                _                    => left
            };
            float baseline = y + line.BaselineOffset;
            foreach (Token token in line.Tokens)
            {
                DrawToken(token, x, y, line.Height, baseline);
                x += token.Width;
            }

            y += line.Height;
        }

        return y - top;
    }

    private void DrawToken(Token token, float x, float lineTop, float lineHeight, float baseline)
    {
        if (token.Formula is { } formula)
        {
            float drawX = x + token.PadLeft;
            float drawY = baseline - formula.Ascent * token.Scale;
            _canvas.Canvas.Save();
            _canvas.Canvas.Translate(drawX, drawY);
            if (MathF.Abs(token.Scale - 1f) > 0.001f)
                _canvas.Canvas.Scale(token.Scale);
            _canvas.Canvas.DrawPicture(formula.Picture);
            _canvas.Canvas.Restore();
            return;
        }

        float size = _style.Size;
        SpanStyle style = token.Style;
        SKColor? box = style.HasFlag(SpanStyle.Placeholder) ? CardPalette.Signal : style.HasFlag(SpanStyle.Code) ? CardPalette.Sunken : null;
        if (box is { } boxColor)
        {
            float boxHeight = size * BOX_HEIGHT_RATIO;
            float boxTop = lineTop + (lineHeight - boxHeight) / 2;
            _canvas.Fill(new SKRect(x, boxTop, x + token.Width, boxTop + boxHeight), boxColor);
        }

        if (style.HasFlag(SpanStyle.Emphasis))
            _canvas.Fill(new SKRect(x, baseline - size * HIGHLIGHT_TOP, x + token.Width, baseline + size * HIGHLIGHT_BOTTOM), CardPalette.Signal);

        SKColor color = Color(style);
        if (!token.IsSpace) _canvas.Text(token.Text, token.Typeface, token.Size, color, x + token.PadLeft, baseline);
        if (style.HasFlag(SpanStyle.Strike))
            _canvas.Fill(new SKRect(x, baseline - size * STRIKE_OFFSET, x + token.Width, baseline - size * STRIKE_OFFSET + STRIKE_WIDTH), color);
        if (style.HasFlag(SpanStyle.Link))
            _canvas.Fill(new SKRect(x, baseline + UNDERLINE_OFFSET, x + token.Width, baseline + UNDERLINE_OFFSET + UNDERLINE_WIDTH), CardPalette.SignalInk);
    }

    private SKColor Color(SpanStyle style) =>
        style switch
        {
            _ when style.HasFlag(SpanStyle.Placeholder) => CardPalette.Ink,
            _ when style.HasFlag(SpanStyle.Secondary)   => CardPalette.InkTertiary,
            _                                           => _style.Color
        };

    private static List<Token> Tokenize(CardCanvas canvas, IReadOnlyList<RichSpan> spans, RichTextStyle style, float maxWidth)
    {
        const float MATH_INLINE_PAD = 2;
        List<Token> tokens = [];
        foreach (RichSpan span in spans)
        {
            if (span.Formula is { } formula)
            {
                float available = Math.Max(1, maxWidth - MATH_INLINE_PAD * 2);
                float scale = formula.Width > available ? available / formula.Width : 1f;
                tokens.Add(new Token
                {
                    Text     = string.Empty,
                    Style    = span.Style,
                    Typeface = style.Typeface,
                    Size     = style.Size,
                    Width    = formula.Width * scale + MATH_INLINE_PAD * 2,
                    PadLeft  = MATH_INLINE_PAD,
                    Formula  = formula,
                    Scale    = scale
                });
                continue;
            }

            (SKTypeface typeface, float size) = Face(canvas, span.Style, style);
            int first = tokens.Count;
            List<string> word = [];
            TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(span.Text);
            while (enumerator.MoveNext())
            {
                string element = enumerator.GetTextElement();
                if (element == LINE_BREAK || string.IsNullOrWhiteSpace(element))
                {
                    Flush();
                    tokens.Add(new Token
                    {
                        Text     = element == LINE_BREAK ? string.Empty : " ",
                        Style    = span.Style,
                        Typeface = typeface,
                        Size     = size,
                        Width    = element == LINE_BREAK ? 0 : canvas.Painter.Measure(" ", typeface, size),
                        IsSpace  = element != LINE_BREAK,
                        IsBreak  = element == LINE_BREAK
                    });
                    continue;
                }

                if (IsClosingPunctuation(element))
                {
                    // 句末标点不放在行首：同样式内并入前一词，跨样式或紧跟公式时保持自身样式并标记粘连前一词。
                    if (word.Count > 0) word.Add(element);
                    else if (tokens.Count > first && !tokens[^1].IsSpace && !tokens[^1].IsBreak && tokens[^1].Formula is null)
                        tokens[^1] = Measure(canvas, tokens[^1].Text + element, span.Style, typeface, size, tokens[^1].StickToPrevious);
                    else if (tokens.Count > 0 && !tokens[^1].IsSpace && !tokens[^1].IsBreak)
                    {
                        tokens.Add(Measure(canvas, element, span.Style, typeface, size, stickToPrevious: true));
                        continue;
                    }
                    else word.Add(element);
                    if (IsStandalone(element)) Flush();
                    continue;
                }

                if (IsStandalone(element))
                {
                    Flush();
                    word.Add(element);
                    Flush();
                }
                else word.Add(element);
            }

            Flush();
            // 行内代码与占位的底色比文字左右各宽一点。
            if (span.Style.HasFlag(SpanStyle.Code) || span.Style.HasFlag(SpanStyle.Placeholder))
            {
                int firstText = tokens.FindIndex(first, token => !token.IsSpace && !token.IsBreak);
                int lastText = tokens.FindLastIndex(token => !token.IsSpace && !token.IsBreak);
                if (firstText >= first && lastText >= firstText)
                {
                    tokens[firstText] = tokens[firstText].Padded(BOX_PADDING, 0);
                    tokens[lastText] = tokens[lastText].Padded(0, BOX_PADDING);
                }
            }

            continue;

            void Flush()
            {
                if (word.Count == 0) return;
                Token token = Measure(canvas, string.Concat(word), span.Style, typeface, size);
                if (token.Width <= maxWidth) tokens.Add(token);
                else tokens.AddRange(word.Select(element => Measure(canvas, element, span.Style, typeface, size)));
                word.Clear();
            }
        }

        return tokens;
    }

    private static Token Measure(CardCanvas canvas, string text, SpanStyle style, SKTypeface typeface, float size, bool stickToPrevious = false) =>
        new()
        {
            Text            = text,
            Style           = style,
            Typeface        = typeface,
            Size            = size,
            Width           = canvas.Painter.Measure(text, typeface, size),
            StickToPrevious = stickToPrevious
        };

    private static (SKTypeface Typeface, float Size) Face(CardCanvas canvas, SpanStyle span, RichTextStyle style) =>
        span switch
        {
            _ when span.HasFlag(SpanStyle.Code)   => (canvas.Fonts.Mono, style.Size * CODE_SIZE_RATIO),
            _ when span.HasFlag(SpanStyle.Strong) => (style.StrongTypeface, style.Size),
            _                                     => (style.Typeface, style.Size)
        };

    // 字母、数字与 ASCII 标点连成一词；其余字素（汉字、全角标点、emoji 等）各自成词，前后都可断开。
    private static bool IsStandalone(string element) =>
        !element.All(character => char.IsAsciiLetterOrDigit(character) || (char.IsAscii(character) && char.IsPunctuation(character)));

    private static bool IsClosingPunctuation(string element) =>
        element.Length == 1
        && char.IsPunctuation(element[0])
        && CharUnicodeInfo.GetUnicodeCategory(element[0]) is not (UnicodeCategory.OpenPunctuation or UnicodeCategory.InitialQuotePunctuation);

    private static List<Token> Trim(List<Token> line)
    {
        while (line.Count > 0 && line[^1].IsSpace) line.RemoveAt(line.Count - 1);
        return line;
    }

    private static LineLayout BuildLine(List<Token> tokens, RichTextStyle style)
    {
        float defaultHeight = style.Size * style.Leading;
        float defaultBaseline = CardCanvas.Baseline(0, style.Size, style.Leading);
        float ascent = defaultBaseline;
        float descent = defaultHeight - defaultBaseline;
        float width = 0;
        foreach (Token token in tokens)
        {
            width += token.Width;
            if (token.Formula is not { } formula) continue;
            float formulaAscent = formula.Ascent * token.Scale + 2;
            float formulaDescent = (formula.Height - formula.Ascent) * token.Scale + 2;
            ascent = Math.Max(ascent, formulaAscent);
            descent = Math.Max(descent, formulaDescent);
        }

        return new LineLayout
        {
            Tokens         = tokens,
            Width          = width,
            Height         = Math.Max(defaultHeight, ascent + descent),
            BaselineOffset = ascent
        };
    }

    private sealed class LineLayout
    {
        public required List<Token> Tokens         { get; init; }
        public required float       Width          { get; init; }
        public required float       Height         { get; init; }
        public required float       BaselineOffset { get; init; }
    }

    private sealed class Token
    {
        public required string               Text     { get; init; }
        public required SpanStyle            Style    { get; init; }
        public required SKTypeface           Typeface { get; init; }
        public required float                Size     { get; init; }
        public required float                Width    { get; init; }
        public          float                PadLeft  { get; init; }
        public          bool                 IsSpace         { get; init; }
        public          bool                 IsBreak         { get; init; }
        public          bool                 StickToPrevious { get; init; }
        public          RenderedMathFormula? Formula         { get; init; }
        public          float                Scale           { get; init; } = 1f;

        public Token Padded(float left, float right) =>
            new()
            {
                Text            = Text,
                Style           = Style,
                Typeface        = Typeface,
                Size            = Size,
                Width           = Width + left + right,
                PadLeft         = PadLeft + left,
                IsSpace         = IsSpace,
                IsBreak         = IsBreak,
                StickToPrevious = StickToPrevious,
                Formula         = Formula,
                Scale           = Scale
            };
    }
}

/// <summary>一段同样式的行内文字或行内公式；文字中的 <c>\n</c> 为强制换行。</summary>
internal sealed class RichSpan
{
    /// <summary>文字。</summary>
    public required string Text { get; init; }

    /// <summary>样式。</summary>
    public SpanStyle Style { get; init; }

    /// <summary>行内 LaTeX 公式；非空时优先按公式绘制。</summary>
    public RenderedMathFormula? Formula { get; init; }
}

/// <summary>文档行内文字的样式，可以组合。</summary>
[Flags]
internal enum SpanStyle
{
    /// <summary>正文。</summary>
    None = 0,

    /// <summary>粗体。</summary>
    Strong = 1,

    /// <summary>强调：信号黄荧光笔底（没有斜体字重）。</summary>
    Emphasis = 2,

    /// <summary>删除线。</summary>
    Strike = 4,

    /// <summary>行内代码：等宽字体、凹陷底色。</summary>
    Code = 8,

    /// <summary>链接：信号墨色下划线。</summary>
    Link = 16,

    /// <summary>次要文字，如附上的链接地址与图片说明。</summary>
    Secondary = 32,

    /// <summary>单独发送的图片在原位的「图 n」占位：信号黄底。</summary>
    Placeholder = 64
}

/// <summary>一块行内文字的基础样式。</summary>
internal sealed class RichTextStyle
{
    /// <summary>正文字体。</summary>
    public required SKTypeface Typeface { get; init; }

    /// <summary>粗体部分的字体。</summary>
    public required SKTypeface StrongTypeface { get; init; }

    /// <summary>字号（逻辑像素）。</summary>
    public required float Size { get; init; }

    /// <summary>行高与字号之比。</summary>
    public required float Leading { get; init; }

    /// <summary>正文颜色。</summary>
    public required SKColor Color { get; init; }
}

/// <summary>行在可用宽度内的对齐方式。</summary>
internal enum LineAlignment
{
    /// <summary>左对齐。</summary>
    Left,

    /// <summary>居中。</summary>
    Center,

    /// <summary>右对齐。</summary>
    Right
}
