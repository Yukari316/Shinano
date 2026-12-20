using System.Text.Json;
using System.Text.Json.Nodes;
using Sora.Core.Enums;

namespace Shinano.Framework.Plugins;

/// <summary>Agent 工具允许被调用的会话类型位标志（群聊同时覆盖群共享与群内个人上下文）。</summary>
[Flags]
public enum AgentSessionKind
{
    /// <summary>不适用于任何会话。</summary>
    None = 0,

    /// <summary>群聊会话（同时覆盖群共享上下文与群内个人隔离上下文）。</summary>
    Group = 1,

    /// <summary>好友私聊会话。</summary>
    Private = 2,

    /// <summary>全部会话类型（群聊与好友私聊）。</summary>
    All = Group | Private
}

/// <summary>一个由业务插件提供给 Agent 模型的工具定义。</summary>
public sealed class AgentToolDefinition
{
    /// <summary>工具全局唯一名称（供模型 Function Calling 使用）。</summary>
    public required string Name { get; init; }

    /// <summary>可选：工具独立版本号；为空时默认继承提供方插件 <c>plugin.json</c> 的版本号。</summary>
    public string? Version { get; init; }

    /// <summary>面向管理面板展示的中文显示名。</summary>
    public required string DisplayName { get; init; }

    /// <summary>面向模型与管理面板的功能说明。</summary>
    public required string Description { get; init; }

    /// <summary>参数的 JSON Schema 定义对象（根类型应为 <c>object</c>）。</summary>
    public required JsonObject ParametersSchema { get; init; }

    /// <summary>
    /// 是否为只读工具：true 表示只做查询/计算且无外部副作用（消费方首次发现时可自动启用）；
    /// false 表示可能产生发消息或改数据等副作用（须管理员手动启用）。
    /// </summary>
    public bool IsReadOnly { get; init; } = true;

    /// <summary>
    /// 可选：覆盖宿主层首次发现时的默认启用状态；为 null 时沿用 <see cref="IsReadOnly" />
    /// （只读默认启用、有副作用默认停用）。供自带独立面板开关管控的高级内置工具声明为默认随卡片启用。
    /// </summary>
    public bool? DefaultHostEnabled { get; init; }

    /// <summary>允许调用该工具的会话类型集合（群聊同时涵盖群共享与群内个人上下文，默认群聊与私聊全部启用）。</summary>
    public AgentSessionKind AllowedSessions { get; init; } = AgentSessionKind.All;

    /// <summary>工具执行处理器。</summary>
    public required Func<AgentToolInvocationContext, JsonElement, CancellationToken, Task<AgentToolResult>> ExecuteAsync { get; init; }
}

/// <summary>调用 Agent 工具时传入的触发上下文，各工具据此完成权限、白名单与会话隔离校验。</summary>
public sealed class AgentToolInvocationContext
{
    /// <summary>当前对话所属会话类型（群聊或好友私聊）。</summary>
    public required AgentSessionKind SessionKind { get; init; }

    /// <summary>群号；私聊会话为 0。</summary>
    public long GroupId { get; init; }

    /// <summary>触发本次对话的发言者 QQ 号。</summary>
    public required long SenderId { get; init; }

    /// <summary>触发者是否为部署配置的 Bot Super User。</summary>
    public bool IsSuperUser { get; init; }

    /// <summary>群聊中触发者的 IM 群成员角色；私聊或未知时为 null。</summary>
    public MemberRole? SenderRole { get; init; }

    /// <summary>触发本次对话的协议消息 ID。</summary>
    public long TriggerMessageId { get; init; }

    /// <summary>单次用户提问周期内的唯一标识，供同轮多次工具调用追踪累计配额或去重状态。</summary>
    public string TurnId { get; init; } = string.Empty;
}

/// <summary>工具返回给模型消费的一张多模态图片。</summary>
public sealed class AgentToolImage
{
    /// <summary>图片 MIME 类型（如 <c>image/jpeg</c>、<c>image/png</c>、<c>image/webp</c>）。</summary>
    public required string MediaType { get; init; }

    /// <summary>原始图片字节。</summary>
    public required byte[] Data { get; init; }
}

/// <summary>工具返回给模型或沙箱工作区消费的通用多模态媒体附件（音频、视频、文档或二进制文件）。</summary>
public sealed class AgentToolMedia
{
    /// <summary>媒体 MIME 类型（如 <c>audio/wav</c>、<c>application/pdf</c>、<c>video/mp4</c>）。</summary>
    public required string MediaType { get; init; }

    /// <summary>可选原始文件名。</summary>
    public string? FileName { get; init; }

    /// <summary>原始媒体字节。</summary>
    public required byte[] Data { get; init; }
}

/// <summary>Agent 工具单次执行的返回结果。</summary>
public sealed class AgentToolResult
{
    /// <summary>返回给模型的文本或 JSON 内容。</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>可选的附带图片列表（如历史聊天图片）。</summary>
    public IReadOnlyList<AgentToolImage> Images { get; init; } = [];

    /// <summary>可选的通用多模态媒体附件列表（音频、视频、文档或文件）。</summary>
    public IReadOnlyList<AgentToolMedia> Media { get; init; } = [];

    /// <summary>是否代表工具执行失败或拒绝。</summary>
    public bool IsError { get; init; }

    /// <summary>构造成功结果。</summary>
    public static AgentToolResult Success(
        string                         text,
        IReadOnlyList<AgentToolImage>? images = null,
        IReadOnlyList<AgentToolMedia>? media  = null) =>
        new()
        {
            Text    = text,
            Images  = images ?? [],
            Media   = media ?? [],
            IsError = false
        };

    /// <summary>构造失败或拒绝结果（不中断整轮对话，交由模型自行降级）。</summary>
    public static AgentToolResult Failure(string errorMessage) =>
        new()
        {
            Text    = errorMessage,
            IsError = true
        };
}

/// <summary>宿主登记表中附带插件归属、版本与启停状态的 Agent 工具描述。</summary>
public sealed class RegisteredAgentTool
{
    /// <summary>提供该工具的插件 ID。</summary>
    public required string PluginId { get; init; }

    /// <summary>提供该工具的插件名称。</summary>
    public required string PluginName { get; init; }

    /// <summary>工具生效版本号（优先取工具独立声明，否则继承提供方插件版本）。</summary>
    public string Version { get; init; } = string.Empty;

    /// <summary>提供该工具的插件当前是否处于启用状态。</summary>
    public required bool PluginEnabled { get; init; }

    /// <summary>宿主层是否全局允许使用该工具。</summary>
    public bool HostEnabled { get; init; } = true;

    /// <summary>工具定义与执行处理器。</summary>
    public required AgentToolDefinition Definition { get; init; }
}
