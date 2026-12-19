using Microsoft.Extensions.Logging;
using Shinano.Framework.Plugins;
using SqlSugar;

namespace Shinano.Plugin.Gemini.Persistence;

/// <summary>Gemini GPT-SoVITS 语音合成配置存储：位于全局 schema，启动读入内存，保存即时生效。</summary>
public sealed class GeminiSpeechSettingsStore
{
    private static readonly HashSet<string> SupportedFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "wav", "ogg", "opus", "aac", "flac"
    };

    private readonly IPluginInitializationContext       _context;
    private readonly ILogger<GeminiSpeechSettingsStore> _logger;
    private readonly SemaphoreSlim                      _saving = new(1, 1);
    private volatile GeminiSpeechSettingsRecord         _current = new();

    /// <summary>创建存储。</summary>
    public GeminiSpeechSettingsStore(IPluginInitializationContext context, ILogger<GeminiSpeechSettingsStore> logger)
    {
        _context = context;
        _logger  = logger;
    }

    private ISqlSugarClient Database => _context.Database.Global;

    /// <summary>当前生效的语音合成配置。</summary>
    public GeminiSpeechSettingsRecord Current => _current;

    /// <summary>创建缺失的表并加载现有设置。</summary>
    public async Task LoadAsync()
    {
        Database.CodeFirst.InitTables<GeminiSpeechSettingsRecord>();
        GeminiSpeechSettingsRecord? existing = await Database.Queryable<GeminiSpeechSettingsRecord>()
                                                             .FirstAsync(record => record.Id == GeminiSpeechSettingsRecord.SINGLETON_ID);
        _current = existing ?? new GeminiSpeechSettingsRecord();
    }

    /// <summary>保存规范化后的语音合成配置并立即生效。</summary>
    public async Task SaveAsync(GeminiSpeechSettingsRecord record)
    {
        string fmt = (record.ResponseFormat ?? "mp3").Trim().ToLowerInvariant();
        if (!SupportedFormats.Contains(fmt))
            fmt = "mp3";

        GeminiSpeechSettingsRecord normalized = new()
        {
            Id              = GeminiSpeechSettingsRecord.SINGLETON_ID,
            Enabled         = record.Enabled,
            BaseUrl         = (record.BaseUrl ?? string.Empty).Trim().TrimEnd('/'),
            DefaultModel    = string.IsNullOrWhiteSpace(record.DefaultModel) ? "default" : record.DefaultModel.Trim(),
            DefaultVoice    = (record.DefaultVoice ?? string.Empty).Trim(),
            ResponseFormat  = fmt,
            Speed           = Math.Clamp(record.Speed, 0.5, 2.0),
            MaxCharacters   = Math.Clamp(record.MaxCharacters, 20, 4000),
            TimeoutSeconds  = Math.Clamp(record.TimeoutSeconds, 5, 300),
            AllowVoiceClone = record.AllowVoiceClone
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
            "面板修改 Gemini 语音合成配置：enabled={Enabled}，model={Model}，voice={Voice}，allowClone={AllowClone}",
            normalized.Enabled,
            normalized.DefaultModel,
            normalized.DefaultVoice,
            normalized.AllowVoiceClone);
    }
}
