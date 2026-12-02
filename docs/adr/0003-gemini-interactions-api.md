# Gemini 对话插件采用官方 Interactions API 后台轮询与服务端上下文

Status: accepted

## Context

Gemini 对话插件（[Shinano.Plugin.Gemini](../../plugins/Shinano.Plugin.Gemini)）早期采用同步非流式 `POST /v1beta/models/{model}:generateContent`。在使用 `gemini-4-hydrogen` 等深度思考模型并开启 `high` / `xhigh` 思考深度与 Google Search 时，单轮服务端推理常耗时 4 分钟以上。同步调用期间客户端与上游之间没有任何响应字节返回，极易触发网络路径（代理、NAT、网关或前端负载均衡）的 240 秒静默空闲断连，导致 Bot 侧报错而 Google 侧实际已推理完毕并计费。

## Decision

将 Gemini 对话插件全面迁移至 Google 官方 **Interactions API**（`/v1beta/interactions`），不再考虑第三方兼容中转协议：

- **后台异步提交 + 定时轮询**：统一以 `background: true`、`store: true` 提交任务并立即拿到 `interaction_id`，随后按渐进短连接轮询 `GET /v1beta/interactions/{id}`（前 15 秒每 2 秒一次，之后固定每 5 秒一次）获取完整 `steps` 与 `usage`，彻底消除单条长连接静默等待。
- **两层超时与超时取消**：面板 `TimeoutSeconds`（上限放宽至 1800 秒）作为整轮任务的总等待上限；单次 HTTP 短请求独立设限（提交 60 秒、轮询 30 秒、取消 15 秒）。不对 `POST` 提交做自动重试（避免上游已受理时重复计费）；对只读幂等的 `GET` 轮询允许连续最多 3 次瞬时故障，遇 `HTTP 429` 记录日志并指数退避。总超时到期时 best-effort 调用 `POST /v1beta/interactions/{id}/cancel` 尝试中止后台继续消耗思考 token。
- **服务端上下文链**：利用 `background: true` 必须开启的 `store: true`，改由 `previous_interaction_id` 串接多轮对话。Bot 内存仅保存最近一次成功的 `interaction_id`、已完成轮数、最后回复时间与并发锁，不再缓存与重传历史图片，同时更好复用 Google 服务端隐式上下文缓存。续聊命中上游 `404` 失效时清除本地引用并提示发言者重开对话。

## Considered Options

- **切换至 `:streamGenerateContent?alt=sse` + 传输层保活（TCP Keep-Alive / HTTP/2 Ping）**：保留对第三方 `generateContent` 中转的兼容，也不强制服务端存储对话。但在 `includeThoughts` 关闭时深思考阶段仍可能长时间无分片输出；即便内部强开思考摘要，若单步工具检索或推理停顿超过中间代理的 L7 读取超时仍可能中断，且需维护 SSE 分片拼接状态机。
- **保留非流式 `:generateContent`，仅在 `SocketsHttpHandler` 增加保活**：改动最小，但无法抵抗 L7 HTTP 响应头或代理读取超时。
- **Interactions API `background: true` + SSE 流式 + `last_event_id` 断线重连**：终态发现延迟更低，但本插件需等完整回复生成后再渲染整张终末地长文卡片，不需要逐字流式展示；引入 SSE 增量拼接与断线重连状态机的复杂度高于轮询，收益不匹配。

## Consequences

- 插件依赖 Google 官方 Interactions API 协议（及其 `steps` 响应结构），不支持仅转发旧版 `generateContent` 或 OpenAI 兼容格式的第三方中转；`BaseUrl` 仅适用于官方地址或透传 Interactions API 的反代。
- 因 `background: true` 要求 `store: true`，对话内容按 Google API 账户层级在服务端留存至 TTL 过期；Bot 本地仅保存会话状态引用，清空或重启不会调用远程删除。
- Bot 内存占用与多轮续聊上行带宽大幅降低（不再在内存中保留历史图片字节与 `thoughtSignature`，也无需历史图片裁剪逻辑）。
- 后台任务长耗时不再受中间代理 240 秒空闲超时影响；单次轮询的偶发网络抖动不会导致正在运行的长思考任务白白失败。
