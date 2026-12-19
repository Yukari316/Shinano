using SqlSugar;

namespace Shinano.Plugin.Gemini.Persistence;

/// <summary>Gemini 语音合成（GPT-SoVITS）配置，位于全局 schema。</summary>
[SugarTable("gemini_speech_settings")]
public sealed class GeminiSpeechSettingsRecord
{
    /// <summary>单行配置主键。</summary>
    public const int SINGLETON_ID = 1;

    /// <summary>主键，固定为 <see cref="SINGLETON_ID" />。</summary>
    [SugarColumn(ColumnName = "id", IsPrimaryKey = true)]
    public int Id { get; set; } = SINGLETON_ID;

    /// <summary>是否启用 GPT-SoVITS 语音合成工具。</summary>
    [SugarColumn(ColumnName = "enabled")]
    public bool Enabled { get; set; }

    /// <summary>GPT-SoVITS 服务端根地址（如 <c>http://127.0.0.1:9880</c>）。</summary>
    [SugarColumn(ColumnName = "base_url", Length = 512, IsNullable = true)]
    public string? BaseUrl { get; set; } = string.Empty;

    /// <summary>默认音色集合（对应服务端 <c>model</c> 字段，默认 <c>default</c>）。</summary>
    [SugarColumn(ColumnName = "default_model", Length = 128, IsNullable = true)]
    public string? DefaultModel { get; set; } = "default";

    /// <summary>默认音色 ID（对应服务端 <c>voice</c> 字段）。</summary>
    [SugarColumn(ColumnName = "default_voice", Length = 256, IsNullable = true)]
    public string? DefaultVoice { get; set; } = string.Empty;

    /// <summary>默认输出音频格式（<c>mp3</c>、<c>wav</c>、<c>ogg</c>、<c>opus</c>、<c>flac</c>）。</summary>
    [SugarColumn(ColumnName = "response_format", Length = 16, IsNullable = true)]
    public string? ResponseFormat { get; set; } = "mp3";

    /// <summary>默认语速倍率（0.5 到 2.0）。</summary>
    [SugarColumn(ColumnName = "speed")]
    public double Speed { get; set; } = 1.0;

    /// <summary>单次合成允许的最大字符数。</summary>
    [SugarColumn(ColumnName = "max_characters")]
    public int MaxCharacters { get; set; } = 500;

    /// <summary>单次合成 HTTP 超时秒数。</summary>
    [SugarColumn(ColumnName = "timeout_seconds")]
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>是否允许模型调用即时参考音频克隆接口（<c>/api/gpt-sovits/clone/upload</c>）；默认关闭。</summary>
    [SugarColumn(ColumnName = "allow_voice_clone")]
    public bool AllowVoiceClone { get; set; }
}
