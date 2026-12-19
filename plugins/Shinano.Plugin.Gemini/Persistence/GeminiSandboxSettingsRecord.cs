using System.Text.Json;
using SqlSugar;

namespace Shinano.Plugin.Gemini.Persistence;

/// <summary>Gemini 沙箱运行时与网络策略配置，位于全局 schema。</summary>
[SugarTable("gemini_sandbox_settings")]
public sealed class GeminiSandboxSettingsRecord
{
    /// <summary>单行配置主键。</summary>
    public const int SINGLETON_ID = 1;

    /// <summary>主键，固定为 <see cref="SINGLETON_ID" />。</summary>
    [SugarColumn(ColumnName = "id", IsPrimaryKey = true)]
    public int Id { get; set; } = SINGLETON_ID;

    /// <summary>是否启用沙箱运行时。</summary>
    [SugarColumn(ColumnName = "enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>全局允许同时存在的活跃沙箱会话上限。</summary>
    [SugarColumn(ColumnName = "max_concurrent_sandboxes")]
    public int MaxConcurrentSandboxes { get; set; } = 4;

    /// <summary>单个沙箱实例内存上限（MiB）。</summary>
    [SugarColumn(ColumnName = "memory_limit_mb")]
    public int MemoryLimitMb { get; set; } = 128;

    /// <summary>单个沙箱虚拟文件系统容量上限（MiB）。</summary>
    [SugarColumn(ColumnName = "vfs_quota_mb")]
    public int VfsQuotaMb { get; set; } = 128;

    /// <summary>单次沙箱脚本或命令执行超时秒数。</summary>
    [SugarColumn(ColumnName = "exec_timeout_seconds")]
    public int ExecTimeoutSeconds { get; set; } = 120;

    /// <summary>是否启用 L3 Linux 微虚拟机层（预留开关，阶段二接入后生效）。</summary>
    [SugarColumn(ColumnName = "enable_l3")]
    public bool EnableL3 { get; set; }

    /// <summary>是否允许沙箱发起出站网络请求。</summary>
    [SugarColumn(ColumnName = "allow_network")]
    public bool AllowNetwork { get; set; } = true;

    /// <summary>是否默认拦截内网、回环、链路本地与保留网段。</summary>
    [SugarColumn(ColumnName = "block_private_networks")]
    public bool BlockPrivateNetworks { get; set; } = true;

    /// <summary>沙箱专用的可选 HTTP 代理地址。</summary>
    [SugarColumn(ColumnName = "proxy_url", Length = 512, IsNullable = true)]
    public string? ProxyUrl { get; set; } = string.Empty;

    /// <summary>自定义禁止访问网段 CIDR 列表（JSON 字符串数组）。</summary>
    [SugarColumn(ColumnName = "deny_cidrs_json", ColumnDataType = "text", IsNullable = true)]
    public string? DenyCidrsJson { get; set; } = "[]";

    /// <summary>自定义显式放行网段 CIDR 列表（JSON 字符串数组）。</summary>
    [SugarColumn(ColumnName = "allow_cidrs_json", ColumnDataType = "text", IsNullable = true)]
    public string? AllowCidrsJson { get; set; } = "[]";

    /// <summary>自定义禁止访问域名规则列表（JSON 字符串数组，支持精确域名与 <c>*.example.com</c>）。</summary>
    [SugarColumn(ColumnName = "deny_domains_json", ColumnDataType = "text", IsNullable = true)]
    public string? DenyDomainsJson { get; set; } = "[]";

    /// <summary>自定义仅允许访问域名规则列表（JSON 字符串数组；非空时白名单模式）。</summary>
    [SugarColumn(ColumnName = "allow_domains_json", ColumnDataType = "text", IsNullable = true)]
    public string? AllowDomainsJson { get; set; } = "[]";

    /// <summary>可选：覆盖 <c>nanocell_ffi</c> 动态库路径（留空时自动在插件目录与部署目录探测）。</summary>
    [SugarColumn(ColumnName = "native_library_path", Length = 512, IsNullable = true)]
    public string? NativeLibraryPath { get; set; } = string.Empty;

    /// <summary>可选：覆盖 L2 Bash 工具箱 <c>wasm/</c> 目录路径（留空时自动探测）。</summary>
    [SugarColumn(ColumnName = "wasm_assets_path", Length = 512, IsNullable = true)]
    public string? WasmAssetsPath { get; set; } = string.Empty;

    /// <summary>解析自定义禁止网段数组。</summary>
    public string[] GetDenyCidrs() => DeserializeList(DenyCidrsJson);

    /// <summary>解析自定义放行网段数组。</summary>
    public string[] GetAllowCidrs() => DeserializeList(AllowCidrsJson);

    /// <summary>解析自定义禁止域名数组。</summary>
    public string[] GetDenyDomains() => DeserializeList(DenyDomainsJson);

    /// <summary>解析自定义允许域名数组。</summary>
    public string[] GetAllowDomains() => DeserializeList(AllowDomainsJson);

    /// <summary>将字符串规则列表序列化为 JSON。</summary>
    public static string SerializeList(IEnumerable<string>? items) =>
        JsonSerializer.Serialize(items is null ? [] : items.ToArray());

    private static string[] DeserializeList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
