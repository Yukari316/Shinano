using System.Text.RegularExpressions;
using Shinano.Framework.Plugins;

namespace Shinano.Host.Plugins;

/// <summary>
/// 宿主级跨插件 Agent 工具登记表：按插件维护登记的工具定义与启停判断，校验工具名称规范与全局唯一性。
/// 线程安全。
/// </summary>
public sealed partial class HostAgentToolRegistry
{
    private readonly Lock                         _sync    = new();
    private readonly Dictionary<string, ToolItem> _byName  = new(StringComparer.Ordinal);
    private readonly List<ToolItem>               _ordered = [];

    /// <summary>为指定插件登记一个工具；名称无效或与已有工具重名时抛出异常。</summary>
    public void Register(string pluginId, string pluginName, Func<bool> isActive, AgentToolDefinition tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        string name = tool.Name?.Trim() ?? string.Empty;
        if (!ToolNameRegex().IsMatch(name))
            throw new ArgumentException($"Agent 工具名称无效：{tool.Name}", nameof(tool));
        if (string.IsNullOrWhiteSpace(tool.DisplayName))
            throw new ArgumentException($"Agent 工具 {name} 缺少显示名", nameof(tool));
        if (string.IsNullOrWhiteSpace(tool.Description))
            throw new ArgumentException($"Agent 工具 {name} 缺少功能说明", nameof(tool));
        if (tool.ParametersSchema is null)
            throw new ArgumentException($"Agent 工具 {name} 缺少参数 Schema", nameof(tool));
        if (tool.ExecuteAsync is null)
            throw new ArgumentException($"Agent 工具 {name} 缺少执行处理器", nameof(tool));

        lock (_sync)
        {
            if (_byName.TryGetValue(name, out ToolItem? existing))
                throw new InvalidOperationException($"Agent 工具名称 {name} 已被插件 {existing.PluginId} 登记");

            ToolItem item = new()
            {
                PluginId   = pluginId,
                PluginName = pluginName,
                IsActive   = isActive,
                Definition = tool
            };
            _byName[name] = item;
            _ordered.Add(item);
        }
    }

    /// <summary>清空指定插件已登记的全部工具（用于初始化失败重试前清理）。</summary>
    public void ResetPlugin(string pluginId)
    {
        lock (_sync)
        {
            for (int i = _ordered.Count - 1; i >= 0; i--)
            {
                if (!string.Equals(_ordered[i].PluginId, pluginId, StringComparison.Ordinal)) continue;
                _byName.Remove(_ordered[i].Definition.Name);
                _ordered.RemoveAt(i);
            }
        }
    }

    /// <summary>返回当前已启用插件登记的全部可用工具。</summary>
    public IReadOnlyList<RegisteredAgentTool> GetAvailableTools()
    {
        lock (_sync)
        {
            List<RegisteredAgentTool> result = [];
            foreach (ToolItem item in _ordered)
            {
                if (!item.IsActive()) continue;
                result.Add(ToRegistered(item, enabled: true));
            }

            return result;
        }
    }

    /// <summary>返回全部已登记工具（含所属插件当前启停状态）。</summary>
    public IReadOnlyList<RegisteredAgentTool> GetRegisteredTools()
    {
        lock (_sync)
        {
            List<RegisteredAgentTool> result = new(_ordered.Count);
            foreach (ToolItem item in _ordered)
                result.Add(ToRegistered(item, enabled: item.IsActive()));
            return result;
        }
    }

    private static RegisteredAgentTool ToRegistered(ToolItem item, bool enabled) =>
        new()
        {
            PluginId      = item.PluginId,
            PluginName    = item.PluginName,
            PluginEnabled = enabled,
            Definition    = item.Definition
        };

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.:-]{0,63}$")]
    private static partial Regex ToolNameRegex();

    private sealed class ToolItem
    {
        public required string              PluginId   { get; init; }
        public required string              PluginName { get; init; }
        public required Func<bool>          IsActive   { get; init; }
        public required AgentToolDefinition Definition { get; init; }
    }
}
