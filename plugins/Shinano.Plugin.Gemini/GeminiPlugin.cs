using Autofac;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Chat;
using Shinano.Plugin.Gemini.Media;
using Shinano.Plugin.Gemini.Panel;
using Shinano.Plugin.Gemini.Persistence;
using Shinano.Plugin.Gemini.Sandbox;
using Sora.Entities.Events;

namespace Shinano.Plugin.Gemini;

/// <summary>Gemini 对话与 PTC 沙箱 Agent 插件入口。</summary>
public sealed class GeminiPlugin : IShinanoPlugin
{
    private const string PAGE_TITLE            = "Gemini 对话设置";
    private const string PAGE_ENTRY            = "index.js";
    private const string SESSION_PURGE_JOB     = "清理闲置对话上下文";
    private const string ARTIFACT_CLEANUP_JOB  = "清理过期出站临时媒体";

    private static readonly TimeSpan SessionPurgeInterval    = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ArtifactCleanupInterval = TimeSpan.FromHours(1);

    private GeminiScopeStore?            _scope;
    private GeminiModelSettingsStore?    _modelSettings;
    private GeminiToolSettingsStore?     _toolSettings;
    private GeminiSandboxSettingsStore?  _sandboxSettings;
    private GeminiSpeechSettingsStore?   _speechSettings;
    private GeminiOutboundSettingsStore? _outboundSettings;
    private GeminiUsageStore?            _usage;
    private GeminiFilesClient?           _filesClient;
    private NanocellSessionManager?      _sandboxManager;
    private GeminiGroupHistoryTool?      _historyTool;
    private GeminiSandboxTools?          _sandboxTools;
    private GeminiMediaTools?            _mediaTools;
    private GeminiOutboundSender?        _outboundSender;
    private GeminiSpeechClient?          _speechClient;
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
        builder.RegisterType<GeminiSandboxSettingsStore>().SingleInstance();
        builder.RegisterType<GeminiSpeechSettingsStore>().SingleInstance();
        builder.RegisterType<GeminiOutboundSettingsStore>().SingleInstance();
        builder.RegisterType<GeminiUsageStore>().SingleInstance();
        builder.RegisterType<GeminiApiClient>().SingleInstance();
        builder.RegisterType<GeminiFilesClient>().SingleInstance();
        builder.RegisterType<GeminiStagedMediaTools>().SingleInstance();
        builder.RegisterType<NanocellSessionManager>().SingleInstance();
        builder.RegisterType<GeminiSandboxTools>().SingleInstance();
        builder.RegisterType<GeminiMediaTools>().SingleInstance();
        builder.RegisterType<GeminiOutboundSender>().SingleInstance();
        builder.RegisterType<GeminiSpeechClient>().SingleInstance();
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
            _scope            = scope.Resolve<GeminiScopeStore>();
            _modelSettings    = scope.Resolve<GeminiModelSettingsStore>();
            _toolSettings     = scope.Resolve<GeminiToolSettingsStore>();
            _sandboxSettings  = scope.Resolve<GeminiSandboxSettingsStore>();
            _speechSettings   = scope.Resolve<GeminiSpeechSettingsStore>();
            _outboundSettings = scope.Resolve<GeminiOutboundSettingsStore>();
            _usage            = scope.Resolve<GeminiUsageStore>();
            _filesClient      = scope.Resolve<GeminiFilesClient>();
            _sandboxManager   = scope.Resolve<NanocellSessionManager>();
            _historyTool      = scope.Resolve<GeminiGroupHistoryTool>();
            _sandboxTools     = scope.Resolve<GeminiSandboxTools>();
            _mediaTools       = scope.Resolve<GeminiMediaTools>();
            _outboundSender   = scope.Resolve<GeminiOutboundSender>();
            _speechClient     = scope.Resolve<GeminiSpeechClient>();
            _handler          = scope.Resolve<GeminiMessageHandler>();
            _panelApi         = scope.Resolve<GeminiPanelApi>();
            _conversations    = scope.Resolve<GeminiConversationStore>();
            _config           = scope.Resolve<IPluginConfig<GeminiConfig>>();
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
        await _sandboxSettings!.LoadAsync();
        await _speechSettings!.LoadAsync();
        await _outboundSettings!.LoadAsync();
        await _usage!.LoadAsync();

        // 对话会话重置、清空、超轮或闲置超时时同步销毁其沙箱工作区并清理 Gemini Files API 远端文件。
        _conversations!.SessionDisposed += OnSessionDisposed;

        context.AgentTools.Register(_historyTool!.CreateDefinition());
        foreach (AgentToolDefinition tool in _sandboxTools!.CreateDefinitions())
            context.AgentTools.Register(tool);
        foreach (AgentToolDefinition tool in _mediaTools!.CreateDefinitions())
            context.AgentTools.Register(tool);
        context.AgentTools.Register(_outboundSender!.CreateDefinition());
        foreach (AgentToolDefinition tool in _speechClient!.CreateDefinitions())
            context.AgentTools.Register(tool);

        context.AgentTools.RegisterConsumer(
            () => _toolSettings!.ToolCallEnabled,
            tool =>
            {
                GeminiSandboxSettingsRecord sandbox = _sandboxSettings!.Current;
                GeminiSpeechSettingsRecord speech = _speechSettings!.Current;
                bool speechEnabled = speech.Enabled && !string.IsNullOrWhiteSpace(speech.BaseUrl);
                bool cloneEnabled = speechEnabled && speech.AllowVoiceClone;
                return GeminiMessageHandler.IsCardManagedToolAvailable(
                           tool.Definition.Name,
                           sandbox.Enabled,
                           speechEnabled,
                           cloneEnabled)
                       && _toolSettings!.IsToolEnabled(tool.Definition.Name, tool.Definition.IsReadOnly);
            });
        context.OnEnabledChanged(enabled =>
        {
            if (!enabled)
                _ = Task.Run(() => _sandboxManager!.DestroyAllSessions());
        });
        context.Events.Subscribe<MessageReceivedEvent>(_handler!.HandleAsync);
        context.Scheduler.Register(SESSION_PURGE_JOB, SessionPurgeInterval, PurgeSessionsAsync, runImmediately: false);
        context.Scheduler.Register(ARTIFACT_CLEANUP_JOB, ArtifactCleanupInterval, CleanupArtifactsAsync, runImmediately: false);
        context.Panel.UsePage(PAGE_TITLE, PAGE_ENTRY);
        context.Panel.MapApi(_panelApi!.Map);
    }

    private void OnSessionDisposed(GeminiSessionKey sessionKey)
    {
        // SAFE: 回调仅在 InitializeAsync 订阅后触发。
        _sandboxManager!.DestroySession(sessionKey);
        _filesClient!.ScheduleDeleteSessionFiles(sessionKey);
    }

    private Task PurgeSessionsAsync(CancellationToken cancellationToken)
    {
        // SAFE: 任务在 InitializeAsync 中登记，此前 BuildCallback 已赋值。
        _conversations!.PurgeExpired(TimeSpan.FromMinutes(_config!.Value.ConversationTimeoutMinutes));
        return Task.CompletedTask;
    }

    private Task CleanupArtifactsAsync(CancellationToken cancellationToken)
    {
        // SAFE: 任务在 InitializeAsync 中登记，此前 BuildCallback 已赋值。
        return _outboundSender!.CleanupExpiredArtifactsAsync(cancellationToken);
    }
}
