using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Shinano.Plugin.Gemini.Sandbox;

/// <summary><c>nanocell_ffi_capabilities_json</c> 返回的原生库能力与构建元数据。</summary>
public sealed class NanocellCapabilities
{
    /// <summary>C-ABI 版本号。</summary>
    [JsonPropertyName("abiVersion")]
    public uint AbiVersion { get; init; }

    /// <summary><c>nanocell-ffi</c> crate 版本号。</summary>
    [JsonPropertyName("crateVersion")]
    public string CrateVersion { get; init; } = string.Empty;

    /// <summary>编译目标三元组（如 <c>x86_64-pc-windows-msvc</c>）。</summary>
    [JsonPropertyName("targetTriple")]
    public string TargetTriple { get; init; } = string.Empty;

    /// <summary>构建配置（如 <c>release</c>、<c>debug</c>）。</summary>
    [JsonPropertyName("buildProfile")]
    public string BuildProfile { get; init; } = string.Empty;

    /// <summary>构建时的 Git 提交哈希（可选）。</summary>
    [JsonPropertyName("gitSha")]
    public string? GitSha { get; init; }

    /// <summary>支持的执行层列表。</summary>
    [JsonPropertyName("tiers")]
    public string[] Tiers { get; init; } = [];

    /// <summary>是否启用 L3 微虚拟机层。</summary>
    [JsonPropertyName("l3Available")]
    public bool L3Available { get; init; }

    /// <summary>是否支持 PTC。</summary>
    [JsonPropertyName("ptc")]
    public bool Ptc { get; init; }

    /// <summary>是否支持二进制安全 PTC。</summary>
    [JsonPropertyName("binarySafePtc")]
    public bool BinarySafePtc { get; init; }

    /// <summary>是否支持受控外部重型工具桥接。</summary>
    [JsonPropertyName("stagedExternalTools")]
    public bool StagedExternalTools { get; init; }

    /// <summary>是否支持细粒度网络策略。</summary>
    [JsonPropertyName("networkPolicy")]
    public bool NetworkPolicy { get; init; }
}

/// <summary>传给 <c>nanocell_runtime_create</c> 的进程级运行时配置。</summary>
public sealed class NanocellRuntimeConfig
{
    /// <summary>包含 <c>brush.wasm</c> 与工具箱 <c>.wasm</c> 的目录路径（可选）。</summary>
    [JsonPropertyName("wasmDir")]
    public string? WasmDir { get; init; }

    /// <summary>是否启用磁盘 AOT <c>.cwasm</c> 缓存。</summary>
    [JsonPropertyName("aotCache")]
    public bool AotCache { get; init; } = true;

    /// <summary>自定义 AOT 缓存目录（可选）。</summary>
    [JsonPropertyName("aotCacheDir")]
    public string? AotCacheDir { get; init; }

    /// <summary>默认单次执行内存上限（字节）。</summary>
    [JsonPropertyName("defaultMemoryLimitBytes")]
    public ulong? DefaultMemoryLimitBytes { get; init; }

    /// <summary>受控外部工具桥接临时暂存根目录（可选）。</summary>
    [JsonPropertyName("stagingRoot")]
    public string? StagingRoot { get; init; }

    /// <summary>运行时初始化时是否自动清扫 <see cref="StagingRoot" /> 下的残留 <c>nanocell-stage-*</c> 目录。</summary>
    [JsonPropertyName("cleanStagingRootOnStart")]
    public bool CleanStagingRootOnStart { get; init; }
}

/// <summary>传给 <c>nanocell_session_create</c> 的单会话沙箱配置。</summary>
public sealed class NanocellSessionConfig
{
    /// <summary>SQLite VFS 文件路径；留空或 <c>:memory:</c> 表示纯内存虚拟文件系统。</summary>
    [JsonPropertyName("sqliteFilename")]
    public string? SqliteFilename { get; init; }

    /// <summary>虚拟文件系统容量与文件数配额。</summary>
    [JsonPropertyName("quota")]
    public NanocellVfsQuota? Quota { get; init; }

    /// <summary>默认工作目录。</summary>
    [JsonPropertyName("workDir")]
    public string WorkDir { get; init; } = "/work";

    /// <summary>单次执行默认内存上限（字节）。</summary>
    [JsonPropertyName("memoryLimitBytes")]
    public ulong? MemoryLimitBytes { get; init; }

    /// <summary>单次执行 stdout/stderr 各自最大字节数。</summary>
    [JsonPropertyName("maxOutputBytes")]
    public ulong? MaxOutputBytes { get; init; }

    /// <summary>单会话允许的最大并发在途 PTC 工具调用数。</summary>
    [JsonPropertyName("maxConcurrentPtc")]
    public int? MaxConcurrentPtc { get; init; }

    /// <summary>工具未显式覆盖时的默认最大二进制输入字节数（0 表示拒绝任意非空二进制入参）。</summary>
    [JsonPropertyName("maxPtcBinaryInputBytes")]
    public ulong? MaxPtcBinaryInputBytes { get; init; }

    /// <summary>沙箱出站网络策略。</summary>
    [JsonPropertyName("networkPolicy")]
    public NanocellNetworkPolicy NetworkPolicy { get; init; } = new();
}

/// <summary>SQLite VFS 容量配额。</summary>
public sealed class NanocellVfsQuota
{
    /// <summary>虚拟文件系统最大总字节数。</summary>
    [JsonPropertyName("maxTotalSize")]
    public ulong? MaxTotalSize { get; init; } = 128UL * 1024 * 1024;

    /// <summary>单文件最大字节数。</summary>
    [JsonPropertyName("maxFileSize")]
    public ulong? MaxFileSize { get; init; } = 64UL * 1024 * 1024;

    /// <summary>最大文件及目录节点总数。</summary>
    [JsonPropertyName("maxNodes")]
    public ulong? MaxNodes { get; init; } = 4096;
}

/// <summary>细粒度沙箱出站网络访问控制策略（对应 Rust <c>nanocell_engine::NetworkPolicy</c>）。</summary>
public sealed class NanocellNetworkPolicy
{
    /// <summary>是否允许出站网络访问。</summary>
    [JsonPropertyName("allowNetwork")]
    public bool AllowNetwork { get; init; } = true;

    /// <summary>是否默认拒绝私网、回环、链路本地、云元数据与保留网段。</summary>
    [JsonPropertyName("blockPrivateNetworks")]
    public bool BlockPrivateNetworks { get; init; } = true;

    /// <summary>禁止访问的 CIDR 列表（最高优先级）。</summary>
    [JsonPropertyName("denyCidrs")]
    public string[] DenyCidrs { get; init; } = [];

    /// <summary>显式放行的 CIDR 列表（优先级次于 <see cref="DenyCidrs" />，高于私网拦截）。</summary>
    [JsonPropertyName("allowCidrs")]
    public string[] AllowCidrs { get; init; } = [];

    /// <summary>禁止访问的域名规则列表（支持 <c>*.example.com</c>）。</summary>
    [JsonPropertyName("denyDomains")]
    public string[] DenyDomains { get; init; } = [];

    /// <summary>域名白名单；非空时只允许匹配列表中的域名。</summary>
    [JsonPropertyName("allowDomains")]
    public string[] AllowDomains { get; init; } = [];

    /// <summary>可选代理 URL。</summary>
    [JsonPropertyName("proxyUrl")]
    public string? ProxyUrl { get; init; }
}

/// <summary>向沙箱 PTC 注册表声明的一个工具规格。</summary>
public sealed class NanocellPtcToolSpec
{
    /// <summary>工具唯一名称。</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>工具说明。</summary>
    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;

    /// <summary>参数 JSON Schema。</summary>
    [JsonPropertyName("parametersSchema")]
    public JsonNode ParametersSchema { get; init; } = new JsonObject { ["type"] = "object" };

    /// <summary>是否可能返回原始二进制结果。</summary>
    [JsonPropertyName("returnsBinary")]
    public bool ReturnsBinary { get; init; }

    /// <summary>单工具二进制输入上限（字节）；为 0 时在 Rust 侧直接拒绝任意非空二进制入参。</summary>
    [JsonPropertyName("maxBinaryInputBytes")]
    public ulong? MaxBinaryInputBytes { get; init; }
}

/// <summary>受控外部工具桥接的路径字段声明。</summary>
public sealed class NanocellStagedPathField
{
    /// <summary>JSON 参数字段名。</summary>
    [JsonPropertyName("field")]
    public required string Field { get; init; }

    /// <summary>路径角色：<c>inputFile</c>、<c>inputDir</c>、<c>outputFile</c> 或 <c>outputDir</c>。</summary>
    [JsonPropertyName("role")]
    public required string Role { get; init; }

    /// <summary>是否为必填路径字段。</summary>
    [JsonPropertyName("required")]
    public bool Required { get; init; }
}

/// <summary>受控外部工具桥接的资源限制。</summary>
public sealed class NanocellStagingLimits
{
    /// <summary>单个输入文件导出上限（字节）。</summary>
    [JsonPropertyName("maxInputFileBytes")]
    public ulong MaxInputFileBytes { get; init; } = 64UL * 1024 * 1024;

    /// <summary>单次输入导出总上限（字节）。</summary>
    [JsonPropertyName("maxTotalInputBytes")]
    public ulong MaxTotalInputBytes { get; init; } = 100UL * 1024 * 1024;

    /// <summary>单个输出文件回写上限（字节）。</summary>
    [JsonPropertyName("maxOutputFileBytes")]
    public ulong MaxOutputFileBytes { get; init; } = 64UL * 1024 * 1024;

    /// <summary>单次输出回写总上限（字节）。</summary>
    [JsonPropertyName("maxTotalOutputBytes")]
    public ulong MaxTotalOutputBytes { get; init; } = 100UL * 1024 * 1024;

    /// <summary>单次输出文件个数上限。</summary>
    [JsonPropertyName("maxOutputFiles")]
    public int MaxOutputFiles { get; init; } = 256;

    /// <summary>单次外部工具执行超时毫秒数。</summary>
    [JsonPropertyName("timeoutMs")]
    public ulong TimeoutMs { get; init; } = 120_000;

    /// <summary>该工具允许的最大并发数。</summary>
    [JsonPropertyName("maxConcurrent")]
    public int MaxConcurrent { get; init; } = 4;
}

/// <summary>向沙箱注册的一个受控外部重型工具规格。</summary>
public sealed class NanocellStagedToolSpec
{
    /// <summary>工具唯一名称。</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>工具说明。</summary>
    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;

    /// <summary>参数 JSON Schema。</summary>
    [JsonPropertyName("parametersSchema")]
    public JsonNode ParametersSchema { get; init; } = new JsonObject { ["type"] = "object" };

    /// <summary>需要由 nanocell 自动导出/重写/回写 VFS 的路径参数列表。</summary>
    [JsonPropertyName("pathFields")]
    public required NanocellStagedPathField[] PathFields { get; init; }

    /// <summary>暂存 I/O 限额。</summary>
    [JsonPropertyName("limits")]
    public NanocellStagingLimits Limits { get; init; } = new();
}

/// <summary>沙箱调用宿主受控外部工具时传入的已重写暂存上下文。</summary>
public sealed class NanocellStagedInvocation
{
    /// <summary>被调用的工具名。</summary>
    [JsonPropertyName("tool")]
    public string Tool { get; init; } = string.Empty;

    /// <summary>本次调用独占的随机暂存根目录绝对路径。</summary>
    [JsonPropertyName("stagingDir")]
    public string StagingDir { get; init; } = string.Empty;

    /// <summary>已把所有路径字段重写为隔离暂存目录绝对路径的参数。</summary>
    [JsonPropertyName("stagedArgs")]
    public JsonElement StagedArgs { get; init; }

    /// <summary>原始 VFS 输出路径到暂存本地路径的映射表。</summary>
    [JsonPropertyName("outputMappings")]
    public Dictionary<string, string> OutputMappings { get; init; } = [];

    /// <summary>允许的最大执行毫秒数。</summary>
    [JsonPropertyName("timeoutMs")]
    public ulong TimeoutMs { get; init; } = 120_000;
}

/// <summary>传给 <c>nanocell_session_exec</c> 的统一执行请求。</summary>
public sealed class NanocellExecRequest
{
    /// <summary>待执行的代码或命令。</summary>
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    /// <summary>执行层：<c>ts</c>、<c>js</c>、<c>py</c>、<c>bash</c> 或 <c>l3</c>。</summary>
    [JsonPropertyName("tier")]
    public string Tier { get; init; } = "ts";

    /// <summary>工作目录（可选，默认 <c>/work</c>）。</summary>
    [JsonPropertyName("cwd")]
    public string? Cwd { get; init; }

    /// <summary>附加环境变量。</summary>
    [JsonPropertyName("env")]
    public Dictionary<string, string>? Env { get; init; }

    /// <summary>超时毫秒数（可选）。</summary>
    [JsonPropertyName("timeoutMs")]
    public ulong? TimeoutMs { get; init; }

    /// <summary>内存上限字节数（可选）。</summary>
    [JsonPropertyName("memoryLimitBytes")]
    public ulong? MemoryLimitBytes { get; init; }

    /// <summary>输出截断上限字节数（可选）。</summary>
    [JsonPropertyName("maxOutputBytes")]
    public ulong? MaxOutputBytes { get; init; }

    /// <summary>是否在执行前创建 VFS 快照并在失败时原子回滚。</summary>
    [JsonPropertyName("atomic")]
    public bool Atomic { get; init; }

    /// <summary>非零退出码时是否触发原子回滚。</summary>
    [JsonPropertyName("rollbackOnNonZeroExit")]
    public bool RollbackOnNonZeroExit { get; init; }
}

/// <summary><c>nanocell_session_exec</c> 返回的统一执行结果。</summary>
public sealed class NanocellExecResult
{
    /// <summary>实际执行的层名称。</summary>
    [JsonPropertyName("tier")]
    public string Tier { get; init; } = string.Empty;

    /// <summary>退出码（0 表示成功）。</summary>
    [JsonPropertyName("exitCode")]
    public int ExitCode { get; init; }

    /// <summary>标准输出文本。</summary>
    [JsonPropertyName("stdout")]
    public string Stdout { get; init; } = string.Empty;

    /// <summary>标准错误文本。</summary>
    [JsonPropertyName("stderr")]
    public string Stderr { get; init; } = string.Empty;

    /// <summary>L1 脚本显式 return 的 JSON 值字符串（可选）。</summary>
    [JsonPropertyName("valueJson")]
    public string? ValueJson { get; init; }

    /// <summary>执行层或脚本异常详情（可选）。</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>stdout 是否被截断。</summary>
    [JsonPropertyName("stdoutTruncated")]
    public bool StdoutTruncated { get; init; }

    /// <summary>stderr 是否被截断。</summary>
    [JsonPropertyName("stderrTruncated")]
    public bool StderrTruncated { get; init; }

    /// <summary>是否触发超时中止。</summary>
    [JsonPropertyName("timedOut")]
    public bool TimedOut { get; init; }

    /// <summary>是否被外部取消。</summary>
    [JsonPropertyName("aborted")]
    public bool Aborted { get; init; }

    /// <summary>执行耗时（毫秒）。</summary>
    [JsonPropertyName("durationMs")]
    public double DurationMs { get; init; }

    /// <summary>本次执行中被 <see cref="NanocellNetworkPolicy" /> 拦截的出站请求总数。</summary>
    [JsonPropertyName("networkBlockedCount")]
    public int NetworkBlockedCount { get; init; }

    /// <summary>本次执行中被网络策略拦截的目标摘要（Rust 侧去重并上限 32 条）。</summary>
    [JsonPropertyName("networkBlockedTargets")]
    public string[] NetworkBlockedTargets { get; init; } = [];
}

/// <summary>VFS 节点元数据。</summary>
public sealed class NanocellVfsStat
{
    /// <summary>节点号。</summary>
    [JsonPropertyName("ino")]
    public long Ino { get; init; }

    /// <summary>节点类型（<c>file</c>、<c>dir</c>、<c>symlink</c>）。</summary>
    [JsonPropertyName("type")]
    public string Type { get; init; } = string.Empty;

    /// <summary>权限模式。</summary>
    [JsonPropertyName("mode")]
    public uint Mode { get; init; }

    /// <summary>文件大小（字节）。</summary>
    [JsonPropertyName("size")]
    public ulong Size { get; init; }

    /// <summary>最后修改时间（Unix 毫秒）。</summary>
    [JsonPropertyName("mtimeMs")]
    public long MtimeMs { get; init; }
}

/// <summary>VFS 目录列表项。</summary>
public sealed class NanocellVfsDirEntry
{
    /// <summary>条目名。</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary>条目类型（<c>file</c>、<c>dir</c>、<c>symlink</c>）。</summary>
    [JsonPropertyName("type")]
    public string Type { get; init; } = string.Empty;

    /// <summary>节点号。</summary>
    [JsonPropertyName("ino")]
    public long Ino { get; init; }
}

/// <summary>宿主 PTC/受控外部工具回调向 Rust 侧返回的统一载荷。</summary>
public sealed class NanocellHostToolReply
{
    /// <summary>JSON 文本载荷（与 <see cref="Text" />、<see cref="BinaryData" />、<see cref="Error" /> 互斥）。</summary>
    public string? Json { get; init; }

    /// <summary>纯文本载荷。</summary>
    public string? Text { get; init; }

    /// <summary>二进制载荷。</summary>
    public byte[]? BinaryData { get; init; }

    /// <summary>二进制载荷对应的 MIME 类型。</summary>
    public string? BinaryMediaType { get; init; }

    /// <summary>失败错误信息。</summary>
    public string? Error { get; init; }

    /// <summary>构造 JSON 成功回复。</summary>
    public static NanocellHostToolReply FromJson(string json) => new() { Json = json };

    /// <summary>构造纯文本成功回复。</summary>
    public static NanocellHostToolReply FromText(string text) => new() { Text = text };

    /// <summary>构造二进制成功回复。</summary>
    public static NanocellHostToolReply FromBinary(string mediaType, byte[] data) =>
        new()
        {
            BinaryMediaType = mediaType,
            BinaryData      = data
        };

    /// <summary>构造错误回复。</summary>
    public static NanocellHostToolReply FromError(string error) => new() { Error = error };
}

/// <summary>沙箱内 PTC 调用回调元数据。</summary>
public sealed class NanocellPtcCallbackMeta
{
    /// <summary>工具名称。</summary>
    [JsonPropertyName("tool")]
    public string Tool { get; init; } = string.Empty;

    /// <summary>JSON 参数。</summary>
    [JsonPropertyName("args")]
    public JsonElement Args { get; init; }

    /// <summary>当前沙箱工作目录。</summary>
    [JsonPropertyName("cwd")]
    public string Cwd { get; init; } = "/work";
}
