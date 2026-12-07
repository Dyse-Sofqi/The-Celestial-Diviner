using System.IO;
using System.Text;
using NLayer;

namespace TheCelestialDiviner.Helpers.Audio;

/// <summary>
/// 内置音频解码（**不经过 Windows Media Player / Media Foundation**）：
/// <list type="bullet">
/// <item><c>wav</c>：自解析 RIFF，支持 PCM 8 / 16 / 24 / 32-bit 整数与 32-bit float
/// （含 WAVE_FORMAT_EXTENSIBLE 的 SubFormat）；</item>
/// <item><c>mp3</c>：NLayer（MIT，纯托管 MPEG 1 / 2 Layer I~III 解码器，随包 76 KB，无原生依赖）。</item>
/// </list>
/// 其余格式（m4a / aac / wma）仍由 WPF MediaPlayer 兜底 —— 只有那条路径依赖 WMP，
/// 所以缺 WMP 组件的机器上「mp3 / wav 照常响，m4a / aac / wma 无声」（见 <see cref="Services.VoiceError"/> 的 VC-08）。
/// </summary>
public static class AudioDecoder
{
    /// <summary>内置解码器支持的扩展名（与 WaveOutPlayer 一起构成完全不依赖系统媒体栈的播放路径）。</summary>
    private static readonly string[] BuiltInExtensions = [".wav", ".mp3"];

    /// <summary>该文件是否走内置解码（按扩展名判断；其余交给 MediaPlayer 兜底）。</summary>
    public static bool IsBuiltInFormat(string path) =>
        Array.Exists(BuiltInExtensions,
            ext => string.Equals(ext, Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));

    /// <summary>解码为 PCM。失败抛 <see cref="AudioDecodeException"/>（消息面向用户）。</summary>
    public static AudioClip Decode(string path)
    {
        if (!IsBuiltInFormat(path))
            throw new AudioDecodeException($"内置解码器不支持该格式：{Path.GetExtension(path)}");

        try
        {
            return string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase)
                ? DecodeWav(path)
                : DecodeMp3(path);
        }
        catch (AudioDecodeException) { throw; }
        catch (Exception ex)
        {
            // 第三方解码器的内部异常（位流损坏 / 不支持的编码）：统一成用户可读的解码失败
            throw new AudioDecodeException($"解码失败：{ex.Message}", ex);
        }
    }

    /// <summary>解析 WAV（整体读入内存——提示音只有几百 KB，换来解析逻辑简单、无文件句柄残留）。</summary>
    private static AudioClip DecodeWav(string path)
    {
        var data = File.ReadAllBytes(path);
        if (data.Length < 44) throw new AudioDecodeException("WAV 文件过短或已损坏");
        if (Tag(data, 0) != "RIFF" || Tag(data, 8) != "WAVE")
            throw new AudioDecodeException("不是 RIFF/WAVE 文件（扩展名与实际格式不符）");

        ushort formatTag = 0, channels = 0, bitsPerSample = 0;
        uint sampleRate = 0;
        var dataOffset = -1;
        var dataLength = 0;

        var pos = 12;
        while (pos + 8 <= data.Length)
        {
            var id = Tag(data, pos);
            var length = BitConverter.ToInt32(data, pos + 4);
            var body = pos + 8;
            if (length < 0 || body + (long)length > data.Length)
                throw new AudioDecodeException("WAV 块长度非法（文件可能被截断）");

            if (id == "fmt ")
            {
                if (length < 16) throw new AudioDecodeException("WAV fmt 块损坏");
                formatTag = BitConverter.ToUInt16(data, body);
                channels = BitConverter.ToUInt16(data, body + 2);
                sampleRate = BitConverter.ToUInt32(data, body + 4);
                bitsPerSample = BitConverter.ToUInt16(data, body + 14);
                // WAVE_FORMAT_EXTENSIBLE：真实编码在 SubFormat GUID 的头 2 个字节
                if (formatTag == 0xFFFE && length >= 40)
                    formatTag = BitConverter.ToUInt16(data, body + 24);
            }
            else if (id == "data")
            {
                dataOffset = body;
                dataLength = length;
            }

            pos = body + length + (length & 1);   // 块按 2 字节对齐
        }

        if (dataOffset < 0) throw new AudioDecodeException("WAV 缺少 data 块");
        if (channels == 0 || sampleRate == 0) throw new AudioDecodeException("WAV 格式信息不完整");

        var bytesPerSample = bitsPerSample / 8;
        if (bytesPerSample == 0) throw new AudioDecodeException($"WAV 位深非法：{bitsPerSample}");
        var sampleCount = dataLength / bytesPerSample;
        if (sampleCount == 0) throw new AudioDecodeException("WAV 没有采样数据");

        var samples = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            var p = dataOffset + i * bytesPerSample;
            samples[i] = (formatTag, bitsPerSample) switch
            {
                (1, 8) => (data[p] - 128) / 128f,
                (1, 16) => BitConverter.ToInt16(data, p) / 32768f,
                (1, 24) => ReadInt24(data, p) / 8388608f,
                (1, 32) => BitConverter.ToInt32(data, p) / 2147483648f,
                (3, 32) => BitConverter.ToSingle(data, p),
                _ => throw new AudioDecodeException(
                    $"不支持的 WAV 编码（格式 {formatTag} / {bitsPerSample}-bit）——请转成 PCM WAV 或 MP3"),
            };
        }

        return new AudioClip(samples, (int)sampleRate, channels);
    }

    /// <summary>24-bit 小端有符号采样（符号扩展）。</summary>
    private static int ReadInt24(byte[] data, int offset)
    {
        var value = data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16);
        if ((value & 0x800000) != 0) value |= unchecked((int)0xFF000000);
        return value;
    }

    /// <summary>NLayer 解码 MP3：逐块读取 float 采样，读到 0 为止。</summary>
    private static AudioClip DecodeMp3(string path)
    {
        using var mpeg = new MpegFile(path);
        var samples = new List<float>(1 << 18);
        var buffer = new float[8192];
        int read;
        while ((read = mpeg.ReadSamples(buffer, 0, buffer.Length)) > 0)
            for (var i = 0; i < read; i++) samples.Add(buffer[i]);

        if (samples.Count == 0) throw new AudioDecodeException("MP3 没有解码出采样（文件可能损坏）");
        return new AudioClip(samples.ToArray(), mpeg.SampleRate, mpeg.Channels);
    }

    /// <summary>读 4 字节 ASCII 块标识。</summary>
    private static string Tag(byte[] data, int offset) => Encoding.ASCII.GetString(data, offset, 4);
}
