namespace Shinano.Framework.Plugins;

/// <summary>
/// 宿主托管的跨插件 Agent 工具登记与发现能力。
/// 业务插件在 <see cref="IShinanoPlugin.InitializeAsync" /> 中登记工具，宿主随提供插件启停及宿主全局开关统一控制可用性；
/// 消费方插件（如 Gemini）经此接口发现可用工具并上报工具使用策略，以便宿主管理面板展示“被哪些插件使用”。
/// </summary>
public interface IPluginAgentTools
{
    /// <summary>
    /// 登记一个 Agent 工具。只能在 <see cref="IShinanoPlugin.InitializeAsync" /> 中调用；
    /// 工具名称须全局唯一且满足模型函数名规范（字母或下划线开头，仅含字母、数字、下划线、点、冒号或短横线，最长 64 字符）。
    /// </summary>
    void Register(AgentToolDefinition tool);

    /// <summary>
    /// 登记当前插件为 Agent 工具消费方，用于在宿主「Agent 工具」管理页实时展示每个工具被哪些插件选用。
    /// 只能在 <see cref="IShinanoPlugin.InitializeAsync" /> 中调用。
    /// </summary>
    /// <param name="isConsumerEnabled">判断当前插件自身的 Tool Call 总开关是否开启。</param>
    /// <param name="usesTool">判断指定已登记工具当前是否被本插件选用。</param>
    void RegisterConsumer(Func<bool> isConsumerEnabled, Func<RegisteredAgentTool, bool> usesTool);

    /// <summary>返回当前实际可用的全部工具（提供插件已启用且宿主层全局已启用）。</summary>
    IReadOnlyList<RegisteredAgentTool> GetAvailableTools();

    /// <summary>返回全部已初始化插件登记的工具（含版本、提供插件启停状态与宿主全局启停状态），供管理面板展示配置状态。</summary>
    IReadOnlyList<RegisteredAgentTool> GetRegisteredTools();
}
