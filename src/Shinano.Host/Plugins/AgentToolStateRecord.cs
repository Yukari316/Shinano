using SqlSugar;

namespace Shinano.Host.Plugins;

/// <summary>Agent 工具在宿主层的持久化全局启停状态，位于全局 schema，切换机器人账号后保留。</summary>
[SugarTable(TABLE_NAME)]
public sealed class AgentToolStateRecord
{
    /// <summary>数据表名。</summary>
    public const string TABLE_NAME = "agent_tool_state";

    /// <summary>工具全局唯一名称。</summary>
    [SugarColumn(ColumnName = "tool_name", IsPrimaryKey = true, Length = 64)]
    public string ToolName { get; set; } = string.Empty;

    /// <summary>提供该工具的插件 ID，用于在清除插件数据时一并删除。</summary>
    [SugarColumn(ColumnName = "plugin_id", Length = 64)]
    public string PluginId { get; set; } = string.Empty;

    /// <summary>宿主层是否全局允许使用该工具。</summary>
    [SugarColumn(ColumnName = "enabled")]
    public bool Enabled { get; set; }

    /// <summary>最近修改时间。</summary>
    [SugarColumn(ColumnName = "updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}
