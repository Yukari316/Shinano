using Shinano.Framework.Plugins;

namespace Shinano.Host.Plugins.Capabilities;

/// <summary>单个插件的 Agent 工具能力：初始化期间允许向宿主登记工具与消费策略，结束后封存，并转发全局发现查询。</summary>
internal sealed class PluginAgentTools : IPluginAgentTools
{
    private readonly string                _pluginId;
    private readonly string                _pluginName;
    private readonly string                _pluginVersion;
    private readonly HostAgentToolRegistry _registry;
    private readonly Func<bool>            _isActive;
    private volatile bool                  _sealed;

    /// <summary>创建能力对象。</summary>
    public PluginAgentTools(
        string                pluginId,
        string                pluginName,
        string                pluginVersion,
        HostAgentToolRegistry registry,
        Func<bool>            isActive)
    {
        _pluginId      = pluginId;
        _pluginName    = pluginName;
        _pluginVersion = pluginVersion;
        _registry      = registry;
        _isActive      = isActive;
    }

    /// <inheritdoc />
    public void Register(AgentToolDefinition tool)
    {
        if (_sealed) throw new InvalidOperationException("Agent 工具只能在插件初始化期间登记");
        _registry.Register(_pluginId, _pluginName, _pluginVersion, _isActive, tool);
    }

    /// <inheritdoc />
    public void RegisterConsumer(Func<bool> isConsumerEnabled, Func<RegisteredAgentTool, bool> usesTool)
    {
        if (_sealed) throw new InvalidOperationException("Agent 工具消费方只能在插件初始化期间登记");
        _registry.RegisterConsumer(_pluginId, _pluginName, _isActive, isConsumerEnabled, usesTool);
    }

    /// <inheritdoc />
    public IReadOnlyList<RegisteredAgentTool> GetAvailableTools() => _registry.GetAvailableTools();

    /// <inheritdoc />
    public IReadOnlyList<RegisteredAgentTool> GetRegisteredTools() => _registry.GetRegisteredTools();

    /// <summary>结束登记。</summary>
    public void Seal() => _sealed = true;

    /// <summary>清空本插件在失败初始化中留下的工具与消费方登记。</summary>
    public void Reset() => _registry.ResetPlugin(_pluginId);
}
