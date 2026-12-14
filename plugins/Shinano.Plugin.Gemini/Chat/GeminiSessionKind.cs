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
