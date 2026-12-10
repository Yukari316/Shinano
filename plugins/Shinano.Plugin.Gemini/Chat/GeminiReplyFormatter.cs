using System.Globalization;
using System.Text;
using Shinano.Framework.Rendering;
using Shinano.Plugin.Gemini.Api;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>拼装 Gemini 回复的 Markdown 文档、卡片页脚与不截断的纯文本分段降级文案。</summary>
internal static class GeminiReplyFormatter
{
    /// <summary>单张卡片的最大高度上限（输出像素）；超出时由宿主分页为多张独立终末地卡片并合并转发。</summary>
    public const int MAX_SINGLE_IMAGE_HEIGHT = 4000;

    /// <summary>单张卡片的安全体积上限（3 MiB，留出余量避开协议端 5 MiB 上传分块拒收线）。</summary>
    public const int MAX_SINGLE_IMAGE_BYTES = 3 * 1024 * 1024;

    /// <summary>纯文本降级单段最大字符数；超过时按段落/换行分段并经合并转发完整发送，不截断。</summary>
    public const int PLAIN_TEXT_CHUNK_LENGTH = 1500;

    private const long    THOUSAND         = 1_000L;
    private const decimal THOUSAND_DECIMAL = 1_000m;
    private const decimal MILLION_DECIMAL  = 1_000_000m;

    /// <summary>生成用于 <see cref="DocumentCard" /> 的完整 Markdown 文本。</summary>
    public static string BuildMarkdown(GeminiGenerateResponse response, bool includeThoughts, bool enableGoogleSearch)
    {
        StringBuilder builder = new();

        if (includeThoughts && !string.IsNullOrWhiteSpace(response.ThoughtSummary))
        {
            builder.AppendLine("> **思考摘要**");
            builder.AppendLine(">");
            string normalizedThoughts = response.ThoughtSummary.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            foreach (string line in normalizedThoughts.Split('\n'))
            {
                if (line.Length == 0) builder.AppendLine(">");
                else builder.Append("> ").AppendLine(line);
            }

            builder.AppendLine();
            builder.AppendLine("---");
            builder.AppendLine();
        }

        builder.Append(response.AnswerText.Trim());

        if (enableGoogleSearch && response.Sources.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine();
            builder.AppendLine("---");
            builder.AppendLine();
            builder.AppendLine("### 参考来源");
            builder.AppendLine();
            foreach (GeminiSearchSource source in response.Sources)
            {
                string label = string.IsNullOrEmpty(source.Domain) || string.Equals(source.Title, source.Domain, StringComparison.OrdinalIgnoreCase)
                    ? source.Title
                    : $"{source.Title}（{source.Domain}）";
                builder.Append("- ").AppendLine(label);
            }
        }

        return builder.ToString().Trim();
    }

    /// <summary>生成卡片页脚左侧文字：模型名与 effort（禁用或默认时不附 effort）。</summary>
    public static string BuildFooterLeft(string model, string effort)
    {
        string normalizedModel = GeminiModelCapabilities.NormalizeModelId(model);
        if (GeminiModelCapabilities.IsExplicitThinkingLevel(effort))
            return $"{normalizedModel} · {effort.ToLowerInvariant()}";
        return normalizedModel;
    }

    /// <summary>
    /// 生成卡片页脚右侧文字：按可用指标拼装 <c>[&lt;speed&gt; t/s|xxx&lt;unit&gt; tokens] [n/limit]</c>，缺失项自动省略。
    /// 保持纯 ASCII 以匹配终末地卡片页脚小字样式。
    /// </summary>
    public static string BuildFooterRight(int turnNumber, int turnLimit, double tokensPerSecond = 0, long conversationTotalTokens = 0)
    {
        string turnBadge = $"[{turnNumber}/{turnLimit}]";
        List<string> metrics = [];
        if (tokensPerSecond > 0)
            metrics.Add($"{tokensPerSecond.ToString("F1", CultureInfo.InvariantCulture)} t/s");
        if (conversationTotalTokens > 0)
            metrics.Add($"{FormatTokenCount(conversationTotalTokens)} tokens");

        return metrics.Count > 0
            ? $"[{string.Join('|', metrics)}] {turnBadge}"
            : turnBadge;
    }

    /// <summary>从单轮用量中解析本次消耗的总 token 数；缺失或非正数时返回 0。</summary>
    public static long ResolveTurnTotalTokens(GeminiUsageMetadata? usage)
    {
        if (usage is null) return 0;
        if (usage.TotalTokens is > 0) return usage.TotalTokens.Value;
        long sum = (long)Math.Max(0, usage.PromptTokens ?? 0) + Math.Max(0, usage.OutputTokens);
        return sum > 0 ? sum : 0;
    }

    /// <summary>将总 token 数自适应格式化为无单位、<c>K</c> 或 <c>M</c>。</summary>
    internal static string FormatTokenCount(long totalTokens)
    {
        if (totalTokens < THOUSAND)
            return totalTokens.ToString(CultureInfo.InvariantCulture);

        decimal thousands = Math.Round(totalTokens / THOUSAND_DECIMAL, 1, MidpointRounding.AwayFromZero);
        if (thousands < THOUSAND_DECIMAL)
            return $"{thousands.ToString("0.#", CultureInfo.InvariantCulture)}K";

        decimal millions = Math.Round(totalTokens / MILLION_DECIMAL, 1, MidpointRounding.AwayFromZero);
        return $"{millions.ToString("0.#", CultureInfo.InvariantCulture)}M";
    }

    /// <summary>
    /// 将完整回复（正文 + 页脚）按自然边界切分为多段纯文本，绝不截断；
    /// 未超过 <paramref name="maxChunkLength" /> 时返回单段，超过时供调用方通过合并转发完整发送。
    /// </summary>
    public static IReadOnlyList<string> SplitPlainTextFallback(
        string markdown,
        string footerLeft,
        string footerRight,
        int    maxChunkLength = PLAIN_TEXT_CHUNK_LENGTH)
    {
        string normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        string footer = $"[{footerLeft}] {footerRight}";
        string fullText = normalized.Length > 0 ? $"{normalized}\n\n{footer}" : footer;
        int limit = Math.Max(200, maxChunkLength);

        if (fullText.Length <= limit)
            return [fullText];

        List<string> chunks = [];
        int offset = 0;
        while (offset < fullText.Length)
        {
            int remaining = fullText.Length - offset;
            if (remaining <= limit)
            {
                string tail = fullText[offset..].Trim();
                if (tail.Length > 0) chunks.Add(tail);
                break;
            }

            int cut = FindTextBreakPosition(fullText, offset, limit);
            string piece = fullText[offset..cut].Trim();
            if (piece.Length > 0) chunks.Add(piece);

            offset = cut;
            while (offset < fullText.Length && fullText[offset] is '\n' or ' ')
                offset++;
        }

        return chunks.Count > 0 ? chunks : [fullText];
    }

    /// <summary>兼容旧单段降级入口（短文本直接返回，长文本拼接完整分段文本）。</summary>
    internal static string BuildPlainTextFallback(string markdown, string footerLeft, string footerRight) =>
        string.Join("\n\n", SplitPlainTextFallback(markdown, footerLeft, footerRight));

    private static int FindTextBreakPosition(string text, int offset, int maxLength)
    {
        int end = offset + maxLength;
        int minSearch = offset + maxLength / 2;

        // 1. 优先在段落双换行处分段。
        int paragraphBreak = text.LastIndexOf("\n\n", end - 1, end - minSearch, StringComparison.Ordinal);
        if (paragraphBreak > minSearch)
            return paragraphBreak;

        // 2. 其次在单换行处分段。
        int lineBreak = text.LastIndexOf('\n', end - 1, end - minSearch);
        if (lineBreak > minSearch)
            return lineBreak;

        // 3. 其次在常见句末标点处分段。
        for (int i = end - 1; i >= minSearch; i--)
        {
            if (text[i] is '。' or '！' or '？' or '.' or '!' or '?' or '；' or ';')
                return i + 1;
        }

        // 4. 退化硬切时避免拆断 UTF-16 代理对（emoji）。
        if (end > offset + 1 && char.IsHighSurrogate(text[end - 1]))
            end--;
        return end;
    }
}
