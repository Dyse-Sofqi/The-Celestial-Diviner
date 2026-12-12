using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using TheCelestialDiviner.Helpers;

namespace TheCelestialDiviner.Services;

/// <summary>
/// DD 驱动「崩溃熔断」状态守卫。
///
/// 为什么需要：dd63330.sys 是闭源内核驱动，自身存在 use-after-free（客户机上 4 份转储
/// 全部停在同一个指令偏移 `+0x10D2`）。用户态改不了驱动里那行代码，但可以保证
/// **崩过一次之后不再自动往同一个坑里跳**：只要上一次是带着 DD 驱动跑的、且没有干净收场，
/// 这次启动就强制退回普通模式，把"要不要继续用 DD"交回给用户手动决定。
///
/// 两个互相独立的信号，覆盖两种不同的死法：
/// 1. **会话标记残留**：进程没走完退出时序（蓝屏时进程还活着 / 被强杀 / 断电）；
/// 2. **BugCheck 事件**：进程正常退出了，但驱动在客户端消失几十秒后才崩
///    （本项目的实际故障形态，也是"刚打开就蓝"的真正成因）。
///
/// 只看 0x50 这一种代码：DD 的已知缺陷是访问非法内核内存，其他蓝屏（显卡/内存/磁盘）
/// 不该导致 DD 被熔断，否则会把用户往普通模式里白推一次。
///
/// **标记残留必须再过一道蓝屏取证**（2026-12-12 补）：标记只证明"进程没走完退出时序"，
/// 断电、死机、长按电源键、强杀、进程自身异常结束都会留下它，**全都不关 DD 的事**。
/// 早期实现把"标记在 + 上次是 DD"直接当熔断依据，导致用户家里意外重启一次，
/// 键盘注入就被永久写成普通模式（`KeyboardMode = 0` 落盘），必须手动选回来。
/// 现在两条路径统一走 <see cref="ReadLastShutdownEvidence"/>：没有蓝屏记录就不牵连 DD。
/// </summary>
public static class DdCrashGuard
{
    /// <summary>参与熔断的键盘模式：DD 虚拟驱动。</summary>
    public const int DdKeyboardMode = 3;

    /// <summary>BugCheck 代码：PAGE_FAULT_IN_NONPAGED_AREA。</summary>
    private const uint BugCheckPageFaultInNonPagedArea = 0x50;

    /// <summary>WER 蓝屏报告（终止代码的权威来源）。</summary>
    private const string BugCheckQuery =
        "*[System[Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and (EventID=1001)]]";

    /// <summary>
    /// Kernel-Power 41：**只有**非正常关机才写，事件数据第一个字段是 BugcheckCode
    /// （0 = 没蓝屏，即断电 / 死机 / 长按电源；非 0 = 蓝屏终止代码）。
    /// 它记录的是"上次关机不干净"这件事本身，正好用来把断电和蓝屏分开。
    /// </summary>
    private const string UnexpectedShutdownQuery =
        "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=41)]]";

    /// <summary>蓝屏事件与本程序上次启动的最大关联间隔：超出即视为无关的另一次蓝屏。</summary>
    private static readonly TimeSpan BugCheckWindow = TimeSpan.FromHours(12);

    private static string StateDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Constants.AppFolderName);

    /// <summary>会话标记：DD 初始化前写入，正常退出时删除。残留 = 上次没走完退出时序。</summary>
    private static string MarkerPath => Path.Combine(StateDir, "dd-session.txt");

    /// <summary>上次运行快照：启动时间 + 当时使用的键盘模式，供下次启动做关联判定。</summary>
    private static string LastRunPath => Path.Combine(StateDir, "dd-last-run.txt");

    /// <summary>
    /// 标记文件是否由**本进程**写入。重复启动的第二个实例会立刻退出并走 OnExit，
    /// 它绝不能顺手删掉第一个实例的标记（否则熔断会被静默掏空）。
    /// </summary>
    private static bool _sessionMarked;

    /// <summary>
    /// 标记"本进程正在使用 DD 内核驱动"。必须写在 **DD 初始化之前**：如果初始化本身
    /// 就把机器蓝屏了，下次启动才能看出"上次是带着 DD 挂掉的"。
    /// </summary>
    public static void MarkSessionInUse()
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            var text = string.Join("\n", new[]
            {
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture),
                typeof(DdCrashGuard).Assembly.GetName().Version?.ToString() ?? "unknown"
            });
            File.WriteAllText(MarkerPath, text);
            _sessionMarked = true;
        }
        catch (Exception ex)
        {
            // 熔断是兜底能力，写不进去不能让主流程失败。
            Logger.Warn($"写入 DD 会话标记失败（崩溃熔断本次失效）：{ex.Message}");
        }
    }

    /// <summary>
    /// 退出时序调用：撤掉会话标记，表示这次是正常退出。
    /// **只有本进程写过标记才删**——重复启动的第二个实例会在秒退时走 OnExit，
    /// 它若顺手删掉正在运行那个实例的标记，熔断就被掏空了。
    /// </summary>
    public static void MarkCleanExit()
    {
        if (!_sessionMarked) return;
        _sessionMarked = false;
        DeleteMarker();
    }

    private static void DeleteMarker()
    {
        try
        {
            if (File.Exists(MarkerPath)) File.Delete(MarkerPath);
        }
        catch (Exception ex)
        {
            Logger.Warn($"清除 DD 会话标记失败（下次启动可能误判为异常退出）：{ex.Message}");
        }
    }

    /// <summary>
    /// 记录本次运行快照（启动时间 + 实际使用的键盘模式）。每次启动、以及用户切换模式时调用，
    /// 供下次启动判断"上次是不是带着 DD 跑的"。
    /// </summary>
    public static void SaveRunState(int keyboardMode, DateTime? startedAt = null)
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            var start = (startedAt ?? DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            File.WriteAllText(LastRunPath, string.Join("\n", new[]
            {
                start,
                keyboardMode.ToString(CultureInfo.InvariantCulture),
                typeof(DdCrashGuard).Assembly.GetName().Version?.ToString() ?? "unknown"
            }));
        }
        catch (Exception ex)
        {
            Logger.Warn($"写入上次运行快照失败（崩溃熔断本次失效）：{ex.Message}");
        }
    }

    /// <summary>
    /// 判断上一次运行是否"带着 DD 崩了"。读取即消费：会话标记会被删除，避免同一次崩溃
    /// 反复触发；BugCheck 判定靠时间窗口自然失效（下次启动会刷新运行快照）。
    /// </summary>
    /// <param name="detail">人类可读的原因（写日志 / 展示给用户）。</param>
    /// <returns>true = 需要熔断（调用方应退回普通模式）。</returns>
    public static bool TryDetectPreviousCrash(out string? detail)
    {
        detail = null;
        try
        {
            var lastRun = ReadLastRunState();
            var markerLeft = File.Exists(MarkerPath);

            if (markerLeft)
            {
                DeleteMarker();   // 消费掉，保证只触发一次
                if (lastRun.RunAt is null || lastRun.Mode != DdKeyboardMode)
                {
                    Logger.Info("检测到 DD 会话标记残留，但上次运行不是 DD 模式，不触发熔断。");
                    return false;
                }

                // 标记残留只证明「进程没走完退出时序」——断电、死机、长按电源键、任务管理器强杀、
                // 进程自身异常结束、以及蓝屏都会留下它，**不等于 DD 崩了**。
                // 早期实现把「标记在 + 上次是 DD」直接当熔断依据，于是用户家里意外重启一次，
                // 键盘注入就被写成普通模式（KeyboardMode = 0 落盘）再也回不来。必须取蓝屏证据。
                var evidence = ReadLastShutdownEvidence();

                if (evidence.Kind == ShutdownEvidenceKind.Unavailable)
                {
                    // 日志读不到：既证明不了蓝屏，也排除不了。宁可熔断一次（用户随时可手动选回 DD），
                    // 也不在真蓝屏之后继续自动往同一个坑里跳。
                    detail = $"上次运行未正常结束（{lastRun.RunAt:MM-dd HH:mm} 启动），"
                             + "且系统日志不可读、无法排除 DD 驱动异常";
                    return true;
                }

                if (evidence.Kind != ShutdownEvidenceKind.BlueScreen)
                {
                    // 带上证据时间：它可能早于本次运行（那次关机跟我们无关，是程序被强杀 / 自己崩了），
                    // 排查时不用再去翻事件查看器对时间。
                    Logger.Warn("上次运行未正常结束，但没有蓝屏记录（断电 / 死机 / 强杀 / 进程自身异常结束）："
                                + $"与 DD 驱动的已知缺陷无关，本次不熔断，DD 模式保持可用。"
                                + $"（最近一次非正常关机：{evidence.When:MM-dd HH:mm}，{evidence.Source}）");
                    return false;
                }

                // 蓝屏时刻必须晚于本次运行开始才算相关（Kernel-Power 41 记的是"下次开机"，
                // 同样晚于 RunAt，这条判断对两种来源都成立）。
                if (evidence.When < lastRun.RunAt.Value)
                {
                    Logger.Info($"上次运行未正常结束，但最近一次蓝屏（{evidence.When:MM-dd HH:mm}，"
                                + $"{evidence.Source}）早于本次运行，与本程序无关，不牵连 DD。");
                    return false;
                }

                if (!IsDdRelatedBugCheck(evidence.Code))
                {
                    // 显卡 / 内存 / 磁盘之类与本程序无关的蓝屏，不该把用户推回普通模式。
                    Logger.Info($"上次运行后系统蓝屏过（终止代码 0x{evidence.Code:X}，{evidence.Source}），"
                                + "不属于 DD 已知缺陷，不熔断。");
                    return false;
                }

                detail = $"上次运行后系统蓝屏过（终止代码 0x{evidence.Code:X}，{evidence.Source}）";
                return true;
            }

            // 标记已撤（上次干净退出）。但驱动可能在进程退出几十秒后才崩——本项目的实际故障形态，
            // 也是「刚打开就蓝」的真正成因：上一轮埋的雷在下一轮引爆。
            if (lastRun.RunAt is null || lastRun.Mode != DdKeyboardMode) return false;

            var later = ReadLastBlueScreen();
            if (later.Kind != ShutdownEvidenceKind.BlueScreen) return false;
            if (later.When < lastRun.RunAt.Value || later.When > lastRun.RunAt.Value + BugCheckWindow)
            {
                // 蓝屏早于我们启动（别的故障）或晚太多（与本程序无关），不牵连 DD。
                return false;
            }

            if (!IsDdRelatedBugCheck(later.Code))
            {
                Logger.Info($"上次运行后系统蓝屏过（终止代码 0x{later.Code:X}，{later.Source}），"
                            + "不属于 DD 已知缺陷，不熔断。");
                return false;
            }

            detail = $"上次运行后系统蓝屏过（终止代码 0x{later.Code:X}，{later.Source}）";
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"崩溃熔断判定失败（按未崩溃处理，不影响启动）：{ex.Message}");
            return false;
        }
    }

    private static (DateTime? RunAt, int Mode) ReadLastRunState()
    {
        try
        {
            if (!File.Exists(LastRunPath)) return (null, -1);
            var lines = File.ReadAllLines(LastRunPath);
            if (lines.Length < 2) return (null, -1);

            DateTime? start = null;
            if (DateTime.TryParseExact(lines[0].Trim(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed))
            {
                start = parsed;
            }
            var mode = int.TryParse(lines[1].Trim(), out var m) ? m : -1;
            return (start, mode);
        }
        catch
        {
            return (null, -1);
        }
    }

    /// <summary>非正常关机的取证结论。</summary>
    private enum ShutdownEvidenceKind
    {
        /// <summary>没有任何非正常关机记录（强杀 / 进程自身异常结束之后正常关机也落在这里）。</summary>
        None,

        /// <summary>系统日志读不到：证明不了蓝屏，也排除不了——调用方按最保守处理。</summary>
        Unavailable,

        /// <summary>非正常关机，但**没有蓝屏**（断电 / 死机 / 长按电源键）。</summary>
        NoBlueScreen,

        /// <summary>蓝屏（<see cref="ShutdownEvidence.Code"/> = 终止代码）。</summary>
        BlueScreen
    }

    /// <summary>一次关机取证的结果：怎么结束的、什么时候、终止代码是多少。</summary>
    private readonly struct ShutdownEvidence
    {
        private ShutdownEvidence(ShutdownEvidenceKind kind, DateTime when, uint code, string source)
        {
            Kind = kind;
            When = when;
            Code = code;
            Source = source;
        }

        public ShutdownEvidenceKind Kind { get; }

        /// <summary>事件时间。WER 1001 是崩溃时刻；Kernel-Power 41 是**下次开机**时刻。</summary>
        public DateTime When { get; }

        /// <summary>终止代码（仅 <see cref="ShutdownEvidenceKind.BlueScreen"/> 有意义）。</summary>
        public uint Code { get; }

        /// <summary>证据来源（写日志用）。</summary>
        public string Source { get; }

        public static ShutdownEvidence None { get; } =
            new(ShutdownEvidenceKind.None, default, 0, "");

        public static ShutdownEvidence Unavailable { get; } =
            new(ShutdownEvidenceKind.Unavailable, default, 0, "");

        public static ShutdownEvidence NoBlueScreen(DateTime when, string source) =>
            new(ShutdownEvidenceKind.NoBlueScreen, when, 0, source);

        public static ShutdownEvidence BlueScreen(DateTime when, uint code, string source) =>
            new(ShutdownEvidenceKind.BlueScreen, when, code, source);
    }

    /// <summary>
    /// 只取 WER 1001（干净退出后的「延迟崩溃」判定用）。这条路径不看 Kernel-Power 41：
    /// 41 记的是"开机时刻"，跨多个开关机周期时无法与本次运行精确对齐，
    /// 而 1001 的时间就是崩溃时刻，12 小时窗口才对得上。读不到日志按"没有证据"处理（不熔断）。
    /// </summary>
    private static ShutdownEvidence ReadLastBlueScreen()
    {
        var bugCheck = ReadLatestEvent(BugCheckQuery, "WER 1001");
        if (!bugCheck.Found) return ShutdownEvidence.None;
        Logger.Info($"最近一次蓝屏记录：{bugCheck.When:yyyy-MM-dd HH:mm:ss}，"
                    + $"终止代码 0x{bugCheck.Code:X}。");
        return ShutdownEvidence.BlueScreen(bugCheck.When, bugCheck.Code, bugCheck.Source);
    }

    /// <summary>
    /// 取证「上一次系统是怎么结束的」：先查 WER 1001（终止代码的权威来源），
    /// 再查 Kernel-Power 41（只有非正常关机才写；BugcheckCode == 0 = 没蓝屏）。
    /// 41 的关键作用是把「蓝屏」和「纯断电 / 死机 / 长按电源」分开——后者同样会留下
    /// 会话标记，但跟 DD 驱动毫无关系，不该熔断。
    /// </summary>
    private static ShutdownEvidence ReadLastShutdownEvidence()
    {
        var bugCheck = ReadLatestEvent(BugCheckQuery, "WER 1001");
        if (bugCheck.Found)
        {
            Logger.Info($"最近一次蓝屏记录：{bugCheck.When:yyyy-MM-dd HH:mm:ss}，"
                        + $"终止代码 0x{bugCheck.Code:X}。");
            return ShutdownEvidence.BlueScreen(bugCheck.When, bugCheck.Code, bugCheck.Source);
        }

        var shutdown = ReadLatestEvent(UnexpectedShutdownQuery, "Kernel-Power 41");
        if (shutdown.Found)
        {
            if (shutdown.Code == 0)
            {
                Logger.Info($"最近一次非正常关机（{shutdown.When:yyyy-MM-dd HH:mm:ss}）没有蓝屏记录："
                            + "断电 / 死机 / 长按电源，与 DD 驱动无关。");
                return ShutdownEvidence.NoBlueScreen(shutdown.When, shutdown.Source);
            }
            Logger.Info($"最近一次非正常关机（{shutdown.When:yyyy-MM-dd HH:mm:ss}）伴随蓝屏，"
                        + $"终止代码 0x{shutdown.Code:X}（Kernel-Power 41 记录）。");
            return ShutdownEvidence.BlueScreen(shutdown.When, shutdown.Code, shutdown.Source);
        }

        // 「没有这条记录」和「读不到日志」必须分开：前者是清白证据，后者不能当清白。
        return bugCheck.Readable && shutdown.Readable
            ? ShutdownEvidence.None
            : ShutdownEvidence.Unavailable;
    }

    /// <summary>
    /// 读取最后一条匹配事件（ReverseDirection，走系统日志索引，耗时毫秒级）。
    /// <c>Readable = false</c> 表示日志读不到（被清理 / 无权限），调用方必须与
    /// 「没有这条记录」区别对待。
    /// </summary>
    private static (bool Readable, bool Found, DateTime When, uint Code, string Source)
        ReadLatestEvent(string xpath, string source)
    {
        try
        {
            var query = new EventLogQuery("System", PathType.LogName, xpath) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            var record = reader.ReadEvent();
            if (record is null) return (true, false, default, 0, source);
            try
            {
                if (record.TimeCreated is null) return (true, false, default, 0, source);
                return (true, true, record.TimeCreated.Value, ExtractBugCheckCode(record), source);
            }
            finally
            {
                record.Dispose();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"读取系统日志「{source}」失败（{ex.Message}）：本次熔断判定缺少这项证据。");
            return (false, false, default, 0, source);
        }
    }

    /// <summary>
    /// 从事件里取终止代码。优先读结构化属性（0x00000050 这种字符串或数值），
    /// 取不到再退回解析消息文本（不同语言版本的消息格式一致，代码总是 0x 前缀）。
    /// </summary>
    private static uint ExtractBugCheckCode(EventRecord record)
    {
        try
        {
            var raw = record.Properties?.FirstOrDefault()?.Value?.ToString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var text = raw!.Trim();
                if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    if (uint.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
                        return hex;
                }
                else if (uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec))
                {
                    return dec;
                }
            }

            var description = record.FormatDescription();
            if (!string.IsNullOrEmpty(description))
            {
                var idx = description.IndexOf("0x", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && description.Length > idx + 2)
                {
                    var length = Math.Min(8, description.Length - idx - 2);
                    var tail = description.Substring(idx + 2, length);
                    if (uint.TryParse(tail, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                        return code;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"解析蓝屏事件终止代码失败：{ex.Message}");
        }
        return 0;
    }

    /// <summary>该终止代码是否属于 DD 驱动的已知缺陷（0x50）。</summary>
    public static bool IsDdRelatedBugCheck(uint code) => code == BugCheckPageFaultInNonPagedArea;
}
