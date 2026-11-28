using System.Diagnostics;
using TheCelestialDiviner.Helpers;
using TheCelestialDiviner.Models;

namespace TheCelestialDiviner.Services;

/// <summary>单个运行中的连发任务（一个任务对应一个逻辑触发单元 + 一条线程；
/// 多宏开关的全部目标键共用一个任务，线程内轮流触发）。</summary>
public sealed class RunningTask
{
    /// <summary>目标键配置快照（方案编辑时整体重建；按索引轮流触发）。</summary>
    public required List<TargetKeyConfig> Configs { get; init; }

    /// <summary>所属输入源（用于日志显示）。</summary>
    public required InputSource Source { get; init; }

    /// <summary>开关模式分区（轮转分区内互斥：开启新键自动停止旧键）。</summary>
    public ToggleSection Section { get; init; } = ToggleSection.Normal;

    /// <summary>触发信号是否有效：Toggle=已开启 / Hold=源按住中。volatile 保证跨线程可见。</summary>
    public volatile bool Active;

    /// <summary>是否已请求停止线程（方案重建 / 退出时置位）。</summary>
    public volatile bool StopRequested;

    /// <summary>工作线程。</summary>
    public Thread? Thread;

    /// <summary>状态唤醒信号：激活 / 停止 / 停发 / Hold 全释放广播时置位。
    /// 任务循环用它做事件等待（替代旧版 2ms 忙轮询——十几个任务待机即产生
    /// 约每秒数千次线程唤醒，与游戏抢调度）。</summary>
    public readonly AutoResetEvent Wake = new(false);

    private int _inFlight;   // 在途点击计数（含按压 Sleep，退出 / 重建前须归零防止按键卡死）

    /// <summary>是否有正在执行的点击（按下 → 按住 → 抬起全过程）。</summary>
    public bool IsBusy => Volatile.Read(ref _inFlight) > 0;

    /// <summary>标记一次点击开始（任务线程 / 滚轮线程池回调调用）。</summary>
    public void BeginClick() => Interlocked.Increment(ref _inFlight);

    /// <summary>标记一次点击结束。</summary>
    public void EndClick() => Interlocked.Decrement(ref _inFlight);

    /// <summary>释放探测存活信号：源键任意事件（含被防抖忽略的自动重复）穿过 EchoGuard
    /// 到达调度器时置位。钩子线程写、任务线程读清，volatile 保证可见。
    /// 探测在监听窗前清零、窗内读取——置位即"仍按住"（见 TaskSchedulerService.TaskLoop）。</summary>
    public volatile bool SenseEventSeen;

    /// <summary>源键最近一次事件到达时刻（Environment.TickCount，与项目其它 TickCount
    /// 时基一致；差值一律 unchecked 相减防回绕）。钩子线程写、任务线程读，探测触发
    /// 判断"存活信号沉默多久"用。</summary>
    public volatile int LastSourceEventTick;

    /// <summary>释放探测启用说明是否已记过日志（仅任务线程读写，无需同步）。</summary>
    public bool ProbeAnnounced;
}

/// <summary>
/// 连发任务调度器：每个启用的目标键一条独立后台线程（多宏开关的全部键位共一条），
/// Stopwatch 控制间隔。
/// 模式逻辑：
/// - Toggle：注册源按一次启动连发，再按一次停止；
/// - Hold：注册源按住期间连发，松开即停；
/// - 全局暂停规则：任一 Hold 任务激活（正在连发）时，暂停所有 Toggle 任务，Hold 全部释放后恢复。
/// - 轮转互斥（ToggleSection.Rotate）：Rotate 分区某键启动时，自动停止该分区其他运行中的任务。
/// 键盘自动重复产生的连续 WM_KEYDOWN 只视为一次按下（防误切换）。
/// 滚轮输入源视为“即按即松”的脉冲（每次滚动 = 一次按下+释放）。
/// Hold 自环释放探测：物理级注入模式（DD / Interception）下回环 RTT 大于连发周期时，
/// EchoGuard 的 FIFO 名额队列深度 ≥2，物理松键会被当成回环吞掉且位移回环永不浮出，
/// 任务松键后无限连发。按住期间物理自动重复会持续穿过队列刷新存活信号，信号沉默
/// 即触发一次"排干 + 监听"探测：有事件 = 仍按住（恢复连发），静默 = 已松开（停止）。
/// </summary>
public sealed class TaskSchedulerService
{
    /// <summary>运行日志事件（供 UI 日志面板显示）。</summary>
    public event Action<string>? Log;

    /// <summary>连发脉冲事件：目标键每实际发射一次触发一次（任务线程回调，订阅方自行封送）。</summary>
    public event Action<TargetKeyConfig>? TargetFired;

    /// <summary>
    /// 连发活动状态变更事件：从"全部停止" ↔ "任一任务激活"翻转时触发一次
    /// （参数 = 是否有连发中；钩子线程 / 任务线程回调，订阅方自行封送 UI 线程）。
    /// </summary>
    public event Action<bool>? FiringChanged;

    private readonly object _gate = new();
    private readonly List<RunningTask> _tasks = new();
    private readonly Dictionary<InputSource, List<RunningTask>> _sourceMap = new();
    // 物理按住中的输入源 → 记录时刻（防自动重复；时刻用于丢失释放事件后的自愈）
    private readonly Dictionary<InputSource, int> _downSources = new();
    private int _activeHoldCount;                                  // 正在连发的 Hold 任务数（Interlocked）
    private bool _masterEnabled = true;
    private bool _anyFiring;                                       // 上次聚合激活态（FiringChanged 去重）

    /// <summary>根据配置重建全部任务：先停止并回收旧线程，再为新方案启动线程。</summary>
    public void ApplyConfig(AppConfig config)
    {
        lock (_gate)
        {
            foreach (var t in _tasks) { t.StopRequested = true; t.Wake.Set(); }
            StopAllCore();
            _tasks.Clear();
            _sourceMap.Clear();
            _downSources.Clear();
            _activeHoldCount = 0;

            foreach (var (sourceKey, scheme) in config.Schemes)
            {
                if (!scheme.Enabled || scheme.Targets.Count == 0) continue;
                var source = ParseSourceKey(sourceKey);
                if (source is null) continue;

                var enabledTargets = scheme.Targets.Where(t => t.Enabled).ToList();
                if (enabledTargets.Count == 0) continue;

                if (scheme.Section == ToggleSection.Multi)
                {
                    // 多宏开关：全部目标键（开关键位 + 触发键位）共用一个任务，
                    // 由 TaskLoop 按索引轮流触发（1-2-…-n-1…）；首键未勾选参与连发时
                    // enabledTargets 只剩触发键位 → 按开关键位启停其单独连发。
                    AddTask(new RunningTask
                    {
                        Configs = enabledTargets.Select(t => t.Clone()).ToList(),
                        Source = source.Clone(),
                        Section = scheme.Section
                    });
                }
                else
                {
                    foreach (var target in enabledTargets)
                    {
                        AddTask(new RunningTask
                        {
                            Configs = new List<TargetKeyConfig> { target.Clone() },
                            Source = source.Clone(),
                            Section = scheme.Section
                        });
                    }
                }
            }

            OnLog($"任务调度器已应用配置：{_tasks.Count} 个连发任务运行中。");
            NotifyFiringChangedLocked();   // 重建后全部处于停止态：向状态提醒键帽同步（若此前连发中）
        }
    }

    /// <summary>创建并启动一个连发任务（须在锁内调用）。</summary>
    private void AddTask(RunningTask task)
    {
        task.Thread = new Thread(() => TaskLoop(task))
        {
            Name = $"AutoFire-{InputNameMapper.GetTargetName(task.Configs[0])}",
            IsBackground = true
        };
        _tasks.Add(task);
        if (!_sourceMap.TryGetValue(task.Source, out var list))
            _sourceMap[task.Source] = list = new List<RunningTask>();
        list.Add(task);
        task.Thread.Start();
    }

    /// <summary>全局启用 / 停用。停用时立即停止所有连发（触发信号清零）。</summary>
    public void SetMasterEnabled(bool enabled)
    {
        lock (_gate)
        {
            _masterEnabled = enabled;
            if (!enabled)
            {
                // 运行期停用不等在途点击收尾：任务循环内的 Click 自身按下→抬起会释放按键，
                // 等待只会把 UI 线程（热键路径）最多阻塞 500ms。退出时序（StopAll）仍会等待。
                StopAllCore(waitForInFlight: false);
                OnLog("全局停用：所有连发任务已停止。");
            }
            else
            {
                OnLog("全局启用：连发任务待触发（不自动重启）。");
            }
            NotifyFiringChangedLocked();
        }
    }

    /// <summary>全局开关当前是否启用。</summary>
    public bool MasterEnabled
    {
        get { lock (_gate) return _masterEnabled; }
    }

    /// <summary>输入源按下事件（来自钩子，UI 线程外调用）。</summary>
    public void HandleSourceDown(InputSource source)
    {
        lock (_gate)
        {
            // 释放探测存活信号（须先于一切早退刷新）：被防抖忽略的自动重复、总开关
            // 停用期间的按下都算"源键仍在活动"，探测据此区分按住与松开。
            MarkProbeEvent(source);

            if (!_masterEnabled) return;

            // 防键盘自动重复：按住期间重复的 down 不再处理。
            if (source.Kind == InputKind.Keyboard)
            {
                if (!TryMarkDown(source)) return;
            }
            else if (source.Kind == InputKind.Mouse && source.Mouse is not (MouseInput.WheelUp or MouseInput.WheelDown))
            {
                if (!TryMarkDown(source)) return;
            }

            if (!_sourceMap.TryGetValue(source, out var tasks)) return;

            var isWheel = source.Kind == InputKind.Mouse &&
                          source.Mouse is MouseInput.WheelUp or MouseInput.WheelDown;

            foreach (var task in tasks)
            {
                if (isWheel && task.Configs[0].Mode == TriggerMode.Hold)
                {
                    // 滚轮为脉冲输入（无“按住”状态）：Hold 目标键直接发送一次完整点击。
                    // 点击含按压时长 Sleep（毫秒级），不得阻塞钩子线程 → 投递线程池；
                    // 以配置实例为锁串行化，保证同方案连续滚动格的 down/up 严格成对不交错。
                    var cfg = task.Configs[0];
                    task.BeginClick();   // 入队前计数：防止"已入队未启动"的点击躲过退出等待
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            lock (cfg)
                                InputSimulatorService.Click(cfg, cfg.HoldMs);
                        }
                        catch (Exception ex)
                        {
                            Logger.Error($"滚轮脉冲点击异常（{InputNameMapper.GetTargetName(cfg)}）。", ex);
                        }
                        finally
                        {
                            task.EndClick();
                        }
                    });
                }
                else
                {
                    // Toggle：翻开关状态（含滚轮每滚动一格切换一次）；Hold：置位激活。
                    Activate(task);
                }
            }

            // 逐键“按下/释放”日志已移除：战斗节奏下约 20 行/秒纯噪音（写盘在 UI/钩子
            // 线程同步执行、UI 日志面板随之刷屏）；任务启停状态变化已在 Activate / Deactivate 落日志。
            NotifyFiringChangedLocked();
        }
    }

    /// <summary>
    /// 按住状态自愈时间窗（毫秒）：系统自动重复的最长间隔（默认设置 500ms，
    /// 最慢档约 1s 量级）远小于此值，所以超过它的旧记录必然是"释放事件丢了"。
    /// </summary>
    private const int StaleDownMs = 1500;

    /// <summary>
    /// 标记输入源为"按住中"，返回 false 表示这是自动重复、应忽略。
    /// 释放事件一旦丢失（驱动模式切换、回环名额误吞、钩子被系统跳过），键会永远卡在
    /// 按住状态，之后同键的按下全被当成重复 —— 外部表现就是"开关按一次停不下来，
    /// 只能按全局开关"（全局停用会清空按住表）。所以旧记录超时即视为新按下。
    /// </summary>
    private bool TryMarkDown(InputSource source)
    {
        var now = Environment.TickCount;
        if (_downSources.TryGetValue(source, out var stamp))
        {
            if (unchecked(now - stamp) < StaleDownMs) return false;   // 按住窗口内：自动重复，忽略

            // 超过窗口只有两种可能：①释放事件丢了（要自愈）②用户一直按着，系统重复间隔本来就慢
            // （最慢档约 1s）。用物理键状态区分 —— 还按着就继续当重复（刷新时刻），已经松开才自愈。
            // 这一条保证「长按开关键」不会被误判成第二次按下（老用户升级后行为不变）。
            if (source.Kind == InputKind.Keyboard &&
                (NativeMethods.GetAsyncKeyState(source.VirtualKey) & 0x8000) != 0)
            {
                _downSources[source] = now;
                return false;
            }

            OnLog($"输入源 [{InputNameMapper.GetSourceName(source)}] 的释放事件丢失，已自愈重置。");
        }
        _downSources[source] = now;
        return true;
    }

    /// <summary>
    /// 清空"按住中"状态（切换键盘注入模式时调用）：跨驱动切换后，
    /// 旧驱动上留下的按住记录与回环名额都失去意义，留着只会让按键卡住。
    /// </summary>
    public void ResetInputState()
    {
        lock (_gate)
        {
            if (_downSources.Count == 0) return;
            _downSources.Clear();
            OnLog("已重置按键按住状态（注入模式切换）。");
        }
    }

    /// <summary>输入源释放事件（来自钩子，UI 线程外调用）。</summary>
    public void HandleSourceUp(InputSource source)
    {
        lock (_gate)
        {
            // 存活信号与按下路径同源刷新（穿过的释放事件也是"源键在活动"的证据）。
            MarkProbeEvent(source);

            _downSources.Remove(source);
            if (!_masterEnabled) return;
            if (!_sourceMap.TryGetValue(source, out var tasks)) return;

            foreach (var task in tasks)
            {
                // 仅 Hold 任务依赖释放事件；Toggle 的 Active 不受 up 影响。
                if (task.Configs[0].Mode == TriggerMode.Hold) Deactivate(task);
            }

            NotifyFiringChangedLocked();
        }
    }

    /// <summary>刷新释放探测存活信号（须在锁内调用）：源键任意事件到达即置位信号并
    /// 刷新时刻戳。仅键盘自环 Hold 任务消费这些信号，其余任务被置位无害（门控不命中）。</summary>
    private void MarkProbeEvent(InputSource source)
    {
        if (!_sourceMap.TryGetValue(source, out var tasks)) return;
        var now = Environment.TickCount;
        foreach (var t in tasks)
        {
            t.SenseEventSeen = true;
            t.LastSourceEventTick = now;
        }
    }

    /// <summary>停止全部任务（退出时序用；用户入口已由全局总开关取代）：
    /// 清零所有触发信号（Hold 释放、Toggle 关闭）。方案保持待触发状态。</summary>
    public void StopAll()
    {
        lock (_gate)
        {
            StopAllCore();
            OnLog("已停止所有连发任务（退出）。");
            NotifyFiringChangedLocked();
        }
    }

    /// <summary>核心停止逻辑（须在锁内调用）：解除全部激活状态，并等待在途点击完成
    /// （点击含按压 Sleep，不等待会在退出 / 重建时把目标键留在"按住"状态；
    /// 上限 500ms 覆盖最大按压 100ms，超时放弃属可接受的极端情况）。
    /// waitForInFlight = false 时只清触发信号立即返回（运行期总开关停用，避免阻塞 UI 线程）。</summary>
    private void StopAllCore(bool waitForInFlight = true)
    {
        foreach (var task in _tasks) Deactivate(task);
        _downSources.Clear();
        if (!waitForInFlight) return;

        var deadline = Environment.TickCount + 500;
        foreach (var task in _tasks)
            while (task.IsBusy && Environment.TickCount < deadline)
                Thread.Sleep(1);
    }

    /// <summary>
    /// 输入源按下时激活任务。
    /// Toggle：翻转开关状态（启动 → 再按停止）；Hold：置位并递增全局 Hold 计数。
    /// 轮转互斥：Rotate 分区的 Toggle 被启动时，自动停止该分区内正在运行的其他任务。
    /// </summary>
    private void Activate(RunningTask task)
    {
        var name = InputNameMapper.GetTargetName(task.Configs[0]);
        if (task.Configs[0].Mode == TriggerMode.Toggle)
        {
            // 开关模式：按一次启动 / 再按一次停止。
            task.Active = !task.Active;
            task.Wake.Set();   // 翻转即时唤醒任务循环（启动开始连发 / 停止退出间隔等待）
            if (task.Active)
            {
                OnLog($"连发 [{name}] 已启动（Toggle）。");
                if (task.Section == ToggleSection.Rotate)
                    StopOtherRotateTasks(task);
            }
            else
            {
                OnLog($"连发 [{name}] 已停止（Toggle）。");
            }
        }
        else if (!task.Active)
        {
            // 按压模式：置位激活，全局 Hold 计数 +1（暂停所有 Toggle）。
            task.Active = true;
            var holds = Interlocked.Increment(ref _activeHoldCount);
            task.Wake.Set();
            if (holds == 1)
                OnLog($"按压连发 [{name}] 已激活：按住期间所有开关模式连发暂停（全局暂停规则），全部释放后恢复。");
        }
    }

    /// <summary>轮转互斥（须在锁内调用）：停止 Rotate 分区内其他正在运行的任务。</summary>
    private void StopOtherRotateTasks(RunningTask keepTask)
    {
        foreach (var other in _tasks)
        {
            if (ReferenceEquals(other, keepTask)) continue;
            if (other.Section != ToggleSection.Rotate || !other.Active) continue;
            Deactivate(other);
            OnLog($"连发 [{InputNameMapper.GetTargetName(other.Configs[0])}] 已自动停止（轮转互斥）。");
        }
    }

    /// <summary>解除激活。Hold 解除会使全局 Hold 计数 -1，从而恢复被暂停的 Toggle。</summary>
    private void Deactivate(RunningTask task)
    {
        if (!task.Active) return;
        task.Active = false;
        task.Wake.Set();   // 唤醒任务循环退出间隔等待 / 待机阻塞
        if (task.Configs[0].Mode == TriggerMode.Hold &&
            Interlocked.Decrement(ref _activeHoldCount) == 0)
        {
            // 最后一个 Hold 释放：Hold 计数归零解除对所有 Toggle 的暂停。
            // 旧版靠任务循环 2ms 轮询感知；事件化后广播唤醒全部任务立即重新评估。
            foreach (var t in _tasks)
                t.Wake.Set();
            OnLog("按压连发已全部释放：开关模式连发恢复。");
        }
    }

    /// <summary>聚合连发激活态并在翻转时触发事件（须在锁内调用）：任一任务 Active 即视为连发中
    /// （Toggle 被 Hold 暂停时 Hold 必在连发，语义一致）；状态无变化不触发。</summary>
    private void NotifyFiringChangedLocked()
    {
        var any = _tasks.Any(t => t.Active);
        if (any == _anyFiring) return;
        _anyFiring = any;
        FiringChanged?.Invoke(any);
    }

    /// <summary>任务主循环：Stopwatch 控制间隔，状态等待全部事件化（Wake 信号）。
    /// 待机不再轮询（旧版每任务 2ms 空转，十几个任务待机即每秒数千次唤醒）；
    /// 间隔等待同样由信号打断（停止 / 停发 / Hold 暂停广播），超时兜底防信号丢失。
    /// 多目标任务（多宏开关）按索引轮流触发，未触发时相位归零（重新激活从第 1 键开始）。</summary>
    private void TaskLoop(RunningTask task)
    {
        var sw = new Stopwatch();
        var phase = 0;

        while (!task.StopRequested)
        {
            try
            {
                var isToggle = task.Configs[0].Mode == TriggerMode.Toggle;

                // 触发条件：信号有效，且 Toggle 类任务未被任何 Hold 暂停。
                var firing = task.Active &&
                             (!isToggle || Interlocked.CompareExchange(ref _activeHoldCount, 0, 0) == 0);

                if (!firing)
                {
                    phase = 0; // 停止期间相位归零：重新激活时从第 1 个目标键开始。
                    sw.Reset();
                    // 事件等待：Activate / Hold 全释放广播 / 停止信号唤醒；
                    // 周期性超时兜底（信号丢失时任务不至永久沉睡）。
                    task.Wake.WaitOne(1000);
                    continue;
                }

                // Hold 释放丢失自愈（物理注入模式下事件在钩子之前就可能被系统丢弃——
                // 实测：DD 鼠标连点洪峰下非方案目标键的物理抬起也会丢，任务卡死继续连点，
                // 成为放大洪峰的恶性循环）。存活信号沉默超阈值时按任务形态分流：
                // - 自环（目标=源）→ 专用释放探测（注入会翻转异步键态，GetAsyncKeyState 不可信）；
                // - 非自环 → 异步键态裁决：源键已抬起即自动停止并清按住表（~0.6-1s 自愈）；
                //   按住期间穿过的自动重复持续刷新信号，正常不触发（零节奏代价）。
                if (!isToggle &&
                    unchecked(Environment.TickCount - task.LastSourceEventTick) > Constants.ProbeLivenessMs &&
                    InputSimulatorService.IsPhysicalInjectionMode)
                {
                    if (IsReleaseProbeEligible(task))
                    {
                        if (!task.ProbeAnnounced)
                        {
                            task.ProbeAnnounced = true;
                            OnLog($"按压连发 [{InputNameMapper.GetTargetName(task.Configs[0])}] 启用释放探测" +
                                  $"（回环 RTT≈{EchoGuard.RttEwmaMs}ms 超过连发周期，物理释放可能被回环名额吞没）。");
                        }
                        sw.Reset();
                        RunReleaseProbe(task);
                        continue;
                    }

                    if (IsAsyncReleaseCheckEligible(task) &&
                        (NativeMethods.GetAsyncKeyState(task.Source.VirtualKey) & 0x8000) == 0)
                    {
                        lock (_gate)
                        {
                            if (!task.Active) continue;
                            Deactivate(task);
                            _downSources.Remove(task.Source);
                            NotifyFiringChangedLocked();
                        }
                        OnLog($"按压连发 [{InputNameMapper.GetTargetName(task.Configs[0])}] 的物理释放事件"
                              + "在注入负载下丢失（存活信号沉默且异步键态已抬起），已自动停止。");
                        continue;
                    }
                }

                // 发射一次完整输入（按住 HoldMs → 抬起）；多目标依次轮换。
                var cfg = task.Configs[phase];
                task.BeginClick();
                try
                {
                    InputSimulatorService.Click(cfg, cfg.HoldMs);
                }
                finally
                {
                    task.EndClick();
                }
                TargetFired?.Invoke(cfg);   // 可视化：目标键脉冲键帽
                phase = (phase + 1) % task.Configs.Count;
                sw.Restart();

                // 间隔等待（弹起 → 下次按下）：事件等待带超时——
                // 被停止 / 停发 / Hold 暂停广播时立即返回重新评估，否则睡满剩余间隔。
                var gapMs = cfg.IntervalMs;
                while (!task.StopRequested && task.Active &&
                       (!isToggle || Interlocked.CompareExchange(ref _activeHoldCount, 0, 0) == 0))
                {
                    var remaining = gapMs - sw.ElapsedMilliseconds;
                    if (remaining <= 0) break;
                    if (task.Wake.WaitOne((int)remaining)) break;
                }
            }
            catch (Exception ex)
            {
                // 任务异常：记录日志后短暂休眠继续循环（自动恢复，不中断服务）。
                Logger.Error($"连发任务 [{InputNameMapper.GetTargetName(task.Configs[0])}] 异常。", ex);
                OnLog($"连发任务 [{InputNameMapper.GetTargetName(task.Configs[0])}] 异常已自动恢复。");
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>
    /// 释放丢失自愈（异步键态裁决）的门控：仅"源键上没有注入名额"的任务可信任
    /// <see cref="NativeMethods.GetAsyncKeyState"/>——自环任务（目标=源）的异步键态
    /// 被自己的注入事件不断翻转，不可用（走 <see cref="IsReleaseProbeEligible"/> 的
    /// 专用释放探测）。鼠标源不收（异步键态映射不同，且滚轮无按住语义）。
    /// </summary>
    private bool IsAsyncReleaseCheckEligible(RunningTask task)
    {
        if (task.Section == ToggleSection.Multi) return false;
        if (task.Configs.Count != 1) return false;
        var cfg = task.Configs[0];
        if (task.Source.Kind != InputKind.Keyboard) return false;
        if (cfg.Kind == TargetKind.Keyboard && cfg.VirtualKey == task.Source.VirtualKey) return false;
        return true;
    }

    /// <summary>
    /// Hold 自环释放探测的门控：仅"自环 + 物理级注入 + 回环管道深于连发周期"时启用。
    /// 非自环（目标≠源）的源键上没有注入名额，物理释放天然直达；Interception
    /// （RTT≈0~16ms）名额队列深度 ≤1，FIFO 守恒成立（物理释放要么直接通过、要么由
    /// 位移回环立即补上），均无需探测；SendInput 模式事件带魔数标记、钩子精确过滤，
    /// 更不涉及。非自环任务的释放丢失走 <see cref="IsAsyncReleaseCheckEligible"/> 的
    /// 异步键态裁决（注入洪峰下事件可能在钩子之前被系统丢弃，与回环名额无关）。
    /// </summary>
    private bool IsReleaseProbeEligible(RunningTask task)
    {
        // 多宏开关任务（Toggle 激活、无"按住中松键丢失"问题）显式排除：
        // 兜住 [Q,Q]+首键不参与连发等"启用目标恰为 1 个且 == 源键"的形态，防误入探测。
        if (task.Section == ToggleSection.Multi) return false;
        if (task.Configs.Count != 1) return false;
        var cfg = task.Configs[0];
        if (cfg.Kind != TargetKind.Keyboard) return false;
        if (task.Source.Kind != InputKind.Keyboard) return false;
        if (cfg.VirtualKey != task.Source.VirtualKey) return false;   // 自环才有回环名额
        if (!InputSimulatorService.IsPhysicalInjectionMode) return false;
        return EchoGuard.RttEwmaMs > cfg.HoldMs + cfg.IntervalMs;     // 名额队列深度 > 1 才会吞释放
    }

    /// <summary>
    /// 释放探测（任务线程调用，不持 _gate；等待全部可被 Wake 打开——停止 / 方案重建 /
    /// 总开关关闭立即让位）：暂停注入，先排干回环名额队列（此后到达的源键事件必然是
    /// 物理输入，不会再被名额吞掉），再监听一小窗：有事件 = 仍按住（恢复连发），
    /// 静默 = 已松开（停止任务并清按住表）。真正的松开裁决由监听窗给出；排干的作用
    /// 是保证监听窗内的事件判定可靠。停发期间连发节奏中断一次（约 RTT + 周期 + 210ms），
    /// 仅在存活信号沉默时发生——按住期间穿过的自动重复会持续刷新信号，正常不触发。
    /// </summary>
    private void RunReleaseProbe(RunningTask task)
    {
        var cfg = task.Configs[0];
        var drainMs = Math.Min(EchoGuard.RttEwmaMs + cfg.HoldMs + cfg.IntervalMs + Constants.ProbeDrainExtraMs,
                               Constants.ProbeMaxDrainMs);

        // 排干：等在途回环全部落网。期间任务被停（总开关 / 方案重建 / 其它 Hold 释放
        // 引发的状态翻转）则直接让出，由主循环重新评估。
        var drain = Stopwatch.StartNew();
        while (!task.StopRequested && task.Active && drain.ElapsedMilliseconds < drainMs)
        {
            if (task.Wake.WaitOne((int)(drainMs - drain.ElapsedMilliseconds))) break;
        }
        if (task.StopRequested || !task.Active) return;

        // 监听窗：清掉排干期间累积的信号，只认窗口内新到达的事件（此时队列已空，
        // 到达即物理输入——按住 = 自动重复穿过，松开 = 静默）。
        task.SenseEventSeen = false;
        var listen = Stopwatch.StartNew();
        while (!task.StopRequested && task.Active && listen.ElapsedMilliseconds < Constants.ProbeListenMs)
        {
            if (task.Wake.WaitOne((int)(Constants.ProbeListenMs - listen.ElapsedMilliseconds))) break;
        }
        if (task.StopRequested || !task.Active || task.SenseEventSeen) return;

        // 静默：判定物理释放已被回环名额吞没。持锁停止任务并清按住表——清表让极端
        // 误判（仍按住但自动重复恰好缺席，如系统关闭了自动重复）可经下一次物理按下
        // 走既有"新按下"路径立即复活，不会卡死。
        lock (_gate)
        {
            if (!task.Active) return;
            Deactivate(task);
            _downSources.Remove(task.Source);
            NotifyFiringChangedLocked();
        }
        OnLog($"按压连发 [{InputNameMapper.GetTargetName(task.Configs[0])}] 的物理释放被回环名额吞没，已由释放探测停止。");
    }

    /// <summary>解析配置字典键为输入源（格式：K:VK:EXT 或 M:MouseInput）。</summary>
    public static InputSource? ParseSourceKey(string key)
    {
        try
        {
            var parts = key.Split(':');
            if (parts.Length == 3 && parts[0] == "K")
            {
                return new InputSource
                {
                    Kind = InputKind.Keyboard,
                    VirtualKey = int.Parse(parts[1]),
                    Extended = parts[2] == "1"
                };
            }
            if (parts.Length == 2 && parts[0] == "M" &&
                Enum.TryParse<MouseInput>(parts[1], out var mouse))
            {
                return new InputSource { Kind = InputKind.Mouse, Mouse = mouse };
            }
        }
        catch
        {
            // 非法键：返回 null 由调用方跳过。
        }
        return null;
    }

    /// <summary>生成配置字典键（与 ParseSourceKey 对应）。</summary>
    public static string BuildSourceKey(InputSource source) => source.Kind switch
    {
        InputKind.Keyboard => $"K:{source.VirtualKey}:{(source.Extended ? 1 : 0)}",
        InputKind.Mouse => $"M:{source.Mouse}",
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    private void OnLog(string message)
    {
        Logger.Info(message);
        Log?.Invoke(message);
    }
}
