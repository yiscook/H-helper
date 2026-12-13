using System.Diagnostics;
using System.IO;
using HHelper.Config;
using HHelper.Core;
using HHelper.Modes;

namespace HHelper.Services;

/// <summary>
/// 后端的唯一入口。监测、档位与风扇、显卡模式、独显限频、刷新率、充电上限、驱动更新、设置都从这里拿,
/// 界面、托盘、命令行与自检都只依赖这一层。
/// 写操作的结果看 OpResult, 不抛异常; 读操作读不到时抛 InvalidOperationException, 消息里带着下一步。
/// 过程说明从 Events 订阅一次收全, 在发出它的线程上交给订阅方, 可能是后台线程。
/// 演练模式 (ActionGate.DryRun) 下写操作只记录不执行。
/// </summary>
public sealed class HHelperHost : IDisposable
{
    /// <summary>
    /// 荣耀电脑管家的性能进程; 它们与本工具下发同一批硬件设置, 同时运行时会互相覆盖。
    /// 管家的主服务不在此列: 它自己不下发这些设置。
    /// </summary>
    private static readonly string[] ManagerProcesses = { "HnPerfPowerNexus", "HnPerformanceCenter", "HnPerfPowerTool" };

    private readonly Action<ActionStep> _onStep;
    private HardwareSnapshot? _latest;

    private HHelperHost(AppConfig config, HardwareMonitor monitor, bool resident)
    {
        Config = config;
        Monitor = monitor;
        var modes = new ModeController(monitor, config, resident, () => RunningManagerProcesses().Any());
        var gpuModes = new GpuModeController();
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
        monitor.Log += text => Raise(new OpEvent(OpEventKind.Diagnostic, text));
        _onStep = step => Raise(new OpEvent(OpEventKind.Step, StepResults.Line(step), step));
        ActionGate.StepRaised += _onStep;
    }

    /// <summary>配置。要改设置走 <see cref="Settings"/>, 那里改完会保存。</summary>
    public AppConfig Config { get; }

    /// <summary>硬件监测: 每秒一份快照, 从 Updated 订阅。用 <see cref="Create"/> 建的后端不采集, 只能读 <see cref="Nvidia"/>。</summary>
    public HardwareMonitor Monitor { get; }

    /// <summary>最近一份硬件快照。只有 <see cref="Start"/> 建的后端会更新它。</summary>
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

    /// <summary>后端在操作过程中发出的消息: 写步骤、进度、需要使用者知道的事、底层接口的提示。</summary>
    public event Action<OpEvent>? Events;

    /// <summary>建起后端并开始采集硬件状态, 供电变化与独显接回时的自动动作从这时起生效。面板与托盘用这个。</summary>
    public static HHelperHost Start(AppConfig config)
    {
        var host = new HHelperHost(config, new HardwareMonitor(), resident: true);
        // 长驻实例才记下没有解除的频率锁定: 一次性任务结束时锁定是有意保留的
        if (host.Monitor.Nvidia is { } nvidia)
            nvidia.LockMarkerPath = Path.Combine(AppConfig.Folder, "clock-lock.txt");
        host.Monitor.Updated += host.OnUpdated;
        host.Monitor.Start();
        return host;
    }

    /// <summary>建起后端但不采集, 也没有自动动作: 跑完就退出的任务 (命令行、自检、测量) 用这个。要硬件状态时读底层的接口。</summary>
    public static HHelperHost Create(AppConfig config) => new(config, new HardwareMonitor(), resident: false);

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

    /// <summary>正在运行的管家性能进程; 它们会与本工具下发同一批硬件设置。</summary>
    public static IEnumerable<string> RunningManagerProcesses() =>
        ManagerProcesses.Where(name => Process.GetProcessesByName(name).Length > 0);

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
