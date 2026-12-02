using System.Globalization;
using System.Text;
using Shinano.Framework.Rendering;
using Shinano.Plugin.Gemini.Api;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>拼装 Gemini 回复的 Markdown 文档、卡片页脚与纯文本降级文案。</summary>
internal static class GeminiReplyFormatter
{
    private const int     PLAIN_TEXT_MAX_LENGTH = 1500;
    private const long    THOUSAND              = 1_000L;
    private const decimal THOUSAND_DECIMAL      = 1_000m;
    private const decimal MILLION_DECIMAL       = 1_000_000m;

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

    /// <summary>渲染或图片发送失败时的纯文本降级文案。</summary>
    public static string BuildPlainTextFallback(string markdown, string footerLeft, string footerRight)
    {
        string body = markdown.Length > PLAIN_TEXT_MAX_LENGTH
            ? markdown[..PLAIN_TEXT_MAX_LENGTH].TrimEnd() + "\n……（内容过长，卡片发送失败已截断）"
            : markdown;
        return $"{body}\n\n[{footerLeft}] {footerRight}";
    }
}
