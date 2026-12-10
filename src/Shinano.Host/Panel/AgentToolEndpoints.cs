using Shinano.Host.Plugins;

namespace Shinano.Host.Panel;

/// <summary>宿主级 Agent 工具管理 API：查询全部已登记工具与切换宿主全局启停状态。</summary>
internal static class AgentToolEndpoints
{
    /// <summary>返回全部已登记的 Agent 工具快照。</summary>
    internal static IReadOnlyList<AgentToolSnapshot> List(PluginRuntime plugins) => plugins.GetAgentTools();

    /// <summary>在宿主层全局启用指定 Agent 工具。</summary>
    internal static Task<IResult> EnableAsync(string name, PluginRuntime plugins, CancellationToken cancellationToken) =>
        SetEnabledAsync(name, enabled: true, plugins, cancellationToken);

    /// <summary>在宿主层全局停用指定 Agent 工具。</summary>
    internal static Task<IResult> DisableAsync(string name, PluginRuntime plugins, CancellationToken cancellationToken) =>
        SetEnabledAsync(name, enabled: false, plugins, cancellationToken);

    private static async Task<IResult> SetEnabledAsync(
        string            name,
        bool              enabled,
        PluginRuntime     plugins,
        CancellationToken cancellationToken)
    {
        AgentToolUpdateResult result = await plugins.SetAgentToolEnabledAsync(name, enabled, cancellationToken);
        return result.Status switch
        {
            AgentToolUpdateStatus.Updated   => Results.NoContent(),
            AgentToolUpdateStatus.NotFound  => PanelResults.Error(StatusCodes.Status404NotFound, result.Error ?? "Agent 工具不存在"),
            _                               => PanelResults.Error(StatusCodes.Status409Conflict, result.Error ?? "当前不允许修改 Agent 工具状态")
        };
    }
}
