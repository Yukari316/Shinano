using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Media;
using Shinano.Plugin.Gemini.Persistence;
using Shinano.Plugin.Gemini.Sandbox;

namespace Shinano.Plugin.Gemini.Panel;

/// <summary>Gemini 专有面板的管理 API 路由登记，前缀由宿主规定为 <c>/api/plugin-api/gemini</c>。</summary>
public sealed class GeminiPanelApi
{
    private readonly GeminiScopeStore              _scope;
    private readonly GeminiModelSettingsStore      _modelSettings;
    private readonly GeminiToolSettingsStore       _toolSettings;
    private readonly GeminiSandboxSettingsStore    _sandboxSettings;
    private readonly GeminiSpeechSettingsStore     _speechSettings;
    private readonly GeminiOutboundSettingsStore   _outboundSettings;
    private readonly GeminiUsageStore              _usage;
    private readonly GeminiApiClient               _api;
    private readonly NanocellSessionManager        _sandboxManager;
    private readonly GeminiSpeechClient            _speechClient;
    private readonly IPluginConfig<GeminiConfig>   _config;
    private readonly IPluginSecrets<GeminiSecrets> _secrets;
    private readonly IPluginAgentTools             _agentTools;
    private readonly IBotAccessor                  _bot;

    /// <summary>创建路由登记。</summary>
    public GeminiPanelApi(
        GeminiScopeStore              scope,
        GeminiModelSettingsStore      modelSettings,
        GeminiToolSettingsStore       toolSettings,
        GeminiSandboxSettingsStore    sandboxSettings,
        GeminiSpeechSettingsStore     speechSettings,
        GeminiOutboundSettingsStore   outboundSettings,
        GeminiUsageStore              usage,
        GeminiApiClient               api,
        NanocellSessionManager        sandboxManager,
        GeminiSpeechClient            speechClient,
        IPluginConfig<GeminiConfig>   config,
        IPluginSecrets<GeminiSecrets> secrets,
        IPluginAgentTools             agentTools,
        IBotAccessor                  bot)
    {
        _scope            = scope;
        _modelSettings    = modelSettings;
        _toolSettings     = toolSettings;
        _sandboxSettings  = sandboxSettings;
        _speechSettings   = speechSettings;
        _outboundSettings = outboundSettings;
        _usage            = usage;
        _api              = api;
        _sandboxManager   = sandboxManager;
        _speechClient     = speechClient;
        _config           = config;
        _secrets          = secrets;
        _agentTools       = agentTools;
        _bot              = bot;
    }

    /// <summary>登记全部路由。</summary>
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/scope", () => GeminiPanelEndpoints.Scopes(_scope));
        routes.MapPut("/scope/{kind}", (string kind, GeminiScopeUpdate update) => GeminiPanelEndpoints.SaveScopeAsync(_scope, kind, update));
        routes.MapGet(
            "/scope/{kind}/candidates",
            (string kind, CancellationToken cancellationToken) => GeminiPanelEndpoints.CandidatesAsync(_bot, _scope, kind, cancellationToken));
        routes.MapGet("/model", () => GeminiPanelEndpoints.GetModelSettings(_modelSettings, _secrets));
        routes.MapPut("/model", (GeminiModelSettingsUpdate update) => GeminiPanelEndpoints.SaveModelSettingsAsync(_modelSettings, _secrets, update));
        routes.MapPut("/system-prompt", (GeminiSystemPromptUpdate update) => GeminiPanelEndpoints.SaveSystemPromptAsync(_modelSettings, _secrets, update));
        routes.MapGet("/models", (CancellationToken cancellationToken) => GeminiPanelEndpoints.ListModelsAsync(_api, _config, _secrets, cancellationToken));
        routes.MapGet("/usage", (int? days) => GeminiPanelEndpoints.UsageAsync(_usage, days));
        routes.MapGet("/tools", () => GeminiPanelEndpoints.GetTools(_toolSettings, _agentTools));
        routes.MapPut("/tools/enabled", (GeminiToolCallToggleUpdate update) => GeminiPanelEndpoints.SaveToolCallEnabledAsync(_toolSettings, _agentTools, update));
        routes.MapPut("/tools/item/{name}", (string name, GeminiToolItemUpdate update) => GeminiPanelEndpoints.SaveToolItemAsync(_toolSettings, _agentTools, name, update));

        routes.MapGet("/sandbox", () => GeminiPanelEndpoints.GetSandboxSettings(_sandboxSettings, _sandboxManager));
        routes.MapPut("/sandbox", (GeminiSandboxSettingsUpdate update) => GeminiPanelEndpoints.SaveSandboxSettingsAsync(_sandboxSettings, _sandboxManager, update));

        routes.MapGet("/speech", () => GeminiPanelEndpoints.GetSpeechSettings(_speechSettings));
        routes.MapPut("/speech", (GeminiSpeechSettingsUpdate update) => GeminiPanelEndpoints.SaveSpeechSettingsAsync(_speechSettings, update));
        routes.MapPost(
            "/speech/test",
            (GeminiSpeechTestRequest? request, CancellationToken cancellationToken) =>
                GeminiPanelEndpoints.TestSpeechAsync(_speechSettings, _speechClient, request, cancellationToken));
        routes.MapGet(
            "/speech/voices",
            (string? query, string? model, int? offset, int? limit, bool? refresh, string? baseUrl, CancellationToken cancellationToken) =>
                GeminiPanelEndpoints.SearchSpeechVoicesAsync(_speechSettings, _speechClient, query, model, offset, limit, refresh, baseUrl, cancellationToken));

        routes.MapGet("/outbound", () => GeminiPanelEndpoints.GetOutboundSettings(_outboundSettings));
        routes.MapPut("/outbound", (GeminiOutboundSettingsView update) => GeminiPanelEndpoints.SaveOutboundSettingsAsync(_outboundSettings, update));
    }
}
