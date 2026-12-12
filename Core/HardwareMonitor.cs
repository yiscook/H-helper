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

        public string DgpuText => Dgpu switch
        {
            DgpuState.Off => "已弹出",
            DgpuState.On => "运行中",
            DgpuState.Ejecting => "弹出中",
            DgpuState.Inserting => "接入中",
            DgpuState.OnBusy => "在位",
            _ => "未知",
        };

    /// <summary>固件的模式开关与档位寄存器不一致: 模式切换由 EC 异步完成, 开关先变、档位寄存器随后才跟上。</summary>
    public bool ModeSwitching => PerformanceMode is { } mode && !mode.Followed(Odv);

    /// <summary>可追踪的两项功耗之和: CPU 封装 + 独显。电池供电时与整机放电功率的差值即屏幕、存储、网络等其余部分。</summary>
    public double? TrackedWatts => (CpuPackageWatts, Nvidia) switch
    {
        (not null, { } gpu) => CpuPackageWatts + gpu.PowerWatts,
        (not null, null) => CpuPackageWatts,
        _ => null,
    };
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
    private int _biosFailures;
    private DateTime _biosRetryAt = DateTime.MinValue;
    private bool _disposed;

    public event Action<HardwareSnapshot>? Updated;

    public event Action<string>? Log;

    public bool IsElevated { get; }

    /// <summary>构造期间产生的诊断信息: 那时还没有订阅者, 界面建立后读出来写进操作记录。</summary>
    public IReadOnlyList<string> StartupNotes => _startupNotes;

    private readonly List<string> _startupNotes = new();

    public HardwareMonitor()
    {
        IsElevated = CpuPowerMeter.IsElevated;
        try
        {
            _nvml = NvmlLibrary.TryLoad();
            _nvml?.Note += text => Log?.Invoke(text);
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
                var now = DateTime.Now;
                var biosOk = BiosChannel.Available && (_biosFailures < 5 || now >= _biosRetryAt);
                int? cpuTemp = null, gpuTemp = null, fan0 = null, fan1 = null;
                // 读方法把异常都吞掉了, 通道级的原因只能从这里带出来
                string? biosError = BiosChannel.Available ? null : $"BIOS 方法通道不可用: {BiosChannel.UnavailableReason}";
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
                    Log?.Invoke($"电池状态读取失败: {e.Message}");
                }

                NvGpuState? nvidia = null;
                _nvml?.TrySample(out nvidia);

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
                        Log?.Invoke($"CPU 功耗读取失败: {e.Message}");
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
                    try
                    {
                        panelVendor = Display.InternalPanelVendor();
                        refresh = Display.CurrentRefreshRate();
                    }
                    catch (Exception)
                    {
                        panelVendor = null;
                    }
                }

                Updated?.Invoke(new HardwareSnapshot(now, biosOk && biosError is null, biosError, cpuTemp, gpuTemp, fan0, fan1, fanTable, odv, performanceMode, dgpu,
                    staticMode, charge, acWatts, battery, nvidia, _nvml is not null, cpuWatts, limits, overlay, scheme, panelVendor, refresh));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public NvmlLibrary? Nvidia => _nvml;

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
