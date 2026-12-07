using System.Runtime.InteropServices;

namespace TheCelestialDiviner.Helpers.Audio;

/// <summary>
/// winmm waveOut 的最小播放器：把 <see cref="AudioClip"/> 渲染成 16-bit PCM 后整块写给声卡，
/// 播完自动释放；<see cref="Stop"/> 立即打断。
/// 不依赖 Windows Media Player / Media Foundation —— waveOut 从 Windows 3.1 起就在，
/// N 版 / 移除过 WMP Legacy / Lite 精简系统同样能出声（这正是本轮修复的目标）。
/// 每个实例是一路独立音频流，多个通道同时播放由系统混音，互不打断
/// （保留“切换音与开关音叠加”的既有语义）。
/// </summary>
public sealed class WaveOutPlayer : IDisposable
{
    private const int WaveMapper = -1;          // WAVE_MAPPER：交给系统默认输出设备
    private const int WaveFormatPcm = 1;
    private const int WaveHeaderDone = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out IntPtr device, int deviceId, ref WaveFormatEx format,
        IntPtr callback, IntPtr instance, int flags);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int headerSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr device, IntPtr header, int headerSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr device);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int headerSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr device);

    private readonly object _sync = new();
    private readonly int _headerSize = Marshal.SizeOf<WaveHeader>();

    private IntPtr _device;
    private IntPtr _header;
    private IntPtr _buffer;
    private bool _prepared;
    private int _generation;
    private bool _disposed;

    /// <summary>
    /// 从头播放（会先停掉本实例上一次播放）。失败抛 <see cref="InvalidOperationException"/>
    /// （调用方按 VC-03 播放失败上报）。
    /// </summary>
    public void Play(AudioClip clip, double volume)
    {
        Stop();
        if (_disposed) return;

        var pcm = clip.RenderPcm16(volume);
        var format = new WaveFormatEx
        {
            FormatTag = WaveFormatPcm,
            Channels = (ushort)clip.Channels,
            SamplesPerSec = (uint)clip.SampleRate,
            BitsPerSample = 16,
            BlockAlign = (ushort)(clip.Channels * 2),
            AvgBytesPerSec = (uint)(clip.SampleRate * clip.Channels * 2),
        };

        lock (_sync)
        {
            var result = waveOutOpen(out _device, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0);
            if (result != 0)
            {
                _device = IntPtr.Zero;
                throw new InvalidOperationException($"waveOutOpen 失败（MMRESULT {result}）");
            }

            _buffer = Marshal.AllocHGlobal(pcm.Length);
            Marshal.Copy(pcm, 0, _buffer, pcm.Length);
            var header = new WaveHeader { Data = _buffer, BufferLength = (uint)pcm.Length };
            _header = Marshal.AllocHGlobal(_headerSize);
            Marshal.StructureToPtr(header, _header, false);

            result = waveOutPrepareHeader(_device, _header, _headerSize);
            if (result != 0)
            {
                ReleaseLocked();
                throw new InvalidOperationException($"waveOutPrepareHeader 失败（MMRESULT {result}）");
            }
            _prepared = true;

            result = waveOutWrite(_device, _header, _headerSize);
            if (result != 0)
            {
                ReleaseLocked();
                throw new InvalidOperationException($"waveOutWrite 失败（MMRESULT {result}）");
            }

            var generation = ++_generation;
            var monitor = new Thread(() => Monitor(generation))
            {
                IsBackground = true,
                Name = "WaveOutMonitor",
            };
            monitor.Start();
        }
    }

    /// <summary>立即停止（打断正在播放的声音）并释放设备与缓冲。</summary>
    public void Stop()
    {
        lock (_sync)
        {
            _generation++;
            ReleaseLocked();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }

    /// <summary>等待驱动把整块缓冲消费完（WHDR_DONE）后释放；被 Stop / 下一次 Play 取代则直接退出。</summary>
    private void Monitor(int generation)
    {
        while (true)
        {
            Thread.Sleep(20);
            lock (_sync)
            {
                if (_generation != generation || _header == IntPtr.Zero) return;
                var header = (WaveHeader)Marshal.PtrToStructure(_header, typeof(WaveHeader));
                if ((header.Flags & WaveHeaderDone) != 0)
                {
                    ReleaseLocked();
                    return;
                }
            }
        }
    }

    /// <summary>释放设备 / 头 / 缓冲（必须在持锁时调用）。</summary>
    private void ReleaseLocked()
    {
        if (_device != IntPtr.Zero)
        {
            try { waveOutReset(_device); } catch { /* 设备已移除时忽略 */ }
            if (_prepared && _header != IntPtr.Zero)
            {
                try { waveOutUnprepareHeader(_device, _header, _headerSize); } catch { /* 忽略 */ }
            }
            try { waveOutClose(_device); } catch { /* 忽略 */ }
            _device = IntPtr.Zero;
        }
        _prepared = false;
        if (_header != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_header);
            _header = IntPtr.Zero;
        }
        if (_buffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
        }
    }
}
