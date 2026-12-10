namespace Shinano.Host.Plugins;

/// <summary>宿主管理面板展示的单个 Agent 工具快照。</summary>
public sealed class AgentToolSnapshot
{
    /// <summary>工具全局唯一名称。</summary>
    public required string Name { get; init; }

    /// <summary>面向管理面板展示的中文显示名。</summary>
    public required string DisplayName { get; init; }

    /// <summary>工具功能说明。</summary>
    public required string Description { get; init; }

    /// <summary>工具生效版本号（优先取工具独立声明，否则继承提供方插件版本）。</summary>
    public required string Version { get; init; }

    /// <summary>提供该工具的插件 ID。</summary>
    public required string PluginId { get; init; }

    /// <summary>提供该工具的插件名称。</summary>
    public required string PluginName { get; init; }

    /// <summary>提供该工具的插件当前是否处于启用状态。</summary>
    public required bool PluginEnabled { get; init; }

    /// <summary>宿主层全局开关是否启用该工具。</summary>
    public required bool HostEnabled { get; init; }

    /// <summary>当前是否实际可用（提供方插件已启用且宿主层全局已启用）。</summary>
    public required bool EffectiveEnabled { get; init; }

    /// <summary>是否为只读工具；false 表示可能产生外部副作用。</summary>
    public required bool IsReadOnly { get; init; }

    /// <summary>允许调用该工具的会话范围标识（<c>groupShared</c>、<c>groupPersonal</c>、<c>private</c>）。</summary>
    public required string[] AllowedSessions { get; init; }

    /// <summary>当前选用该工具的消费方插件列表。</summary>
    public required IReadOnlyList<AgentToolConsumerSnapshot> Consumers { get; init; }
}

/// <summary>正在使用某个 Agent 工具的消费方插件信息。</summary>
public sealed class AgentToolConsumerSnapshot
{
    /// <summary>消费方插件 ID。</summary>
    public required string PluginId { get; init; }

    /// <summary>消费方插件名称。</summary>
    public required string PluginName { get; init; }

    /// <summary>消费方插件当前是否处于启用状态。</summary>
    public required bool PluginEnabled { get; init; }
}

/// <summary>切换宿主 Agent 工具全局开关的结果状态。</summary>
public enum AgentToolUpdateStatus
{
    /// <summary>更新成功。</summary>
    Updated,

    /// <summary>未找到指定名称的工具。</summary>
    NotFound,

    /// <summary>数据库离线，当前不允许修改。</summary>
    Suspended
}

/// <summary>切换宿主 Agent 工具全局开关的返回值。</summary>
public sealed class AgentToolUpdateResult
{
    /// <summary>结果状态。</summary>
    public required AgentToolUpdateStatus Status { get; init; }

    /// <summary>失败时的说明；成功时为 null。</summary>
    public string? Error { get; init; }
}
