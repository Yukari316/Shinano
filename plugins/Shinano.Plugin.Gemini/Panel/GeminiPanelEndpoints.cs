using Microsoft.AspNetCore.Http;
using Shinano.Framework.Plugins;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Media;
using Shinano.Plugin.Gemini.Persistence;
using Shinano.Plugin.Gemini.Sandbox;
using Sora.Entities.Info;

namespace Shinano.Plugin.Gemini.Panel;

/// <summary>Gemini 专有面板的管理 API 处理方法，路由见 <see cref="GeminiPanelApi" />。</summary>
internal static class GeminiPanelEndpoints
{
    /// <summary>群聊与好友私聊的响应白名单。</summary>
    internal static IResult Scopes(GeminiScopeStore store) =>
        Results.Ok(
            new GeminiScopesView
            {
                Group   = new GeminiScopeView { Ids = store.Get(GeminiScopeKind.Group).Ids },
                Private = new GeminiScopeView { Ids = store.Get(GeminiScopeKind.Private).Ids }
            });

    /// <summary>保存一类会话的白名单，保存后立即生效。</summary>
    internal static async Task<IResult> SaveScopeAsync(GeminiScopeStore store, string kind, GeminiScopeUpdate update)
    {
        if (ParseKind(kind) is not { } scopeKind)
            return Results.NotFound(new { error = $"没有 {kind} 类会话" });
        if (update.Ids is null || update.Ids.Any(id => id <= 0))
            return Results.BadRequest(new { error = "号码必须是正整数" });

        await store.SaveAsync(
            new GeminiScopeRecord
            {
                Kind = scopeKind,
                Ids  = [.. update.Ids.Distinct().Order()]
            });
        return Results.NoContent();
    }

    /// <summary>可选的群或好友列表，附带已在名单中但 Bot 已不在的群或已不是好友的号码。</summary>
    internal static async Task<IResult> CandidatesAsync(
        IBotAccessor      bot,
        GeminiScopeStore  store,
        string            kind,
        CancellationToken cancellationToken)
    {
        if (ParseKind(kind) is not { } scopeKind)
            return Results.NotFound(new { error = $"没有 {kind} 类会话" });

        IReadOnlyList<GeminiScopeCandidateView> current = scopeKind == GeminiScopeKind.Group
            ? await GroupsAsync(bot, cancellationToken)
            : await FriendsAsync(bot, cancellationToken);
        HashSet<long> currentIds = [.. current.Select(candidate => candidate.Id)];
        IEnumerable<GeminiScopeCandidateView> missing = store.Get(scopeKind)
                                                             .Ids.Where(id => !currentIds.Contains(id))
                                                             .Select(id => new GeminiScopeCandidateView { Id = id });
        return Results.Ok(current.Concat(missing).ToArray());
    }

    /// <summary>读取当前模型与思考深度配置。</summary>
    internal static IResult GetModelSettings(GeminiModelSettingsStore store, IPluginSecrets<GeminiSecrets> secrets) =>
        Results.Ok(BuildModelSettingsView(store.Current, secrets, thinking: null));

    /// <summary>保存模型与思考深度配置，保存后立即生效。</summary>
    internal static async Task<IResult> SaveModelSettingsAsync(
        GeminiModelSettingsStore      store,
        IPluginSecrets<GeminiSecrets> secrets,
        GeminiModelSettingsUpdate     update)
    {
        string model = GeminiModelCapabilities.NormalizeModelId(update.Model);
        if (model.Length == 0)
            return Results.BadRequest(new { error = "模型名称不能为空" });
        if (model.Length > 128)
            return Results.BadRequest(new { error = "模型名称不能超过 128 个字符" });

        string effort = GeminiModelCapabilities.NormalizeEffort(model, update.Effort, update.Thinking);
        await store.SaveAsync(model, effort);

        return Results.Ok(BuildModelSettingsView(store.Current, secrets, update.Thinking));
    }

    /// <summary>保存多行系统提示词，保存后立即生效。</summary>
    internal static async Task<IResult> SaveSystemPromptAsync(
        GeminiModelSettingsStore      store,
        IPluginSecrets<GeminiSecrets> secrets,
        GeminiSystemPromptUpdate      update)
    {
        string normalized = (update.SystemPrompt ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        if (normalized.Length > 8000)
            return Results.BadRequest(new { error = "系统提示词不能超过 8000 字" });

        await store.SaveSystemPromptAsync(normalized);
        return Results.Ok(BuildModelSettingsView(store.Current, secrets, thinking: null));
    }

    private static GeminiModelSettingsView BuildModelSettingsView(
        GeminiModelSettingsRecord     current,
        IPluginSecrets<GeminiSecrets> secrets,
        bool?                         thinking)
    {
        string model = GeminiModelCapabilities.NormalizeModelId(current.Model);
        if (model.Length == 0) model = GeminiModelCapabilities.DEFAULT_MODEL;
        // 空 effort 表示保存时已确认该模型不支持思考；重新读取时没有模型列表的 thinking 标记，不能再按模型名推断。
        bool thinkingDisabled = current.Effort.Length == 0;
        IReadOnlyList<string> allowed = thinkingDisabled ? [] : GeminiModelCapabilities.GetAllowedEfforts(model, thinking);
        string effort = thinkingDisabled ? string.Empty : GeminiModelCapabilities.NormalizeEffort(model, current.Effort, thinking);

        return new GeminiModelSettingsView
        {
            Model          = model,
            Effort         = effort,
            AllowedEfforts = allowed,
            HasApiKey      = !string.IsNullOrWhiteSpace(secrets.Value.ApiKey),
            SystemPrompt   = current.SystemPrompt ?? string.Empty
        };
    }

    /// <summary>经配置中的 Base URL 与代理调用 Gemini API 拉取可用模型列表。</summary>
    internal static async Task<IResult> ListModelsAsync(
        GeminiApiClient               api,
        IPluginConfig<GeminiConfig>   config,
        IPluginSecrets<GeminiSecrets> secrets,
        CancellationToken             cancellationToken)
    {
        string apiKey = secrets.Value.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
            return Results.BadRequest(new { error = "尚未配置 Gemini API Key，请先在上方的机密卡片中填写并保存" });

        try
        {
            GeminiConfig currentConfig = config.Value;
            IReadOnlyList<GeminiModelInfo> models = await api.ListModelsAsync(
                currentConfig.BaseUrl,
                currentConfig.ProxyUrl,
                apiKey,
                cancellationToken);
            GeminiModelOptionView[] views =
            [
                .. models.Select(model => new GeminiModelOptionView
                {
                    Id             = model.Id,
                    DisplayName    = model.DisplayName,
                    Description    = model.Description,
                    Thinking       = model.Thinking,
                    AllowedEfforts = model.AllowedEfforts
                })
            ];
            return Results.Ok(views);
        }
        catch (GeminiApiException exception)
        {
            return Results.Json(new { error = $"拉取模型列表失败：{exception.Message}" }, statusCode: StatusCodes.Status502BadGateway);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Json(new { error = "拉取模型列表超时，请检查 Base URL、代理与网络连接" }, statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }

    /// <summary>查询指定时间窗口内的用量统计（成本 USD、请求数、token 消耗与缓存命中率）。</summary>
    internal static async Task<IResult> UsageAsync(GeminiUsageStore store, int? days)
    {
        int window = days is null ? 30 : days.Value <= 0 ? 0 : Math.Clamp(days.Value, 1, 3650);
        IReadOnlyList<GeminiUsageRecord> rows = await store.QueryAsync(window);

        GeminiUsageMetricsView totals = Aggregate(rows);
        GeminiModelUsageView[] byModel =
        [
            .. rows.GroupBy(row => row.Model, StringComparer.OrdinalIgnoreCase)
                   .Select(group => new GeminiModelUsageView
                   {
                       Model   = group.First().Model,
                       Metrics = Aggregate(group)
                   })
                   .OrderByDescending(item => item.Metrics.CostUsd)
                   .ThenByDescending(item => item.Metrics.RequestCount)
        ];
        GeminiDailyUsageView[] daily =
        [
            .. rows.GroupBy(row => row.StatDate, StringComparer.Ordinal)
                   .Select(group => new GeminiDailyUsageView
                   {
                       Date    = group.Key,
                       Metrics = Aggregate(group)
                   })
                   .OrderByDescending(item => item.Date, StringComparer.Ordinal)
        ];

        return Results.Ok(
            new GeminiUsageSummaryView
            {
                Days    = window,
                Totals  = totals,
                ByModel = byModel,
                Daily   = daily
            });
    }

    private static GeminiUsageMetricsView Aggregate(IEnumerable<GeminiUsageRecord> rows)
    {
        long requests = 0;
        long successes = 0;
        long prompt = 0;
        long cached = 0;
        long candidates = 0;
        long thoughts = 0;
        long total = 0;
        decimal cost = 0m;

        foreach (GeminiUsageRecord row in rows)
        {
            requests   += row.RequestCount;
            successes  += row.SuccessCount;
            prompt     += row.PromptTokens;
            cached     += row.CachedTokens;
            candidates += row.CandidatesTokens;
            thoughts   += row.ThoughtsTokens;
            total      += row.TotalTokens;
            cost       += row.CostUsd;
        }

        double cacheHitRate = prompt > 0 ? Math.Clamp((double)cached / prompt, 0, 1) : 0;
        return new GeminiUsageMetricsView
        {
            RequestCount     = requests,
            SuccessCount     = successes,
            FailedCount      = Math.Max(0, requests - successes),
            PromptTokens     = prompt,
            CachedTokens     = cached,
            CandidatesTokens = candidates,
            ThoughtsTokens   = thoughts,
            TotalTokens      = total,
            CacheHitRate     = cacheHitRate,
            CostUsd          = Math.Round(cost, 6, MidpointRounding.AwayFromZero)
        };
    }

    /// <summary>查询当前 Agent 工具总开关、已启用工具列表与可添加工具列表。</summary>
    internal static IResult GetTools(GeminiToolSettingsStore toolSettings, IPluginAgentTools agentTools) =>
        Results.Ok(BuildToolsView(toolSettings, agentTools));

    /// <summary>保存 Tool Call 总开关并立即生效。</summary>
    internal static async Task<IResult> SaveToolCallEnabledAsync(
        GeminiToolSettingsStore    toolSettings,
        IPluginAgentTools          agentTools,
        GeminiToolCallToggleUpdate update)
    {
        await toolSettings.SetToolCallEnabledAsync(update.Enabled);
        return Results.Ok(BuildToolsView(toolSettings, agentTools));
    }

    /// <summary>添加或移除单个 Agent 工具并立即生效。</summary>
    internal static async Task<IResult> SaveToolItemAsync(
        GeminiToolSettingsStore toolSettings,
        IPluginAgentTools       agentTools,
        string                  toolName,
        GeminiToolItemUpdate    update)
    {
        string normalized = toolName.Trim();
        IReadOnlyList<RegisteredAgentTool> registered = agentTools.GetRegisteredTools();
        if (!registered.Any(item => string.Equals(item.Definition.Name, normalized, StringComparison.Ordinal)))
            return Results.NotFound(new { error = $"未找到 Agent 工具 {normalized}" });

        await toolSettings.SetToolEnabledAsync(normalized, update.Enabled);
        return Results.Ok(BuildToolsView(toolSettings, agentTools));
    }

    internal static GeminiToolsView BuildToolsView(GeminiToolSettingsStore toolSettings, IPluginAgentTools agentTools)
    {
        IReadOnlyList<RegisteredAgentTool> registered = agentTools.GetRegisteredTools();
        List<GeminiAgentToolView> enabled = [];
        List<GeminiAgentToolView> availableToAdd = [];

        foreach (RegisteredAgentTool item in registered.OrderBy(t => t.PluginName, StringComparer.CurrentCulture)
                                                       .ThenBy(t => t.Definition.DisplayName, StringComparer.CurrentCulture))
        {
            GeminiAgentToolView view = new()
            {
                Name            = item.Definition.Name,
                DisplayName     = item.Definition.DisplayName,
                Description     = item.Definition.Description,
                Version         = item.Version,
                PluginId        = item.PluginId,
                PluginName      = item.PluginName,
                PluginEnabled   = item.PluginEnabled,
                HostEnabled     = item.HostEnabled,
                IsReadOnly      = item.Definition.IsReadOnly,
                AllowedSessions = FormatAllowedSessions(item.Definition.AllowedSessions)
            };

            if (toolSettings.IsToolEnabled(item.Definition.Name, item.Definition.IsReadOnly))
                enabled.Add(view);
            else
                availableToAdd.Add(view);
        }

        return new GeminiToolsView
        {
            ToolCallEnabled = toolSettings.ToolCallEnabled,
            EnabledTools    = enabled,
            AvailableToAdd  = availableToAdd
        };
    }

    /// <summary>读取当前沙箱与网络策略配置及运行就绪状态。</summary>
    internal static IResult GetSandboxSettings(GeminiSandboxSettingsStore store, NanocellSessionManager manager) =>
        Results.Ok(BuildSandboxView(store.Current, manager.ProbeAvailability()));

    /// <summary>校验并保存沙箱与网络策略配置，立即生效并热更新活跃沙箱。</summary>
    internal static async Task<IResult> SaveSandboxSettingsAsync(
        GeminiSandboxSettingsStore  store,
        NanocellSessionManager      manager,
        GeminiSandboxSettingsUpdate update)
    {
        if (!TryNormalizeCidrs(update.DenyCidrs, out string[] denyCidrs, out string cidrError))
            return Results.BadRequest(new { error = cidrError });
        if (!TryNormalizeCidrs(update.AllowCidrs, out string[] allowCidrs, out cidrError))
            return Results.BadRequest(new { error = cidrError });
        if (!TryNormalizeDomains(update.DenyDomains, out string[] denyDomains, out string domainError))
            return Results.BadRequest(new { error = domainError });
        if (!TryNormalizeDomains(update.AllowDomains, out string[] allowDomains, out domainError))
            return Results.BadRequest(new { error = domainError });

        string proxy = (update.ProxyUrl ?? string.Empty).Trim();
        if (proxy.Length > 0 && (!Uri.TryCreate(proxy, UriKind.Absolute, out Uri? proxyUri) || proxyUri.Scheme is not ("http" or "https")))
            return Results.BadRequest(new { error = "沙箱代理地址必须是有效的 http:// 或 https:// URL" });

        await store.SaveAsync(
            new GeminiSandboxSettingsRecord
            {
                Id                     = GeminiSandboxSettingsRecord.SINGLETON_ID,
                Enabled                = update.Enabled,
                MaxConcurrentSandboxes = update.MaxConcurrentSandboxes,
                MemoryLimitMb          = update.MemoryLimitMb,
                VfsQuotaMb             = update.VfsQuotaMb,
                ExecTimeoutSeconds     = update.ExecTimeoutSeconds,
                EnableL3               = update.EnableL3,
                AllowNetwork           = update.AllowNetwork,
                BlockPrivateNetworks   = update.BlockPrivateNetworks,
                ProxyUrl               = proxy,
                DenyCidrsJson          = GeminiSandboxSettingsRecord.SerializeList(denyCidrs),
                AllowCidrsJson         = GeminiSandboxSettingsRecord.SerializeList(allowCidrs),
                DenyDomainsJson        = GeminiSandboxSettingsRecord.SerializeList(denyDomains),
                AllowDomainsJson       = GeminiSandboxSettingsRecord.SerializeList(allowDomains),
                NativeLibraryPath      = (update.NativeLibraryPath ?? string.Empty).Trim(),
                WasmAssetsPath         = (update.WasmAssetsPath ?? string.Empty).Trim()
            });

        return Results.Ok(BuildSandboxView(store.Current, manager.ProbeAvailability()));
    }

    /// <summary>读取当前 GPT-SoVITS 语音合成配置。</summary>
    internal static IResult GetSpeechSettings(GeminiSpeechSettingsStore store) =>
        Results.Ok(BuildSpeechView(store.Current));

    /// <summary>校验并保存 GPT-SoVITS 语音合成配置。</summary>
    internal static async Task<IResult> SaveSpeechSettingsAsync(
        GeminiSpeechSettingsStore  store,
        GeminiSpeechSettingsUpdate update)
    {
        string baseUrl = (update.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (baseUrl.Length > 0 && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https")))
            return Results.BadRequest(new { error = "GPT-SoVITS 服务地址必须是有效的 http:// 或 https:// URL" });

        await store.SaveAsync(
            new GeminiSpeechSettingsRecord
            {
                Id              = GeminiSpeechSettingsRecord.SINGLETON_ID,
                Enabled         = update.Enabled,
                BaseUrl         = baseUrl,
                DefaultModel    = update.DefaultModel,
                DefaultVoice    = update.DefaultVoice,
                ResponseFormat  = update.ResponseFormat,
                Speed           = update.Speed,
                MaxCharacters   = update.MaxCharacters,
                TimeoutSeconds  = update.TimeoutSeconds,
                AllowVoiceClone = update.AllowVoiceClone
            });

        return Results.Ok(BuildSpeechView(store.Current));
    }

    /// <summary>测试 GPT-SoVITS 服务端连通性。</summary>
    internal static async Task<IResult> TestSpeechAsync(
        GeminiSpeechSettingsStore store,
        GeminiSpeechClient        client,
        GeminiSpeechTestRequest?  request,
        CancellationToken         cancellationToken)
    {
        string baseUrl = !string.IsNullOrWhiteSpace(request?.BaseUrl)
            ? request.BaseUrl.Trim()
            : store.Current.BaseUrl ?? string.Empty;
        SpeechHealthResult res = await client.CheckHealthAsync(baseUrl, store.Current.TimeoutSeconds, cancellationToken);
        return Results.Ok(
            new GeminiSpeechTestView
            {
                Healthy = res.Healthy,
                Message = res.Message,
                Detail  = res.Detail
            });
    }

    /// <summary>按关键字与集合分页检索 GPT-SoVITS 音色列表（供面板带搜索音色对话框使用）。</summary>
    internal static async Task<IResult> SearchSpeechVoicesAsync(
        GeminiSpeechSettingsStore store,
        GeminiSpeechClient        client,
        string?                   query,
        string?                   model,
        int?                      offset,
        int?                      limit,
        bool?                     refresh,
        string?                   baseUrl,
        CancellationToken         cancellationToken)
    {
        string targetUrl = !string.IsNullOrWhiteSpace(baseUrl)
            ? baseUrl.Trim()
            : store.Current.BaseUrl ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetUrl))
            return Results.BadRequest(new { error = "请先填写 GPT-SoVITS 服务地址" });

        try
        {
            SpeechVoicesPage page = await client.SearchVoicesAsync(
                targetUrl,
                query,
                model,
                offset ?? 0,
                limit ?? 30,
                store.Current.TimeoutSeconds,
                refresh ?? false,
                cancellationToken);
            return Results.Ok(page);
        }
        catch (Exception exception)
        {
            return Results.Json(new { error = $"拉取音色列表失败：{exception.Message}" }, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>读取当前富媒体出站配额配置。</summary>
    internal static IResult GetOutboundSettings(GeminiOutboundSettingsStore store) =>
        Results.Ok(BuildOutboundView(store.Current));

    /// <summary>保存富媒体出站配额配置。</summary>
    internal static async Task<IResult> SaveOutboundSettingsAsync(
        GeminiOutboundSettingsStore store,
        GeminiOutboundSettingsView  update)
    {
        await store.SaveAsync(
            new GeminiOutboundSettingsRecord
            {
                Id                      = GeminiOutboundSettingsRecord.SINGLETON_ID,
                MaxMessagesPerTurn      = update.MaxMessagesPerTurn,
                MaxFilesPerTurn         = update.MaxFilesPerTurn,
                MaxFileSizeMb           = update.MaxFileSizeMb,
                ShortPlainTextThreshold = update.ShortPlainTextThreshold
            });
        return Results.Ok(BuildOutboundView(store.Current));
    }

    private static GeminiSandboxSettingsView BuildSandboxView(GeminiSandboxSettingsRecord r, SandboxAvailabilityStatus status) =>
        new()
        {
            Enabled                = r.Enabled,
            MaxConcurrentSandboxes = r.MaxConcurrentSandboxes,
            MemoryLimitMb          = r.MemoryLimitMb,
            VfsQuotaMb             = r.VfsQuotaMb,
            ExecTimeoutSeconds     = r.ExecTimeoutSeconds,
            EnableL3               = r.EnableL3,
            AllowNetwork           = r.AllowNetwork,
            BlockPrivateNetworks   = r.BlockPrivateNetworks,
            ProxyUrl               = r.ProxyUrl ?? string.Empty,
            DenyCidrs              = r.GetDenyCidrs(),
            AllowCidrs             = r.GetAllowCidrs(),
            DenyDomains            = r.GetDenyDomains(),
            AllowDomains           = r.GetAllowDomains(),
            NativeLibraryPath      = r.NativeLibraryPath ?? string.Empty,
            WasmAssetsPath         = r.WasmAssetsPath ?? string.Empty,
            NativeLibraryFound     = status.NativeLibraryFound,
            WasmAssetsFound        = status.WasmAssetsFound,
            ActiveSessions         = status.ActiveSessions,
            LastError              = status.LastError,
            NativeVersion          = status.NativeVersion,
            NativeTarget           = status.NativeTarget,
            NativeBuildProfile     = status.NativeBuildProfile,
            NativeGitSha           = status.NativeGitSha
        };

    private static GeminiSpeechSettingsView BuildSpeechView(GeminiSpeechSettingsRecord r) =>
        new()
        {
            Enabled         = r.Enabled,
            BaseUrl         = r.BaseUrl ?? string.Empty,
            DefaultModel    = string.IsNullOrWhiteSpace(r.DefaultModel) ? "default" : r.DefaultModel,
            DefaultVoice    = r.DefaultVoice ?? string.Empty,
            ResponseFormat  = string.IsNullOrWhiteSpace(r.ResponseFormat) ? "mp3" : r.ResponseFormat,
            Speed           = r.Speed,
            MaxCharacters   = r.MaxCharacters,
            TimeoutSeconds  = r.TimeoutSeconds,
            AllowVoiceClone = r.AllowVoiceClone
        };

    private static GeminiOutboundSettingsView BuildOutboundView(GeminiOutboundSettingsRecord r) =>
        new()
        {
            MaxMessagesPerTurn      = r.MaxMessagesPerTurn,
            MaxFilesPerTurn         = r.MaxFilesPerTurn,
            MaxFileSizeMb           = r.MaxFileSizeMb,
            ShortPlainTextThreshold = r.ShortPlainTextThreshold
        };

    private static bool TryNormalizeCidrs(string[]? rawList, out string[] normalized, out string error)
    {
        List<string> items = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        if (rawList is not null)
        {
            foreach (string raw in rawList)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (!GeminiSandboxSettingsStore.TryValidateCidr(raw, out string clean, out error))
                {
                    normalized = [];
                    return false;
                }

                if (seen.Add(clean))
                    items.Add(clean);
            }
        }

        normalized = [.. items];
        error      = string.Empty;
        return true;
    }

    private static bool TryNormalizeDomains(string[]? rawList, out string[] normalized, out string error)
    {
        List<string> items = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        if (rawList is not null)
        {
            foreach (string raw in rawList)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (!GeminiSandboxSettingsStore.TryValidateDomainPattern(raw, out string clean, out error))
                {
                    normalized = [];
                    return false;
                }

                if (seen.Add(clean))
                    items.Add(clean);
            }
        }

        normalized = [.. items];
        error      = string.Empty;
        return true;
    }

    private static string[] FormatAllowedSessions(AgentSessionKind sessions)
    {
        List<string> labels = [];
        if (sessions.HasFlag(AgentSessionKind.Group)) labels.Add("group");
        if (sessions.HasFlag(AgentSessionKind.Private)) labels.Add("private");
        return [.. labels];
    }

    private static GeminiScopeKind? ParseKind(string kind) =>
        kind switch
        {
            "group"   => GeminiScopeKind.Group,
            "private" => GeminiScopeKind.Private,
            _         => null
        };

    private static async Task<IReadOnlyList<GeminiScopeCandidateView>> GroupsAsync(IBotAccessor bot, CancellationToken cancellationToken)
    {
        IReadOnlyList<GroupInfo> groups = bot.Api is { } api && await api.GetGroupListAsync(false, cancellationToken) is { IsSuccess: true, Data: { } list }
            ? list
            : [];
        return
        [
            .. groups.OrderBy(group => group.GroupName, StringComparer.CurrentCulture)
                     .Select(group => new GeminiScopeCandidateView
                     {
                         Id   = group.GroupId,
                         Name = group.GroupName
                     })
        ];
    }

    private static async Task<IReadOnlyList<GeminiScopeCandidateView>> FriendsAsync(IBotAccessor bot, CancellationToken cancellationToken)
    {
        IReadOnlyList<FriendInfo> friends = bot.Api is { } api && await api.GetFriendListAsync(false, cancellationToken) is { IsSuccess: true, Data: { } list }
            ? list
            : [];
        return
        [
            .. friends.Select(friend => new GeminiScopeCandidateView
                      {
                          Id   = friend.UserId,
                          Name = string.IsNullOrEmpty(friend.Remark) ? friend.Nickname : friend.Remark
                      })
                      .OrderBy(candidate => candidate.Name, StringComparer.CurrentCulture)
        ];
    }
}
