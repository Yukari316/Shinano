# 宿主经框架契约提供跨插件 Agent 工具登记与只读聊天归档访问

Status: accepted

## Context

Shinano 的各**业务插件**运行在各自独立的 `AssemblyLoadContext` 与 Autofac 容器中，插件之间不能直接互相引用；同时，**聊天记录**与**聊天媒体**由宿主归档到 PostgreSQL 账号分区表与 RustFS `<prefix>-chat` bucket，此前未向插件开放只读查询接口。随着 **Gemini 对话会话**需要支持群共享上下文自动拉取群聊记录、允许模型按需经 Tool Call 主动查询聊天记录并调用其他插件提供的能力（且后续可能扩展全天群聊总结等能力），需要确定跨插件工具集成与聊天记录访问的长期边界。

## Decision

在 `Shinano.Framework` 与 `Shinano.Host` 新增两项宿主能力，经 `IPluginInitializationContext` 统一向插件提供，并由宿主按插件生命周期统一管理：

- **跨插件 Agent 工具契约与宿主统一管理（`IPluginAgentTools`）**：任意业务插件均可在 `InitializeAsync` 中向宿主登记 **Agent 工具**（声明唯一名称、可选独立版本号——未填时默认继承提供插件 `plugin.json` 版本、显示名、描述、JSON Schema、只读/副作用标记、适用会话类型与执行回调）。宿主通过全局表 `agent_tool_state` 与管理面板一级页面「Agent 工具」（`/agent-tools`）统一托管全部已注册工具：展示版本、提供插件、使用插件（由消费插件经 `RegisterConsumer` 上报策略实时计算）与宿主全局开关，遵循「只读工具首次发现默认启用、有副作用工具默认停用」的分级默认，停用提供插件时保留条目并标灰，清除插件数据时一并清理其工具状态；只有提供插件与宿主全局开关同时启用时，工具才经 `GetAvailableTools()` 暴露。各消费插件（如 Gemini）仍可在自身面板按需添加/移除选用的工具，实现「宿主全局治理 + 消费插件按需选用」两层控制。调用时传入完整触发上下文（会话类型、群号、发言者、群成员角色与 Bot Super User 标识），由各工具自行执行所在插件的权限与范围校验；返回值支持文本与多模态图片。
- **只读聊天归档契约（`IPluginChatArchive`）**：由宿主向插件开放当前机器人账号的只读聊天记录与聊天媒体读取接口，直接查询 PostgreSQL 归档表与 RustFS，不依赖协议端历史接口。接口层保持通用查询能力（按游标翻页、按发言者、按消息锚点取前后上下文、按时间区间分页以及按聊天媒体 ID 读取媒体流），不把单轮对话的条数上限写死在框架层，以便后续全天群聊总结等功能直接复用；单次调用与单轮累计条数上限由上层插件工具自行约束。

## Considered Options

- **仅在 Gemini 插件内部实现私有工具并直查数据库/LLBot 历史**：改动范围最小，但其他业务插件无法向模型暴露能力；直接依赖 LLBot 历史接口违背聊天归档设计初衷，而让单个插件绕过宿主直连 `chat_message` 分区表与 RustFS 聊天 bucket 会把基础设施存储结构耦合到插件内部。
- **引入外部 MCP 服务或本地 HTTP 桥接**：跨语言解耦程度高，但同进程原生插件本就共享 `Shinano.Framework` 契约且受宿主统一启停控制，增加额外进程通信协议与序列化层只会提高部署与运维复杂度，收益不匹配。

## Consequences

- `IPluginAgentTools` 与 `IPluginChatArchive` 成为 `Shinano.Framework` 的公开契约，后续演进需保持向后兼容，由宿主统一承担生命周期清理与停用拦截。
- 聊天归档查询统一经过宿主，新增或优化 `chat_message` 索引及媒体读取策略时插件无需感知底层分区表与 RustFS bucket 细节。
- 业务插件接入 Agent 能力时无需依赖 Gemini 插件，停用插件自动撤销其工具暴露，且只读与副作用工具在安全策略上具有明确边界。
