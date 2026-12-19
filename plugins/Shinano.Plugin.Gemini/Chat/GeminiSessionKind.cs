using Sora.Core.Types;

namespace Shinano.Plugin.Gemini.Chat;

/// <summary>Gemini 插件内部维护的对话上下文类型：严格隔离群共享、群内个人与好友私聊三类上下文。</summary>
public enum GeminiSessionKind
{
    /// <summary>群聊共享上下文会话（直接以触发前缀发起，全群共用）。</summary>
    GroupShared,

    /// <summary>群聊内按发言者隔离的个人会话（以 @Bot + 触发前缀发起，按群与发言者独立）。</summary>
    GroupPersonal,

    /// <summary>好友私聊会话（按发言者独立）。</summary>
    Private
}

/// <summary>规范化后的 Gemini 对话会话唯一标识，用于同步对话上下文、沙箱工作区与 Files API 远端文件生命周期。</summary>
public readonly record struct GeminiSessionKey(GeminiSessionKind Kind, GroupId GroupId, UserId UserId)
{
    /// <summary>按会话类型规范化键值（群共享忽略发言者，好友私聊忽略群号）。</summary>
    public static GeminiSessionKey Normalize(GeminiSessionKind sessionKind, GroupId groupId, UserId userId) =>
        sessionKind switch
        {
            GeminiSessionKind.GroupShared   => new GeminiSessionKey(GeminiSessionKind.GroupShared, groupId, default),
            GeminiSessionKind.GroupPersonal => new GeminiSessionKey(GeminiSessionKind.GroupPersonal, groupId, userId),
            GeminiSessionKind.Private       => new GeminiSessionKey(GeminiSessionKind.Private, default, userId),
            _                               => throw new ArgumentOutOfRangeException(nameof(sessionKind), sessionKind, "不支持的会话类型")
        };
}
