using Autofac;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Chat;
using Shinano.Plugin.Gemini.Panel;
using Shinano.Plugin.Gemini.Persistence;
using Sora.Entities.Events;

namespace Shinano.Plugin.Gemini;

/// <summary>Gemini 对话插件入口。</summary>
public sealed class GeminiPlugin : IShinanoPlugin
{
    private const string PAGE_TITLE        = "Gemini 对话设置";
    private const string PAGE_ENTRY        = "index.js";
    private const string SESSION_PURGE_JOB = "清理闲置对话上下文";

    // 闲置判断在每次提问时即时进行，此任务只负责及时释放闲置会话状态。
    private static readonly TimeSpan SessionPurgeInterval = TimeSpan.FromMinutes(5);

    private GeminiScopeStore?            _scope;
    private GeminiModelSettingsStore?    _modelSettings;
    private GeminiToolSettingsStore?     _toolSettings;
    private GeminiUsageStore?            _usage;
    private GeminiGroupHistoryTool?      _historyTool;
    private GeminiMessageHandler?        _handler;
    private GeminiPanelApi?              _panelApi;
    private GeminiConversationStore?     _conversations;
    private IPluginConfig<GeminiConfig>? _config;

    /// <inheritdoc />
    public void ConfigureServices(ContainerBuilder builder)
    {
        builder.Register(context => context.Resolve<IPluginInitializationContext>().Config<GeminiConfig>())
               .As<IPluginConfig<GeminiConfig>>()
               .SingleInstance();
        builder.Register(context => context.Resolve<IPluginInitializationContext>().Secrets<GeminiSecrets>())
               .As<IPluginSecrets<GeminiSecrets>>()
               .SingleInstance();
        builder.Register(context => context.Resolve<IPluginInitializationContext>().Bot)
               .As<IBotAccessor>()
               .SingleInstance();
        builder.Register(context => context.Resolve<IPluginInitializationContext>().Images)
               .As<IPluginImages>()
               .SingleInstance();
        builder.Register(context => context.Resolve<IPluginInitializationContext>().AgentTools)
               .As<IPluginAgentTools>()
               .SingleInstance();

        builder.RegisterInstance(TimeProvider.System).As<TimeProvider>();
        builder.RegisterType<GeminiScopeStore>().SingleInstance();
        builder.RegisterType<GeminiModelSettingsStore>().SingleInstance();
        builder.RegisterType<GeminiToolSettingsStore>().SingleInstance();
        builder.RegisterType<GeminiUsageStore>().SingleInstance();
        builder.RegisterType<GeminiApiClient>().SingleInstance();
        builder.RegisterType<GeminiToolExecutor>().SingleInstance();
        builder.RegisterType<GeminiCooldownTracker>().SingleInstance();
        builder.RegisterType<GeminiInputReader>().SingleInstance();
        builder.RegisterType<GeminiGroupHistoryReader>().SingleInstance();
        builder.RegisterType<GeminiTurnHistoryTracker>().SingleInstance();
        builder.RegisterType<GeminiGroupHistoryTool>().SingleInstance();
        builder.RegisterType<GeminiConversationStore>().SingleInstance();
        builder.RegisterType<GeminiMessageHandler>().SingleInstance();
        builder.RegisterType<GeminiPanelApi>().SingleInstance();

        builder.RegisterBuildCallback(scope =>
        {
            _scope         = scope.Resolve<GeminiScopeStore>();
            _modelSettings = scope.Resolve<GeminiModelSettingsStore>();
            _toolSettings  = scope.Resolve<GeminiToolSettingsStore>();
            _usage         = scope.Resolve<GeminiUsageStore>();
            _historyTool   = scope.Resolve<GeminiGroupHistoryTool>();
            _handler       = scope.Resolve<GeminiMessageHandler>();
            _panelApi      = scope.Resolve<GeminiPanelApi>();
            _conversations = scope.Resolve<GeminiConversationStore>();
            _config        = scope.Resolve<IPluginConfig<GeminiConfig>>();
        });
    }

    /// <inheritdoc />
    public void ConfigurePanel(IPanelRegistration panel)
    {
        panel.UseConfig<GeminiConfig>();
        panel.UseSecrets<GeminiSecrets>();
    }

    /// <inheritdoc />
    public async ValueTask InitializeAsync(IPluginInitializationContext context, CancellationToken cancellationToken)
    {
        // SAFE: ConfigureServices 阶段已由 Autofac BuildCallback 解析并赋值。
        await _scope!.LoadAsync();
        await _modelSettings!.LoadAsync();
        await _toolSettings!.LoadAsync();
        await _usage!.LoadAsync();
        context.AgentTools.Register(_historyTool!.CreateDefinition());
        context.AgentTools.RegisterConsumer(
            () => _toolSettings!.ToolCallEnabled,
            tool => _toolSettings!.IsToolEnabled(tool.Definition.Name, tool.Definition.IsReadOnly));
        context.Events.Subscribe<MessageReceivedEvent>(_handler!.HandleAsync);
        context.Scheduler.Register(SESSION_PURGE_JOB, SessionPurgeInterval, PurgeSessionsAsync, runImmediately: false);
        context.Panel.UsePage(PAGE_TITLE, PAGE_ENTRY);
        context.Panel.MapApi(_panelApi!.Map);
    }

    private Task PurgeSessionsAsync(CancellationToken cancellationToken)
    {
        // SAFE: 任务在 InitializeAsync 中登记，此前 BuildCallback 已赋值。
        _conversations!.PurgeExpired(TimeSpan.FromMinutes(_config!.Value.ConversationTimeoutMinutes));
        return Task.CompletedTask;
    }
}
