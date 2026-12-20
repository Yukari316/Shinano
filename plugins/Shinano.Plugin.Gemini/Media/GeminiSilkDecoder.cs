using System.Buffers.Binary;
using System.Text;
using Shinano.Plugin.Gemini.Api;
using Shinano.Plugin.Gemini.Chat;
using SilkCodec.NET;

namespace Shinano.Plugin.Gemini.Media;

/// <summary>
/// QQ 语音 SILK v3 解码器与 Gemini 原生多模态格式识别器：
/// 将 Tencent/标准 SILK v3 音频在内存中解码为 24 kHz 16-bit 单声道 RIFF WAV（无需启动外部进程），
/// 并按魔数与声明 MIME 分类图片、音频、视频与 PDF 文档，供 Gemini Files API 原生读取或沙箱挂载使用。
/// </summary>
public static class GeminiSilkDecoder
{
    /// <summary>解码 SILK v3 输出 WAV 的默认采样率（Hz）。</summary>
    public const int DEFAULT_SAMPLE_RATE = 24000;

    /// <summary>允许在内存中解码的 SILK v3 输入最大字节数（4 MiB）。</summary>
    public const int MAX_SILK_INPUT_BYTES = 4 * 1024 * 1024;

    /// <summary>允许解码的最大 SILK 帧数（每帧 20 ms，15,000 帧 ≈ 5 分钟 ≈ 14.4 MiB 24 kHz WAV，防止超高倍率解压炸弹 OOM）。</summary>
    public const int MAX_SILK_FRAMES = 15_000;

    private const int MAX_DECODED_PCM_BYTES = 16 * 1024 * 1024;
    private const int WAV_HEADER_BYTES      = 44;
    private const int PCM_BITS_PER_SAMPLE   = 16;
    private const int PCM_CHANNELS          = 1;

    private static readonly HashSet<string> KnownTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".csv", ".tsv", ".log", ".json", ".xml", ".md", ".yaml", ".yml",
        ".ini", ".cfg", ".conf", ".html", ".htm", ".css", ".js", ".ts", ".py", ".cs", ".sql"
    };

    private static readonly HashSet<string> KnownAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".ogg", ".opus", ".flac", ".aac", ".m4a", ".aiff"
    };

    private static ReadOnlySpan<byte> StandardSilkMagic => "#!SILK_V3"u8;

    /// <summary>检测字节流是否为标准或腾讯（前导 <c>0x02</c>）SILK v3 音频。</summary>
    public static bool IsSilkAudio(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= StandardSilkMagic.Length && bytes[..StandardSilkMagic.Length].SequenceEqual(StandardSilkMagic))
            return true;

        if (bytes.Length >= StandardSilkMagic.Length + 1
            && bytes[0] == 0x02
            && bytes.Slice(1, StandardSilkMagic.Length).SequenceEqual(StandardSilkMagic))
            return true;

        return false;
    }

    /// <summary>将 SILK v3 字节流解码为标准 RIFF WAV（s16le 单声道）；超出体积/帧数安全上限或损坏时返回 null。</summary>
    public static byte[]? TryDecodeSilkToWav(ReadOnlySpan<byte> silkBytes, int sampleRate = DEFAULT_SAMPLE_RATE)
    {
        if (!IsSilkAudio(silkBytes) || silkBytes.Length > MAX_SILK_INPUT_BYTES)
            return null;

        if (!IsWithinSilkFrameLimit(silkBytes, MAX_SILK_FRAMES))
            return null;

        try
        {
            SilkDecoder decoder = new(
                new SilkDecoderOptions
                {
                    SampleRate = sampleRate
                });
            byte[] pcm = decoder.Decode(silkBytes);
            if (pcm.Length == 0 || pcm.Length > MAX_DECODED_PCM_BYTES)
                return null;

            return WrapPcmAsWav(pcm, sampleRate, PCM_CHANNELS, PCM_BITS_PER_SAMPLE);
        }
        catch (SilkCodecException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // 解码前线性扫描 2 字节小端帧长头统计总帧数：1 字节伪造静音/短帧可产生 300+ 倍 PCM 膨胀，必须在分配前截断。
    private static bool IsWithinSilkFrameLimit(ReadOnlySpan<byte> silkBytes, int maxFrames)
    {
        int offset = silkBytes[0] == 0x02 ? StandardSilkMagic.Length + 1 : StandardSilkMagic.Length;
        int frames = 0;

        while (offset + 2 <= silkBytes.Length)
        {
            ushort rawLen = BinaryPrimitives.ReadUInt16LittleEndian(silkBytes.Slice(offset, 2));
            offset += 2;
            if (rawLen == 0xFFFF)
                break;

            if (rawLen > silkBytes.Length - offset)
                return false;

            offset += rawLen;
            frames++;
            if (frames > maxFrames)
                return false;
        }

        return frames > 0;
    }

    /// <summary>将原始小端 PCM 字节封装为标准 44 字节 RIFF/WAVE 音频。</summary>
    public static byte[] WrapPcmAsWav(ReadOnlySpan<byte> pcmBytes, int sampleRate, short channels, short bitsPerSample)
    {
        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        short blockAlign = (short)(channels * (bitsPerSample / 8));
        byte[] wav = new byte[WAV_HEADER_BYTES + pcmBytes.Length];
        Span<byte> header = wav.AsSpan(0, WAV_HEADER_BYTES);

        Encoding.ASCII.GetBytes("RIFF", header[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], 36 + pcmBytes.Length);
        Encoding.ASCII.GetBytes("WAVE", header[8..12]);
        Encoding.ASCII.GetBytes("fmt ", header[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(header[22..24], channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..32], byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..34], blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..36], bitsPerSample);
        Encoding.ASCII.GetBytes("data", header[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..44], pcmBytes.Length);

        pcmBytes.CopyTo(wav.AsSpan(WAV_HEADER_BYTES));
        return wav;
    }

    /// <summary>
    /// 规范化入站音频字节为 Gemini 原生支持的音频格式：自动解码 SILK v3 为 WAV，
    /// 对 WAV/MP3/OGG/FLAC/AAC/M4A/WebM 直接返回对应 MIME；无法识别时返回 null。
    /// </summary>
    public static GeminiMediaPart? NormalizeIncomingAudio(byte[] content, string? declaredMediaType, string? displayName = null)
    {
        if (content.Length == 0)
            return null;

        if (IsSilkAudio(content))
        {
            byte[]? wav = TryDecodeSilkToWav(content);
            if (wav is null)
                return null;

            string wavName = string.IsNullOrWhiteSpace(displayName)
                ? "voice.wav"
                : Path.ChangeExtension(displayName, ".wav");
            return new GeminiMediaPart
            {
                Kind        = GeminiMediaKind.Audio,
                MediaType   = "audio/wav",
                Data        = wav,
                DisplayName = wavName
            };
        }

        string? detected = DetectAudioMime(content, declaredMediaType, displayName);
        if (detected is null)
            return null;

        return new GeminiMediaPart
        {
            Kind        = GeminiMediaKind.Audio,
            MediaType   = detected,
            Data        = content,
            DisplayName = displayName
        };
    }

    /// <summary>
    /// 尝试把任意二进制附件规范化为 Gemini 原生支持的多模态部件（图片、音频、视频或 PDF 文档）。
    /// 不属于原生支持类型（如 ZIP、Excel、二进制可执行文件等）返回 null，由调用方改为落盘到沙箱 <c>/inbox/</c> 或文本提取处理。
    /// </summary>
    public static GeminiMediaPart? TryNormalizeNativeMedia(byte[] content, string? declaredMediaType, string? fileName = null)
    {
        if (content.Length == 0)
            return null;

        // 1. 优先识别 SILK 与音频（防止魔数模糊时误判）
        if (IsSilkAudio(content))
            return NormalizeIncomingAudio(content, declaredMediaType, fileName);

        // 2. PDF 文档
        if (IsPdf(content, declaredMediaType, fileName))
        {
            return new GeminiMediaPart
            {
                Kind        = GeminiMediaKind.Document,
                MediaType   = "application/pdf",
                Data        = content,
                DisplayName = fileName
            };
        }

        // 3. 图片（复用 SkiaSharp 格式规范化，GIF 自动转首帧 PNG 供模型读取）
        string? normalizedDecl = NormalizeMime(declaredMediaType);
        if (normalizedDecl is not null && normalizedDecl.StartsWith("image/", StringComparison.Ordinal)
            || HasImageMagic(content))
        {
            GeminiMediaPart? image = GeminiImageCompressor.NormalizeImage(content, normalizedDecl);
            if (image is not null)
            {
                return new GeminiMediaPart
                {
                    Kind        = GeminiMediaKind.Image,
                    MediaType   = image.MediaType,
                    Data        = image.Data,
                    DisplayName = fileName
                };
            }
        }

        // 4. 明确声明或扩展名为音频的文件（如 .m4a）优先于通用视频 ftyp 识别，避免 M4A 被抢判为 video/mp4。
        string ext = string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetExtension(fileName).ToLowerInvariant();
        if ((normalizedDecl is not null && normalizedDecl.StartsWith("audio/", StringComparison.Ordinal))
            || KnownAudioExtensions.Contains(ext))
        {
            if (DetectAudioMime(content, normalizedDecl, fileName) is { } explicitAudioMime)
            {
                return new GeminiMediaPart
                {
                    Kind        = GeminiMediaKind.Audio,
                    MediaType   = explicitAudioMime,
                    Data        = content,
                    DisplayName = fileName
                };
            }
        }

        // 5. 视频
        if (DetectVideoMime(content, normalizedDecl, fileName) is { } videoMime)
        {
            return new GeminiMediaPart
            {
                Kind        = GeminiMediaKind.Video,
                MediaType   = videoMime,
                Data        = content,
                DisplayName = fileName
            };
        }

        // 6. 其他常规音频
        if (DetectAudioMime(content, normalizedDecl, fileName) is { } audioMime)
        {
            return new GeminiMediaPart
            {
                Kind        = GeminiMediaKind.Audio,
                MediaType   = audioMime,
                Data        = content,
                DisplayName = fileName
            };
        }

        return null;
    }

    /// <summary>根据文件名与 MIME 推断用于沙箱落盘的安全扩展名（含前导点）。</summary>
    public static string InferExtension(string? mediaType, string? fileName, ReadOnlySpan<byte> content)
    {
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            string ext = Path.GetExtension(fileName).Trim();
            if (ext.Length is > 1 and <= 12 && ext.All(c => char.IsLetterOrDigit(c) || c == '.'))
                return ext.ToLowerInvariant();
        }

        if (IsSilkAudio(content))
            return ".silk";

        string? mime = NormalizeMime(mediaType);
        return mime switch
        {
            "image/png"       => ".png",
            "image/jpeg"      => ".jpg",
            "image/webp"      => ".webp",
            "image/gif"       => ".gif",
            "image/heic"      => ".heic",
            "image/heif"      => ".heif",
            "audio/wav"       => ".wav",
            "audio/x-wav"     => ".wav",
            "audio/mpeg"      => ".mp3",
            "audio/mp3"       => ".mp3",
            "audio/ogg"       => ".ogg",
            "audio/opus"      => ".opus",
            "audio/flac"      => ".flac",
            "audio/aac"       => ".aac",
            "audio/mp4"       => ".m4a",
            "audio/silk"      => ".silk",
            "video/mp4"       => ".mp4",
            "video/webm"      => ".webm",
            "video/quicktime" => ".mov",
            "application/pdf" => ".pdf",
            "text/plain"      => ".txt",
            "text/markdown"   => ".md",
            "application/json"=> ".json",
            _                 => ".bin"
        };
    }

    private static bool IsPdf(ReadOnlySpan<byte> content, string? declaredMediaType, string? fileName)
    {
        if (content.Length >= 5 && content[..5].SequenceEqual("%PDF-"u8))
            return true;
        if (string.Equals(NormalizeMime(declaredMediaType), "application/pdf", StringComparison.Ordinal))
            return true;
        return !string.IsNullOrWhiteSpace(fileName)
               && fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasImageMagic(ReadOnlySpan<byte> content)
    {
        if (content.Length < 4) return false;
        // PNG
        if (content[0] == 0x89 && content[1] == 0x50 && content[2] == 0x4E && content[3] == 0x47) return true;
        // JPEG
        if (content[0] == 0xFF && content[1] == 0xD8 && content[2] == 0xFF) return true;
        // GIF
        if (content[..3].SequenceEqual("GIF"u8)) return true;
        // RIFF....WEBP
        if (content.Length >= 12 && content[..4].SequenceEqual("RIFF"u8) && content.Slice(8, 4).SequenceEqual("WEBP"u8)) return true;
        return false;
    }

    private static string? DetectAudioMime(ReadOnlySpan<byte> content, string? declared, string? fileName)
    {
        if (content.Length >= 12 && content[..4].SequenceEqual("RIFF"u8) && content.Slice(8, 4).SequenceEqual("WAVE"u8))
            return "audio/wav";
        if (content.Length >= 4 && content[..4].SequenceEqual("OggS"u8))
            return "audio/ogg";
        if (content.Length >= 4 && content[..4].SequenceEqual("fLaC"u8))
            return "audio/flac";
        if (content.Length >= 3 && content[..3].SequenceEqual("ID3"u8))
            return "audio/mp3";
        if (content.Length >= 12
            && content.Slice(4, 4).SequenceEqual("ftyp"u8)
            && IsM4aBrand(content.Slice(8, 4)))
        {
            return "audio/mp4";
        }

        string ext = string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetExtension(fileName).ToLowerInvariant();
        if (!KnownTextExtensions.Contains(ext) && LooksLikeRawMp3Frame(content))
            return "audio/mp3";

        string? mime = NormalizeMime(declared);
        if (mime is "audio/wav" or "audio/x-wav" or "audio/wave") return "audio/wav";
        if (mime is "audio/mp3" or "audio/mpeg") return "audio/mp3";
        if (mime is "audio/ogg" or "audio/opus") return "audio/ogg";
        if (mime is "audio/flac" or "audio/x-flac") return "audio/flac";
        if (mime is "audio/aac" or "audio/x-aac") return "audio/aac";
        if (mime is "audio/mp4" or "audio/m4a" or "audio/x-m4a") return "audio/mp4";
        if (mime is "audio/aiff" or "audio/x-aiff") return "audio/aiff";
        if (mime is "audio/webm") return "audio/webm";

        return ext switch
        {
            ".wav"  => "audio/wav",
            ".mp3"  => "audio/mp3",
            ".ogg"  => "audio/ogg",
            ".opus" => "audio/ogg",
            ".flac" => "audio/flac",
            ".aac"  => "audio/aac",
            ".m4a"  => "audio/mp4",
            ".aiff" => "audio/aiff",
            _       => null
        };
    }

    // 校验 4 字节 MPEG Audio Layer III 帧头，避免 UTF-16 LE BOM（0xFF 0xFE，Layer I 位型）与普通二进制误判为 MP3。
    private static bool LooksLikeRawMp3Frame(ReadOnlySpan<byte> content)
    {
        if (content.Length < 4 || content[0] != 0xFF || (content[1] & 0xE0) != 0xE0)
            return false;
        if (content[1] == 0xFE)
            return false;

        int version = (content[1] >> 3) & 0x03;
        int layer = (content[1] >> 1) & 0x03;
        int bitrateIndex = (content[2] >> 4) & 0x0F;
        int sampleRateIndex = (content[2] >> 2) & 0x03;
        return version != 1 && layer == 1 && bitrateIndex is > 0 and < 15 && sampleRateIndex != 3;
    }

    private static bool IsM4aBrand(ReadOnlySpan<byte> brand) =>
        brand.SequenceEqual("M4A "u8) || brand.SequenceEqual("M4B "u8);

    private static bool IsVideoFtypBrand(ReadOnlySpan<byte> brand) =>
        brand.SequenceEqual("isom"u8)
        || brand.SequenceEqual("iso2"u8)
        || brand.SequenceEqual("iso3"u8)
        || brand.SequenceEqual("iso4"u8)
        || brand.SequenceEqual("iso5"u8)
        || brand.SequenceEqual("iso6"u8)
        || brand.SequenceEqual("mp41"u8)
        || brand.SequenceEqual("mp42"u8)
        || brand.SequenceEqual("avc1"u8)
        || brand.SequenceEqual("M4V "u8)
        || brand.SequenceEqual("qt  "u8)
        || brand.SequenceEqual("3gp4"u8)
        || brand.SequenceEqual("3gp5"u8)
        || brand.SequenceEqual("3gp6"u8)
        || brand.SequenceEqual("3g2a"u8)
        || brand.SequenceEqual("f4v "u8)
        || brand.SequenceEqual("dash"u8);

    private static string? DetectVideoMime(ReadOnlySpan<byte> content, string? declared, string? fileName)
    {
        string? mime = NormalizeMime(declared);
        if (mime is "video/mp4" or "video/mpeg" or "video/mov" or "video/quicktime"
            or "video/avi" or "video/x-msvideo" or "video/x-flv" or "video/mpg"
            or "video/webm" or "video/wmv" or "video/3gpp")
        {
            return mime switch
            {
                "video/quicktime" => "video/mov",
                "video/x-msvideo" => "video/avi",
                _                 => mime
            };
        }

        string ext = string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is ".mp4" or ".m4v") return "video/mp4";
        if (ext is ".mov") return "video/mov";
        if (ext is ".webm") return "video/webm";
        if (ext is ".avi") return "video/avi";
        if (ext is ".mpeg" or ".mpg") return "video/mpeg";
        if (ext is ".flv") return "video/x-flv";
        if (ext is ".wmv") return "video/wmv";
        if (ext is ".3gp") return "video/3gpp";

        // 仅对明确的视频 major brand 识别为 MP4，排除 M4A 音频与 HEIC/AVIF 图像容器。
        if (content.Length >= 12
            && content.Slice(4, 4).SequenceEqual("ftyp"u8)
            && IsVideoFtypBrand(content.Slice(8, 4))
            && (mime is null || !mime.StartsWith("audio/", StringComparison.Ordinal)))
        {
            return "video/mp4";
        }

        return null;
    }

    private static string? NormalizeMime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        int semi = raw.IndexOf(';', StringComparison.Ordinal);
        string clean = semi >= 0 ? raw[..semi] : raw;
        return clean.Trim().ToLowerInvariant();
    }
}
