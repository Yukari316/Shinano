using SqlSugar;

namespace Shinano.Plugin.Gemini.Persistence;

/// <summary>Gemini Tool Call 全局开关配置，位于全局 schema。</summary>
[SugarTable("gemini_tool_config")]
public sealed class GeminiToolConfigRecord
{
    /// <summary>单行配置主键。</summary>
    public const int SINGLETON_ID = 1;

    /// <summary>主键，固定为 <see cref="SINGLETON_ID" />。</summary>
    [SugarColumn(ColumnName = "id", IsPrimaryKey = true)]
    public int Id { get; set; } = SINGLETON_ID;

    /// <summary>是否开启自定义 Agent 工具调用总开关（默认开启）。</summary>
    [SugarColumn(ColumnName = "tool_call_enabled")]
    public bool ToolCallEnabled { get; set; } = true;
}
