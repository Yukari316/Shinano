using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using SqlSugar;

namespace Shinano.Plugin.Gemini.Persistence;

/// <summary>
/// Gemini Agent 工具启停策略存储：维护全局总开关与单工具显式覆盖状态（位于全局 schema，启动载入内存，保存即时生效）。
/// 线程安全。
/// </summary>
public sealed class GeminiToolSettingsStore
{
    // 由 Gemini 自身专用设置卡片独立托管开关的内置工具：未显式禁用时默认随对应功能卡片开关生效。
    private static readonly HashSet<string> BuiltInCardManagedTools = new(StringComparer.Ordinal)
    {
        "gemini_sandbox_exec",
        "gemini_sandbox_files",
        "gemini_send_message",
        "gemini_tts_synthesize",
        "gemini_tts_clone"
    };

    private readonly IPluginInitializationContext     _context;
    private readonly ILogger<GeminiToolSettingsStore> _logger;
    private readonly SemaphoreSlim                    _saving      = new(1, 1);
    private readonly Lock                             _sync        = new();
    private readonly Dictionary<string, bool>         _preferences = new(StringComparer.Ordinal);
    private          bool                             _toolCallEnabled = true;

    /// <summary>创建存储。</summary>
    public GeminiToolSettingsStore(IPluginInitializationContext context, ILogger<GeminiToolSettingsStore> logger)
    {
        _context = context;
        _logger  = logger;
    }

    private ISqlSugarClient Database => _context.Database.Global;

    /// <summary>是否开启 Tool Call 总开关。</summary>
    public bool ToolCallEnabled
    {
        get
        {
            lock (_sync)
            {
                return _toolCallEnabled;
            }
        }
    }

    /// <summary>创建缺失的表并加载全部工具配置。</summary>
    public async Task LoadAsync()
    {
        Database.CodeFirst.InitTables<GeminiToolConfigRecord, GeminiToolPreferenceRecord>();
        GeminiToolConfigRecord? config = await Database.Queryable<GeminiToolConfigRecord>()
                                                       .FirstAsync(row => row.Id == GeminiToolConfigRecord.SINGLETON_ID);
        List<GeminiToolPreferenceRecord> rows = await Database.Queryable<GeminiToolPreferenceRecord>().ToListAsync();

        lock (_sync)
        {
            _toolCallEnabled = config?.ToolCallEnabled ?? true;
            _preferences.Clear();
            foreach (GeminiToolPreferenceRecord row in rows)
                _preferences[row.ToolName] = row.Enabled;
        }
    }

    /// <summary>
    /// 判断某个工具按当前配置是否处于启用状态：有显式记录时以记录为准；
    /// 否则只读工具与由 Gemini 专用面板独立托管开关的内置工具默认启用，其他有副作用工具默认禁用。
    /// </summary>
    public bool IsToolEnabled(string toolName, bool isReadOnly)
    {
        lock (_sync)
        {
            if (_preferences.TryGetValue(toolName, out bool explicitEnabled))
                return explicitEnabled;
            return isReadOnly || BuiltInCardManagedTools.Contains(toolName);
        }
    }

    /// <summary>保存全局 Tool Call 总开关并立即生效。</summary>
    public async Task SetToolCallEnabledAsync(bool enabled)
    {
        await _saving.WaitAsync();
        try
        {
            GeminiToolConfigRecord record = new()
            {
                Id              = GeminiToolConfigRecord.SINGLETON_ID,
                ToolCallEnabled = enabled
            };
            await Database.Storageable(record).ExecuteCommandAsync();
            lock (_sync)
            {
                _toolCallEnabled = enabled;
            }
        }
        finally
        {
            _saving.Release();
        }

        _logger.LogInformation("面板修改 Gemini Tool Call 总开关：{State}", enabled ? "开启" : "关闭");
    }

    /// <summary>显式启用或禁用指定工具并立即生效。</summary>
    public async Task SetToolEnabledAsync(string toolName, bool enabled)
    {
        string normalized = toolName.Trim();
        await _saving.WaitAsync();
        try
        {
            GeminiToolPreferenceRecord record = new()
            {
                ToolName  = normalized,
                Enabled   = enabled,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await Database.Storageable(record).ExecuteCommandAsync();
            lock (_sync)
            {
                _preferences[normalized] = enabled;
            }
        }
        finally
        {
            _saving.Release();
        }

        _logger.LogInformation("面板修改 Gemini 工具开关：{ToolName} -> {State}", normalized, enabled ? "启用" : "移除");
    }
}
