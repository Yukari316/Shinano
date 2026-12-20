namespace Shinano.Plugin.Gemini.Panel;

/// <summary>群聊与好友私聊的响应白名单视图。</summary>
public sealed class GeminiScopesView
{
    /// <summary>群聊白名单。</summary>
    public required GeminiScopeView Group { get; init; }

    /// <summary>好友私聊白名单。</summary>
    public required GeminiScopeView Private { get; init; }
}

/// <summary>一类会话的响应白名单视图。</summary>
public sealed class GeminiScopeView
{
    /// <summary>允许响应的群号或好友 QQ 号。</summary>
    public long[] Ids { get; init; } = [];
}

/// <summary>保存一类会话白名单的请求体。</summary>
public sealed class GeminiScopeUpdate
{
    /// <summary>允许响应的群号或好友 QQ 号。</summary>
    public long[]? Ids { get; init; }
}

/// <summary>响应白名单的可选会话项。</summary>
public sealed class GeminiScopeCandidateView
{
    /// <summary>群号或好友 QQ 号。</summary>
    public required long Id { get; init; }

    /// <summary>群名或好友备注/昵称；Bot 已不在该群或已不是好友时为 null。</summary>
    public string? Name { get; init; }
}

/// <summary>当前生效的模型与思考深度视图。</summary>
public sealed class GeminiModelSettingsView
{
    /// <summary>模型 ID。</summary>
    public required string Model { get; init; }

    /// <summary>思考深度。</summary>
    public required string Effort { get; init; }

    /// <summary>当前模型允许选择的思考深度列表。</summary>
    public required IReadOnlyList<string> AllowedEfforts { get; init; }

    /// <summary>是否已配置 Gemini API Key。</summary>
    public required bool HasApiKey { get; init; }

    /// <summary>当前生效的系统提示词。</summary>
    public string SystemPrompt { get; init; } = string.Empty;
}

/// <summary>保存系统提示词的请求体。</summary>
public sealed class GeminiSystemPromptUpdate
{
    /// <summary>系统提示词内容；为空表示清除。</summary>
    public string? SystemPrompt { get; init; }
}

/// <summary>保存模型与思考深度的请求体。</summary>
public sealed class GeminiModelSettingsUpdate
{
    /// <summary>模型 ID。</summary>
    public string? Model { get; init; }

    /// <summary>思考深度。</summary>
    public string? Effort { get; init; }

    /// <summary>可选：来自模型列表的 <c>thinking</c> 能力标记。</summary>
    public bool? Thinking { get; init; }
}

/// <summary>从 Gemini API 拉取到的模型项视图。</summary>
public sealed class GeminiModelOptionView
{
    /// <summary>模型 ID。</summary>
    public required string Id { get; init; }

    /// <summary>显示名称。</summary>
    public required string DisplayName { get; init; }

    /// <summary>模型简介。</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>API 报告的是否支持思考。</summary>
    public bool? Thinking { get; init; }

    /// <summary>可选的 effort 列表。</summary>
    public required IReadOnlyList<string> AllowedEfforts { get; init; }
}

/// <summary>管理面板展示的用量统计汇总视图。</summary>
public sealed class GeminiUsageSummaryView
{
    /// <summary>统计天数窗口；0 表示全部历史。</summary>
    public required int Days { get; init; }

    /// <summary>汇总总览指标。</summary>
    public required GeminiUsageMetricsView Totals { get; init; }

    /// <summary>按模型分组的明细列表（按成本与请求数降序）。</summary>
    public required IReadOnlyList<GeminiModelUsageView> ByModel { get; init; }

    /// <summary>按日期分组的明细列表（按日期降序）。</summary>
    public required IReadOnlyList<GeminiDailyUsageView> Daily { get; init; }
}

/// <summary>一组用量汇总指标。</summary>
public sealed class GeminiUsageMetricsView
{
    /// <summary>总请求数。</summary>
    public required long RequestCount { get; init; }

    /// <summary>成功请求数。</summary>
    public required long SuccessCount { get; init; }

    /// <summary>失败请求数。</summary>
    public required long FailedCount { get; init; }

    /// <summary>总输入 token 数（含缓存命中）。</summary>
    public required long PromptTokens { get; init; }

    /// <summary>缓存命中 token 数。</summary>
    public required long CachedTokens { get; init; }

    /// <summary>可见输出 token 数。</summary>
    public required long CandidatesTokens { get; init; }

    /// <summary>思考 token 数。</summary>
    public required long ThoughtsTokens { get; init; }

    /// <summary>总计 token 数。</summary>
    public required long TotalTokens { get; init; }

    /// <summary>缓存命中率（0 到 1，输入为 0 时为 0）。</summary>
    public required double CacheHitRate { get; init; }

    /// <summary>估算成本（USD）。</summary>
    public required decimal CostUsd { get; init; }
}

/// <summary>按模型分组的用量行。</summary>
public sealed class GeminiModelUsageView
{
    /// <summary>模型 ID。</summary>
    public required string Model { get; init; }

    /// <summary>该模型的汇总指标。</summary>
    public required GeminiUsageMetricsView Metrics { get; init; }
}

/// <summary>按日期分组的用量行。</summary>
public sealed class GeminiDailyUsageView
{
    /// <summary>统计日期（<c>yyyy-MM-dd</c>）。</summary>
    public required string Date { get; init; }

    /// <summary>当日汇总指标。</summary>
    public required GeminiUsageMetricsView Metrics { get; init; }
}

/// <summary>管理面板展示的 Gemini Agent 工具配置视图。</summary>
public sealed class GeminiToolsView
{
    /// <summary>Tool Call 总开关是否开启。</summary>
    public required bool ToolCallEnabled { get; init; }

    /// <summary>当前在 Gemini 中已启用的工具列表（含所属插件已停用的条目）。</summary>
    public required IReadOnlyList<GeminiAgentToolView> EnabledTools { get; init; }

    /// <summary>可添加到 Gemini 的其他已登记工具列表。</summary>
    public required IReadOnlyList<GeminiAgentToolView> AvailableToAdd { get; init; }
}

/// <summary>单个 Agent 工具的面板视图。</summary>
public sealed class GeminiAgentToolView
{
    /// <summary>工具唯一名称。</summary>
    public required string Name { get; init; }

    /// <summary>中文显示名。</summary>
    public required string DisplayName { get; init; }

    /// <summary>功能说明。</summary>
    public required string Description { get; init; }

    /// <summary>工具生效版本号。</summary>
    public string Version { get; init; } = string.Empty;

    /// <summary>所属插件 ID。</summary>
    public required string PluginId { get; init; }

    /// <summary>所属插件名称。</summary>
    public required string PluginName { get; init; }

    /// <summary>所属插件当前是否处于启用状态。</summary>
    public required bool PluginEnabled { get; init; }

    /// <summary>宿主层是否全局允许使用该工具。</summary>
    public bool HostEnabled { get; init; } = true;

    /// <summary>是否为只读工具；false 表示可能产生外部副作用。</summary>
    public required bool IsReadOnly { get; init; }

    /// <summary>适用会话范围标识（<c>group</c>、<c>private</c>）。</summary>
    public required string[] AllowedSessions { get; init; }
}

/// <summary>切换 Tool Call 总开关的请求体。</summary>
public sealed class GeminiToolCallToggleUpdate
{
    /// <summary>是否开启总开关。</summary>
    public bool Enabled { get; init; }
}

/// <summary>添加或移除单个 Agent 工具的请求体。</summary>
public sealed class GeminiToolItemUpdate
{
    /// <summary>是否启用该工具。</summary>
    public bool Enabled { get; init; }
}

/// <summary>沙箱与网络策略面板视图。</summary>
public sealed class GeminiSandboxSettingsView
{
    /// <summary>是否启用沙箱运行时。</summary>
    public bool Enabled { get; init; }

    /// <summary>全局活跃沙箱并发上限。</summary>
    public int MaxConcurrentSandboxes { get; init; }

    /// <summary>单沙箱内存上限（MiB）。</summary>
    public int MemoryLimitMb { get; init; }

    /// <summary>单沙箱 VFS 容量上限（MiB）。</summary>
    public int VfsQuotaMb { get; init; }

    /// <summary>单次沙箱执行超时秒数。</summary>
    public int ExecTimeoutSeconds { get; init; }

    /// <summary>是否开启 L3 微虚拟机（预留）。</summary>
    public bool EnableL3 { get; init; }

    /// <summary>是否允许沙箱访问网络。</summary>
    public bool AllowNetwork { get; init; }

    /// <summary>是否默认拦截内网与保留网段。</summary>
    public bool BlockPrivateNetworks { get; init; }

    /// <summary>可选沙箱 HTTP 代理地址。</summary>
    public string ProxyUrl { get; init; } = string.Empty;

    /// <summary>自定义禁止访问 CIDR 列表。</summary>
    public string[] DenyCidrs { get; init; } = [];

    /// <summary>自定义显式放行 CIDR 列表。</summary>
    public string[] AllowCidrs { get; init; } = [];

    /// <summary>自定义禁止访问域名列表。</summary>
    public string[] DenyDomains { get; init; } = [];

    /// <summary>自定义允许访问域名白名单。</summary>
    public string[] AllowDomains { get; init; } = [];

    /// <summary>可选原生库覆盖路径。</summary>
    public string NativeLibraryPath { get; init; } = string.Empty;

    /// <summary>可选 Wasm 资产覆盖目录。</summary>
    public string WasmAssetsPath { get; init; } = string.Empty;

    /// <summary>原生动态库是否已就绪。</summary>
    public bool NativeLibraryFound { get; init; }

    /// <summary>L2 Bash Wasm 工具箱是否已就绪。</summary>
    public bool WasmAssetsFound { get; init; }

    /// <summary>当前活跃沙箱会话数。</summary>
    public int ActiveSessions { get; init; }

    /// <summary>最近一次初始化失败原因（正常时为 null）。</summary>
    public string? LastError { get; init; }

    /// <summary>已加载原生库的 crate 版本号（尚未初始化时为 null）。</summary>
    public string? NativeVersion { get; init; }

    /// <summary>已加载原生库的编译目标三元组（尚未初始化时为 null）。</summary>
    public string? NativeTarget { get; init; }

    /// <summary>已加载原生库的构建配置（尚未初始化时为 null）。</summary>
    public string? NativeBuildProfile { get; init; }

    /// <summary>已加载原生库的 Git 提交哈希（可选）。</summary>
    public string? NativeGitSha { get; init; }
}

/// <summary>保存沙箱与网络策略的请求体。</summary>
public sealed class GeminiSandboxSettingsUpdate
{
    /// <summary>是否启用沙箱运行时。</summary>
    public bool Enabled { get; init; }

    /// <summary>全局活跃沙箱并发上限。</summary>
    public int MaxConcurrentSandboxes { get; init; } = 4;

    /// <summary>单沙箱内存上限（MiB）。</summary>
    public int MemoryLimitMb { get; init; } = 128;

    /// <summary>单沙箱 VFS 容量上限（MiB）。</summary>
    public int VfsQuotaMb { get; init; } = 128;

    /// <summary>单次沙箱执行超时秒数。</summary>
    public int ExecTimeoutSeconds { get; init; } = 120;

    /// <summary>是否开启 L3 微虚拟机（预留）。</summary>
    public bool EnableL3 { get; init; }

    /// <summary>是否允许沙箱访问网络。</summary>
    public bool AllowNetwork { get; init; } = true;

    /// <summary>是否默认拦截内网与保留网段。</summary>
    public bool BlockPrivateNetworks { get; init; } = true;

    /// <summary>可选沙箱 HTTP 代理地址。</summary>
    public string? ProxyUrl { get; init; }

    /// <summary>自定义禁止访问 CIDR 列表。</summary>
    public string[]? DenyCidrs { get; init; }

    /// <summary>自定义显式放行 CIDR 列表。</summary>
    public string[]? AllowCidrs { get; init; }

    /// <summary>自定义禁止访问域名列表。</summary>
    public string[]? DenyDomains { get; init; }

    /// <summary>自定义允许访问域名白名单。</summary>
    public string[]? AllowDomains { get; init; }

    /// <summary>可选原生库覆盖路径。</summary>
    public string? NativeLibraryPath { get; init; }

    /// <summary>可选 Wasm 资产覆盖目录。</summary>
    public string? WasmAssetsPath { get; init; }
}

/// <summary>GPT-SoVITS 语音合成配置面板视图。</summary>
public sealed class GeminiSpeechSettingsView
{
    /// <summary>是否启用语音合成。</summary>
    public bool Enabled { get; init; }

    /// <summary>GPT-SoVITS 服务地址。</summary>
    public string BaseUrl { get; init; } = string.Empty;

    /// <summary>默认音色集合。</summary>
    public string DefaultModel { get; init; } = "default";

    /// <summary>默认音色 ID。</summary>
    public string DefaultVoice { get; init; } = string.Empty;

    /// <summary>默认输出音频格式。</summary>
    public string ResponseFormat { get; init; } = "mp3";

    /// <summary>默认语速倍率。</summary>
    public double Speed { get; init; } = 1.0;

    /// <summary>单次合成最大字符数。</summary>
    public int MaxCharacters { get; init; } = 500;

    /// <summary>单次合成超时秒数。</summary>
    public int TimeoutSeconds { get; init; } = 60;

    /// <summary>是否允许参考音频即时音色克隆。</summary>
    public bool AllowVoiceClone { get; init; }
}

/// <summary>保存 GPT-SoVITS 语音合成配置的请求体。</summary>
public sealed class GeminiSpeechSettingsUpdate
{
    /// <summary>是否启用语音合成。</summary>
    public bool Enabled { get; init; }

    /// <summary>GPT-SoVITS 服务地址。</summary>
    public string? BaseUrl { get; init; }

    /// <summary>默认音色集合。</summary>
    public string? DefaultModel { get; init; }

    /// <summary>默认音色 ID。</summary>
    public string? DefaultVoice { get; init; }

    /// <summary>默认输出音频格式。</summary>
    public string? ResponseFormat { get; init; }

    /// <summary>默认语速倍率。</summary>
    public double Speed { get; init; } = 1.0;

    /// <summary>单次合成最大字符数。</summary>
    public int MaxCharacters { get; init; } = 500;

    /// <summary>单次合成超时秒数。</summary>
    public int TimeoutSeconds { get; init; } = 60;

    /// <summary>是否允许参考音频即时音色克隆。</summary>
    public bool AllowVoiceClone { get; init; }
}

/// <summary>测试 GPT-SoVITS 连接的请求体。</summary>
public sealed class GeminiSpeechTestRequest
{
    /// <summary>可选临时覆盖服务地址；为空时使用已保存地址。</summary>
    public string? BaseUrl { get; init; }
}

/// <summary>测试 GPT-SoVITS 连接的结果视图。</summary>
public sealed class GeminiSpeechTestView
{
    /// <summary>是否连接成功。</summary>
    public bool Healthy { get; init; }

    /// <summary>结果摘要。</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>服务端返回详情。</summary>
    public string Detail { get; init; } = string.Empty;
}

/// <summary>富媒体出站配额视图与保存请求体。</summary>
public sealed class GeminiOutboundSettingsView
{
    /// <summary>单轮最大消息条数。</summary>
    public int MaxMessagesPerTurn { get; init; } = 5;

    /// <summary>单轮最大文件个数。</summary>
    public int MaxFilesPerTurn { get; init; } = 3;

    /// <summary>单文件最大体积（MiB）。</summary>
    public int MaxFileSizeMb { get; init; } = 50;

    /// <summary>纯短文本自动普通消息发送阈值（0 表示全部长文卡片）。</summary>
    public int ShortPlainTextThreshold { get; init; }
}
