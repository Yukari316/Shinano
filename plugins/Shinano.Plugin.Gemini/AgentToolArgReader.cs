using System.Globalization;
using System.Text.Json;

namespace Shinano.Plugin.Gemini;

/// <summary>Gemini 插件全部 Agent 工具共用的 <see cref="JsonElement" /> 参数读取辅助。</summary>
internal static class AgentToolArgReader
{
    /// <summary>读取字符串参数；缺失或非字符串时返回空串。</summary>
    public static string ReadString(JsonElement obj, string name, bool trim = true)
    {
        if (obj.ValueKind != JsonValueKind.Object
            || !obj.TryGetProperty(name, out JsonElement prop)
            || prop.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        string raw = prop.GetString() ?? string.Empty;
        return trim ? raw.Trim() : raw;
    }

    /// <summary>读取 32 位整数参数（可选兼容数字字符串）。</summary>
    public static int? TryReadInt(JsonElement obj, string name, bool allowString = false)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v))
            return v;
        if (allowString
            && prop.ValueKind == JsonValueKind.String
            && int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s))
        {
            return s;
        }

        return null;
    }

    /// <summary>读取 32 位整数参数，缺失或无效时返回默认值。</summary>
    public static int ReadInt(JsonElement obj, string name, int defaultValue, bool allowString = false) =>
        TryReadInt(obj, name, allowString) ?? defaultValue;

    /// <summary>读取 64 位整数参数（可选兼容数字字符串）。</summary>
    public static long? TryReadInt64(JsonElement obj, string name, bool allowString = false)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long v))
            return v;
        if (allowString
            && prop.ValueKind == JsonValueKind.String
            && long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long s))
        {
            return s;
        }

        return null;
    }

    /// <summary>读取双精度浮点参数。</summary>
    public static double? TryReadDouble(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double v))
            return v;
        return null;
    }

    /// <summary>读取布尔参数，缺失或非布尔值时返回默认值。</summary>
    public static bool ReadBool(JsonElement obj, string name, bool defaultValue)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement prop))
            return defaultValue;
        return prop.ValueKind switch
        {
            JsonValueKind.True  => true,
            JsonValueKind.False => false,
            _                   => defaultValue
        };
    }
}
