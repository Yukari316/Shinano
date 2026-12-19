# 文档卡片以宿主无头浏览器通道统一离网渲染 Mermaid 与 SVG 并改为异步契约

Status: accepted

## Context

宿主 [DocumentRenderer.cs](../../src/Shinano.Host/Rendering/DocumentRenderer.cs) 基于 Markdig 与 SkiaSharp 渲染终末地风格**文档卡片**，已具备语法高亮与 LaTeX 数学公式能力（见 [ADR-0002](./0002-native-skia-markdown-code-and-math.md)），但尚不支持在 Markdown 中直接呈现 Mermaid 图表与 SVG 矢量图。随着 Gemini 对话与各类报告输出越来越多地使用流程图、时序图、架构图和轻量矢量示意，需要在保持普通 Markdown 零外部进程开销的前提下，将 **文档内嵌图形** 纳入宿主共享文档渲染能力。

## Decision

在宿主共享的 `IPluginImages` 文档渲染管线中统一引入以下方案：

- **统一无头浏览器离网批量光栅化，无图文档零开销**：不引入额外的 C# SVG 解析库，避免多套渲染引擎在 `<foreignObject>`、CSS 样式、中文字体回退与依赖版本上的分叉。文档不含 Mermaid/SVG 时仍走纯 SkiaSharp 路径、绝不启动浏览器；包含任意 Mermaid/SVG 时，在 [BrowserService.cs](../../src/Shinano.Host/Tools/BrowserService.cs) 新增宿主专用的轻量内部渲染通道（不建持久插件 Profile、不做反爬探测、单次文档在同一临时页面批量渲染全部图表后立即关页、浏览器进程空闲 2 分钟自动关闭回收），通过本地虚拟域名拦截加载随宿主打包的离线 Mermaid 13 UMD 脚本（`src/Shinano.Host/Resource/Mermaid/mermaid.min.js`）与宿主公共字体，并严格阻断所有外部 HTTP/HTTPS 请求，光栅化后的高清 PNG 再交由 SkiaSharp 合成进终末地文档卡片。
- **四类输入与宽松安全兜底**：支持 ```` ```mermaid ````、```` ```svg ````、Markdown 顶层裸 `<svg ...>...</svg>` 块（继续对其他全部 HTML 保持禁用）以及 `DocumentCard.Images` 中自动识别的 SVG 字节。渲染前对原始 SVG 剥离 `<script>` 并在离网页面与 Mermaid `securityLevel: 'strict'` 下执行；Mermaid 默认使用对齐 `CardPalette` 的终末地浅色工业风主题，同时允许单图 `%%{init:...}%%` 覆盖。浏览器不可用或单块图表语法错误时逐块降级（代码块 / 纯文本 / 说明文字），不影响文档其余内容。
- **统一异步文档渲染契约**：将 `IPluginImages.RenderDocument` 直接替换为 `Task<RenderedDocument> RenderDocumentAsync(DocumentCard card, CancellationToken cancellationToken = default)`，不保留同步纯 Skia 双路径，全仓调用方与测试统一迁移，避免框架与宿主长期维护两套并行渲染分支。
- **含图分页按图片位置截断**：当开启 `MaxPageHeight` / `MaxPageBytes` 分页且整篇文档确实需要分页时（单页装得下时仍保持图文一体的单张卡片），按内嵌图片与图表的位置截断 Markdown 正文：文字段各自渲染为带完整终末地外框与页码的卡片页，被截断的图片/图表作为独立高清图片按原文阅读顺序插入 `RenderedDocument.Pages`（SVG/Mermaid 铺纸白底加留白输出独立 PNG，普通位图保持原图），避免把复杂图表压缩模糊或跨页腰斩；`DocumentImageMode.Separate` 继续维持原有的正文占位与 `Attachments` 行为不变。

## Considered Options

- **混合引擎（引入 `Svg.Skia` 渲染 SVG + 无头浏览器渲染 Mermaid）**：需额外维护两套字体回退与 SVG 子集兼容性，且 Mermaid 依赖浏览器 `<foreignObject>` 排版，浏览器渲染通道本就不可省去；统一走 Chrome 渲染实现更简单且视觉表现完全一致。
- **保留同步 `RenderDocument` 并新增 `RenderDocumentAsync` 双路径**：虽可减少调用点修改，但全仓调用方极少且均已处于异步流程中，保留双路径会迫使框架与测试长期维护两套重复渲染逻辑。
- **分页时强制压缩超高图表或按像素高度直接腰斩**：压缩会让大流程图字体不可读，腰斩会切断节点与连线；按图片位置截断并独立发出图片能同时保证文字版面连贯与图表清晰可读。

## Consequences

- 含 Mermaid/SVG 的文档渲染依赖宿主无头浏览器可用性；在未下载或无法启动浏览器的环境中，图表按既定规则逐块降级并记录警告日志，不会导致普通 Markdown 渲染或宿主启动失败。
- 宿主交付包新增一份固定版本的离线 `mermaid.min.js`（MIT 许可），换取完全离线、无外网依赖且跨部署一致的渲染结果。
- `IPluginImages.RenderDocumentAsync` 成为插件与宿主共用的唯一文档渲染入口；`DocumentCard` 的 `Pages` 列表在分页且含图时按原文顺序交替包含终末地文字卡片页与独立高清图片，调用方按序发送或合并转发即可自然呈现。
