using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using SqlSugar;

namespace Shinano.Plugin.Gemini.Persistence;

/// <summary>Gemini 出站与媒体配额配置存储：位于全局 schema，启动读入内存，保存即时生效。</summary>
public sealed class GeminiOutboundSettingsStore
{
    private readonly IPluginInitializationContext         _context;
    private readonly ILogger<GeminiOutboundSettingsStore> _logger;
    private readonly SemaphoreSlim                        _saving = new(1, 1);
    private volatile GeminiOutboundSettingsRecord         _current = new();

    /// <summary>创建存储。</summary>
    public GeminiOutboundSettingsStore(IPluginInitializationContext context, ILogger<GeminiOutboundSettingsStore> logger)
    {
        _context = context;
        _logger  = logger;
    }

    private ISqlSugarClient Database => _context.Database.Global;

    /// <summary>当前生效的出站配额配置。</summary>
    public GeminiOutboundSettingsRecord Current => _current;

    /// <summary>创建缺失的表并加载现有设置。</summary>
    public async Task LoadAsync()
    {
        Database.CodeFirst.InitTables<GeminiOutboundSettingsRecord>();
        GeminiOutboundSettingsRecord? existing = await Database.Queryable<GeminiOutboundSettingsRecord>()
                                                               .FirstAsync(record => record.Id == GeminiOutboundSettingsRecord.SINGLETON_ID);
        _current = existing ?? new GeminiOutboundSettingsRecord();
    }

    /// <summary>保存规范化后的出站配额配置并立即生效。</summary>
    public async Task SaveAsync(GeminiOutboundSettingsRecord record)
    {
        GeminiOutboundSettingsRecord normalized = new()
        {
            Id                      = GeminiOutboundSettingsRecord.SINGLETON_ID,
            MaxMessagesPerTurn      = Math.Clamp(record.MaxMessagesPerTurn, 1, 20),
            MaxFilesPerTurn         = Math.Clamp(record.MaxFilesPerTurn, 1, 10),
            MaxFileSizeMb           = Math.Clamp(record.MaxFileSizeMb, 1, 200),
            ShortPlainTextThreshold = Math.Clamp(record.ShortPlainTextThreshold, 0, 1000)
        };

        await _saving.WaitAsync();
        try
        {
            await Database.Storageable(normalized).ExecuteCommandAsync();
            _current = normalized;
        }
        finally
        {
            _saving.Release();
        }

        _logger.LogInformation(
            "面板修改 Gemini 出站配额配置：maxMsgs={MaxMsgs}，maxFiles={MaxFiles}，maxFileMb={MaxFileMb}，shortText={ShortText}",
            normalized.MaxMessagesPerTurn,
            normalized.MaxFilesPerTurn,
            normalized.MaxFileSizeMb,
            normalized.ShortPlainTextThreshold);
    }
}
