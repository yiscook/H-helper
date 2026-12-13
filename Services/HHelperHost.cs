using System.IO;
using HHelper.Config;
using HHelper.Core;
using HHelper.Modes;

namespace HHelper.Services;

/// <summary>
/// 后端的唯一入口。监测、档位与风扇、显卡模式、独显限频、刷新率、充电上限、驱动更新、设置都从这里拿,
/// 界面、托盘与命令行不直接碰底层的硬件接口。
/// 写操作的结果看 OpResult, 不抛异常; 读操作读不到时抛 InvalidOperationException, 消息里带着下一步。
/// 过程说明从 Events 订阅一次收全, 在发出它的线程上交给订阅方, 可能是后台线程。
/// 演练模式 (ActionGate.DryRun) 下写操作只记录不执行。
/// </summary>
public sealed class HHelperHost
{
    private readonly Action<ActionStep> _onStep;
    private HardwareSnapshot? _latest;

    private HHelperHost(AppConfig config, HardwareMonitor monitor, ModeController modes, GpuModeController gpuModes)
    {
        Config = config;
        Monitor = monitor;
        Tiers = new TierService(modes, config, Raise);
        GpuModes = new GpuModeService(gpuModes);
        GpuLimits = new GpuLimitService(() => monitor.Nvidia, Raise);
        Tiers.GpuLimits = GpuLimits;
        Display = new DisplayService();
        Charge = new ChargeService();
        Drivers = new DriverService(Raise);
        Settings = new SettingsService(config);
        Automation = new AutomationService(this);
        modes.Notice += text => Raise(new OpEvent(OpEventKind.Notice, text));
        gpuModes.Progress += text => Raise(new OpEvent(OpEventKind.Progress, text));
        monitor.Log += text => Raise(new OpEvent(OpEventKind.Notice, text));
        _onStep = step => Raise(new OpEvent(OpEventKind.Step, StepResults.Line(step), step.State));
        ActionGate.StepRaised += _onStep;
    }

    /// <summary>配置。要改设置走 <see cref="Settings"/>, 那里改完会保存。</summary>
    public AppConfig Config { get; }

    /// <summary>硬件监测: 每秒一份快照, 从 Updated 订阅。</summary>
    public HardwareMonitor Monitor { get; }

    /// <summary>最近一份硬件快照。</summary>
    public HardwareSnapshot? Latest
    {
        get => Volatile.Read(ref _latest);
        private set => Volatile.Write(ref _latest, value);
    }

    public TierService Tiers { get; }
    public GpuModeService GpuModes { get; }
    public GpuLimitService GpuLimits { get; }
    public DisplayService Display { get; }
    public ChargeService Charge { get; }
    public DriverService Drivers { get; }
    public SettingsService Settings { get; }
    public AutomationService Automation { get; }

    /// <summary>后端在操作过程中发出的消息: 写步骤、进度、需要使用者知道的事。</summary>
    public event Action<OpEvent>? Events;

    /// <summary>建起后端并开始采集硬件状态。</summary>
    public static HHelperHost Start(AppConfig config)
    {
        var monitor = new HardwareMonitor();
        // 长驻实例才记下没有解除的频率锁定: 命令行任务结束时锁定是有意保留的
        if (monitor.Nvidia is { } nvidia)
            nvidia.LockMarkerPath = Path.Combine(AppConfig.Folder, "clock-lock.txt");
        var host = new HHelperHost(config, monitor, new ModeController(monitor, config), new GpuModeController());
        monitor.Updated += host.OnUpdated;
        monitor.Start();
        return host;
    }

    /// <summary>停止采集硬件状态, 并与写步骤的消息脱钩。退出程序时调用。</summary>
    public void Dispose()
    {
        ActionGate.StepRaised -= _onStep;
        Monitor.Dispose();
    }

    /// <summary>固件的版本; 读不到时为 null。</summary>
    public string? FirmwareVersion()
    {
        try
        {
            return Bios.FirmwareVersion();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>固件此刻的性能模式, 读的是硬件; 读不到时为 null。</summary>
    public FirmwareMode? CurrentFirmwareMode()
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

    /// <summary>一个写步骤念给使用者听: 生效时是系统返回的说明, 没生效时带上原因。</summary>
    public static string Text(ActionStep step) => StepResults.Text(step);

    /// <summary>发一条消息。订阅方出了错不影响其余订阅方, 也不打断发出消息的操作。</summary>
    internal void Raise(OpEvent message)
    {
        var handlers = Events;
        if (handlers is null)
            return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                handler.DynamicInvoke(message);
            }
            catch (Exception)
            {
                // 消息没有送到不改变操作的结果
            }
        }
    }

    private void OnUpdated(HardwareSnapshot snapshot)
    {
        Latest = snapshot;
        Automation.Observe(snapshot);
        GpuLimits.Observe(snapshot);
    }
}
