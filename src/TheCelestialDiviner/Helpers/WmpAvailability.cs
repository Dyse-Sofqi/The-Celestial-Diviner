using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace TheCelestialDiviner.Helpers;

/// <summary>
/// Windows Media Player（旧版 / Legacy）可用性探测。
/// WPF 的 <c>MediaPlayer</c> / <c>MediaElement</c> 底层是 WMP 的 ActiveX 播放器（<c>WMPlayer.OCX</c>），
/// **不是** Media Foundation（dotnet/wpf#10366）：系统没有 WMP 10+ 时，每一次 Open 都必然失败
/// （InvalidWmpVersionException / MILAVERR_INVALIDWMPVERSION <c>0x88980507</c>）。
/// 典型机器：Windows N 版未装「媒体功能包」、Win11 移除了「Windows Media Player Legacy」、
/// 第三方 Lite / 精简系统删掉了 WMP——这类机器 mfplat.dll 往往还在，只探 Media Foundation 会误判「正常」。
/// <para>
/// 判定口径：WMP 组件版本（Active Setup 组件项；缺失时退回 wmp.dll 文件版本）≥ 10，且 ActiveX 已注册，
/// 才算可用。探测本身出错 / 读不到时按「可用」处理——宁可漏报（真失败仍由播放时的 VC-08 兜底），
/// 也不能让正常机器每次启动都弹窗。
/// </para>
/// </summary>
public static class WmpAvailability
{
    /// <summary>WPF 媒体管线要求的最低 WMP 版本（10）。</summary>
    private const int MinMajorVersion = 10;

    /// <summary>WMP（旧版）的 Active Setup 组件项：安装器在此登记版本，卸载时整项移除。</summary>
    private const string ActiveSetupKey =
        @"SOFTWARE\Microsoft\Active Setup\Installed Components\{22D6F312-B0F6-11D0-94AB-0080C74C7E95}";

    /// <summary>WMP ActiveX 控件的版本无关 ProgID（WPF 播放器实际创建的就是它）。</summary>
    private const string OcxProgId = "WMPlayer.OCX";

    /// <summary>WMP ActiveX 控件的 CLSID（ProgID 登记缺失时按它再确认一次注册状态）。</summary>
    private const string OcxClsid = "{6BF52A52-394A-11D3-B153-00C04F79FAA6}";

    /// <summary>探测结果（进程内只探一次，Lazy 保证并发安全）。</summary>
    private static readonly Lazy<WmpStatus> StatusLazy = new(Detect);

    /// <summary>WMP 是否可用（版本 ≥ 10 且 ActiveX 已注册）。
    /// 2.0.2 起只影响 m4a / aac / wma 兜底路径；mp3 / wav 由内置解码器播放，不查这里。</summary>
    public static bool Supported => StatusLazy.Value.Supported;

    /// <summary>展示用版本：「12」/「版本 9」/「未注册」/「缺失」/「未知」（诊断行用）。</summary>
    public static string VersionText => StatusLazy.Value.VersionText;

    /// <summary>判定依据（启动自检日志用：版本来源 + ActiveX 注册状态）。</summary>
    public static string Detail => StatusLazy.Value.Detail;

    /// <summary>一次探测的结果。</summary>
    private sealed record WmpStatus(bool Supported, string VersionText, string Detail);

    private static WmpStatus Detect()
    {
        var activeSetup = ReadActiveSetupVersion();
        var dll = ReadDllVersion();
        var registered = IsOcxRegistered();

        var major = activeSetup.Major ?? dll.Major;
        var source = activeSetup.Major is not null
            ? $"Active Setup {activeSetup.Raw}"
            : dll.Major is not null
                ? $"wmp.dll {dll.Raw}"
                : "未找到 WMP 组件";
        var registration = registered switch
        {
            true => "已注册",
            false => "未注册",
            null => "注册状态未知",
        };
        var detail = $"{source} · {OcxProgId} {registration}";

        // 版本读不到（注册表 / 文件都不可用）：只有 ActiveX 明确未注册才判缺失，否则放行避免误报。
        if (major is null)
            return registered == false
                ? new WmpStatus(false, "缺失", detail)
                : new WmpStatus(true, "未知", detail);

        if (major < MinMajorVersion) return new WmpStatus(false, $"版本 {major}", detail);
        if (registered == false) return new WmpStatus(false, "未注册", detail);
        return new WmpStatus(true, major.Value.ToString(), detail);
    }

    /// <summary>读 Active Setup 组件项里的 WMP 版本（形如 "12,0,10011,16384"）；读不到返回 null。</summary>
    private static (int? Major, string Raw) ReadActiveSetupVersion()
    {
        try
        {
            // 64 位视图优先：32 位进程 / 旧安装可能只在 WOW6432Node 里登记。
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = hklm.OpenSubKey(ActiveSetupKey);
                if (key?.GetValue("Version") is string raw && TryParseMajor(raw, out var major))
                    return (major, raw);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"WMP 版本探测失败（Active Setup）：{ex.Message}");
        }
        return (null, "");
    }

    /// <summary>读 wmp.dll 文件版本（Active Setup 项缺失时的兜底）；读不到返回 null。</summary>
    private static (int? Major, string Raw) ReadDllVersion()
    {
        try
        {
            var path = Path.Combine(Environment.SystemDirectory, "wmp.dll");
            if (!File.Exists(path)) return (null, "");
            var info = FileVersionInfo.GetVersionInfo(path);
            // 版本资源缺失时 FileMajorPart 为 0：按未知处理，不据此判缺失（避免误报）。
            return info.FileMajorPart > 0 ? (info.FileMajorPart, info.FileVersion ?? "") : (null, "");
        }
        catch (Exception ex)
        {
            Logger.Warn($"WMP 版本探测失败（wmp.dll）：{ex.Message}");
            return (null, "");
        }
    }

    /// <summary>WMP ActiveX 是否已注册（ProgID → CLSID 两级）；探测出错返回 null（按已注册处理）。</summary>
    private static bool? IsOcxRegistered()
    {
        try
        {
            if (Type.GetTypeFromProgID(OcxProgId) is not null) return true;
            // ProgID 缺失但 CLSID 仍登记时 WPF 仍可能创建成功：再看一眼 CLSID 的 InProcServer32。
            using var hkcr = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Default);
            using var key = hkcr.OpenSubKey($@"CLSID\{OcxClsid}\InProcServer32");
            return key?.GetValue(null) is string server && server.Length > 0;
        }
        catch (Exception ex)
        {
            Logger.Warn($"WMP ActiveX 注册状态探测失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>从 "12,0,10011,16384" / "12.0.10011.16384" 取主版本号。</summary>
    private static bool TryParseMajor(string raw, out int major)
    {
        major = 0;
        var end = 0;
        while (end < raw.Length && char.IsDigit(raw[end])) end++;
        return end > 0
            && int.TryParse(raw.Substring(0, end), out major)
            && major > 0;
    }
}
