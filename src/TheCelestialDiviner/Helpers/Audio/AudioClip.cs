namespace TheCelestialDiviner.Helpers.Audio;

/// <summary>
/// 解码后的 PCM 音频：交错排列的 float 采样（-1.0 ~ 1.0），采样率与声道数。
/// 内置解码路径（mp3 / wav）的产物，播放交给 <see cref="WaveOutPlayer"/>；
/// 音量在渲染 16-bit PCM 时以软件增益施加（winmm 没有逐流音量）。
/// </summary>
public sealed class AudioClip
{
    /// <summary>防御上限：提示音都是几秒的短音频，超长文件按解码失败处理（避免一次性占几百 MB）。</summary>
    private const double MaxDurationSeconds = 120;

    public AudioClip(float[] samples, int sampleRate, int channels)
    {
        if (samples.Length == 0) throw new AudioDecodeException("音频没有采样数据");
        if (sampleRate <= 0) throw new AudioDecodeException($"采样率非法：{sampleRate}");
        if (channels is not (1 or 2)) throw new AudioDecodeException($"暂不支持 {channels} 声道（只支持单声道 / 立体声）");

        var duration = (double)samples.Length / channels / sampleRate;
        if (duration > MaxDurationSeconds)
            throw new AudioDecodeException($"音频过长（{duration:0} 秒，上限 {MaxDurationSeconds:0} 秒）");

        Samples = samples;
        SampleRate = sampleRate;
        Channels = channels;
    }

    /// <summary>交错采样（-1.0 ~ 1.0）。</summary>
    public float[] Samples { get; }

    public int SampleRate { get; }

    /// <summary>1 = 单声道，2 = 立体声。</summary>
    public int Channels { get; }

    public double Duration => (double)Samples.Length / Channels / SampleRate;

    /// <summary>
    /// 按音量（0.0 ~ 1.0）渲染成 16-bit 小端 PCM（waveOut 的唯一格式，兼容性最好）。
    /// 音量 = 软件增益：滑块 0% 时输出全零，50% 时峰值减半，逐流独立。
    /// </summary>
    public byte[] RenderPcm16(double volume)
    {
        var gain = (float)Compat.Clamp(volume, 0.0, 1.0);
        var pcm = new byte[Samples.Length * 2];
        for (var i = 0; i < Samples.Length; i++)
        {
            var scaled = Samples[i] * gain * 32767f;
            var value = scaled >= short.MaxValue ? short.MaxValue
                : scaled <= short.MinValue ? short.MinValue
                : (short)scaled;
            pcm[i * 2] = (byte)(value & 0xFF);
            pcm[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }
        return pcm;
    }
}

/// <summary>音频解码失败（格式不支持 / 文件损坏 / 参数非法）。消息直接面向用户。</summary>
public sealed class AudioDecodeException : Exception
{
    public AudioDecodeException(string message) : base(message) { }
    public AudioDecodeException(string message, Exception inner) : base(message, inner) { }
}
