using HHelper.Config;
using HHelper.Core;

namespace HHelper.Modes;

/// <summary>
/// 一次档位应用的结果。Partial: 固件的性能模式没有切换 (电池供电、适配器功率不足或固件没有响应), 原因在 FirmwareNote, 其余设置已按该档应用;
/// Failed: 有写操作步骤被拒绝, 在 FailedSteps 里; Skipped: 距上一次下发不到 1 秒, 没有执行任何操作。
/// </summary>
internal sealed record ApplyResult(Outcome Outcome, string? FirmwareNote = null, IReadOnlyList<string>? FailedSteps = null);

/// <summary>性能档位的应用: 固件性能模式、Windows 电源设置、独显频率与功耗墙、风扇表, 逐项执行并汇总结果。</summary>
internal sealed class ModeController
{
    /// <summary>荣耀电脑管家判定 HUNTER 模式可用所用的适配器功率门槛(W): 达到它, 或恰好为 94 W 时可用, 读不到功率时也放行。</summary>
    public const int HunterMinAcWatts = 135;

    private const int HunterAcWattsException = 94;

    /// <summary>固件对模式切换的处理是异步的, 等待开关与档位寄存器两者一致的上限。</summary>
    private const int SwitchTimeoutMs = 6000;

    /// <summary>手动风扇档位的检查间隔, 与监控读回风扇表号的间隔相同。</summary>
    private const int FanCheckSeconds = 5;

    /// <summary>EC 选中的表与手动档位不一致时的补发次数上限; 用完之后仍不一致, 视为有别的程序在改这张表。</summary>
    private const int MaxFanRetries = 3;

    /// <summary>等别的程序切换活动电源方案, 从发出固件模式切换请求算起的最长时间。</summary>
    private const int SchemeFollowMs = 3000;

    /// <summary>活动电源方案变化之后, 留给别的程序写入它自己那套处理器设置的余量。</summary>
    private const int SchemeSettleMs = 700;

    private const int SchemePollMs = 150;

    private readonly HardwareMonitor _monitor;
    private readonly AppConfig _config;

    /// <summary>这个后端在进程退出后还要不要记得这次的选择: 面板与托盘是, 命令行与自检不是。</summary>
    private readonly bool _resident;

    /// <summary>荣耀电脑管家的性能进程是否在运行。只有它会跟着固件模式切换活动电源方案。</summary>
    private readonly Func<bool> _managerRunning;
    private DateTime _lastApply = DateTime.MinValue;
    private readonly SemaphoreSlim _applyLock = new(1, 1);

    /// <summary>最近一次真实下发的档位里的处理器设置。交还给固件管理后它们仍要留在活动的电源方案上。</summary>
    private ProcessorSettings? _lastWindows;

    /// <summary>手动风扇档位的表已经下发、还没有交还给固件; 离开 HUNTER 模式时据此恢复默认表。演练不改变它。</summary>
    private bool _customFanActive;
    private int _fanRetries;
    private bool _fanGaveUp;
    private FirmwareMode? _fanModeSeen;
    private DateTime _lastFanCheck = DateTime.MinValue;
    private FanLevel? _dryRunFan;

    public event Action<string>? Notice;

    public PerformanceTier? CurrentTier { get; private set; }

    /// <summary>已交还给固件管理: 此后硬件的状态不属于任何档位, 直到再次下发档位。演练不改变它。</summary>
    private bool _handedOver;

    /// <summary>
    /// H-Helper 最近一次切换成功的固件性能模式。固件读回的值与它不同, 说明是 Fn+P 或别的程序切换的。
    /// 程序启动后、第一次切换成功之前为 null。
    /// </summary>
    public FirmwareMode? RequestedFirmware { get; private set; }

    /// <summary>正在应用或恢复档位。这段时间里固件读回的值可能在切换途中, 不能当作外部切换的依据。</summary>
    public bool Busy => _applyLock.CurrentCount == 0;

    /// <summary>
    /// 手动选择的风扇档位, null 表示不手动指定。真实执行下就是配置里的值;
    /// 演练模式下是演练中选的档位, 只保存在内存里。
    /// </summary>
    public FanLevel? CustomFan => ActionGate.DryRun ? _dryRunFan : _config.CustomFan;

    public ModeController(HardwareMonitor monitor, AppConfig config, bool resident, Func<bool> managerRunning)
    {
        _monitor = monitor;
        _config = config;
        _resident = resident;
        _managerRunning = managerRunning;
        monitor.Updated += WatchCustomFan;
    }

    /// <summary>某档位的生效配置: 默认值叠加用户的覆盖项。</summary>
    public TierProfile Resolve(PerformanceTier tier) =>
        PerformanceModes.Default(tier).WithOverrides(_config.TierOverrides.GetValueOrDefault(tier));

    /// <summary>
    /// 按硬件当前的状态识别档位, 用来选中面板与托盘菜单里的档位: 取固件性能模式相同的档位里处理器电源设置最接近的一个。
    /// 静音与均衡的固件模式相同, 只能靠处理器电源设置区分, 两档都对不上时不属于任何档位。
    /// 交还给固件管理之后的状态也不算: 那时固件是智能模式, 处理器电源设置仍是最后下发的档位留下的值。
    /// </summary>
    public PerformanceTier? Detect(HardwareSnapshot snapshot)
    {
        if (snapshot.PerformanceMode is not { } firmware || _handedOver)
            return null;
        var same = PerformanceModes.Defaults.Select(p => Resolve(p.Tier)).Where(p => p.Firmware == firmware).ToList();
        return same.Count == 0 ? null : ClosestTier(same, snapshot.Battery is { OnAc: false });
    }

    /// <summary>电源设置离档位的取值超过这一比例(相对该项的取值范围)时, 不认为电脑处于该档。</summary>
    private const double TierTolerance = 0.2;

    private static PerformanceTier? ClosestTier(List<TierProfile> same, bool onBattery)
    {
        if (same.Count == 1)
            return same[0].Tier;
        var worst = new double[same.Count];
        var settings = same.Select(profile => PowerSettings.ToDictionary(profile.Windows)).ToList();
        try
        {
            foreach (var def in PowerSettings.All)
            {
                var wanted = settings.Select(values => values[def.Key]).ToList();
                // 各档取值相同的设置区分不了档位, 不参与比较
                if (wanted.Skip(1).All(value => value == wanted[0]))
                    continue;
                var current = PowerSettings.Read(def);
                var value = onBattery ? current.Dc : current.Ac;
                for (var i = 0; i < same.Count; i++)
                {
                    if (wanted[i] is { } target)
                        worst[i] = Math.Max(worst[i], Math.Abs((long)value - target) / (double)(def.Max - def.Min));
                }
            }
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        var best = Array.IndexOf(worst, worst.Min());
        return worst[best] <= TierTolerance ? same[best].Tier : null;
    }

    public async Task<ApplyResult> ApplyAsync(PerformanceTier tier, TierProfile? profile = null, BatteryState? battery = null)
    {
        profile ??= Resolve(tier);
        await _applyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var dryRun = ActionGate.DryRun;
            // 真实执行时限制下发频率, 避免连点造成硬件侧的状态抖动
            if (!dryRun && (DateTime.UtcNow - _lastApply).TotalMilliseconds < 1000)
                return new ApplyResult(Outcome.Skipped);
            if (!dryRun)
                _lastApply = DateTime.UtcNow;

            // 1) 固件的性能模式
            var firmwareBefore = ReadFirmwareMode();
            var firmwareAskedAt = DateTime.UtcNow;
            var firmwareNote = profile.Firmware == FirmwareMode.None ? null : await SwitchFirmwareAsync(profile.Firmware, battery, dryRun).ConfigureAwait(false);

            var failures = new List<string>();

            // 2) Windows: 电源滑块与处理器设置
            PowerOverlay? wantedOverlay = null;
            if (profile.Overlay is { } overlay)
            {
                if (!PowerSettings.SetOverlay(overlay).Ok)
                    failures.Add("电源滑块");
                wantedOverlay = overlay;
            }
            if (profile.Windows is not null)
            {
                // 读不到电源方案时处理器设置一项都没写; 原因进日志, 后面的独显与风扇表照常下发
                try
                {
                    failures.AddRange(PowerSettings.Apply(profile.Windows).Where(s => !s.Ok).Select(s => s.Title));
                }
                catch (InvalidOperationException e)
                {
                    failures.Add("处理器电源设置");
                    Notice?.Invoke($"处理器电源设置没有写入: {e.Message}");
                }
            }
            // 滑块放在最后核对: 处理器设置写完要重新应用电源方案, 这之后读到的才是最终留下的位置
            if (wantedOverlay is { } wanted && !dryRun)
            {
                if (!PowerSettings.StaysAt(wanted))
                    Notice?.Invoke($"电源滑块没有生效: 本档要的是“{PowerSettings.OverlayName(wanted)}”, 读回的不是它; 通常是别的程序在改电源滑块(例如荣耀电脑管家的性能进程)");
                else if (PowerSettings.GetEffectiveOverlay() is { } effective && effective != wanted)
                    Notice?.Invoke($"电源滑块已在“{PowerSettings.OverlayName(wanted)}”, 但系统报告的生效位置是“{PowerSettings.OverlayName(effective)}”; 处理器电源设置不受影响");
            }
            // 固件模式刚切换过、管家的性能进程在运行时, 它随后会换掉活动电源方案: 等它换完再往下走
            if (!dryRun && firmwareNote is null && firmwareBefore is { } before && before != profile.Firmware
                && profile.Firmware != FirmwareMode.None && profile.Windows is { } windows && _managerRunning())
                await FollowSchemeChangeAsync(windows, firmwareAskedAt, failures).ConfigureAwait(false);

            // 3) 独显频率与功耗墙
            if (_monitor.Nvidia is { } nvidia)
            {
                if (profile.GpuClockMaxMhz is { } maxMhz)
                {
                    if (!nvidia.SetLockedClocks(maxMhz).Ok)
                        failures.Add("4060 频率上限");
                }
                else if (nvidia.IsClockLocked && !nvidia.ResetLockedClocks().Ok)
                    failures.Add("解除 4060 频率锁定");
                if (profile.GpuPowerLimitWatts is { } watts)
                {
                    if (nvidia.PowerLimitAdjustable)
                    {
                        if (!nvidia.SetPowerLimit(watts).Ok)
                            failures.Add("4060 功耗墙");
                    }
                    else
                        Notice?.Invoke($"本机显卡的功耗墙({nvidia.EnforcedLimitWatts:F0} W)由整机电源管理分配, 档位中的功耗墙 {watts} W 不生效");
                }
            }
            else if (profile.GpuClockMaxMhz is not null || profile.GpuPowerLimitWatts is not null)
                Notice?.Invoke("独显不在位, 频率上限与功耗墙在它重新在位后下发");

            // 4) 风扇曲线表。固件处于 HUNTER 模式时手动选的风扇档位优先于档位里的表;
            //    其它模式下手动档位不下发, 之前下发过的在这里交还给默认表
            // 档位要切到 HUNTER 且没有被供电条件拦下时, 固件就处于 HUNTER: 演练不改固件模式, 也按这个结论演练后面的风扇步骤
            var hunter = profile.Firmware == FirmwareMode.Hunter && firmwareNote is null || ReadFirmwareMode() == FirmwareMode.Hunter;
            if (hunter && CustomFan is { } custom)
            {
                ResetFanTracking();
                failures.AddRange(WriteCustomFan(custom, Bios.AcWatts()));
            }
            else
            {
                if (CustomFan is not null && profile.Firmware == FirmwareMode.Hunter)
                    Notice?.Invoke("固件不在 HUNTER 模式, 自定义风扇档位没有下发; 进入 HUNTER 模式后生效");
                if (profile.FanTable is { } table)
                {
                    if (!Bios.SetFanTable(table).Ok)
                        failures.Add("智能风扇表");
                    // 写成功了, 档位自己的表才替换掉手动档位的表; 写失败时 EC 里仍是手动档的表, 以后离开 HUNTER 模式要交还
                    else if (!dryRun)
                        _customFanActive = false;
                }
                else
                {
                    failures.AddRange(WriteCustomFan(null, Bios.AcWatts()));
                }
            }

            // 演练不改写“上次使用的档位”: 开启了启动恢复时, 演练中随手点的档位会在下次启动时被真实下发
            if (!dryRun)
            {
                CurrentTier = tier;
                _handedOver = false;
                _lastWindows = profile.Windows;
                _config.LastTier = tier;
                if (!_config.Save())
                    Notice?.Invoke($"档位已下发, 但没有保存到配置文件: {_config.SaveError}");
            }
            var outcome = dryRun ? Outcome.DryRun : failures.Count > 0 ? Outcome.Failed : firmwareNote is null ? Outcome.Done : Outcome.Partial;
            return new ApplyResult(outcome, firmwareNote, failures);
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>只切换固件的性能模式, 不动 Windows 电源设置、独显与风扇。返回 null 表示已处于目标模式, 否则返回没有切换的原因。</summary>
    public async Task<string?> SetFirmwareAsync(FirmwareMode target, BatteryState? battery = null)
    {
        await _applyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return await SwitchFirmwareAsync(target, battery, ActionGate.DryRun).ConfigureAwait(false);
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>
    /// 选择手动风扇档位; 传 null 表示不手动指定。固件处于 HUNTER 模式时立即下发,
    /// 其它模式下只记住这个选择, 等进入 HUNTER 模式后下发。
    /// </summary>
    public async Task<ApplyResult> SetCustomFanAsync(FanLevel? level)
    {
        await _applyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var dryRun = ActionGate.DryRun;
            if (dryRun)
                _dryRunFan = level;
            else
            {
                _config.CustomFan = level;
                if (!_config.Save())
                    Notice?.Invoke($"自定义风扇档位已生效, 但没有保存到配置文件: {_config.SaveError}");
            }
            ResetFanTracking();
            var failures = new List<string>();
            string? note = null;
            var watts = Bios.AcWatts();
            if (ReadFirmwareMode() == FirmwareMode.Hunter)
                failures.AddRange(WriteCustomFan(level, watts));
                else if (level is null)
                    failures.AddRange(WriteCustomFan(null, watts));
                else
                    note = _resident
                        ? "固件不在 HUNTER 模式, 已记住这个选择, 进入 HUNTER 模式后下发"
                        : "固件不在 HUNTER 模式, 这次没有下发; 这个选择不写入配置, 要保留请在面板上选";
            var outcome = dryRun ? Outcome.DryRun : failures.Count > 0 ? Outcome.Failed : Outcome.Done;
            return new ApplyResult(outcome, note, failures);
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>
    /// 写入手动风扇档位的表; level 为 null 表示交还给固件的默认表, 没下发过手动档位时不动 EC。
    /// watts 是读到的适配器功率, 用来折算档位。返回没有成功的步骤名。
    /// </summary>
    private List<string> WriteCustomFan(FanLevel? level, int? watts)
    {
        var failures = new List<string>();
        if (level is not { } requested)
        {
            if (!_customFanActive)
                return failures;
            // EC 自己已经回到默认表时不必再写
            if (Bios.ReadFanTable() != FanLevels.DefaultTable && !Bios.SetFanTable(FanLevels.DefaultTable).Ok)
                failures.Add("自定义风扇");
            else if (!ActionGate.DryRun)
                _customFanActive = false;
            return failures;
        }
        var effective = requested.ForAdapter(watts);
        if (effective != requested)
            Notice?.Invoke($"适配器功率 {watts} W: 自定义风扇{requested.Name()}按{effective.Name()}下发, 与荣耀电脑管家相同");
        if (!Bios.SetFanTable(effective.Table()).Ok)
            failures.Add("自定义风扇");
        else if (!ActionGate.DryRun)
            _customFanActive = true;
        return failures;
    }

    private void ResetFanTracking()
    {
        _fanRetries = 0;
        _fanGaveUp = false;
    }

    /// <summary>
    /// 保持手动风扇档位: 固件处于 HUNTER 模式而 EC 选中的不是该档的表时重新下发, 离开 HUNTER 模式时把表交还给默认。
    /// 切换模式与睡眠唤醒后 EC 会回到自己的表, 荣耀电脑管家也是在每次档位事件之后补发一次。
    /// </summary>
    private void WatchCustomFan(HardwareSnapshot snapshot)
    {
        if (ActionGate.DryRun || snapshot.PerformanceMode is null || snapshot.FanTable is null)
            return;
        _ = KeepCustomFanAsync();
    }

    private async Task KeepCustomFanAsync()
    {
        await _applyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // 表号随慢轮询更新, 快照每秒到一次, 按读回的间隔检查
            if (ActionGate.DryRun || (DateTime.UtcNow - _lastFanCheck).TotalSeconds < FanCheckSeconds)
                return;
            _lastFanCheck = DateTime.UtcNow;
            var mode = ReadFirmwareMode();
            if (mode != _fanModeSeen)
            {
                _fanModeSeen = mode;
                ResetFanTracking();
            }
            if (mode == FirmwareMode.Hunter)
            {
                if (CustomFan is not { } level)
                    return;
                var watts = Bios.AcWatts();
                var target = level.ForAdapter(watts).Table();
                // 读不到表号时无从判断是否一致
                if (Bios.ReadFanTable() is not { } actual)
                    return;
                if (actual == target)
                {
                    _customFanActive = true;
                    ResetFanTracking();
                    return;
                }
                if (_fanRetries >= MaxFanRetries)
                {
                    if (_fanGaveUp)
                        return;
                    _fanGaveUp = true;
                    Notice?.Invoke($"自定义风扇{level.Name()}下发后, EC 选中的风扇表仍是 0x{actual:X2} 而不是 0x{target:X2}, 已停止补发; 通常是别的程序在改这张表");
                    return;
                }
                _fanRetries++;
                if (WriteCustomFan(level, watts).Count == 0)
                    Notice?.Invoke($"EC 选中的风扇表是 0x{actual:X2}, 已重新下发自定义风扇{level.Name()} (0x{target:X2})");
            }
            else if (_customFanActive && _fanRetries < MaxFanRetries)
            {
                _fanRetries++;
                if (WriteCustomFan(null, null).Count > 0)
                    Notice?.Invoke("已离开 HUNTER 模式, 但风扇表没有交还给固件的默认表; 详见日志");
            }
        }
        catch (Exception e)
        {
            // 这里没有人等待结果, 原因只能记进日志
            Notice?.Invoke($"自定义风扇: {e.Message}");
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>
    /// 把固件切到指定的性能模式, 与荣耀电脑管家、Fn+P 走同一个固件方法。
    /// EC 完成切换时发出档位事件: 档位寄存器、整机与显卡的功耗预算和原厂的屏幕提示都随这个事件变化。
    /// 返回 null 表示固件已处于目标模式, 否则返回没有切换的原因。
    /// </summary>
    private async Task<string?> SwitchFirmwareAsync(FirmwareMode target, BatteryState? battery, bool dryRun)
    {
        var current = ReadFirmwareMode();
        if (current is null)
        {
            Notice?.Invoke("读不到固件的性能模式, 跳过固件模式切换");
            return "读不到固件的性能模式";
        }
        // 固件已处于目标模式时不会再有档位事件, 也就不会有屏幕提示
        if (current == target)
        {
            if (!dryRun)
                RequestedFirmware = target;
            Notice?.Invoke($"固件性能模式 → {target.Name()}: 已处于该模式");
            return null;
        }
        // 智能与高能由 EC 校验供电条件, 只有 HUNTER 是 BIOS 直接写入功耗预算。判断只读供电状态, 演练时同样做
        if (target == FirmwareMode.Hunter && !HunterAllowed(battery ?? SafeBattery(), out var reason))
        {
            Notice?.Invoke($"{reason}, 未切换固件的性能模式; 处理器设置照常应用");
            return reason;
        }
        var request = Bios.SetFirmwareMode(target);
        if (!request.Ok)
        {
            Notice?.Invoke($"{request.Title}未生效: {request.Detail}");
            return "固件拒绝了模式切换的请求";
        }
        if (dryRun)
            return null;
        var done = await WaitForAsync(() => ReadFirmwareMode() == target && target.Followed(SafeOdv()), SwitchTimeoutMs).ConfigureAwait(false);
        if (done)
            RequestedFirmware = target;
        Notice?.Invoke(done
            ? $"固件性能模式 → {target.Name()}: 已切换"
            : $"固件性能模式 → {target.Name()}: 固件未在 {SwitchTimeoutMs / 1000} 秒内完成切换, 可以重新点一次本档位");
        return done ? null : "固件没有完成模式切换";
    }

    /// <summary>
    /// HUNTER 模式的功耗预算由 BIOS 直接写入, 不经过 EC 对适配器功率的校验。按荣耀电脑管家相同的规则先判断:
    /// 电池供电时不可用; 适配器功率达到 HunterMinAcWatts 时可用, 读不到功率时放行。
    /// 读不到供电状态时按电池供电处理, 宁可不切。
    /// </summary>
    private static bool HunterAllowed(BatteryState? battery, out string note)
    {
        note = string.Empty;
        if (battery is not { OnAc: true })
        {
            note = battery is null ? "读不到供电状态, 为避免在电池供电时进入 HUNTER 模式" : "电池供电时固件不进入 HUNTER 模式";
            return false;
        }
        var watts = Bios.AcWatts();
        if (watts is null or 0 || watts == HunterAcWattsException || watts >= HunterMinAcWatts)
            return true;
        note = $"适配器功率 {watts} W, 低于 HUNTER 模式要求的 {HunterMinAcWatts} W";
        return false;
    }

    private static BatteryState? SafeBattery()
    {
        try
        {
            return Battery.Read();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static byte[] SafeOdv()
    {
        try
        {
            return Bios.ReadAllOdv();
        }
        catch (Exception)
        {
            return new byte[9];
        }
    }

    private static FirmwareMode? ReadFirmwareMode()
    {
        try
        {
            return Bios.ReadFirmwareMode();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<bool> WaitForAsync(Func<bool> finished, int timeoutMilliseconds)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        while (!finished())
        {
            if (DateTime.UtcNow >= deadline)
                return false;
            await Task.Delay(250).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>
    /// 固件的性能模式切换后, 荣耀电脑管家的性能进程会把活动电源方案换成它为这个模式准备的方案, 再写入它自己的处理器设置:
    /// 写在原来那个方案上的值就此不生效。在这里等它换完, 把这组处理器设置重新写入活动的方案 (只写与目标不同的项)。
    /// 没有完成的步骤名加进 failures。
    /// </summary>
    private async Task FollowSchemeChangeAsync(ProcessorSettings windows, DateTime askedAt, List<string> failures)
    {
        var scheme = PowerSettings.ActiveScheme();
        // 管家换方案的时刻从固件切换请求算起; 固件自己切得慢时, 到这里可能已经过了那个时刻, 至少再看一小会儿
        var until = new[] { askedAt.AddMilliseconds(SchemeFollowMs), DateTime.UtcNow.AddMilliseconds(SchemeSettleMs) }.Max();
        var changedAt = DateTime.UtcNow.AddMilliseconds(-(SchemeSettleMs + 1000));
        var rewritten = false;
        var notWritten = new HashSet<string>();
        try
        {
            while (true)
            {
                await Task.Delay(SchemePollMs).ConfigureAwait(false);
                var now = DateTime.UtcNow;
                var current = PowerSettings.ActiveScheme();
                if (current != scheme)
                {
                    scheme = current;
                    changedAt = now;
                }
                // 方案刚换过时先等一等: 管家写入它的设置比换方案晚零点几秒
                if ((now - changedAt).TotalMilliseconds >= SchemeSettleMs)
                {
                    var wrote = false;
                    foreach (var step in PowerSettings.Apply(windows))
                    {
                        wrote |= step.Ok;
                        rewritten |= step.Ok;
                        if (!step.Ok)
                            notWritten.Add(step.Title);
                    }
                    if (wrote)
                        changedAt = now;
                        // 写入之后的一轮里各项都等于目标值: 管家的设置已经落在这次写入之前
                    else if (rewritten)
                        break;
                }
                if (now >= until)
                    break;
            }
            failures.AddRange(notWritten);
            if (rewritten)
                Notice?.Invoke($"活动电源方案被换成「{PowerSettings.SchemeName(scheme)}」, 处理器电源设置已按本档重新写入");
        }
        catch (InvalidOperationException e)
        {
            failures.Add("处理器电源设置");
            Notice?.Invoke($"处理器电源设置没有重新写入: {e.Message}");
        }
    }

    /// <summary>
    /// 交还给固件管理: 切到智能模式(功耗由固件按负载调度), 解除独显的频率锁定。
    /// 处理器电源设置、电源滑块与档位里的风扇表保持最后一次档位下发的值; 手动选的风扇档位交还给固件的默认表。
    /// </summary>
    public async Task<ApplyResult> RestoreAutomaticAsync()
    {
        await _applyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var dryRun = ActionGate.DryRun;
            var firmwareBefore = ReadFirmwareMode();
            var firmwareAskedAt = DateTime.UtcNow;
            var firmwareNote = await SwitchFirmwareAsync(FirmwareMode.Smart, null, dryRun).ConfigureAwait(false);
            var failures = new List<string>();
            if (_monitor.Nvidia is { } nvidia && nvidia.IsClockLocked && !nvidia.ResetLockedClocks().Ok)
                failures.Add("解除 4060 频率锁定");
            // 手动选的风扇档位只在 HUNTER 模式下使用, 回到智能模式时把表交还给固件
            if (!dryRun && firmwareNote is null)
                failures.AddRange(WriteCustomFan(null, null));
            // 从高能或 HUNTER 切回智能时管家同样会换方案: 交还之后处理器设置仍要留在活动的方案上
            if (!dryRun && firmwareNote is null && firmwareBefore is { } before && before != FirmwareMode.Smart && _managerRunning()
                && _lastWindows is { } windows)
                await FollowSchemeChangeAsync(windows, firmwareAskedAt, failures).ConfigureAwait(false);
            if (!dryRun)
            {
                CurrentTier = null;
                _handedOver = true;
                _config.LastTier = null;
                if (!_config.Save())
                    Notice?.Invoke($"已交还给固件管理, 但没有保存到配置文件: {_config.SaveError}");
            }
            var outcome = dryRun ? Outcome.DryRun : failures.Count > 0 ? Outcome.Failed : firmwareNote is null ? Outcome.Done : Outcome.Partial;
            return new ApplyResult(outcome, firmwareNote, failures);
        }
        finally
        {
            _applyLock.Release();
        }
    }
}
