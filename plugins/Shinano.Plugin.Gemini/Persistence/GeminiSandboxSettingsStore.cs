using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using SqlSugar;

namespace Shinano.Plugin.Gemini.Persistence;

/// <summary>Gemini 沙箱与网络策略配置存储：位于全局 schema，启动加载入内存，保存后即时生效并通知活跃沙箱刷新网络策略。</summary>
public sealed class GeminiSandboxSettingsStore
{
    private readonly IPluginInitializationContext        _context;
    private readonly ILogger<GeminiSandboxSettingsStore> _logger;
    private readonly SemaphoreSlim                       _saving = new(1, 1);
    private volatile GeminiSandboxSettingsRecord         _current = new();

    /// <summary>配置更新后触发，供沙箱管理器实时热更新所有活跃会话的网络策略。</summary>
    public event Action<GeminiSandboxSettingsRecord>? SettingsChanged;

    /// <summary>创建存储。</summary>
    public GeminiSandboxSettingsStore(IPluginInitializationContext context, ILogger<GeminiSandboxSettingsStore> logger)
    {
        _context = context;
        _logger  = logger;
    }

    private ISqlSugarClient Database => _context.Database.Global;

    /// <summary>当前生效的沙箱配置。</summary>
    public GeminiSandboxSettingsRecord Current => _current;

    /// <summary>创建缺失的表并加载现有设置。</summary>
    public async Task LoadAsync()
    {
        Database.CodeFirst.InitTables<GeminiSandboxSettingsRecord>();
        GeminiSandboxSettingsRecord? existing = await Database.Queryable<GeminiSandboxSettingsRecord>()
                                                              .FirstAsync(record => record.Id == GeminiSandboxSettingsRecord.SINGLETON_ID);
        _current = existing ?? new GeminiSandboxSettingsRecord();
    }

    /// <summary>保存规范化后的沙箱与网络策略配置并立即生效。</summary>
    public async Task SaveAsync(GeminiSandboxSettingsRecord record)
    {
        GeminiSandboxSettingsRecord normalized = Normalize(record);
        await _saving.WaitAsync();
        try
        {
            await Database.Storageable(normalized).ExecuteCommandAsync();
            _current = normalized;
        }
        finally
        {
            _saving.Release();
        }

        _logger.LogInformation(
            "面板修改 Gemini 沙箱配置：enabled={Enabled}，allowNetwork={AllowNetwork}，blockPrivate={BlockPrivate}，denyCidrs={DenyCidrs}，allowCidrs={AllowCidrs}",
            normalized.Enabled,
            normalized.AllowNetwork,
            normalized.BlockPrivateNetworks,
            normalized.GetDenyCidrs().Length,
            normalized.GetAllowCidrs().Length);
        SettingsChanged?.Invoke(normalized);
    }

    /// <summary>校验一条 CIDR 或单 IP 规则（如 <c>192.0.2.0/24</c>、<c>2001:db8::/32</c> 或 <c>192.0.2.1</c>）。</summary>
    public static bool TryValidateCidr(string raw, out string normalized, out string error)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            normalized = string.Empty;
            error      = "网段不能为空";
            return false;
        }

        int slash = trimmed.IndexOf('/', StringComparison.Ordinal);
        string ipPart = slash >= 0 ? trimmed[..slash].Trim() : trimmed;
        if (!IPAddress.TryParse(ipPart, out IPAddress? ip))
        {
            normalized = string.Empty;
            error      = $"无效的 IP 地址：{raw}";
            return false;
        }

        int maxPrefix = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        int prefix = maxPrefix;
        if (slash >= 0)
        {
            string prefixStr = trimmed[(slash + 1)..].Trim();
            if (!int.TryParse(prefixStr, out prefix) || prefix < 0 || prefix > maxPrefix)
            {
                normalized = string.Empty;
                error      = $"无效的 CIDR 前缀长度：{raw}（须在 0 到 {maxPrefix} 之间）";
                return false;
            }
        }

        normalized = $"{ip}/{prefix}";
        error      = string.Empty;
        return true;
    }

    /// <summary>校验一条域名匹配规则（如 <c>api.example.com</c> 或 <c>*.example.com</c>）。</summary>
    public static bool TryValidateDomainPattern(string raw, out string normalized, out string error)
    {
        string trimmed = raw.Trim().TrimEnd('.').ToLowerInvariant();
        if (trimmed.Length == 0 || trimmed.Length > 253)
        {
            normalized = string.Empty;
            error      = $"无效的域名规则：{raw}";
            return false;
        }

        string body = trimmed.StartsWith("*.", StringComparison.Ordinal) ? trimmed[2..] : trimmed;
        if (body.Length == 0 || body.Contains('*', StringComparison.Ordinal) || body.Contains('/', StringComparison.Ordinal) || body.Contains(' ', StringComparison.Ordinal))
        {
            normalized = string.Empty;
            error      = $"无效的域名规则（只支持精确域名或 *.domain 形式）：{raw}";
            return false;
        }

        foreach (char ch in body)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-'))
            {
                normalized = string.Empty;
                error      = $"域名规则包含非法字符：{raw}";
                return false;
            }
        }

        normalized = trimmed;
        error      = string.Empty;
        return true;
    }

    private static GeminiSandboxSettingsRecord Normalize(GeminiSandboxSettingsRecord input) =>
        new()
        {
            Id                     = GeminiSandboxSettingsRecord.SINGLETON_ID,
            Enabled                = input.Enabled,
            MaxConcurrentSandboxes = Math.Clamp(input.MaxConcurrentSandboxes, 1, 32),
            MemoryLimitMb          = Math.Clamp(input.MemoryLimitMb, 32, 2048),
            VfsQuotaMb             = Math.Clamp(input.VfsQuotaMb, 16, 2048),
            ExecTimeoutSeconds     = Math.Clamp(input.ExecTimeoutSeconds, 5, 600),
            EnableL3               = input.EnableL3,
            AllowNetwork           = input.AllowNetwork,
            BlockPrivateNetworks   = input.BlockPrivateNetworks,
            ProxyUrl               = (input.ProxyUrl ?? string.Empty).Trim(),
            DenyCidrsJson          = input.DenyCidrsJson ?? "[]",
            AllowCidrsJson         = input.AllowCidrsJson ?? "[]",
            DenyDomainsJson        = input.DenyDomainsJson ?? "[]",
            AllowDomainsJson       = input.AllowDomainsJson ?? "[]",
            NativeLibraryPath      = (input.NativeLibraryPath ?? string.Empty).Trim(),
            WasmAssetsPath         = (input.WasmAssetsPath ?? string.Empty).Trim()
        };
}
