namespace HHelper.Core;

/// <summary>一次硬件状态快照。取不到的项为 null, 界面据此显示 "--"。</summary>
public sealed record HardwareSnapshot(
    DateTime Time,
    bool BiosAvailable,
    string? BiosError,
    int? CpuTemperature,
    int? GpuTemperature,
    int? Fan0Rpm,
    int? Fan1Rpm,
    /// <summary>EC 当前选中的智能风扇曲线表号; 读不到时为 null。</summary>
    byte? FanTable,
    byte[] Odv,
    FirmwareMode? PerformanceMode,
    DgpuState Dgpu,
    int? GpuStaticMode,
    (int Start, int Stop)? Charge,
    int? AcWatts,
    BatteryState? Battery,
    NvGpuState? Nvidia,
    bool NvidiaLibraryLoaded,
    double? CpuPackageWatts,
    (uint Pl1, uint Pl2)? PowerLimits,
    PowerOverlay? Overlay,
    string? ActiveScheme,
    DisplayAdapterVendor? InternalPanelVendor,
    uint RefreshHz)
{
    /// <summary>固件当前的性能模式名称; 读不到时为 "--"。</summary>
    public string ModeText => PerformanceMode?.Name() ?? "--";

    /// <summary>独显的连接状态; 读不到时是“未知”。</summary>
    public string DgpuText => Dgpu switch
    {
        DgpuState.Off => "已弹出",
        DgpuState.On => "运行中",
        DgpuState.Ejecting => "弹出中",
        DgpuState.Inserting => "接入中",
        DgpuState.OnBusy => "在位",
        _ => "未知",
    };

    /// <summary>读不到独显时的原因, 按固件报告的连接状态区分。</summary>
    public string GpuMissingText => Dgpu switch
    {
        DgpuState.Ejecting => "弹出中",
        DgpuState.Inserting => "接入中",
        DgpuState.Off when BiosAvailable => "不在位 (已弹出)",
        _ when !BiosAvailable => "状态读不到",
        _ => NvidiaLibraryLoaded ? "重新连接中…" : "驱动库不可用",
    };

    /// <summary>内屏由哪块显卡输出: 核显、独显或未知。</summary>
    public string InternalPanelText => InternalPanelVendor switch
    {
        DisplayAdapterVendor.Intel => "核显",
        DisplayAdapterVendor.Nvidia => "独显",
        _ => "未知",
    };

    /// <summary>固件的模式开关与档位寄存器不一致: 模式切换由 EC 异步完成, 开关先变、档位寄存器随后才跟上。</summary>
    public bool ModeSwitching => PerformanceMode is { } mode && !mode.Followed(Odv);
}

/// <summary>
/// 后台轮询各项硬件状态并合并为快照。BIOS 方法在 ACPI 解释器里串行执行, 轮询全部放在一个顺序循环中,
/// 不与界面线程争用。
/// </summary>
public sealed class HardwareMonitor : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly NvmlLibrary? _nvml;
    private readonly CpuPowerMeter? _cpuMeter;
    private Task? _loop;
    private DateTime _lastSlowPoll = DateTime.MinValue;
    /// <summary>本次运行里读到过独显不在位、正在弹出或接入; 之后读它的读数之前要先让读数库重新准备好。</summary>
    private bool _gpuLeft;
    /// <summary>独显离开过之后, 读数库最近一次准备好的时刻; 还没准备好时为 null。</summary>
    private DateTime? _nvmlReadyAt;
    /// <summary>
    /// 读数库重新准备好之后, 再过这么多秒才读数: 准备好之后第 1 秒与第 3 秒的那次读数见过让进程直接结束
    /// (各两次, 托管代码接不住), 更晚的没有见过。
    /// </summary>
    private const int NvmlSettleSeconds = 5;
    /// <summary>在途的显示配置查询; 读到结果后清空。</summary>
    private Task<(DisplayAdapterVendor? Vendor, uint Refresh)>? _displayQuery;
    private int _biosFailures;
    private DateTime _biosRetryAt = DateTime.MinValue;
    private bool _disposed;

    public event Action<HardwareSnapshot>? Updated;

    public event Action<string>? Log;

    public bool IsElevated { get; }

    /// <summary>构造期间产生的诊断信息: 那时还没有订阅者, 界面建立后读出来记进日志。</summary>
    public IReadOnlyList<string> StartupNotes => _startupNotes;

    private readonly List<string> _startupNotes = new();

    public HardwareMonitor()
    {
        IsElevated = CpuPowerMeter.IsElevated;
        try
        {
            _nvml = NvmlLibrary.TryLoad();
            _nvml?.Note += RaiseLog;
        }
        catch (Exception e)
        {
            _startupNotes.Add($"NVML 加载失败: {e.Message}");
        }
        if (IsElevated)
        {
            _cpuMeter = CpuPowerMeter.TryOpen();
            if (_cpuMeter is null)
                _startupNotes.Add($"{CpuPowerMeter.OpenFailure}; CPU 封装功耗不可用");
            else if (CpuPowerMeter.LoadNote is { } loadNote)
                _startupNotes.Add(loadNote);
        }
    }

    public void Start()
    {
        _loop ??= Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        byte[] odv = new byte[9];
        FirmwareMode? performanceMode = null;
        var dgpu = DgpuState.Unknown;
        int? staticMode = null;
        (int, int)? charge = null;
        int? acWatts = null;
        byte? fanTable = null;
        PowerOverlay? overlay = null;
        string? scheme = null;
        DisplayAdapterVendor? panelVendor = null;
        uint refresh = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(_cancellation.Token).ConfigureAwait(false))
            {
                // 节流与等待都按 UTC 计时: 系统时间被校正时本地时钟会跳变, 按它算出的等待时间会跟着错
                var now = DateTime.UtcNow;
                var biosOk = BiosChannel.Available && (_biosFailures < 5 || now >= _biosRetryAt);
                int? cpuTemp = null, gpuTemp = null, fan0 = null, fan1 = null;
                // 读方法把异常都吞掉了, 通道级的原因只能从这里带出来
                string? biosError = BiosChannel.Available ? null : $"BIOS 方法通道暂不可用, 稍后自动重试: {BiosChannel.UnavailableReason}";
                if (biosOk)
                {
                    try
                    {
                        cpuTemp = Bios.Temperature(0);
                        gpuTemp = Bios.Temperature(1);
                        fan0 = Bios.Fan(0)?.Rpm;
                        fan1 = Bios.Fan(1)?.Rpm;
                        dgpu = Bios.ReadDgpuState();
                        performanceMode = Bios.ReadFirmwareMode();
                        _biosFailures = 0;
                    }
                    catch (Exception e)
                    {
                        _biosFailures++;
                        _biosRetryAt = now.AddSeconds(30);
                        biosError = e.Message;
                    }
                }
                else if (BiosChannel.Available)
                {
                    biosError = "BIOS 通道连续失败, 稍后重试";
                }

                var slowDue = (now - _lastSlowPoll).TotalSeconds >= 5;
                if (slowDue && biosOk && biosError is null)
                {
                    try
                    {
                        odv = Bios.ReadAllOdv();
                        staticMode = Bios.ReadGpuStaticMode();
                        charge = Bios.ChargeThresholds();
                        acWatts = Bios.AcWatts();
                        fanTable = Bios.ReadFanTable();
                    }
                    catch (Exception e)
                    {
                        biosError = e.Message;
                    }
                    _lastSlowPoll = now;
                }

                BatteryState? battery = null;
                try
                {
                    battery = Battery.Read();
                }
                catch (Exception e)
                {
                    RaiseLog($"电池状态读取失败: {e.Message}");
                }

                if (dgpu is DgpuState.Off or DgpuState.Ejecting or DgpuState.Inserting)
                {
                    _gpuLeft = true;
                    // 独显离开系统后它手里的设备句柄随之失效, 驱动也会丢弃本进程下发的频率锁定。
                    // 采样失败时库会自己失效; 独显不在位时不读数, 所以在这里做
                    _nvml?.Invalidate();
                }

                NvGpuState? nvidia = null;
                if (_nvml is { } library)
                {
                    if (!_gpuLeft)
                        library.TrySample(out nvidia);
                    else if (dgpu is DgpuState.On or DgpuState.OnBusy)
                    {
                        // 独显回到在位之后读数库还要一两秒才初始化得了: 没准备好时只做准备, 不读数。
                        // 每次失败都让库回到未初始化, 下一秒重来
                        if (!library.IsPrepared)
                        {
                            try
                            {
                                library.Prepare();
                                _nvmlReadyAt = now;
                            }
                            catch (Exception)
                            {
                                library.Invalidate();
                                _nvmlReadyAt = null;
                            }
                        }
                        // 从库准备好那一刻起等够了才读: 独显离开几秒再接回之后, 库刚就绪的头几秒里读数会让进程直接结束,
                        // 托管代码接不住这种结束。等多久只取决于库就绪了多久, 与独显接回多久无关
                        if (library.IsPrepared && _nvmlReadyAt is { } ready && (now - ready).TotalSeconds >= NvmlSettleSeconds)
                            library.TrySample(out nvidia);
                    }
                }

                double? cpuWatts = null;
                (uint, uint)? limits = null;
                if (_cpuMeter is not null)
                {
                    try
                    {
                        cpuWatts = _cpuMeter.ReadAverageWatts();
                        limits = _cpuMeter.ReadPowerLimits();
                    }
                    catch (Exception e)
                    {
                        RaiseLog($"CPU 功耗读取失败: {e.Message}");
                    }
                }

                if (slowDue)
                {
                    try
                    {
                        overlay = PowerSettings.GetOverlay();
                        scheme = PowerSettings.SchemeName(PowerSettings.ActiveScheme());
                    }
                    catch (Exception)
                    {
                        overlay = null;
                    }
                    // 查显示配置有时要等驱动切换内屏的走线或移除显卡结束才返回 (见过 160 秒), 所以放在线程池上, 同一时间最多一个在途,
                    // 采集循环不等它: 没有新的结果时沿用上一次的值。独显弹出或接入的途中不发起查询
                    if (_displayQuery is null && dgpu is not (DgpuState.Ejecting or DgpuState.Inserting))
                        _displayQuery = System.Threading.Tasks.Task.Run(() => (Display.InternalPanelVendor(), Display.CurrentRefreshRate()));
                }
                if (_displayQuery is { IsCompleted: true } done)
                {
                    try
                    {
                        var (vendor, rate) = done.Result;
                        panelVendor = vendor;
                        if (rate > 0)
                            refresh = rate;
                    }
                    catch (Exception)
                    {
                        panelVendor = null;
                    }
                    _displayQuery = null;
                }

                RaiseUpdated(new HardwareSnapshot(DateTime.Now, biosOk && biosError is null, biosError, cpuTemp, gpuTemp, fan0, fan1, fanTable, odv, performanceMode, dgpu,
                    staticMode, charge, acWatts, battery, nvidia, _nvml is not null, cpuWatts, limits, overlay, scheme, panelVendor, refresh));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public NvmlLibrary? Nvidia => _nvml;
    /// <summary>逐个调用订阅方: 订阅方抛出的异常不能传回采集循环, 循环一停就没有快照, 也没有日志。</summary>
    private void RaiseUpdated(HardwareSnapshot snapshot)
    {
        foreach (var handler in Updated?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try
            {
                ((Action<HardwareSnapshot>)handler)(snapshot);
            }
            catch (Exception e)
            {
                RaiseLog($"处理硬件快照时出错: {e.Message}");
            }
        }
    }

    private void RaiseLog(string text)
    {
        foreach (var handler in Log?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try
            {
                ((Action<string>)handler)(text);
            }
            catch (Exception)
            {
                // 日志的订阅方出错时没有别的地方可记
            }
        }
    }


    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _cancellation.Cancel();
        // 采集循环可能正停在一次慢的固件调用里: 等一小会儿, 等不到就不动它手里的驱动与库, 让它们随进程退出。
        // 超时后仍释放会让循环去调用已经卸载的库。
        var exited = false;
        try
        {
            exited = _loop?.Wait(TimeSpan.FromSeconds(1)) ?? true;
        }
        catch (AggregateException)
        {
            exited = true;
        }
        if (!exited)
            return;
        _cpuMeter?.Dispose();
        _nvml?.Dispose();
        _cancellation.Dispose();
    }
}
