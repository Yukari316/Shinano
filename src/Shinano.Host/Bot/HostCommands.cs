using Microsoft.Extensions.Logging;
using Shinano.Framework.Commands;
using Shinano.Framework.Rendering;
using Shinano.Host.Plugins;
using Shinano.Host.Rendering;
using Shinano.Infrastructure.Health;
using Shinano.Infrastructure.Hosting;
using Shinano.Infrastructure.Logging;
using Sora.Command.Attributes;
using Sora.Core.Types;
using Sora.Entities.Events;
using Sora.Entities.Message;
using Sora.Entities.Segments;

namespace Shinano.Host.Bot;

/// <summary>宿主内置的运维指令，不属于任何插件，数据库离线时仍可用。</summary>
[CommandGroup(Name = "host")]
public sealed class HostCommands
{
    private const long   BYTES_PER_MIB          = 1024L * 1024;
    private const int    MAX_TEST_PAGE_HEIGHT   = 4000;
    private const int    MAX_TEST_PAGE_BYTES    = 3 * 1024 * 1024;
    private const string BASE64_PREFIX          = "base64://";
    private const string TITLE                  = "健康检查";
    private const string RENDER_TEST_NOTE       = "Markdown 渲染测试";
    private const string RENDER_TEST_FOOTER     = "HOST DEBUG";
    private const string RENDER_TEST_TRIGGER    = "渲染测试";
    private const string RENDER_TEST_ALIAS      = "md测试";
    private const string DEFAULT_MARKDOWN_SAMPLE = """
        # Markdown 渲染测试

        本卡片用于综合验证宿主的 **粗体**、__双下划线粗体__、*高亮强调*、~~删除线~~、***粗体加高亮***、`行内代码` 与 [文档链接](https://example.com) 排版效果，同时验证禁用 HTML 时 <b>原样标签</b> 不会被吞掉。

        ## 中文与混排定界符边界

        - **双定界符**：中文标点同行多处如**“魂锁典狱长”**与**锤石**。中英数字混排如 LoL**“混排”**、2026**“年度”**、中文**C++**English、中文**100%**English、中文__双下划线__、LoL~~“删除线”~~与中文**`code`**A 均应准确开合；内侧空白如 ** 空格不加粗 ** 保持原样。
        - **单定界符与防护**：*公式*：A*B、A*B和*高亮*、LoL*“高亮”*、中文*(说明)*中文 正常标黄；算式 A*B*C、2*3*4、**2*3*4=24**、2*(a+b)*3 与词内下划线 user_id_1、测试_v1_正式.png、范围 10~20 保持原样；带空格的中文 _下划线高亮_ 中文 生效。
        - **转义字符**：\*\*字面星号\*\* 与 \*单星号\* 保持原样。
        - **软换行空格**：**hello**
          world（英文保留空格）；**中文**
          测试（汉字不插空格）。

        ## 行内与块级 LaTeX 公式

        质能方程 $E = mc^2$、紧贴中文的当$x>0$时与设$x=1$，则$y=2$，以及无歧义 \(e^{i\pi} + 1 = 0\)、a\(y>0\)b 均与正文同基线排布；复杂分数 $\frac{-b \pm \sqrt{b^2 - 4ac}}{2a}$ 会自动扩展行高。

        含中文的公式 $\text{速度} = \frac{\text{路程}}{\text{时间}}$ 与 $速度 = 路程 / 时间$ 使用中文后备字体排版；货币价格$5和$10、售价 $5，运费 10$ 左右、变量$a和$b 保持原样，且同行共存如价格$5和$10，公式$x$ 与变量$a和$b，满足$a+b=1$ 均应正常渲染；跳过 `$skip$`、`\(skip\)` 与 \$x\$。

        $$
        \int_{-\infty}^{+\infty} e^{-x^2}\,dx = \sqrt{\pi}, \qquad \sum_{n=1}^{\infty} \frac{1}{n^2} = \frac{\pi^2}{6}
        $$

        ## 终末地暗色代码高亮

        ```csharp
        public sealed class GreetingService
        {
            private const int MAX_RETRY = 3;

            // 返回格式化问候语（代码块内 ** 与 $x$ 不应被解析）
            public static string Build(string name, int round) =>
                $"Hello, {name}! Round [{round}/{MAX_RETRY}]";
        }
        ```

        ```python
        def fibonacci(limit: int) -> list[int]:
            # 生成不超过上限的斐波那契数列
            seq = [0, 1]
            while seq[-1] + seq[-2] <= limit:
                seq.append(seq[-1] + seq[-2])
            return seq
        ```

        ## 列表、引用与表格

        > 终末地风格引用块：支持行内公式 $\alpha + \beta = \gamma$ 与多行块级公式：
        > \[
        > \int_0^1 x^2\,dx = \frac{1}{3}
        > \]

        1. 有序列表第 1 项：**“中文标点”**与**嵌套子项**
           - 嵌套无序子项，验证长句末尾样式接句末标点时的跨样式避头尾**效果**。
        2. 有序列表第 2 项：任务列表如下

        - [x] 语法高亮（TextMateSharp）
        - [x] LaTeX 数学公式（CSharpMath）
        - [x] 文档内嵌图形（Mermaid 与 SVG 离网渲染）
        - [ ] 持续迭代更多样例

        | 项目 | 状态 | 数值 |
        | --- | :---: | ---: |
        | 宿主**“文档卡片”** | 正常 | 1200 |
        | 公式容错回退 | 正常 | 100% |
        | 单元格公式 | $$a^2 + b^2 = c^2$$ | 3 |

        ## 文档内嵌图形（Mermaid 与 SVG）

        ```mermaid
        flowchart LR
            A["Markdown 文档"] --> B{"含 Mermaid / SVG?"}
            B -- "否" --> C["纯 Skia 绘制"]
            B -- "是" --> D["离网浏览器渲染"]
            D --> E["终末地文档卡片"]
        ```

        ```svg
        <svg viewBox="0 0 360 88" width="360" height="88" xmlns="http://www.w3.org/2000/svg">
          <rect x="0" y="0" width="360" height="88" fill="#191919"/>
          <polygon points="0,0 120,0 104,88 0,88" fill="#FFFA00"/>
          <text x="20" y="52" font-family="Saira Expanded, Noto Sans SC, sans-serif" font-size="22" font-weight="700" fill="#141414">SVG</text>
          <text x="136" y="38" font-family="Noto Sans SC, sans-serif" font-size="16" font-weight="700" fill="#FFFFFF">围栏 SVG 矢量渲染</text>
          <text x="136" y="62" font-family="JetBrains Mono, monospace" font-size="12" fill="#B3B3B3">OFFLINE CHROMIUM PIPELINE</text>
        </svg>
        ```

        <svg viewBox="0 0 320 44" width="320" height="44" xmlns="http://www.w3.org/2000/svg">
          <rect x="1" y="1" width="318" height="42" fill="#F2F2F2" stroke="#191919" stroke-width="2"/>
          <rect x="1" y="1" width="8" height="42" fill="#FFFA00"/>
          <text x="22" y="27" font-family="Noto Sans SC, sans-serif" font-size="14" fill="#191919">顶层裸 SVG 块（其余 HTML 仍禁用）</text>
        </svg>

        ---

        ### 容错回退

        非法公式 $\invalidmacro{\frac{1}$ 与无字形覆盖的公式 $\text{😀} + 1$ 应回退为纯文本而不影响整卡渲染；非法 Mermaid 应退回暗色代码块：

        ```mermaid
        flowchart LR
            A --> --> B
        ```
        """;

    private static readonly HealthComponent[] ReportedComponents =
        [HealthComponent.Database, HealthComponent.ObjectStorage, HealthComponent.Bot];

    private readonly HostInfrastructure   _infrastructure;
    private readonly RuntimeHealth        _health;
    private readonly PluginRuntime        _plugins;
    private readonly LogFileLayout        _logLayout;
    private readonly int                  _maxLogSizeMiB;
    private readonly CardRenderer         _images;
    private readonly TimeProvider         _time;
    private readonly TimeZoneInfo         _timeZone;
    private readonly ILogger<HostCommands> _logger;

    /// <summary>创建指令组。</summary>
    public HostCommands(
        HostInfrastructure    infrastructure,
        RuntimeHealth         health,
        PluginRuntime         plugins,
        LogFileLayout         logLayout,
        int                   maxLogSizeMiB,
        CardRenderer          images,
        TimeProvider          time,
        TimeZoneInfo          timeZone,
        ILogger<HostCommands> logger)
    {
        _infrastructure = infrastructure;
        _health         = health;
        _plugins        = plugins;
        _logLayout      = logLayout;
        _maxLogSizeMiB  = maxLogSizeMiB;
        _images         = images;
        _time           = time;
        _timeZone       = timeZone;
        _logger         = logger;
    }

    /// <summary>
    /// 健康检查：强制探测数据库与 RustFS，以状态报告卡片回复数据库、RustFS、LLBot 连接、日志目录占用与已启用的插件
    /// （含初始化失败的）。仅 Super User 可用，群聊与私聊均可；绘制失败时改发文字。
    /// </summary>
    [Command(Expressions = ["健康检查"], SuperUserOnly = true, Description = "强制检查宿主依赖并回复结果")]
    public async ValueTask HealthCheckAsync(MessageReceivedEvent e)
    {
        await _infrastructure.DatabaseAvailability.CheckAsync(force: true, CancellationToken.None);
        await _infrastructure.StorageAvailability.CheckAsync(force: true, CancellationToken.None);

        IReadOnlyList<StatusItem> items = await ItemsAsync();
        await e.ReplyAsync(Compose(items));
    }

    /// <summary>
    /// 渲染测试：渲染内置综合 Markdown 样例或紧随其后的自定义 Markdown，用于验证宿主文档卡片的代码高亮、LaTeX 公式、
    /// Mermaid 与 SVG 渲染及分页效果。仅 Super User 可用，群聊与私聊均可。
    /// </summary>
    [Command(
        Expressions   = [@"^渲染测试(?:\s+[\s\S]+)?$", @"^md测试(?:\s+[\s\S]+)?$"],
        MatchType     = Sora.Core.Enums.MatchType.Regex,
        SuperUserOnly = true,
        Description   = "测试宿主 Markdown 文档卡片渲染")]
    public async ValueTask RenderMarkdownTestAsync(MessageReceivedEvent e)
    {
        string markdown = ExtractMarkdownSample(e.Message.Body.GetText());
        await e.ReplyAsync(await ComposeDocumentAsync(e, markdown, CancellationToken.None));
    }

    /// <summary>从指令文本中提取自定义 Markdown；为空时返回内置综合样例。</summary>
    internal static string ExtractMarkdownSample(string rawText)
    {
        string trimmed = rawText.Trim();
        string body = trimmed.StartsWith(RENDER_TEST_TRIGGER, StringComparison.OrdinalIgnoreCase)
            ? trimmed[RENDER_TEST_TRIGGER.Length..].Trim()
            : trimmed.StartsWith(RENDER_TEST_ALIAS, StringComparison.OrdinalIgnoreCase)
                ? trimmed[RENDER_TEST_ALIAS.Length..].Trim()
                : string.Empty;
        return body.Length > 0 ? body : DEFAULT_MARKDOWN_SAMPLE;
    }

    private async Task<MessageBody> ComposeDocumentAsync(MessageReceivedEvent e, string markdown, CancellationToken cancellationToken)
    {
        try
        {
            RenderedDocument rendered = await _images.RenderDocumentAsync(
                new DocumentCard
                {
                    Markdown      = markdown,
                    Note          = RENDER_TEST_NOTE,
                    FooterRight   = RENDER_TEST_FOOTER,
                    MaxPageHeight = MAX_TEST_PAGE_HEIGHT,
                    MaxPageBytes  = MAX_TEST_PAGE_BYTES
                },
                cancellationToken);
            IReadOnlyList<byte[]> pages = rendered.Pages.Count > 0 ? rendered.Pages : [rendered.Image];
            if (pages.Count == 1)
                return new MessageBody().AddImage(BASE64_PREFIX + Convert.ToBase64String(pages[0]));

            UserId senderId = (long)e.SelfId > 0 ? e.SelfId : (UserId)10000L;
            ForwardedMessageNode[] nodes =
            [
                .. pages.Select(page => new ForwardedMessageNode
                {
                    UserId     = senderId,
                    SenderName = RENDER_TEST_NOTE,
                    Segments   = new MessageBody().AddImage(BASE64_PREFIX + Convert.ToBase64String(page))
                })
            ];
            MessageBody forward = new();
            forward.Add(SegmentBuilder.Forward(nodes, title: RENDER_TEST_NOTE, summary: $"共 {pages.Count} 页"));
            return forward;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "渲染 Markdown 测试卡片失败");
            return new MessageBody($"渲染失败：{exception.Message}");
        }
    }

    private static CardLevel ToCardLevel(HealthLevel level) =>
        level switch
        {
            HealthLevel.Stopped  => CardLevel.Error,
            HealthLevel.Degraded => CardLevel.Warning,
            _                    => CardLevel.Normal
        };

    private async Task<IReadOnlyList<StatusItem>> ItemsAsync()
    {
        List<StatusItem> items =
        [
            .. ReportedComponents.Select(_health.Get).Select(status => new StatusItem
            {
                Level  = ToCardLevel(status.Level),
                Name   = HealthText.ComponentName(status.Component),
                Value  = HealthText.Describe(status.Level),
                Detail = status.Detail.Length > 0 ? status.Detail : null
            })
        ];

        long logBytes = new DirectoryInfo(_logLayout.Directory).EnumerateFiles().Sum(file => file.Length);
        items.Add(
            new StatusItem
            {
                Level  = CardLevel.Normal,
                Name   = "日志目录",
                Value  = $"{logBytes / BYTES_PER_MIB} MiB",
                Detail = $"上限 {_maxLogSizeMiB} MiB"
            });

        IReadOnlyList<PluginSnapshot> plugins = await _plugins.SnapshotAsync(CancellationToken.None);
        items.AddRange(
            plugins.Where(plugin => plugin.Status != PluginStatus.Disabled)
                   .Select(plugin => new StatusItem
                   {
                       Level  = plugin.Status == PluginStatus.Active ? CardLevel.Normal : CardLevel.Warning,
                       Name   = plugin.Name,
                       Value = plugin.Status switch
                       {
                           PluginStatus.Active  => "已启用",
                           PluginStatus.Pending => "等待激活",
                           _                    => "失败"
                       },
                       Detail = plugin.Error is null ? $"v{plugin.Version}" : $"v{plugin.Version}，{plugin.Error}"
                   }));
        return items;
    }

    private MessageBody Compose(IReadOnlyList<StatusItem> items)
    {
        try
        {
            byte[] png = _images.RenderStatus(
                new StatusCard
                {
                    Title = TITLE,
                    Time  = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _timeZone),
                    Items = items
                });
            return new MessageBody().AddImage(BASE64_PREFIX + Convert.ToBase64String(png));
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "绘制健康检查卡片失败，改发文字");
            return new MessageBody(
                string.Join(
                    '\n',
                    [TITLE, .. items.Select(item => item.Detail is null ? $"{item.Name}：{item.Value}" : $"{item.Name}：{item.Value}（{item.Detail}）")]));
        }
    }
}
