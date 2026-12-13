using HHelper.Core;

namespace HHelper.Modes;

/// <summary>
/// 显卡模式是"独显是否上电"与"内屏由谁输出"两种状态的组合:
/// Eco=独显弹出(最省电), Hybrid=独显在位但内屏由核显输出(独显随时可被调用, 桌面合成不占独显),
/// DgpuDirect=独显在位且内屏由独显输出(延迟最低)。
/// </summary>
public enum GpuMode
{
    Eco,
    Hybrid,
    DgpuDirect,
}

/// <summary>显卡模式切换的动作清单与风险提示。演练与真实执行共用同一份清单。</summary>
public sealed record GpuSwitchPlan(GpuMode Target, List<string> Steps, List<string> Warnings, bool AlreadyThere)
{
    public string TargetName => Name(Target);

    /// <summary>
    /// 内屏的显示输出还连在核显上, 而目标是独显直出。内屏连到哪块显卡由一颗切换芯片决定,
    /// 芯片的固件接口只对显卡驱动开放, Windows 的显示配置里此时也没有独显到内屏的路径;
    /// 能让内屏改由独显输出的只有 NVIDIA 驱动 (它的驱动设置接口, 或经 NVIDIA App 的显示模式对话框)。
    /// </summary>
    public bool NeedsDriver { get; init; }

    public static string Name(GpuMode mode) => mode switch
    {
        GpuMode.Eco => "集显(弹出独显)",
        GpuMode.Hybrid => "混合(独显在位, 内屏走核显)",
        _ => "独显直出",
    };
}

public enum GpuSwitchOutcome
{
    Done,
    /// <summary>独显已在位, 内屏的显示输出要在 NVIDIA App 里切换。</summary>
    Partial,
    DryRun,
    Failed,
}

public sealed class GpuModeController
{
    private static readonly TimeSpan EjectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan InsertTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan PanelTimeout = TimeSpan.FromSeconds(15);
    // 系统设置显示模式的调用偶尔要 40 多秒才返回 (切到独显直出后不久又切回核显时见过 45 秒), 短了会把一次慢的切换判成失败
    private static readonly TimeSpan DisplayModeTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DriverReadyTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReinsertReadyTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DriverSettleTimeout = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _switchLock = new(1, 1);

    /// <summary>最近一次切换走线的驱动调用。它要等驱动收尾结束才返回, 收尾结束前驱动还没记住新的显示模式。</summary>
    private Task? _driverCall;

    /// <summary>最近一次请求驱动切换走线时, 驱动没有报错、请求也很快返回, 但内屏的显示输出没有变。</summary>
    private bool _driverIgnored;

    /// <summary>等到上限仍然没有返回的那一次驱动调用; 它不参与“等上一次切换收尾”。</summary>
    private Task? _driverAbandoned;

    /// <summary>最近一次切到独显直出的时刻; 0 表示本进程启动以来没有切到过。</summary>
    private long _directEnteredTicks;

    /// <summary>本进程最近一次确认独显已弹出的时刻; 0 表示本进程没有弹出过。</summary>
    private long _ejectedTicks;

    /// <summary>弹出独显之后这么长时间之内不给它上电, 见 WaitAfterEjectAsync。</summary>
    private static readonly TimeSpan EjectSettleTime = TimeSpan.FromSeconds(5);

    /// <summary>切到独显直出之后这么长时间之内又切回混合, 驱动有一段收尾做不完, 之后的走线请求要经独显重新接入才被接受。</summary>
    private static readonly TimeSpan DirectSettleTime = TimeSpan.FromSeconds(90);

    public event Action<string>? Progress;

    /// <summary>最近一次切换里驱动报告的会阻止切换的程序; 驱动没有阻止时为 null。</summary>
    private string? _blocked;

    /// <summary>切换过程中最近的一条说明, 没有完成时作为原因。</summary>
    private string? _lastNote;

    /// <summary>最近一次切换没有完成的原因与下一步; 完成了、还没有切换过或只是演练时为 null。</summary>
    public string? LastFailure { get; private set; }

    private void Report(string text)
    {
        _lastNote = text;
        Progress?.Invoke(text);
    }

    /// <summary>切换没有完成: 报告原因, 记下来给界面。</summary>
    private GpuSwitchOutcome Fail(string text, GpuSwitchOutcome outcome)
    {
        Report(text);
        LastFailure = text;
        return outcome;
    }

    /// <summary>有一次切换正在执行。</summary>
    public bool Busy => _switchLock.CurrentCount == 0;

    private volatile int _switchingTo = -1;

    /// <summary>
    /// 正在切换到的目标模式; 没有切换在进行时为 null。
    /// 独显弹出时切到独显直出要先把独显接回, 这段时间硬件处于混合模式, 界面显示目标而不是这个中间状态。
    /// </summary>
    public GpuMode? SwitchingTo => _switchingTo < 0 ? null : (GpuMode)_switchingTo;

    private static bool IsOn(DgpuState state) => state is DgpuState.On or DgpuState.OnBusy;

    /// <summary>根据硬件状态推断当前的显卡模式; 两者组合不在三种模式之内时为 null。</summary>
    public static GpuMode? Detect(HardwareSnapshot snapshot)
    {
        var panel = snapshot.InternalPanelVendor;
        if (!IsOn(snapshot.Dgpu) && panel == DisplayAdapterVendor.Intel)
            return GpuMode.Eco;
        if (IsOn(snapshot.Dgpu) && panel == DisplayAdapterVendor.Nvidia)
            return GpuMode.DgpuDirect;
        if (IsOn(snapshot.Dgpu) && panel == DisplayAdapterVendor.Intel)
            return GpuMode.Hybrid;
        return null;
    }

    /// <summary>生成切换清单。只读取当前状态, 不做任何修改。</summary>
    public GpuSwitchPlan Plan(GpuMode target, HardwareSnapshot snapshot)
    {
        var steps = new List<string>();
        var warnings = new List<string>();
        var dgpuOn = IsOn(snapshot.Dgpu);
        var panel = snapshot.InternalPanelVendor;
        var needsDriver = false;

        switch (target)
        {
            case GpuMode.Eco:
                if (dgpuOn)
                {
                    var route = PanelSwitchRoute();
                    if (panel == DisplayAdapterVendor.Nvidia && route != PanelRoute.None)
                    {
                        steps.Add(route == PanelRoute.Driver
                            ? "让 NVIDIA 驱动把内屏的显示输出切回核显 (屏幕黑屏 1~2 秒, 约需 2~6 秒)"
                            : "在 NVIDIA App 里把显示模式切到 Optimus (内屏改由核显输出, 屏幕黑屏 1~2 秒; NVIDIA App 的窗口会短暂出现)");
                        if (route == PanelRoute.Driver)
                            steps.Add("等 NVIDIA 驱动记下新的显示模式 (约需 10 秒)");
                    }
                    else if (panel == DisplayAdapterVendor.Nvidia)
                    {
                        steps.Add("内屏显示输出随独显的移除交还给核显");
                        warnings.Add("本机没有 NVIDIA 的驱动设置接口: 驱动记着内屏走独显, 独显下次接回后约半分钟会把内屏切回独显, 这之后 H-Helper 无法切回核显");
                    }
                    steps.Add("弹出独显 (HPDG 0)");
                    steps.Add($"等待 BIOS 确认独显已弹出 (最长 {EjectTimeout.TotalSeconds:F0} 秒)");
                    if (snapshot.Nvidia is { } gpu)
                        warnings.Add($"独显当前功耗 {gpu.PowerWatts:F1} W、显存占用 {gpu.MemoryUtilization}%, 正在使用独显的程序会中断或回退到核显");
                }
                break;

            case GpuMode.Hybrid:
                if (panel == DisplayAdapterVendor.Nvidia && PanelSwitchRoute() != PanelRoute.None)
                {
                    steps.Add(PanelSwitchRoute() == PanelRoute.Driver
                        ? "让 NVIDIA 驱动把内屏的显示输出切回核显 (屏幕黑屏 1~2 秒, 约需 2~6 秒)"
                        : "在 NVIDIA App 里把显示模式切到 Optimus (内屏改由核显输出, 屏幕黑屏 1~2 秒; NVIDIA App 的窗口会短暂出现)");
                    warnings.Add("正在使用独显的程序不受影响");
                }
                else if (panel == DisplayAdapterVendor.Nvidia)
                {
                    // 驱动接口与 NVIDIA App 都没有时, 内屏的显示输出离开独显的唯一途径是独显被移除, 所以先弹出、再接回
                    steps.Add("弹出独显, 让内屏显示输出交还给核显 (HPDG 0)");
                    steps.Add($"等待 BIOS 确认独显已弹出 (最长 {EjectTimeout.TotalSeconds:F0} 秒)");
                    steps.Add("重新给独显上电 (HPDG 1)");
                    steps.Add($"等待 BIOS 确认独显就绪 (最长 {InsertTimeout.TotalSeconds:F0} 秒)");
                    warnings.Add("正在使用独显的程序会中断或回退到核显, 全程约半分钟");
                    warnings.Add("本机没有 NVIDIA 的驱动设置接口: 独显接回后, 驱动会在半分钟左右把内屏自己切到独显");
                }
                else if (!dgpuOn)
                {
                    steps.Add("给独显上电 (HPDG 1)");
                    steps.Add($"等待 BIOS 确认独显就绪 (最长 {InsertTimeout.TotalSeconds:F0} 秒)");
                    if (PanelSwitchRoute() == PanelRoute.Driver)
                        steps.Add("把 NVIDIA 驱动的显示模式明确设为 Optimus (独显接入后驱动先处于自动模式)");
                    warnings.Add("独显接入期间画面可能闪烁, 一般几秒内完成, 最长约 25 秒");
                }
                break;

            default:
                if (!dgpuOn)
                {
                    steps.Add("给独显上电 (HPDG 1)");
                    steps.Add($"等待 BIOS 确认独显就绪 (最长 {InsertTimeout.TotalSeconds:F0} 秒)");
                    warnings.Add("独显接入期间画面可能闪烁, 一般几秒内完成, 最长约 25 秒");
                }
                if (panel != DisplayAdapterVendor.Nvidia)
                {
                    needsDriver = true;
                    var route = PanelSwitchRoute();
                    steps.Add(route switch
                    {
                        PanelRoute.Driver => "让 NVIDIA 驱动把内屏的显示输出切到独显 (屏幕黑屏 1~2 秒, 约需 5~10 秒)",
                        PanelRoute.App => "在 NVIDIA App 里把显示模式切到“NVIDIA GPU” (内屏改由独显输出, 屏幕黑屏 1~2 秒; NVIDIA App 的窗口会短暂出现)",
                        _ => "内屏显示输出 → 独显: 本机没有 NVIDIA 的驱动设置接口, 这一步无法自动完成",
                    });
                    if (route == PanelRoute.Driver)
                    {
                        warnings.Add("有程序在运行时驱动可能拒绝切换 (驱动的例外名单里的不算), 需要先完全退出它们");
                        warnings.Add("驱动不接受直接切换时, 会让独显离开系统几秒再接回, 正在使用独显的程序会中断");
                    }
                    else
                    {
                        warnings.Add(route switch
                        {
                            PanelRoute.App => "NVIDIA App 的界面如果已经改版, 自动操作会失败并提示手动切换",
                            _ => "需要安装 NVIDIA App, 再到它的“系统 → 显示器模式”里手动切换",
                        });
                    }
                }
                break;
        }

        var there = target switch
        {
            GpuMode.Eco => !dgpuOn && panel == DisplayAdapterVendor.Intel,
            GpuMode.Hybrid => dgpuOn && panel == DisplayAdapterVendor.Intel,
            _ => dgpuOn && panel == DisplayAdapterVendor.Nvidia,
        };
        return new GpuSwitchPlan(target, steps, warnings, there) { NeedsDriver = needsDriver };
    }

    /// <summary>执行显卡模式切换。切换会造成画面中断并可能中断正在使用独显的程序, 本方法不含交互式确认。</summary>
    public async Task<GpuSwitchOutcome> SwitchAsync(GpuMode target, HardwareSnapshot snapshot)
    {
        await _switchLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _blocked = null;
            _lastNote = null;
            LastFailure = null;
            _driverIgnored = false;
            var plan = Plan(target, snapshot);
            if (plan.AlreadyThere)
            {
                Report($"已经是 {plan.TargetName} 模式");
                return ActionGate.DryRun ? GpuSwitchOutcome.DryRun : GpuSwitchOutcome.Done;
            }

            var dryRun = ActionGate.DryRun;
            _switchingTo = (int)target;
            Report($"正在切换到{plan.TargetName}…");
            var failed = false;
            var panel = snapshot.InternalPanelVendor;
            var route = PanelSwitchRoute();

            // 读不到内屏由哪块显卡输出时(独显直出并连接了外接显示器会出现)确认不了切换结果: 除“独显已弹出时留在集显”外不做动作
            if (!dryRun && panel is null && (IsOn(snapshot.Dgpu) || target != GpuMode.Eco))
            {
                return Fail("读不到内屏由哪块显卡输出, 没有切换。连接了外接显示器时先拔掉再试, 或到 NVIDIA App → 系统 → 显示器模式 里手动选择", GpuSwitchOutcome.Partial);
            }

            // 弹出独显之前内屏没有切回核显, 或驱动没有记下新的显示模式: 驱动记住的还是独显直出
            var dgpuModeKept = false;
            if (target == GpuMode.Eco)
            {
                if (panel == DisplayAdapterVendor.Nvidia && !dryRun && route != PanelRoute.None)
                {
                    // 独显被移除的那一刻, NVIDIA 驱动记下当时的显示模式, 接回后约半分钟恢复它:
                    // 内屏还由独显输出时先把显示模式切回核显, 并等驱动记完, 否则独显接回后内屏又会回到独显
                    var switched = await SwitchDisplayModeAsync(NvidiaDisplayMode.Optimus, DisplayAdapterVendor.Intel).ConfigureAwait(false);
                    var settled = await WaitForDriverAsync().ConfigureAwait(false);
                    dgpuModeKept = !switched || !settled;
                }
                failed |= !await EjectAsync(snapshot, dryRun).ConfigureAwait(false);
            }
            else
            {
                // 回到混合: 让 NVIDIA 驱动把内屏的显示输出切回核显, 独显不用离开系统, 正在使用它的程序不受影响
                var switchedBack = target == GpuMode.Hybrid && panel == DisplayAdapterVendor.Nvidia && route != PanelRoute.None && !dryRun
                    && await SwitchDisplayModeAsync(NvidiaDisplayMode.Optimus, DisplayAdapterVendor.Intel).ConfigureAwait(false);
                // 驱动接口与 NVIDIA App 都没有, 或它们没有切成功时, 内屏的显示输出离开独显的唯一途径是独显被移除: 先弹出、再接回
                var viaEject = target == GpuMode.Hybrid && panel == DisplayAdapterVendor.Nvidia && !switchedBack;
                if (viaEject)
                {
                    if (!dryRun && !await WaitForDriverAsync().ConfigureAwait(false))
                        Report("独显接回后内屏可能回到独显, 到时再点一次「混合」");
                    failed |= !await EjectAsync(snapshot, dryRun).ConfigureAwait(false);
                }
                if (!failed && (viaEject || !IsOn(snapshot.Dgpu)))
                {
                    Report("正在给独显上电并接入…");
                    if (!dryRun)
                        await WaitAfterEjectAsync().ConfigureAwait(false);
                    failed |= !await InsertAsync(dryRun).ConfigureAwait(false);
                    // 独显刚接入的几秒内, 驱动的设置接口还没就绪
                    if (!failed && !dryRun && route == PanelRoute.Driver)
                    {
                        Report("独显已接入, 等 NVIDIA 驱动就绪…");
                        failed |= !await WaitUntilAsync(NvCpl.IsReady, DriverReadyTimeout, "等待 NVIDIA 驱动的设置接口就绪").ConfigureAwait(false);
                    }
                    // 独显经热插入回到系统后, NVIDIA 驱动先处于“自动”显示模式, 约半分钟后恢复它记住的模式;
                    // 回到混合时明确把它设为 Optimus
                    if (!failed && !dryRun && target == GpuMode.Hybrid && route == PanelRoute.Driver)
                    {
                        Report("把 NVIDIA 驱动的显示模式明确设为 Optimus…");
                        failed |= !await SwitchDisplayModeAsync(NvidiaDisplayMode.Optimus, DisplayAdapterVendor.Intel).ConfigureAwait(false);
                    }
                }
                if (!failed && plan.NeedsDriver && !dryRun)
                {
                    var entered = route != PanelRoute.None
                        && await SwitchDisplayModeAsync(NvidiaDisplayMode.NvidiaGpu, DisplayAdapterVendor.Nvidia).ConfigureAwait(false);
                    // 独显一直在位而驱动对请求没有反应: 它记下的走线还停在独显上, 重发请求没有用, 要经独显重新接入来纠正
                    if (!entered && _driverIgnored && _blocked is null && route == PanelRoute.Driver && IsOn(snapshot.Dgpu))
                    {
                        Report("驱动没有执行这次切换: 它记下的走线还停在独显上。让独显离开系统几秒再接回…");
                        if (await ReinsertDgpuAsync(snapshot).ConfigureAwait(false))
                            entered = await SwitchDisplayModeAsync(NvidiaDisplayMode.NvidiaGpu, DisplayAdapterVendor.Nvidia).ConfigureAwait(false);
                    }
                    if (entered)
                    {
                        if (target == GpuMode.DgpuDirect)
                            _directEnteredTicks = DateTime.UtcNow.Ticks;
                        Report($"已切换到 {plan.TargetName}");
                        return GpuSwitchOutcome.Done;
                    }
                    if (_blocked is not null)
                        return Fail($"没有切到{plan.TargetName}, 现在是混合模式。{_blocked}", GpuSwitchOutcome.Partial);
                    return Fail(route switch
                    {
                        PanelRoute.Driver => $"独显已在位, 但驱动没有把内屏的显示输出切到独显。点「集显」, 等独显弹出后再点「独显直出」; 仍不行时重启电脑",
                        PanelRoute.App => $"独显已在位, 但内屏的显示输出没有切到独显。请手动打开 NVIDIA App → 系统 → 显示器模式, 选“{NvidiaApp.Label(NvidiaDisplayMode.NvidiaGpu)}”; 切换后这里会自动显示为独显直出",
                        _ => $"独显已在位, 但内屏的显示输出只能由 NVIDIA 驱动切换。安装 NVIDIA App 后, 到它的“系统 → 显示器模式”里选“{NvidiaApp.Label(NvidiaDisplayMode.NvidiaGpu)}”",
                    }, GpuSwitchOutcome.Partial);
                }
            }

            if (failed)
            {
                if (dryRun)
                {
                    Report("演练完成, 以上为切换时将执行的动作");
                    return GpuSwitchOutcome.DryRun;
                }
                return Fail((_blocked ?? _lastNote) is { } note ? $"切换没有完成: {note}" : "切换没有完成, 请查看日志", GpuSwitchOutcome.Failed);
            }
            if (dgpuModeKept)
                return Fail($"已切到{plan.TargetName}, 但内屏的显示输出没有先切回核显。{_blocked ?? "NVIDIA 驱动没有及时记下新的显示模式"}; 驱动记住的还是独显直出, 独显接回后约半分钟内屏会自己切到独显, 想留在混合就到时再点一次「混合」", GpuSwitchOutcome.Partial);
            Report(dryRun ? $"演练完成, 以上为切换到 {plan.TargetName} 时将执行的动作" : $"已切换到 {plan.TargetName}");
            // 独显没有离开系统就切了回来, 驱动要再过一会儿才能接受下一次切到独显的请求
            if (!dryRun && target == GpuMode.Hybrid && panel == DisplayAdapterVendor.Nvidia && RecentlyEnteredDirect())
                Report("切到独显直出后不到一分钟就切回了混合: 驱动这时会记错走线, 接下来点「独显直出」时会让独显离开系统几秒再接回");
            return dryRun ? GpuSwitchOutcome.DryRun : GpuSwitchOutcome.Done;
        }
        finally
        {
            _switchingTo = -1;
            _switchLock.Release();
        }
    }

    private bool RecentlyEnteredDirect() =>
        _directEnteredTicks != 0 && DateTime.UtcNow - new DateTime(_directEnteredTicks, DateTimeKind.Utc) < DirectSettleTime;

    /// <summary>
    /// 弹出独显。内屏还由独显输出时直接弹出: 固件只做 PCIe 的移除, 内屏的显示输出在移除过程中由 Windows 交还给核显。
    /// 调用方先让驱动把显示模式切回核显, 因为驱动记住的是独显被移除那一刻的模式。
    /// </summary>
    private async Task<bool> EjectAsync(HardwareSnapshot snapshot, bool dryRun)
    {
        if (!Bios.SetDgpuPower(false).Ok)
            return false;
        if (dryRun)
            return true;
        if (!await WaitUntilAsync(() => Bios.ReadDgpuState() == DgpuState.Off, EjectTimeout, $"等待独显弹出({EjectTimeout.TotalSeconds:F0} 秒)").ConfigureAwait(false))
            return false;
        _ejectedTicks = DateTime.UtcNow.Ticks;
        return snapshot.InternalPanelVendor != DisplayAdapterVendor.Nvidia
            || await WaitUntilAsync(() => Display.InternalPanelVendor() == DisplayAdapterVendor.Intel, PanelTimeout, "等待内屏显示输出交还给核显").ConfigureAwait(false);
    }

    private async Task<bool> InsertAsync(bool dryRun)
    {
        if (!Bios.SetDgpuPower(true).Ok)
            return false;
        return dryRun || await WaitUntilAsync(() => IsOn(Bios.ReadDgpuState()), InsertTimeout, $"等待独显接入({InsertTimeout.TotalSeconds:F0} 秒)").ConfigureAwait(false);
    }

    /// <summary>
    /// 切换内屏的显示输出: 优先让 NVIDIA 驱动直接切换, 没有驱动接口时操作 NVIDIA App 的界面。
    /// 返回时内屏的显示输出已经变到 panelVendor。走驱动接口时不等那次调用返回, 它留在 _driverCall 里;
    /// 要弹出独显之前必须先等它, 见 WaitForDriverAsync。
    /// </summary>
    private async Task<bool> SwitchDisplayModeAsync(NvidiaDisplayMode mode, DisplayAdapterVendor panelVendor)
    {
        _driverIgnored = false;
        var route = PanelSwitchRoute();
        if (route == PanelRoute.None)
            return false;
        try
        {
            if (route == PanelRoute.App)
            {
                // NVIDIA App 的窗口保持到内屏切换完成: 驱动切换显示模式的中途关掉它, 切换不会进行
                await Task.Run(() => NvidiaApp.SetDisplayMode(mode, () => Display.InternalPanelVendor() == panelVendor, DisplayModeTimeout,
                    text => Report(text))).ConfigureAwait(false);
                return true;
            }

            Report("正在让 NVIDIA 驱动切换内屏的显示输出…");
            var call = Task.Run(() => NvCpl.SetDisplayMode(mode));
            var queued = _driverCall is { } earlier ? earlier.ContinueWith(_ => { }, TaskScheduler.Default) : Task.CompletedTask;
            _driverCall = call;
            // 驱动把新请求排在前面请求的收尾之后处理, 在那之前显示配置反映的是前面请求的结果
            if (await Task.WhenAny(queued, Task.Delay(DriverSettleTimeout)).ConfigureAwait(false) != queued)
            {
                Report($"驱动 {DriverSettleTimeout.TotalSeconds:F0} 秒内没有处理完前面的切换请求, 等它结束后再点一次本模式");
                return false;
            }
            // 驱动的接口要等它收尾结束才返回, 比走线的变化晚 8~15 秒; 走线是否已切换看显示配置
            var deadline = DateTime.UtcNow + DisplayModeTimeout;
            while (DateTime.UtcNow < deadline && !call.IsCompleted)
            {
                if (PanelIs(panelVendor))
                    return true;
                await Task.Delay(200).ConfigureAwait(false);
            }
            // 内屏没有按时换边时驱动的接口也会迟迟不返回 (见过超过 4 分钟): 再等一段就放手, 这次调用留在 _driverCall 里
            if (!call.IsCompleted && await Task.WhenAny(call, Task.Delay(DriverSettleTimeout)).ConfigureAwait(false) != call)
            {
                _driverAbandoned = call;
                Report($"驱动 {DisplayModeTimeout.TotalSeconds + DriverSettleTimeout.TotalSeconds:F0} 秒内没有完成切换内屏的显示输出, 不再等它");
                return false;
            }
            try
            {
                await call.ConfigureAwait(false);
            }
            catch (DisplayModeBlockedException e)
            {
                if (_driverCall == call)
                    _driverCall = null;
                // 原因由调用方连同现状与下一步一起报告
                _blocked = e.Message;
                return false;
            }
            catch (Exception e)
            {
                if (_driverCall == call)
                    _driverCall = null;
                Report($"驱动没有切换内屏的显示输出: {e.Message}");
                return false;
            }
            // 驱动返回时显示配置可能还没跟上
            if (await WaitUntilAsync(() => Display.InternalPanelVendor() == panelVendor, TimeSpan.FromSeconds(3), "等待内屏显示输出切换").ConfigureAwait(false))
                return true;
            _driverIgnored = true;
            return false;
        }
        catch (Exception e)
        {
            Report($"切换内屏的显示输出没有完成: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// NVIDIA 驱动在切到独显直出后约一分钟内又切回混合时, 有一段收尾做不完: 它记下的走线还停在独显上,
    /// 把内屏切到独显的请求在它看来是“没有变化”, 不会执行。这个状态下要让驱动重建它对显示连接的认识,
    /// 独显离开系统再接回就会重建。内屏此时在核显上, 显示不受影响; 正在使用独显的程序会中断几秒。
    /// </summary>
    private async Task<bool> ReinsertDgpuAsync(HardwareSnapshot snapshot)
    {
        if (!await WaitForDriverAsync().ConfigureAwait(false) || !await EjectAsync(snapshot, dryRun: false).ConfigureAwait(false))
            return false;
        await WaitAfterEjectAsync().ConfigureAwait(false);
        if (!await InsertAsync(dryRun: false).ConfigureAwait(false))
            return false;
        Report("独显已重新接入, 等 NVIDIA 驱动就绪…");
        return await WaitUntilAsync(NvCpl.IsReady, ReinsertReadyTimeout, "等待 NVIDIA 驱动的设置接口就绪").ConfigureAwait(false);
    }

    /// <summary>
    /// 本进程刚弹出过独显时, 等到弹出后满 EjectSettleTime 再上电。NVIDIA 的用户体验驱动服务在独显移除两三秒后才停,
    /// 停到一半时独显就回来, 它要半分钟左右才重新就绪。独显早已不在位的场合不等待。
    /// 不用驱动的接口去问这个服务停了没有: 服务停着时那一次查询要阻塞 5 秒, 查询之后上电的固件调用也要慢十来秒。
    /// </summary>
    private async Task WaitAfterEjectAsync()
    {
        if (_ejectedTicks == 0)
            return;
        var left = new DateTime(_ejectedTicks, DateTimeKind.Utc) + EjectSettleTime - DateTime.UtcNow;
        if (left > TimeSpan.Zero)
            await Task.Delay(left).ConfigureAwait(false);
        _ejectedTicks = 0;
    }

    private static bool PanelIs(DisplayAdapterVendor vendor)
    {
        try
        {
            return Display.InternalPanelVendor() == vendor;
        }
        catch (Exception)
        {
            // 显示配置变化的途中查询会短暂失败
            return false;
        }
    }

    /// <summary>
    /// 等最近一次切换走线的驱动调用返回。驱动要到收尾结束才记住新的显示模式, 这之前弹出独显的话,
    /// 独显接回后内屏会回到旧的走线。返回 false 表示没等到或驱动报了错, 调用方照常继续并说明后果。
    /// </summary>
    private async Task<bool> WaitForDriverAsync()
    {
        if (_driverCall is not { } call)
            return true;
        _driverCall = null;
        if (call == _driverAbandoned)
        {
            Report("驱动上一次切换内屏显示输出的调用还没有返回");
            return false;
        }
        if (await Task.WhenAny(call, Task.Delay(DriverSettleTimeout)).ConfigureAwait(false) != call)
        {
            // 这次调用没有人等了: 记为已放弃, 下一次切换见到它还在运行就不并发地发新请求
            _driverAbandoned = call;
            Report($"驱动结束上一次切换的收尾超过了 {DriverSettleTimeout.TotalSeconds:F0} 秒");
            return false;
        }
        try
        {
            await call.ConfigureAwait(false);
            return true;
        }
        catch (Exception e)
        {
            Report($"上一次切换: {e.Message}");
            return false;
        }
    }

    private enum PanelRoute { None, Driver, App }

    /// <summary>内屏走线的切换途径: 驱动接口优先, 没有时操作 NVIDIA App 的界面。</summary>
    private static PanelRoute PanelSwitchRoute() => NvCpl.IsPresent
        ? PanelRoute.Driver
        : NvidiaApp.IsInstalled() ? PanelRoute.App : PanelRoute.None;

    /// <summary>每 500 ms 检查一次直到条件成立。检查抛出异常时视为尚未完成: 显示配置变化的途中查询会短暂失败。</summary>
    private async Task<bool> WaitUntilAsync(Func<bool> done, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (done())
                    return true;
            }
            catch (Exception)
            {
            }
            await Task.Delay(500).ConfigureAwait(false);
        }
        Report($"{what}超时, 可以重新点一次本模式");
        return false;
    }
}
