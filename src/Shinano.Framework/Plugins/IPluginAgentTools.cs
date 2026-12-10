namespace Shinano.Framework.Plugins;

/// <summary>
/// 宿主托管的跨插件 Agent 工具登记与发现能力。
/// 业务插件在 <see cref="IShinanoPlugin.InitializeAsync" /> 中登记工具，宿主随提供插件的启停自动生效或下线其工具；
/// 消费方插件（如 Gemini）统一经此接口发现可用工具并在自身界面管理启用策略。
/// </summary>
public interface IPluginAgentTools
{
    /// <summary>
    /// 登记一个 Agent 工具。只能在 <see cref="IShinanoPlugin.InitializeAsync" /> 中调用；
    /// 工具名称须全局唯一且满足模型函数名规范（字母或下划线开头，仅含字母、数字、下划线、点、冒号或短横线，最长 64 字符）。
    /// </summary>
    void Register(AgentToolDefinition tool);

    /// <summary>返回当前已启用插件登记的全部可用工具。</summary>
    IReadOnlyList<RegisteredAgentTool> GetAvailableTools();

    /// <summary>返回全部已初始化插件登记的工具（含所属插件当前启停状态），供管理面板展示配置状态。</summary>
    IReadOnlyList<RegisteredAgentTool> GetRegisteredTools();
}
