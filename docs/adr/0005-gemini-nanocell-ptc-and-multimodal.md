# Gemini 插件经 P/Invoke 嵌入纯 Rust nanocell 实现按需沙箱、编程式工具调用与原生多模态收发

Status: accepted

## Context

现有 [Shinano.Plugin.Gemini](../../plugins/Shinano.Plugin.Gemini) 仅支持纯文本与图片的输入，回复固定渲染为终末地长文卡片；群聊归档读取也只提取图片与表情包，无法让模型原生读取音频、视频或文档，亦无法在隔离环境中编写代码、处理文件或向聊天自由组合发送纯文本、Markdown 卡片、图片（含 GIF）、文件与语音。

与此同时，宿主已具备聊天全媒体归档（PostgreSQL + RustFS）、无头浏览器、`ffmpeg` 与跨插件 **Agent 工具**体系，需要一套跨 Windows 与 Linux、免 Docker、低内存开销且不引入额外桥接插件与重型运行时的沙箱方案，使模型可自主决定普通对话直接作答或切入**沙箱工作区**完成复杂任务。

## Decision

在现有 `Shinano.Plugin.Gemini` 上原地演进，采用以下核心架构边界：

- **纯 Rust 嵌入式沙箱（C# P/Invoke，零 Node.js 依赖）**：复用并共建 `nanocell`，将其 L1（QuickJS-NG + Oxc TS、Pydantic Monty Python）、L2（Wasmtime + WASI 0.3 Brush Bash 及 Rust 工具集）与 L3（基于纯 Rust Wasmtime 托管 `unkernel` 的可选 Wasm-Linux）收口至纯 Rust 核心层与 C-ABI 动态库（`nanocell-ffi`），由 Gemini 插件通过 C# P/Invoke 直接加载调用，不新增独立桥接插件。实施分两阶段：阶段 1 交付 L1+L2、编程式工具调用、受控外部工具桥接与网络策略过滤；阶段 2 在同一 FFI 契约下接入纯 Rust L3（运行期按需下载缓存的外部内核与镜像不静态编入仓库）。
- **会话级按需沙箱与双轨编程式工具调用**：沿用现有三类 **Gemini 对话会话**（群共享、群内个人与好友私聊），不引入脱离**对话轮**的异步后台任务队列；每类会话均支持按需懒创建独立的**沙箱工作区**，在多轮续聊间保留文件，随会话重置、超轮数、闲置超时或进程重启销毁。现有跨插件 **Agent 工具**与插件内置工具采用双轨暴露：顶层保留普通 Function Calling 以维持简单对话的低延迟，同时自动投影为沙箱内二进制安全的结构化**编程式工具调用**函数（支持 TS/JS、Python 与 Bash 三种执行入口及自动 Stub 声明）。
- **可扩展的受控外部工具桥接下沉至 `nanocell`**：对于需要外部重型程序（如宿主 `ffmpeg`、无头浏览器、SkiaSharp 等）完成的操作，在 `nanocell` 核心层提供通用的声明式暂存桥接能力。沙箱仅传递虚拟路径，由沙箱层统一校验 `PolicyVfs` 权限、导出至单次调用独享临时目录、交由宿主在严格参数与协议限制下执行、校验产物配额后原子回写 VFS 并清理临时目录，不向沙箱暴露宿主机路径或任意命令行。
- **原生多模态读取与 Files API 全量优先**：扩展入站与拉取能力，支持图片、语音（对 QQ `audio/silk` 自动解码为标准音频）、视频与文档（PDF 等）进入 Gemini 原生多模态，同时将媒体/文件拉取拆分为独立于历史记录查询的按需工具（聊天媒体按媒体 ID/消息拉取、群文件目录独立列出与下载），并支持在「模型直读」与「落盘至沙箱」间分流，避免经历史记录拉取造成上下文 token 浪费。所有送入 Gemini 原生多模态的媒体（含小媒体）均优先经 **Gemini Files API** 上传并以 `uri` 引用，以规避 Interactions API 后台轮询期间因内联大负载导致的超时，同会话按内容摘要去重、会话销毁时 best-effort 清理云端文件；仅当 Files API 不可用且体积位于 14 MiB 内联预算内时降级内联。
- **富媒体出站与语音合成**：向 Agent 提供结构化出站发送能力，允许单轮按序组合发送纯文本、Markdown 卡片（终末地长文图）、图片（含 GIF）、文件（群文件 / 私聊文件）与语音（按协议约束自动拆分独立单元，大文件与语音经插件专用临时 RustFS bucket 签发预签名直链发送并定时清理）；简单对话未显式调用发送工具时沿用既有默认回复路径。语音合成按独立部署的 GPT-SoVITS 服务协议（`/v1/models`、`/v1/audio/voices`、`/v1/audio/speech`）直接对接，管理面板提供带搜索的音色选择对话框；即时声音克隆接口（`/api/gpt-sovits/clone/upload`）默认关闭，须管理员显式开启。
- **沙箱网络策略与资源治理**：在 `nanocell` 底层（L2 WASI HTTP 与 L3 网络栈）统一实现基于连接前真实解析 IP 的访问控制（含 HTTP 重定向重检，防止 DNS Rebinding）。默认允许沙箱访问公网并内置屏蔽敏感保留网段（回环、链路本地、云元数据及 RFC 1918 / ULA 私网段），管理面板以可增删列表维护自定义的禁止与放行网段/域名规则。全进程限制最大同时活跃沙箱数、单沙箱内存与 VFS 配额，并区分普通工具超时与沙箱单次执行超时。
- **最小公共框架扩展**：仅向 `Shinano.Framework` 追加两处向后兼容扩展——在 `IPluginChatArchive` 补充好友私聊归档只读查询方法，在 `AgentToolResult` 新增通用多模态媒体附件载体以支撑跨插件非图片媒体返回。

## Considered Options

- **在 Gemini 插件内托管 Node.js Sidecar（JSON-RPC）调用现有 `@nanocell/core`**：近期改造成本较低且可立刻使用 JS 版 L3，但会把 Node.js 24+ 与 V8 JSPI 运行时绑入 Shinano 跨平台部署包，增加进程运维、跨进程大文件序列化与内存开销；既然 `nanocell` 的 L1/L2 与社区 `unkernel-rs` L3 均可直接运行在纯 Rust + Wasmtime 上，选择直接共建纯 Rust 核心与 C-ABI FFI 长期收益更高。
- **引入 Docker / 容器或独立 Bridge 插件**：容器方案破坏 Shinano 免容器的本地轻量部署模型；新建独立 Bridge 插件会割裂触发入口、会话上下文、模型配置与响应范围治理。
- **小媒体继续内联 base64、仅大媒体走 Files API**：实现更简单，但在 Interactions API 后台轮询读取包含内联媒体的交互记录时容易触发高延迟与超时，全量优先 Files API 更稳健。
- **脱离对话轮的异步后台任务队列**：虽可让同一公共群共享会话在长任务期间继续对话，但会引入 `previous_interaction_id` 上下文分叉合并与复杂任务管理状态机；当前通过允许群友使用互不阻塞的群内个人隔离会话与私聊会话运行沙箱任务即可满足隔离需求。
- **内置多套 TTS 提供商适配（Gemini TTS + 通用 OpenAI + GPT-SoVITS）**：增加不必要的配置与维护复杂度，直接围绕实际运行的 GPT-SoVITS 服务契约设计更聚焦。

## Consequences

- `nanocell` 成为 Gemini 沙箱的原生依赖，需随插件按目标平台（Windows x64、Linux x64/arm64）交付预编译动态库；Rust FFI 边界必须严格拦截 panic（`catch_unwind`）并施加 Wasmtime 内存与 epoch 抢占上限以保护宿主进程稳定性。
- `Shinano.Framework` 新增的私聊归档查询与 `AgentToolResult` 通用媒体载体成为长期公开契约，需保持向后兼容；其他业务插件亦可直接返回音频、视频或文件供 Agent 消费。
- 所有送入模型的多模态媒体统一优先经过 Gemini Files API，对自定义 `BaseUrl` 反代提出需透传 `/upload/v1beta/files` 与 `/v1beta/files/*` 的要求（仅小媒体可降级回内联）。
- 沙箱内通过受控外部工具桥接复用宿主 `ffmpeg`、无头浏览器与 SkiaSharp，既避免在 Wasm 内重复打包或慢速软渲染重型多媒体工具，又保持完整的虚拟路径与临时目录隔离边界。
