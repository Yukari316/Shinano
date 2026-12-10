using System.Text.RegularExpressions;
using Shinano.Framework.Plugins;

namespace Shinano.Host.Plugins;

/// <summary>
/// 宿主级跨插件 Agent 工具登记表：维护工具定义、版本号、持久化全局启停覆盖状态以及消费方插件使用关系。
/// 线程安全；查询快照时在锁外执行插件回调，避免死锁或单个插件异常拖垮面板。
/// </summary>
public sealed partial class HostAgentToolRegistry
{
    private readonly Lock                         _sync            = new();
    private readonly Dictionary<string, ToolItem> _byName          = new(StringComparer.Ordinal);
    private readonly List<ToolItem>               _ordered         = [];
    private readonly Dictionary<string, bool>     _persistedStates = new(StringComparer.Ordinal);
    private readonly List<ConsumerItem>           _consumers       = [];

    /// <summary>加载数据库持久化的工具全局启停覆盖状态。</summary>
    public void LoadPersistedStates(IReadOnlyDictionary<string, bool> states)
    {
        ArgumentNullException.ThrowIfNull(states);
        lock (_sync)
        {
            _persistedStates.Clear();
            foreach (KeyValuePair<string, bool> pair in states)
                _persistedStates[pair.Key] = pair.Value;
        }
    }

    /// <summary>为指定插件登记一个工具；名称无效或与已有工具重名时抛出异常。</summary>
    public void Register(
        string              pluginId,
        string              pluginName,
        string              pluginVersion,
        Func<bool>          isActive,
        AgentToolDefinition tool)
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

        string resolvedVersion = !string.IsNullOrWhiteSpace(tool.Version)
            ? tool.Version.Trim()
            : pluginVersion.Trim();

        lock (_sync)
        {
            if (_byName.TryGetValue(name, out ToolItem? existing))
                throw new InvalidOperationException($"Agent 工具名称 {name} 已被插件 {existing.PluginId} 登记");

            ToolItem item = new()
            {
                PluginId   = pluginId,
                PluginName = pluginName,
                Version    = resolvedVersion,
                IsActive   = isActive,
                Definition = tool
            };
            _byName[name] = item;
            _ordered.Add(item);
        }
    }

    /// <summary>登记消费方插件的使用策略回调；同一插件重复登记时覆盖旧登记。</summary>
    public void RegisterConsumer(
        string                            pluginId,
        string                            pluginName,
        Func<bool>                        isActive,
        Func<bool>                        isConsumerEnabled,
        Func<RegisteredAgentTool, bool>   usesTool)
    {
        ArgumentNullException.ThrowIfNull(isConsumerEnabled);
        ArgumentNullException.ThrowIfNull(usesTool);

        lock (_sync)
        {
            _consumers.RemoveAll(item => string.Equals(item.PluginId, pluginId, StringComparison.Ordinal));
            _consumers.Add(
                new ConsumerItem
                {
                    PluginId          = pluginId,
                    PluginName        = pluginName,
                    IsActive          = isActive,
                    IsConsumerEnabled = isConsumerEnabled,
                    UsesTool          = usesTool
                });
        }
    }

    /// <summary>清空指定插件已登记的全部工具与消费方声明（用于初始化失败重试前清理）。</summary>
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

            _consumers.RemoveAll(item => string.Equals(item.PluginId, pluginId, StringComparison.Ordinal));
        }
    }

    /// <summary>查找指定工具所属的提供方插件 ID。</summary>
    public bool TryFindOwnerPluginId(string toolName, out string pluginId)
    {
        lock (_sync)
        {
            if (_byName.TryGetValue(toolName, out ToolItem? item))
            {
                pluginId = item.PluginId;
                return true;
            }
        }

        pluginId = string.Empty;
        return false;
    }

    /// <summary>更新指定工具在内存中的宿主全局启停状态。</summary>
    public bool SetHostEnabled(string toolName, bool enabled)
    {
        lock (_sync)
        {
            if (!_byName.ContainsKey(toolName)) return false;
            _persistedStates[toolName] = enabled;
            return true;
        }
    }

    /// <summary>返回当前实际可用的全部工具（提供插件已启用且宿主层全局已启用）。</summary>
    public IReadOnlyList<RegisteredAgentTool> GetAvailableTools()
    {
        List<(ToolItem Item, bool HostEnabled)> snapshot = CaptureTools();
        List<RegisteredAgentTool> result = [];
        foreach ((ToolItem item, bool hostEnabled) in snapshot)
        {
            if (!hostEnabled || !item.IsActive()) continue;
            result.Add(ToRegistered(item, pluginEnabled: true, hostEnabled: true));
        }

        return result;
    }

    /// <summary>返回全部已登记工具（含版本、提供插件启停状态与宿主全局启停状态）。</summary>
    public IReadOnlyList<RegisteredAgentTool> GetRegisteredTools()
    {
        List<(ToolItem Item, bool HostEnabled)> snapshot = CaptureTools();
        List<RegisteredAgentTool> result = new(snapshot.Count);
        foreach ((ToolItem item, bool hostEnabled) in snapshot)
            result.Add(ToRegistered(item, item.IsActive(), hostEnabled));
        return result;
    }

    /// <summary>返回面向宿主管理面板的工具快照列表（含版本、宿主全局开关与消费插件列表）。</summary>
    public IReadOnlyList<AgentToolSnapshot> GetSnapshots()
    {
        List<(ToolItem Item, bool HostEnabled)> tools;
        List<ConsumerItem> consumers;
        lock (_sync)
        {
            tools = new List<(ToolItem, bool)>(_ordered.Count);
            foreach (ToolItem item in _ordered)
                tools.Add((item, ResolveHostEnabledLocked(item)));
            consumers = [.. _consumers];
        }

        // 在锁外先评估消费插件状态，避免重复调用并隔离单个消费插件的异常。
        List<(ConsumerItem Consumer, bool PluginEnabled, bool Active)> evaluatedConsumers = new(consumers.Count);
        foreach (ConsumerItem consumer in consumers)
        {
            bool pluginEnabled = SafeInvoke(consumer.IsActive);
            bool consumerEnabled = SafeInvoke(consumer.IsConsumerEnabled);
            evaluatedConsumers.Add((consumer, pluginEnabled, consumerEnabled));
        }

        List<AgentToolSnapshot> snapshots = new(tools.Count);
        foreach ((ToolItem item, bool hostEnabled) in tools.OrderBy(t => t.Item.PluginName, StringComparer.CurrentCulture)
                                                           .ThenBy(t => t.Item.Definition.DisplayName, StringComparer.CurrentCulture))
        {
            bool pluginEnabled = SafeInvoke(item.IsActive);
            RegisteredAgentTool registered = ToRegistered(item, pluginEnabled, hostEnabled);

            List<AgentToolConsumerSnapshot> toolConsumers = [];
            foreach ((ConsumerItem consumer, bool consumerPluginEnabled, bool consumerEnabled) in evaluatedConsumers)
            {
                if (!consumerEnabled) continue;
                if (!SafeInvoke(() => consumer.UsesTool(registered))) continue;
                toolConsumers.Add(
                    new AgentToolConsumerSnapshot
                    {
                        PluginId      = consumer.PluginId,
                        PluginName    = consumer.PluginName,
                        PluginEnabled = consumerPluginEnabled
                    });
            }

            toolConsumers.Sort((left, right) => StringComparer.CurrentCulture.Compare(left.PluginName, right.PluginName));

            snapshots.Add(
                new AgentToolSnapshot
                {
                    Name             = item.Definition.Name,
                    DisplayName      = item.Definition.DisplayName,
                    Description      = item.Definition.Description,
                    Version          = item.Version,
                    PluginId         = item.PluginId,
                    PluginName       = item.PluginName,
                    PluginEnabled    = pluginEnabled,
                    HostEnabled      = hostEnabled,
                    EffectiveEnabled = pluginEnabled && hostEnabled,
                    IsReadOnly       = item.Definition.IsReadOnly,
                    AllowedSessions  = FormatAllowedSessions(item.Definition.AllowedSessions),
                    Consumers        = toolConsumers
                });
        }

        return snapshots;
    }

    private List<(ToolItem Item, bool HostEnabled)> CaptureTools()
    {
        lock (_sync)
        {
            List<(ToolItem, bool)> list = new(_ordered.Count);
            foreach (ToolItem item in _ordered)
                list.Add((item, ResolveHostEnabledLocked(item)));
            return list;
        }
    }

    // 宿主层沿用分级默认：有持久化覆盖记录时以记录为准，否则只读工具默认启用、有副作用工具默认停用。
    private bool ResolveHostEnabledLocked(ToolItem item) =>
        _persistedStates.TryGetValue(item.Definition.Name, out bool explicitEnabled)
            ? explicitEnabled
            : item.Definition.IsReadOnly;

    private static RegisteredAgentTool ToRegistered(ToolItem item, bool pluginEnabled, bool hostEnabled) =>
        new()
        {
            PluginId      = item.PluginId,
            PluginName    = item.PluginName,
            Version       = item.Version,
            PluginEnabled = pluginEnabled,
            HostEnabled   = hostEnabled,
            Definition    = item.Definition
        };

    private static string[] FormatAllowedSessions(AgentSessionKind sessions)
    {
        List<string> labels = [];
        if (sessions.HasFlag(AgentSessionKind.GroupShared)) labels.Add("groupShared");
        if (sessions.HasFlag(AgentSessionKind.GroupPersonal)) labels.Add("groupPersonal");
        if (sessions.HasFlag(AgentSessionKind.Private)) labels.Add("private");
        return [.. labels];
    }

    private static bool SafeInvoke(Func<bool> func)
    {
        try
        {
            return func();
        }
        catch
        {
            return false;
        }
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.:-]{0,63}$")]
    private static partial Regex ToolNameRegex();

    private sealed class ToolItem
    {
        public required string              PluginId   { get; init; }
        public required string              PluginName { get; init; }
        public required string              Version    { get; init; }
        public required Func<bool>          IsActive   { get; init; }
        public required AgentToolDefinition Definition { get; init; }
    }

    private sealed class ConsumerItem
    {
        public required string                          PluginId          { get; init; }
        public required string                          PluginName        { get; init; }
        public required Func<bool>                      IsActive          { get; init; }
        public required Func<bool>                      IsConsumerEnabled { get; init; }
        public required Func<RegisteredAgentTool, bool> UsesTool          { get; init; }
    }
}
