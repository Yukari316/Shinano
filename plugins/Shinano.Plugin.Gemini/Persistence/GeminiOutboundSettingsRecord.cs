using SqlSugar;

namespace Shinano.Plugin.Gemini.Persistence;

/// <summary>Gemini 富媒体出站与文件配额配置，位于全局 schema。</summary>
[SugarTable("gemini_outbound_settings")]
public sealed class GeminiOutboundSettingsRecord
{
    /// <summary>单行配置主键。</summary>
    public const int SINGLETON_ID = 1;

    /// <summary>主键，固定为 <see cref="SINGLETON_ID" />。</summary>
    [SugarColumn(ColumnName = "id", IsPrimaryKey = true)]
    public int Id { get; set; } = SINGLETON_ID;

    /// <summary>单轮对话允许模型通过出站工具发送的最大消息条数（防刷屏）。</summary>
    [SugarColumn(ColumnName = "max_messages_per_turn")]
    public int MaxMessagesPerTurn { get; set; } = 5;

    /// <summary>单轮对话允许上传的最大文件个数。</summary>
    [SugarColumn(ColumnName = "max_files_per_turn")]
    public int MaxFilesPerTurn { get; set; } = 3;

    /// <summary>单次出站文件或媒体允许的最大体积（MiB）。</summary>
    [SugarColumn(ColumnName = "max_file_size_mb")]
    public int MaxFileSizeMb { get; set; } = 50;

    /// <summary>未显式调用出站工具时，纯短文本自动以普通消息发出的字符数上限；0 表示保持全部用长文卡片渲染。</summary>
    [SugarColumn(ColumnName = "short_plain_text_threshold")]
    public int ShortPlainTextThreshold { get; set; }
}
