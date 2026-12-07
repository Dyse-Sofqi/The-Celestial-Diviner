namespace TheCelestialDiviner.Services;

/// <summary>
/// 语音链路错误（用户可见、可复制上报）：稳定短码 + 发生环节 + 系统错误码。
/// 弹窗 / 日志 / 警示条共用同一行 <see cref="Report"/> 格式——用户在弹窗上按 Ctrl+C
/// 整体复制（标准 MessageBox 支持）原样发给开发者，凭短码 + HRESULT + 诊断行即可直接定位，
/// 不再依赖用户主动翻日志文件。
/// </summary>
public sealed record VoiceError(string Code, string Cue, string Detail, int HResult = 0)
{
    /// <summary>发生时刻（展示用；记录等值比较只看内容——同一错误去重按 Code/Cue/Detail/HResult）。</summary>
    public DateTime Time { get; init; } = DateTime.Now;

    /// <summary>错误码 → 面向用户的解释与解决方向（弹窗正文用）。</summary>
    public string Hint => Code switch
    {
        VoiceCodes.LoadFailed => "打开音频文件时出错：文件可能被占用、路径无效或没有读取权限。",
        VoiceCodes.MediaFailed => "音频解码失败：文件可能损坏、格式不受支持（建议转成 mp3 或 wav 再导入），"
            + "或文件被其他程序占用。",
        VoiceCodes.WmpUnsupported => "系统缺少「Windows 媒体播放器（旧版）」组件，或版本低于 10"
            + "——m4a / aac / wma 这类语音靠它解码（mp3 / wav 由内置解码器播放，不受影响）。"
            + "最省事的办法：把音频转成 mp3 或 wav 再导入。要装回组件（装好需重启）："
            + "Win11「设置 → 系统 → 可选功能 → 添加功能」搜索「Windows Media Player Legacy」；"
            + "N 版 Windows 在同一入口安装「媒体功能包」（Win10 为「应用 → 可选功能」）；"
            + "其余可在「控制面板 → 程序 → 启用或关闭 Windows 功能」勾选「媒体功能」。",
        VoiceCodes.PlayFailed => "播放调用出错。",
        VoiceCodes.FileMissing => "音频文件不存在（配套文件被删 / 自定义文件丢失）。",
        VoiceCodes.VolumeZero => "提示语音音量为 0%，所有语音（含试听）都不会发声。",
        VoiceCodes.MediaFoundationMissing => "系统缺少 Windows 媒体组件（Media Foundation）：N 版 Windows 请在"
            + "「设置 → 可选功能」安装「媒体功能包」（Win11 在「系统」下、Win10 在「应用」下）；"
            + "精简 / Lite 系统需补齐系统组件。",
        VoiceCodes.NoAudioDevice => "系统当前没有可用的音频输出设备：请检查 Windows 声音设置里的默认播放设备"
            + "（蓝牙耳机断开 / 设备被禁用时常见）。",
        _ => "",
    };

    /// <summary>单行上报格式（弹窗 / 日志 / 警示条共用）：
    /// [VC-02] 试听·媒体 · HRESULT 0xC00D11B1 · 描述 · 14:23:05。</summary>
    public string Report =>
        $"[{Code}] {Cue}"
        + (HResult != 0 ? $" · HRESULT 0x{HResult:X8}" : "")
        + (Detail.Length > 0 ? $" · {Detail}" : "")
        + $" · {Time:HH:mm:ss}";

    /// <summary>
    /// 内容判等（<see cref="Time"/> 不参与）——运行时错误去重的唯一基准。
    /// 注意：记录类型自带的 <c>Equals</c> 会把 <see cref="Time"/> 的自动属性背衬字段也算进去，
    /// 两条内容相同的错误**永远不相等**（原先按 Equals 去重等于没去重，每次触发都刷一条日志）；
    /// 去重必须走本方法。
    /// </summary>
    public bool SameAs(VoiceError? other) =>
        other is not null
        && Code == other.Code
        && Cue == other.Cue
        && Detail == other.Detail
        && HResult == other.HResult;
}

/// <summary>语音链路错误码（稳定值：已发布的码语义不再改动，新增错误追加新码）。</summary>
public static class VoiceCodes
{
    /// <summary>装载失败：打开音频文件时同步抛异常（文件被占用 / URI 无效 / 系统组件缺失）。</summary>
    public const string LoadFailed = "VC-01";

    /// <summary>媒体加载失败：解码失败（内置解码器 / WMP 兜底都归这里，HRESULT 为底层错误码）。</summary>
    public const string MediaFailed = "VC-02";

    /// <summary>播放调用失败：Play 阶段抛异常。</summary>
    public const string PlayFailed = "VC-03";

    /// <summary>音频文件缺失（试听时定位不到可播文件）。</summary>
    public const string FileMissing = "VC-04";

    /// <summary>提示语音音量为 0（试听被拦截）。</summary>
    public const string VolumeZero = "VC-05";

    /// <summary>系统缺少 Media Foundation（2.0.2 起内置解码不再依赖它，本码不再产生；
    /// 保留旧码语义供历史反馈对照）。</summary>
    public const string MediaFoundationMissing = "VC-06";

    /// <summary>系统没有可用的音频输出设备。</summary>
    public const string NoAudioDevice = "VC-07";

    /// <summary>Windows Media Player 组件缺失 / 版本过旧（mfplat 可在但 WMP 层缺失或过旧，
    /// 特征 = InvalidWmpVersionException / MILAVERR_INVALIDWMPVERSION 0x88980507）。</summary>
    public const string WmpUnsupported = "VC-08";
}
