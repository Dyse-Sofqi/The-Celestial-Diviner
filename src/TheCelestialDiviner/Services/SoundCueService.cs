using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using TheCelestialDiviner.Helpers;
using TheCelestialDiviner.Helpers.Audio;
using TheCelestialDiviner.Models;

namespace TheCelestialDiviner.Services;

/// <summary>可自定义的提示音用途（语音设置对话框的三行）。</summary>
public enum SoundCue
{
    /// <summary>总开关开启（“启动”音；衍天高手变体不参与自定义）。</summary>
    Start,

    /// <summary>总开关关闭（“停止”音）。</summary>
    Stop,

    /// <summary>切换方案热键触发（“切换”音）。</summary>
    Cycle,
}

/// <summary>
/// 提示语音服务：播放各主题配套的基础提示音（开启 / 关闭 / 切换，散装音频随发布包分发，
/// 见 SectThemes.CueFiles：默认主题与衍天高手 = 高松灯、莫问高手 = 墨提斯），
/// 以及内嵌的主题启动变体（衍天高手启动 / 莫问糕手启动，“成为衍天/莫问高手”激活时替代启动音）。
/// 解析优先级：主题自定义（语音设置按主题选择，存于配置 ThemeSounds）> 主题配套音频 >
/// 静音（配套文件缺失留痕——基础提示音已从程序分离，不再内嵌）；启动变体不可自定义，恒为内嵌资源。
/// <para>
/// 播放引擎（2.0.2 起双路径，目标是**默认提示音不再依赖 Windows Media Player**）：
/// ① **内置解码**：mp3 由 NLayer（纯托管）解码、wav 自解析 PCM，统一交给 winmm waveOut 输出。
///    完全不经过 WMP / Media Foundation——N 版 Windows、移除过「Windows Media Player Legacy」、
///    Lite / 精简系统也能正常出声（此前这类机器上「所有提示音都没声」，见 VC-08）。
///    音量是软件增益（滑块精确生效）；每个用途一路独立音频流，系统混音，切换音与开关音仍可叠加。
/// ② **WMP 兜底**：m4a / aac / wma 等内置解码器不覆盖的格式仍用 WPF <see cref="MediaPlayer"/>，
///    只有这条路径依赖 WMP；缺组件时 VC-08 的 Hint 会直接建议「转成 mp3 / wav」。
/// 内嵌资源仍解包到临时目录以文件 URI 装载（内置解码按文件路径打开；MediaPlayer 也不解析 pack://）。
/// </para>
/// <para>
/// 装载策略：每个用途包一个 <see cref="Cue"/>；同源且已就绪时**不重装**（切方案会整套 ApplyTheme，
/// 无谓重装会打断正在播放的声音）；换源重建播放器。内置路径同步解码、失败即时上报；
/// WMP 路径保留 MediaFailed 自动重试一次 + 播放前自愈（1.9.10 的“偶发永久静音”修复）。
/// </para>
/// <para>
/// 失败上报（补齐“文件在、音量正常却无声”的最后一段静默路）：装载 / 解码 / 播放三级失败
/// 都带错误码（<see cref="VoiceError"/>，VC-01~03，WMP 兜底再细分 VC-08）对外上报——
/// 试听失败 <see cref="PreviewFailed"/> 由语音设置窗口弹窗（用户主动操作，允许模态），
/// 运行时失败 <see cref="CueFailed"/> 只进事件日志与警示条（游戏中弹模态窗会打断操作）。
/// 2.0.2 起「必然无声」的系统侧问题只剩音量 0（VC-05）与没有输出设备（VC-07）。
/// </para>
/// </summary>
public sealed class SoundCueService
{
    private static readonly Uri DivinerStartCueUri =
        new("pack://application:,,,/Resources/Sounds/DivinerStartVoice.mp3");

    private static readonly Uri MoWenDivinerStartCueUri =
        new("pack://application:,,,/Resources/Sounds/MoWenDivinerStartVoice.wav");

    private readonly Cue _start;
    private readonly Cue _stop;
    private readonly Cue _divinerStart;
    private readonly Cue _mowenDivinerStart;
    private readonly Cue _cycle;
    private readonly Cue _preview;   // 试听专用（可播当前主题之外的主题方案音频；失败即时弹窗上报，不自动重试）

    // 主题启动变体（内嵌资源解包到临时目录后的文件 URI；不可自定义，恒为内嵌）。
    private Uri? _defaultDivinerStart;
    private Uri? _defaultMowenDivinerStart;

    // 当前主题的自定义音频（语音目录下的文件 URI；null = 未设置 / 文件缺失，回退主题配套音频）。
    private Uri? _customStart;
    private Uri? _customStop;
    private Uri? _customCycle;

    // 当前主题的配套音频（程序目录文件 URI；null = 配套文件缺失，留痕后静音）。
    private Uri? _themeStart;
    private Uri? _themeStop;
    private Uri? _themeCycle;

    // 当前主题是否莫问高手（启动音变体选择：莫问主题播「莫问糕手启动」，其余播「衍天高手启动」）。
    private bool _moWenActive;

    private double _volume = Constants.DefaultSoundVolume / 100.0;

    /// <summary>试听装载 / 播放失败（用户主动操作，允许即时模态上报——语音设置窗口订阅后弹窗）。</summary>
    public event Action<VoiceError>? PreviewFailed;

    /// <summary>运行时语音失败（开关 / 切换音）。可能发生在游戏进行中，**不做模态弹窗**：
    /// 由语音设置警示条（本次运行最近一条）与日志呈现，避免打断操作。</summary>
    public event Action<VoiceError>? CueFailed;

    /// <summary>本次运行最近一次语音错误（语音设置警示条呈现；null = 尚无）。</summary>
    public VoiceError? LastError { get; private set; }

    private VoiceError? _lastCueError;   // CueFailed 去重基准（按错误内容判等，Time 不参与比较）

    /// <summary>MILAVERR_INVALIDWMPVERSION：WPF 媒体管线（MIL = Media Integration Layer）找不到可用的
    /// Windows Media Player。与 <see cref="InvalidWmpVersionException"/> 同源，两者都要认。</summary>
    private const int MilErrInvalidWmpVersion = unchecked((int)0x88980507);

    /// <summary>
    /// 按异常特征细分媒体错误码：WPF 的 MediaPlayer 走 Windows Media Player（旧版）的 ActiveX 播放器，
    /// 系统没有 WMP 10+ 时 Open 必然失败——外层 InvalidWmpVersionException，内层
    /// MILAVERR_INVALIDWMPVERSION (0x88980507)。这类机器 mfplat.dll 通常仍在（自检显示「媒体组件正常」
    /// 会误导排查），单独成码 VC-08，Hint 直接给组件安装路径；其余解码失败维持 VC-02。
    /// </summary>
    private static string ClassifyMediaCode(Exception? ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is InvalidWmpVersionException) return VoiceCodes.WmpUnsupported;
            if (cur.HResult == MilErrInvalidWmpVersion) return VoiceCodes.WmpUnsupported;
            if (cur.Message.IndexOf("INVALIDWMPVERSION", StringComparison.OrdinalIgnoreCase) >= 0)
                return VoiceCodes.WmpUnsupported;
        }
        return VoiceCodes.MediaFailed;
    }

    /// <summary>试听失败上报：一律透传（“每次试听点击至多弹一个窗”的节奏由窗口侧控制）。</summary>
    private void RaisePreview(VoiceError? error)
    {
        if (error is null) return;
        LastError = error;
        PreviewFailed?.Invoke(error);
    }

    /// <summary>运行时失败上报：同一错误连续触发只报一次（按住热键自动重复 / 反复开关时不刷屏）；
    /// 装载成功（error = null）清掉去重基准——此后再失败仍会重新上报。</summary>
    private void RaiseCue(VoiceError? error)
    {
        if (error is null)
        {
            _lastCueError = null;
            return;
        }
        LastError = error;
        if (error.SameAs(_lastCueError)) return;
        _lastCueError = error;
        CueFailed?.Invoke(error);
    }

    /// <summary>
    /// 该用途当前是否走 WMP 兜底（m4a / aac / wma 等非 mp3 / wav 源）。语音设置据此提示
    /// 「这几种格式才需要 WMP」；默认提示音（mp3 / wav）恒为 false。
    /// </summary>
    public bool IsWmpFallback(SoundCue cue) => Channel(cue).UsesWmpFallback;

    /// <summary>自定义语音目录：导入的音频复制到此处，配置只记录文件名。</summary>
    public static string SoundsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Constants.AppFolderName, "sounds");

    /// <summary>程序目录（exe 同级）：候选提示音的放置位置（不集成进程序，散装文件即可识别）。</summary>
    public static string AppDir => AppDomain.CurrentDomain.BaseDirectory;

    /// <summary>可识别为提示音的扩展名（与「导入…」过滤器一致）。</summary>
    private static readonly string[] AudioExtensions = [".mp3", ".wav", ".m4a", ".aac", ".wma"];

    /// <summary>
    /// 扫描程序目录里的候选提示音（exe 同目录 + 可选 audio 子目录，按文件名排序）。
    /// 这些文件**不内嵌进程序**：用户把音频放进程序目录即可在「语音设置」下拉列表里选择，
    /// 选中后与手动「导入…」同效（复制到语音目录 + 落盘）。
    /// </summary>
    public static List<string> ScanCandidates()
    {
        var found = new List<string>();
        foreach (var dir in new[] { AppDir, Path.Combine(AppDir, "audio") })
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var path in Directory.EnumerateFiles(dir))
                {
                    if (Array.Exists(AudioExtensions,
                            ext => string.Equals(ext, Path.GetExtension(path), StringComparison.OrdinalIgnoreCase)))
                        found.Add(path);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"候选提示音扫描失败（{dir}）：{ex.Message}");
            }
        }
        return found
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public SoundCueService()
    {
        // 通道构造（失败上报经实例方法接线，字段初始化器不能引用实例成员）：
        // 运行时用途 → RaiseCue（去重后进事件日志 / 警示条），试听 → RaisePreview（即时弹窗，不自动重试）。
        _start = new Cue("启动", RaiseCue);
        _stop = new Cue("停止", RaiseCue);
        _divinerStart = new Cue("衍天高手启动", RaiseCue);
        _mowenDivinerStart = new Cue("莫问糕手启动", RaiseCue);
        _cycle = new Cue("切换", RaiseCue);
        _preview = new Cue("试听", RaisePreview, allowRetry: false);

        try
        {
            var dir = Path.Combine(Path.GetTempPath(), Constants.AppFolderName);
            Directory.CreateDirectory(dir);
            _defaultDivinerStart = ExtractToTemp(DivinerStartCueUri, dir, "DivinerStartVoice.mp3");
            _defaultMowenDivinerStart = ExtractToTemp(MoWenDivinerStartCueUri, dir, "MoWenDivinerStartVoice.wav");
        }
        catch (Exception ex)
        {
            Logger.Error("启动变体提示音资源加载失败。", ex);
        }

        ReloadAll();
    }

    /// <summary>
    /// 应用主题语音方案：解析该主题的自定义选择（配置 ThemeSounds 对应项，按主题独立）
    /// 与主题配套音频（SectThemes.CueFiles：高松灯 / 墨提斯，散装于程序目录）并整套装载。
    /// 切换方案档位 / 方案定制 / 导入配置（ApplyAppearance）与语音设置修改（编辑当前主题时）调用
    /// ——语音方案随主题整套切换。配套文件缺失时该用途静音并留痕（基础提示音已不内嵌）。
    /// 目标源与当前一致且已就绪的用途不会重装（不打断正在播放的声音）。
    /// </summary>
    public void ApplyTheme(SectTheme theme, CustomSoundConfig? custom)
    {
        _moWenActive = ReferenceEquals(theme, SectThemes.MoWen);
        _customStart = ResolveCustom(custom?.Start);
        _customStop = ResolveCustom(custom?.Stop);
        _customCycle = ResolveCustom(custom?.Cycle);
        var (start, stop, cycle) = SectThemes.CueFiles(theme);
        _themeStart = ResolveThemeFile(start);
        _themeStop = ResolveThemeFile(stop);
        _themeCycle = ResolveThemeFile(cycle);
        ReloadAll();
    }

    /// <summary>主题配套候选文件名 → 程序目录文件 URI（缺失返回 null 并留痕）。</summary>
    private static Uri? ResolveThemeFile(string fileName)
    {
        var path = FindCandidate(fileName);
        if (path is null)
        {
            Logger.Warn($"主题配套提示音缺失，该用途将静音：{fileName}（随发布包 audio/ 分发）");
            return null;
        }
        return new Uri(path);
    }

    /// <summary>按文件名在程序目录（exe 同级 + audio 子目录）查找候选音频（大小写不敏感）；缺失返回 null。</summary>
    public static string? FindCandidate(string fileName)
    {
        foreach (var dir in new[] { AppDir, Path.Combine(AppDir, "audio") })
        {
            try
            {
                var path = Path.Combine(dir, fileName);
                if (File.Exists(path)) return path;
            }
            catch (Exception ex)
            {
                Logger.Warn($"主题配套提示音查找失败（{dir}）：{ex.Message}");
            }
        }
        return null;
    }

    /// <summary>按当前优先级重装各用途的播放器：主题自定义 > 主题配套音频（文件缺失静音）；
    /// 衍天 / 莫问启动变体不可自定义，恒为内嵌资源。</summary>
    private void ReloadAll()
    {
        _start.Load(_customStart ?? _themeStart);
        _stop.Load(_customStop ?? _themeStop);
        _cycle.Load(_customCycle ?? _themeCycle);
        _divinerStart.Load(_defaultDivinerStart);
        _mowenDivinerStart.Load(_defaultMowenDivinerStart);
    }

    /// <summary>自定义文件名 → 文件 URI（空 / 文件缺失返回 null 并留痕）。</summary>
    private static Uri? ResolveCustom(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var path = Path.Combine(SoundsDir, fileName);
        if (File.Exists(path)) return new Uri(path);
        Logger.Warn($"自定义提示音文件缺失，已回退默认音频：{path}");
        return null;
    }

    /// <summary>
    /// 释放某个语音的媒体源占用（导入覆盖 / 删除文件前调用；随后 ApplyTheme 会重新装载）。
    /// 不释放时 MediaPlayer 持有文件句柄，覆盖 / 删除自定义音频会失败。
    /// </summary>
    public void UnloadCue(SoundCue cue) => Channel(cue).Close();

    /// <summary>用途 → 对应通道。</summary>
    private Cue Channel(SoundCue cue) => cue switch
    {
        SoundCue.Start => _start,
        SoundCue.Stop => _stop,
        _ => _cycle,
    };

    /// <summary>
    /// 把内嵌音频解包到临时目录并返回文件 URI。临时文件按内容与内嵌资源比对，
    /// 一致才复用；音频更换后（同名不同内容）自动重新解包，避免继续播放旧缓存。
    /// 目标文件被占用（杀软扫描 / 残留句柄）无法覆盖时，改用带内容标记的备用文件名——
    /// 否则一次写入失败会让两个启动变体（衍天 / 莫问）在本轮运行中整体静音。
    /// </summary>
    private static Uri ExtractToTemp(Uri packUri, string dir, string fileName)
    {
        var path = Path.Combine(dir, fileName);
        var sri = Application.GetResourceStream(packUri)
            ?? throw new InvalidOperationException($"内嵌资源缺失：{packUri}");
        using var src = sri.Stream;
        using var buffer = new MemoryStream();
        src.CopyTo(buffer);
        var data = buffer.ToArray();

        if (File.Exists(path) && ContentMatches(path, data)) return new Uri(path);
        if (TryWrite(path, data)) return new Uri(path);

        var alt = Path.Combine(dir,
            $"{Path.GetFileNameWithoutExtension(fileName)}.{ContentTag(data)}{Path.GetExtension(fileName)}");
        if (TryWrite(alt, data))
        {
            Logger.Warn($"内嵌提示音原缓存文件被占用，已改用备用文件：{Path.GetFileName(alt)}");
            return new Uri(alt);
        }
        throw new IOException($"内嵌提示音无法写入临时目录：{path}");
    }

    /// <summary>写文件（失败返回 false，由调用方决定备用路径）。</summary>
    private static bool TryWrite(string path, byte[] data)
    {
        try
        {
            using var dst = File.Create(path);
            dst.Write(data, 0, data.Length);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"内嵌提示音写入失败（{Path.GetFileName(path)}）：{ex.Message}");
            return false;
        }
    }

    /// <summary>内容标记（SHA256 前 4 字节十六进制）：同名不同内容时用于区分备用文件名。
    /// net48 无 Convert.ToHexString，手拼（只有 4 字节，开销可忽略）。</summary>
    private static string ContentTag(byte[] data)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(data);
        var tag = new char[8];
        for (var i = 0; i < 4; i++)
        {
            var b = hash[i];
            tag[i * 2] = "0123456789abcdef"[b >> 4];
            tag[i * 2 + 1] = "0123456789abcdef"[b & 0xF];
        }
        return new string(tag);
    }

    /// <summary>临时文件与内嵌资源内容是否一致（长度 + 逐字节比对；文件被占用等异常按不一致处理）。</summary>
    private static bool ContentMatches(string path, byte[] data)
    {
        try
        {
            using var fs = File.OpenRead(path);
            if (fs.Length != data.Length) return false;
            var buf = new byte[data.Length];
            var read = 0;
            while (read < buf.Length)
            {
                var n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0) return false;
                read += n;
            }
            for (var i = 0; i < data.Length; i++)
                if (buf[i] != data[i]) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>提示语音音量（0.0 ~ 1.0）。</summary>
    public double Volume
    {
        get => _volume;
        set => _volume = Compat.Clamp(value, 0.0, 1.0);
    }

    /// <summary>播放“启动”提示音（总开关开启时）。自定义开启音优先；否则按激活与主题选变体：
    /// diviner（成为衍天/莫问高手激活）→ 莫问主题播「莫问糕手启动」、其余播「衍天高手启动」；普通态播「启动」。</summary>
    public void PlayStart(bool diviner = false) =>
        Play(diviner && _customStart is null
            ? (_moWenActive ? _mowenDivinerStart : _divinerStart)
            : _start);

    /// <summary>播放“停止”提示音（总开关停用时）。</summary>
    public void PlayStop() => Play(_stop);

    /// <summary>播放“切换”提示音（切换方案热键触发并实际切换档位时；独立播放器，可与开关语音叠加）。</summary>
    public void PlayCycle() => Play(_cycle);

    /// <summary>试听指定音频文件（语音设置对话框用；经独立播放器，可试听当前主题之外的主题方案）。
    /// 返回 false = 没有可播的音频（路径为空 / 文件缺失）——界面据此提示，不再静默无反应。</summary>
    public bool PreviewFile(string? path)
    {
        if (path is null || !File.Exists(path)) return false;
        _preview.Load(new Uri(path));   // 同源已就绪时不重装，播放时从头开始即可
        Play(_preview);
        return true;
    }

    /// <summary>
    /// 导入自定义语音：复制到语音目录并清理该用途的其他旧文件，返回存储文件名。
    /// 先复制后清理——复制失败时旧自定义音频原样保留。调用前须先 <see cref="UnloadCue"/>
    /// 释放旧文件占用（同名单文件覆盖需要）；失败抛异常，由调用方提示。
    /// </summary>
    public static string ImportCustom(SoundCue cue, string sourcePath)
    {
        Directory.CreateDirectory(SoundsDir);
        var prefix = CuePrefix(cue);
        var name = prefix + "_" + Path.GetFileName(sourcePath);
        var dest = Path.Combine(SoundsDir, name);

        File.Copy(sourcePath, dest, overwrite: true);   // 失败则旧文件原样保留
        foreach (var old in Directory.EnumerateFiles(SoundsDir, prefix + "_*"))
        {
            if (string.Equals(old, dest, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(old); }
            catch (Exception ex) { Logger.Warn($"清理旧自定义语音失败（{Path.GetFileName(old)}）：{ex.Message}"); }
        }
        return name;
    }

    /// <summary>删除自定义语音文件（重置回默认时调用；缺失 / 占用静默忽略）。</summary>
    public static void DeleteCustom(string? storedName)
    {
        if (string.IsNullOrWhiteSpace(storedName)) return;
        try
        {
            var path = Path.Combine(SoundsDir, storedName);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Logger.Warn($"删除自定义语音失败（{storedName}）：{ex.Message}");
        }
    }

    /// <summary>用途 → 语音目录文件名前缀（start / stop / cycle）。</summary>
    private static string CuePrefix(SoundCue cue) => cue switch
    {
        SoundCue.Start => "start",
        SoundCue.Stop => "stop",
        _ => "cycle",
    };

    /// <summary>
    /// 存储文件名（"{用途前缀}_{原文件名}"）→ 原始文件名（界面显示用）。
    /// 只按本用途的前缀剥离，避免把文件名里本来就有的下划线误当分隔符。
    /// </summary>
    public static string OriginalFileName(SoundCue cue, string? storedName)
    {
        // net48 参考程序集里 string.IsNullOrEmpty 无 NotNullWhen 注解，用模式匹配让编译器确认非空
        if (storedName is not { Length: > 0 }) return "";
        var prefix = CuePrefix(cue) + "_";
        return storedName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? storedName.Substring(prefix.Length)
            : storedName;
    }

    /// <summary>精简展示名：去路径与扩展名（下拉列表显示用，不展示路径）。</summary>
    public static string ShortDisplayName(string? pathOrFileName)
    {
        if (pathOrFileName is not { Length: > 0 }) return "";
        var fileName = Path.GetFileName(pathOrFileName);
        return Path.GetFileNameWithoutExtension(fileName);
    }

    private void Play(Cue cue)
    {
        try
        {
            if (cue.Source is null) return;   // 该用途静音中（配套 / 自定义文件缺失）：静默跳过，缺失原因装载时已留痕
            cue.EnsureReady();                // 仅 WMP 兜底路径：装载失败过 → 就地重装，避免此后永久静音
            cue.Play(_volume);                // 内置路径：从头播放；WMP 路径：Position 归零后 Play
        }
        catch (Exception ex)
        {
            Logger.Error("提示语音播放失败。", ex);
            cue.Notify(VoiceCodes.PlayFailed, ex);
        }
    }

    /// <summary>
    /// 单个提示音通道：二选一的播放路径 + 当前装载源。
    /// 内置路径（mp3 / wav）：同步解码成 PCM → <see cref="WaveOutPlayer"/>（winmm），不依赖 WMP；
    /// WMP 路径（m4a / aac / wma 等）：保留 1.9.10 的三条约束 ——
    /// 1) 同源且已就绪 → 不重装（ApplyTheme 每次切方案都会整套调用，无谓重装会打断正在播放的声音）；
    /// 2) 换源 → 换全新 MediaPlayer 实例（复用实例在播放中被 Stop/Close 后 WMP 内部会话残留，
    ///    下次 Open 可能报 0xC00D11B1 且此后静默无声，只有重建实例才能恢复）；
    /// 3) 装载失败 → 250ms 后自动重试一次；播放前若仍处失败态再自愈一次。
    /// 失败（VC-01 装载 / VC-02 解码 / VC-03 播放 / VC-08 WMP 组件缺失）经 <see cref="_report"/> 上报：
    /// null = 装载成功（兼作运行时错误的去重复位）。
    /// </summary>
    private sealed class Cue
    {
        private readonly string _label;
        private readonly Action<VoiceError?> _report;
        private readonly bool _allowRetry;                // 仅 WMP 路径：MediaFailed 后是否自动重试（试听不重试）
        private readonly WaveOutPlayer _output = new();   // 内置路径的独立音频流（每通道一路，系统混音）

        private AudioClip? _clip;        // 内置解码结果（非 null = 本通道走内置路径）
        private MediaPlayer? _player;    // WMP 兜底实例（仅非 mp3 / wav 源时创建）
        private int _retries;

        public Cue(string label, Action<VoiceError?> report, bool allowRetry = true)
        {
            _label = label;
            _report = report;
            _allowRetry = allowRetry;
        }

        /// <summary>当前装载源是否走 WMP 兜底（供语音设置提示「这几种格式才需要 WMP」）。</summary>
        public bool UsesWmpFallback => _player is not null;

        /// <summary>当前装载源（null = 静音 / 未装载；Service.Play 据此跳过静音用途）。</summary>
        internal Uri? Source { get; private set; }

        /// <summary>是否已成功装载并可播放（内置路径解码成功 / WMP 路径 MediaOpened）。</summary>
        private bool Ready { get; set; }

        /// <summary>最近一次装载是否失败（WMP 路径供播放前自愈判断）。</summary>
        private bool Failed { get; set; }

        /// <summary>装载（或保持）目标源：null = 释放并静音。</summary>
        public void Load(Uri? uri)
        {
            if (uri is null)
            {
                Close();
                return;
            }
            // 同源：已就绪或正在装载中都不重装，避免打断播放 / 与异步打开竞争。
            if (Source is not null && Source.Equals(uri) && (Ready || !Failed)) return;
            Open(uri);
        }

        /// <summary>播放前自愈：仅 WMP 路径需要（源还在但异步装载失败过）。</summary>
        public void EnsureReady()
        {
            if (_player is not null && Failed && Source is { } uri) Open(uri);
        }

        /// <summary>从头播放：内置路径重建输出流；WMP 路径 Position 归零。异常交给 Service 上报 VC-03。</summary>
        public void Play(double volume)
        {
            if (_clip is not null)
            {
                _output.Play(_clip, volume);
                return;
            }
            if (_player is null) return;
            _player.Position = TimeSpan.Zero;
            _player.Volume = volume;
            _player.Play();
        }

        /// <summary>释放媒体源并回到未装载状态（导入 / 删除自定义音频前调用）。</summary>
        public void Close()
        {
            _output.Stop();
            _clip = null;
            if (_player is not null)
            {
                try
                {
                    _player.Stop();
                    _player.Close();
                }
                catch (Exception ex)
                {
                    Logger.Error($"{_label}提示音释放失败。", ex);
                }
                Detach();
                _player = null;
            }
            Source = null;
            Ready = false;
            Failed = false;
            _retries = 0;
        }

        /// <summary>播放阶段失败（Service.Play 捕获后经此上报）。</summary>
        public void Notify(string code, Exception ex) =>
            _report(new VoiceError(code, $"{_label}·播放", ExceptionText.Describe(ex), ex.HResult));

        private void Open(Uri uri)
        {
            Close();
            Source = uri;

            // 内置解码：mp3 / wav 同步解码（几秒的提示音只需几毫秒），失败立即定责、不重试。
            var path = uri.IsFile ? uri.LocalPath : null;
            if (path is not null && AudioDecoder.IsBuiltInFormat(path))
            {
                try
                {
                    _clip = AudioDecoder.Decode(path);
                    Ready = true;
                    Failed = false;
                    _report(null);   // 装载成功：清掉运行时错误的去重基准
                }
                catch (Exception ex)
                {
                    Failed = true;
                    Logger.Error($"{_label}提示音解码失败。", ex);
                    _report(new VoiceError(
                        ex is IOException or UnauthorizedAccessException ? VoiceCodes.LoadFailed : VoiceCodes.MediaFailed,
                        $"{_label}·解码", ExceptionText.Describe(ex), ex.HResult));
                }
                return;
            }

            OpenWmp(uri);
        }

        /// <summary>WMP 兜底装载（非 mp3 / wav 源）。每次换全新实例，避开复用实例的会话残留。</summary>
        private void OpenWmp(Uri uri)
        {
            _player = new MediaPlayer();
            Attach();
            try
            {
                _player.Open(uri);
            }
            catch (Exception ex)
            {
                Failed = true;
                Logger.Error($"{_label}提示音装载失败。", ex);
                _report(new VoiceError(VoiceCodes.LoadFailed, $"{_label}·装载",
                    ExceptionText.Describe(ex), ex.HResult));
            }
        }

        private void Attach()
        {
            if (_player is null) return;
            _player.MediaOpened += OnMediaOpened;
            _player.MediaFailed += OnMediaFailed;
        }

        private void Detach()
        {
            if (_player is null) return;
            _player.MediaOpened -= OnMediaOpened;
            _player.MediaFailed -= OnMediaFailed;
        }

        private void OnMediaOpened(object? sender, EventArgs e)
        {
            Ready = true;
            Failed = false;
            _retries = 0;
            _report(null);   // 装载成功：清掉运行时错误的去重基准（此后再失败仍会重新上报）
        }

        private void OnMediaFailed(object? sender, ExceptionEventArgs e)
        {
            Logger.Error($"{_label}提示音加载失败。", e.ErrorException);
            Ready = false;
            Failed = true;
            var code = ClassifyMediaCode(e.ErrorException);
            _report(new VoiceError(code, $"{_label}·媒体",
                ExceptionText.Describe(e.ErrorException), e.ErrorException.HResult));

            // 缺 WMP 组件（VC-08）是确定性故障：250ms 重试只会再失败一次，纯属噪音。
            if (code == VoiceCodes.WmpUnsupported) return;

            // 偶发失败（WMP 会话冲突等）：250ms 后重试一次，成功即恢复，不必等下次 ApplyTheme。
            // 试听不自动重试（_allowRetry = false）：失败即时弹窗，再点一次试听即手动重试。
            if (!_allowRetry || Source is null || _retries >= 1) return;
            _retries++;
            var uri = Source;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null) return;
            var timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(250),
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (Ready || !Failed || Source is null || !Source.Equals(uri)) return;
                // 不经过 Close()：保留 _retries，永久失败（坏文件等）不会变成每 250ms 无限重开
                if (_player is not null)
                {
                    try { _player.Stop(); _player.Close(); } catch { /* 忽略 */ }
                    Detach();
                    _player = null;
                }
                OpenWmp(uri);
            };
            timer.Start();
        }
    }
}
