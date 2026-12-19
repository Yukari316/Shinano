using System.ComponentModel.DataAnnotations;

namespace Shinano.Plugin.Gemini;

/// <summary>Gemini 插件普通配置，存于数据库并在管理面板通用表单中编辑。</summary>
public sealed class GeminiConfig
{
    /// <summary>触发对话的前缀。</summary>
    [Display(Name = "触发前缀", Description = "消息以此前缀开头时触发 Gemini 对话，如 # 或 /ask", Order = 1)]
    [Required(ErrorMessage = "触发前缀不能为空")]
    [StringLength(16, MinimumLength = 1, ErrorMessage = "触发前缀长度必须在 1 到 16 之间")]
    public string TriggerPrefix { get; set; } = "#";

    /// <summary>群聊共享会话连续对话的最大轮数，超出后的下一次提问开启新对话。</summary>
    [Display(Name = "群共享最大对话轮数", Description = "群聊直接发送前缀触发的群内共享上下文最大轮数；达到上限后的下一次提问清空上下文开启新对话", Order = 2)]
    [Range(1, 100, ErrorMessage = "群共享最大对话轮数必须在 1 到 100 之间")]
    public int GroupSharedMaxTurns { get; set; } = 10;

    /// <summary>群聊个人会话连续对话的最大轮数，超出后的下一次提问开启新对话。</summary>
    [Display(Name = "群个人最大对话轮数", Description = "群聊 @Bot + 前缀触发的个人隔离上下文最大轮数；达到上限后的下一次提问清空上下文开启新对话", Order = 3)]
    [Range(1, 100, ErrorMessage = "群个人最大对话轮数必须在 1 到 100 之间")]
    public int GroupPersonalMaxTurns { get; set; } = 5;

    /// <summary>好友私聊单个发言者连续对话的最大轮数，超出后的下一次提问开启新对话。</summary>
    [Display(Name = "私聊最大对话轮数", Description = "好友私聊中按发言者独立计数；达到上限后的下一次提问清空上下文开启新对话", Order = 4)]
    [Range(1, 100, ErrorMessage = "私聊最大对话轮数必须在 1 到 100 之间")]
    public int PrivateMaxTurns { get; set; } = 8;

    /// <summary>对话上下文的闲置保留分钟数：上一轮回复后超过该时长没有继续提问，上下文即被清空。</summary>
    [Display(Name = "对话超时（分钟）", Description = "上一轮回复后超过该时长没有继续提问时清空上下文，下次提问开启新对话；每次成功回复后重新计时", Order = 5)]
    [Range(1, 1440, ErrorMessage = "对话超时必须在 1 到 1440 分钟之间")]
    public int ConversationTimeoutMinutes { get; set; } = 30;

    /// <summary>单个发言者跨群与私聊的全局冷却秒数，从 Bot 发出回复后开始计时；为 0 时关闭限制。</summary>
    [Display(Name = "发言者冷却（秒）", Description = "同一发言者跨群聊与私聊共享冷却，从 Bot 发出回复后开始计时；0 表示不限制", Order = 6)]
    [Range(0, 3600, ErrorMessage = "冷却秒数必须在 0 到 3600 之间")]
    public int UserCooldownSeconds { get; set; } = 30;

    /// <summary>群共享会话每次触发时自动拉取的最近群聊记录条数；为 0 时关闭自动拉取。</summary>
    [Display(Name = "自动拉取群聊记录条数", Description = "群共享会话触发时自动附带的最新非 Bot 群聊记录上限（续聊时只取增量，不重复）；0 表示关闭", Order = 7)]
    [Range(0, 50, ErrorMessage = "自动拉取群聊记录条数必须在 0 到 50 之间")]
    public int AutoHistoryCount { get; set; } = 10;

    /// <summary>自动拉取或单次工具拉取群聊记录时最多附带的图片与表情包张数；为 0 时仅附带文字。</summary>
    [Display(Name = "群聊历史图片张数上限", Description = "每次自动拉取或单次工具拉取群聊记录时最多附带的图片与表情包数（按最新优先）；0 表示仅文字", Order = 8)]
    [Range(0, 30, ErrorMessage = "群聊历史图片张数上限必须在 0 到 30 之间")]
    public int HistoryMaxImages { get; set; } = 10;

    /// <summary>等待 API 生成超过该秒数时向聊天发送一次进度提示；为 0 时关闭。</summary>
    [Display(Name = "等待提示延迟（秒）", Description = "提交 API 后超过该秒数仍未返回最终回复时发送一次提示消息；0 表示关闭", Order = 9)]
    [Range(0, 300, ErrorMessage = "等待提示延迟必须在 0 到 300 秒之间")]
    public int SlowReplyNoticeSeconds { get; set; } = 10;

    /// <summary>单次用户提问内允许连续执行的最大 Tool Call 步数。</summary>
    [Display(Name = "单轮最大工具调用步数", Description = "单次提问内允许模型连续发起工具调用的最大轮次，达到上限后强制基于已有信息作答", Order = 10)]
    [Range(1, 40, ErrorMessage = "单轮最大工具调用步数必须在 1 到 40 之间")]
    public int MaxToolCallSteps { get; set; } = 15;

    /// <summary>Gemini API 根地址。</summary>
    [Display(Name = "API Base URL", Description = "需兼容官方 Gemini Interactions API，默认官方地址", Order = 11)]
    [Required(ErrorMessage = "API Base URL 不能为空")]
    [StringLength(512, MinimumLength = 1, ErrorMessage = "API Base URL 长度无效")]
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com";

    /// <summary>可选 HTTP/HTTPS/SOCKS 代理地址。</summary>
    [Display(Name = "HTTP 代理地址（可选）", Description = "留空则直连；例如 http://127.0.0.1:7890", Order = 12)]
    [StringLength(512, ErrorMessage = "代理地址过长")]
    public string ProxyUrl { get; set; } = string.Empty;

    /// <summary>是否在回复卡片顶部展示模型的思考摘要。</summary>
    [Display(Name = "显示思考摘要", Description = "开启后请求模型返回思考摘要，并显示在长文卡片正文顶部（默认关闭）", Order = 13)]
    public bool IncludeThoughts { get; set; }

    /// <summary>是否启用 Google Search 联网搜索工具。</summary>
    [Display(Name = "启用 Google Search 联网搜索", Description = "开启后允许模型调用 Google Search Grounding 检索最新信息（默认关闭）", Order = 14)]
    public bool EnableGoogleSearch { get; set; }

    /// <summary>联网搜索在回复末尾最多列出的参考来源条数。</summary>
    [Display(Name = "联网搜索引用条数上限", Description = "启用联网搜索且返回来源时，在卡片末尾最多显示的去重参考来源数", Order = 15)]
    [Range(1, 20, ErrorMessage = "引用条数上限必须在 1 到 20 之间")]
    public int MaxSearchSources { get; set; } = 5;

    /// <summary>单次 Gemini 交互（含多步工具调用）等待总超时秒数。</summary>
    [Display(Name = "请求超时（秒）", Description = "等待整轮 Gemini 交互（含工具调用）完成的最长秒数", Order = 16)]
    [Range(10, 1800, ErrorMessage = "请求超时必须在 10 到 1800 秒之间")]
    public int TimeoutSeconds { get; set; } = 240;
}
