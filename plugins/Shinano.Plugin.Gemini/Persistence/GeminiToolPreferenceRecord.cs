using SqlSugar;

namespace Shinano.Plugin.Gemini.Persistence;

/// <summary>
/// 管理员对单个 Agent 工具的显式启用/禁用记录，位于全局 schema。
/// 未记录的工具遵循默认规则：只读工具自动启用，有副作用工具默认禁用；
/// 管理员在面板手动移除只读工具时写入 <c>Enabled = false</c>，重启后不会再次自动启用。
/// </summary>
[SugarTable("gemini_tool_preference")]
public sealed class GeminiToolPreferenceRecord
{
    /// <summary>工具唯一名称。</summary>
    [SugarColumn(ColumnName = "tool_name", Length = 64, IsPrimaryKey = true)]
    public string ToolName { get; set; } = string.Empty;

    /// <summary>是否显式启用。</summary>
    [SugarColumn(ColumnName = "enabled")]
    public bool Enabled { get; set; }

    /// <summary>最后修改时间（UTC）。</summary>
    [SugarColumn(ColumnName = "updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}
