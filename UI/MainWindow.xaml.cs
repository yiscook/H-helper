using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HHelper.Config;
using HHelper.Core;
using HHelper.Modes;
using HHelper.Tray;

namespace HHelper.UI;

public partial class MainWindow : Window
{
    private const int TrayGap = 10;
    /// <summary>留给界面快照的日志行数上限。</summary>
    private const int MaxLogEntries = 400;

    /// <summary>取自管家遥测统计的差值: 电池供电、相同 CPU 负载下, 独显在位比弹出多耗的整机功率。</summary>

    private readonly TrayIcon _tray;
    /// <summary>日志行的文本。面板不显示日志; 界面快照不写日志文件, 只能从这里取。</summary>
    private readonly List<string> _log = new();
    private readonly DispatcherTimer _sliderDebounce;
    private readonly DispatcherTimer _gpuReturn;
    private HardwareSnapshot? _latest;
    private string? _firmware;
    private bool _syncingControls;
    private int _enforcedLimitAtStart;
    private DateTime _lastManagerCheck = DateTime.MinValue;
    private string[] _managerProcesses = Array.Empty<string>();
    /// <summary>在途的管家进程查询; 读到结果后清空。</summary>
    private System.Threading.Tasks.Task<string[]>? _managerQuery;
    private bool? _lastOnAc;
    /// <summary>改用电池前内屏的刷新率; 只在持有 <see cref="_batteryRefreshQueue"/> 时读写。</summary>
    private uint? _refreshBeforeBattery;
    /// <summary>供电变化带来的刷新率切换排成一队, 同一时间只有一个在跑。</summary>
    private readonly System.Threading.SemaphoreSlim _batteryRefreshQueue = new(1, 1);

    /// <summary>驱动更新页里的一行: 这一项的本机状态、版本文字、状态位。</summary>
    private sealed record DriverRow(DriverState State, TextBlock Version, Border Status);

    private readonly List<DriverRow> _driverRows = new();
    private IReadOnlyList<DriverState> _driverStates = Array.Empty<DriverState>();
    /// <summary>最近一次向更新服务器查到的结果; 没查过时为 null。</summary>
    private DriverCheckResult? _driverCheck;
    /// <summary>驱动的检查、下载或安装正在进行。</summary>
    private bool _driverBusy;
    /// <summary>这次运行里装过要重启才生效的驱动。</summary>
    private bool _driverRebootPending;

    /// <summary>上一次快照里独显读不到; 由读不到变为读得到时, 需要把频率上限重新下发给驱动。</summary>
    private bool _gpuMissing;
    /// <summary>独显接回后重新下发频率上限的剩余次数。</summary>
    private int _gpuReturnAttempts = GpuReturnAttempts;
    /// <summary>独显接回后重新下发频率上限的总次数, 每次隔几秒。</summary>
    private const int GpuReturnAttempts = 3;

    /// <summary>后台线程送来的最新快照; 后台线程只写, 界面的线程取走后清空。</summary>
    private HardwareSnapshot? _pendingSnapshot;

    /// <summary>后台线程要界面做的事, 按放下的先后顺序执行。</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _pendingUi = new();

    /// <summary>界面线程取走后台线程送来的东西的窗口定时器。</summary>
    private const uint PumpTimerId = 1;
    private const uint PumpMilliseconds = 200;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr window, uint id, uint milliseconds, IntPtr callback);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr window, uint id);

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        SetTimer(handle, PumpTimerId, PumpMilliseconds, IntPtr.Zero);
        System.Windows.Interop.HwndSource.FromHwnd(handle)?.AddHook(PumpHook);
    }

    /// <summary>WM_TIMER: 定时器消息由界面线程自己的消息循环在空闲时给出, 不需要别的线程来唤醒。</summary>
    private IntPtr PumpHook(IntPtr window, int message, IntPtr wparam, IntPtr lparam, ref bool handled)
    {
        if (message == 0x0113 && (uint)wparam == PumpTimerId)
        {
            if (Interlocked.Exchange(ref _pendingSnapshot, null) is { } snapshot)
                Render(snapshot);
            while (_pendingUi.TryDequeue(out var action))
                action();
        }
        return IntPtr.Zero;
    }

    /// <summary>界面首次布局完成, 此后窗口位置才可用。</summary>
    public event Action? Ready;

    public MainWindow(TrayIcon tray)
    {
        InitializeComponent();
        _tray = tray;
        MaxHeight = SystemParameters.WorkArea.Height - TrayGap * 2;
        AppendLog(ActionGate.DryRun
            ? "演练模式: 所有写操作只记录不执行。"
            : "档位、显卡模式、自定义风扇、刷新率、充电上限与频率上限的改动会直接下发到硬件。");
        if (LogBook.Enabled)
            AppendLog($"日志文件: {LogBook.FilePath}");
        if (App.Config.LoadNote is { } loadNote)
            AppendLog(loadNote);

        _syncingControls = true;
        AutoStartCheck.IsChecked = Startup.IsEnabled();
        RestoreTierCheck.IsChecked = App.Config.RestoreTierOnStart;
        ConfirmGpuCheck.IsChecked = App.Config.ConfirmGpuSwitch;
        BatteryRefreshCheck.IsChecked = App.Config.BatteryRefreshRate > 0;
        DriverAutoCheck.IsChecked = App.Config.CheckDriversOnStart;
        DriverSummary.Text = App.Config.CheckDriversOnStart ? "稍后自动检查" : "未检查";
        AcTierBox.ItemsSource = PowerTierChoices(onAc: true);
        BatteryTierBox.ItemsSource = PowerTierChoices(onAc: false);
        AcTierBox.SelectedItem = PowerTierLabel(App.Config.AcTier);
        BatteryTierBox.SelectedItem = PowerTierLabel(App.Config.BatteryTier);
        _syncingControls = false;

        ActionGate.StepRaised += step =>
        {
            if (Dispatcher.CheckAccess())
                AppendStep(step);
            else
                _pendingUi.Enqueue(() => AppendStep(step));
        };
        // 后台线程只把要界面做的事放下, 由界面线程的定时器 (PumpHook) 取走: 独显被系统移除的途中,
        // 从后台线程唤醒界面线程的调用要到移除结束才返回, 面板的采集线程会被它拖住
        App.Monitor.Updated += snapshot => Volatile.Write(ref _pendingSnapshot, snapshot);
        App.Monitor.Log += text => _pendingUi.Enqueue(() => AppendLog(text));
        App.Modes.Notice += text => _pendingUi.Enqueue(() => AppendLog(text));
        App.GpuModes.Progress += text => _pendingUi.Enqueue(() => { _gpuProgress = text; AppendLog(text); });
        foreach (var note in App.Monitor.StartupNotes)
            AppendLog(note);
        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) => KillTimer(new System.Windows.Interop.WindowInteropHelper(this).Handle, PumpTimerId);

        _sliderDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _sliderDebounce.Tick += (_, _) =>
        {
            _sliderDebounce.Stop();
            ApplyGpuLimits();
        };

        // 独显刚回到可访问状态时驱动还在初始化, 稍等再下发
        _gpuReturn = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _gpuReturn.Tick += (_, _) =>
        {
            _gpuReturn.Stop();
            OnGpuReturned();
        };

        if (TimerResolution.Current100Ns() is { } resolution && resolution < TimerResolution.Default100Ns)
            AppendLog(TimerResolution.Describe());

        _ = LoadDriverStatesAsync();
        TierSummary.Text = "正在读取电脑当前的性能状态…";
        BuildRefreshButtons();
        UpdatePrivilegeBadge();

        ContentRendered += (_, _) =>
        {
            PlaceNearTray();
            Ready?.Invoke();
            if (App.Config.RestoreTierOnStart && App.Config.LastTier is { } tier && !ActionGate.DryRun)
                _ = ApplyTierAsync(tier);
            // 快照模式不写日志文件, 只渲染界面, 也不联网; 启动后等硬件监控先稳定下来再查
            if (LogBook.Enabled && App.Config.CheckDriversOnStart)
            {
                var autoCheck = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
                autoCheck.Tick += async (_, _) =>
                {
                    autoCheck.Stop();
                    await CheckDriversAsync();
                };
                autoCheck.Start();
            }
        };
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
                PlaceNearTray();
        };
    }

    /// <summary>记一条日志。面板不显示日志。</summary>
    private void AppendLog(string text) => AppendToLog("信息", text);

    /// <summary>保存配置; 写不进去时记进日志, 不影响已经下发的设置。</summary>
    private void SaveConfig()
    {
        if (!App.Config.Save())
            AppendLog($"设置没有保存到配置文件: {App.Config.SaveError}");
    }

    private void AppendStep(ActionStep step)
    {
        var mark = step.State switch
        {
            StepState.DryRun => "演练",
            StepState.Failed => "失败",
            _ => "完成",
        };
        AppendToLog(mark, step.Title + (string.IsNullOrEmpty(step.Detail) || step.Detail == step.Title ? string.Empty : $"  ← {step.Detail}"));
    }

    private void AppendToLog(string mark, string text)
    {
        if (_log.Count >= MaxLogEntries)
            _log.RemoveAt(0);
        _log.Add($"[{DateTime.Now:HH:mm:ss}] [{mark}] {text}");
        LogBook.Append($"[{mark}] {text}");
    }

    public IReadOnlyList<string> LogLines => _log;

    /// <summary>把窗口当前内容渲染成图片(1.5 倍尺寸)。用于不依赖屏幕捕获的界面留档。</summary>
    public string RenderToPng(string path)
    {
        const double scale = 1.5;
        // 先把挂起的布局计算做完, 否则会渲染到半截的文字
        UpdateLayout();
        Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        var content = (FrameworkElement)Content;
        var width = (int)Math.Ceiling(content.ActualWidth * scale);
        var height = (int)Math.Ceiling(content.ActualHeight * scale);
        content.UpdateLayout();
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96 * scale, 96 * scale, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return $"{width}x{height}";
    }

    /// <summary>演练一遍主要操作(应用一个档位、切换显卡模式), 用于界面留档与流程验证。</summary>
    public async Task RunDemoAsync()
    {
        await Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        await ApplyTierAsync(PerformanceTier.Balanced);
        if (_latest is { } snapshot)
            await App.GpuModes.SwitchAsync(GpuMode.Hybrid, snapshot);
        // 驱动更新页用本机的真实版本加编的查询结果渲染一遍: 演示不联网
        if (await System.Threading.Tasks.Task.Run(ReadLocalDrivers) is var (demoStates, _))
        {
            DriverState? At(int id) => demoStates.FirstOrDefault(state => state.Entry.Id == id);
            var demoUpdates = new List<DriverUpdate>();
            if (At(16) is { } bluetooth)
                demoUpdates.Add(new DriverUpdate(bluetooth, new DriverOffer(16, "23.150.0.1", "900001", new Uri("https://update.hihonorcdn.com/TDS/data/files/p4/s155/G96/g0/v664841/f1/full/"), "update.hihonorcdn.com")));
            if (At(23) is { } bios)
                demoUpdates.Add(new DriverUpdate(bios, new DriverOffer(23, "1.16", "1", new Uri("https://example.invalid/full/"), string.Empty)));
            if (At(39) is { } onekey)
                demoUpdates.Add(new DriverUpdate(onekey, new DriverOffer(39, "1.0.0.10", "2", new Uri("https://example.invalid/full/"), string.Empty)));
            RenderDriverList(demoStates, new DriverCheckResult(demoUpdates, At(27) is { } ssd ? new[] { ssd } : Array.Empty<DriverState>(), Array.Empty<DriverOffer>()));
        }
        AppendLog("演示: 以上为演练模式下的一次完整操作");
    }

    /// <summary>把未显示的对话框内容按内容大小排版后渲染成图片(1.5 倍尺寸)。</summary>
    public static string RenderDialogToPng(Window dialog, string path)
    {
        const double scale = 1.5;
        // 未显示的窗口没有实际尺寸, 排版与渲染都针对它的内容元素
        var root = (FrameworkElement)dialog.Content;
        root.Measure(new Size(dialog.Width, 4000));
        root.Arrange(new Rect(0, 0, dialog.Width, root.DesiredSize.Height));
        root.UpdateLayout();
        var width = (int)Math.Ceiling(root.ActualWidth * scale);
        var height = (int)Math.Ceiling(root.ActualHeight * scale);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96 * scale, 96 * scale, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return $"{width}x{height}";
    }

    /// <summary>窗口贴在工作区右下角、任务栏上方。</summary>
    private void PlaceNearTray()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - TrayGap;
        Top = Math.Max(area.Top, area.Bottom - ActualHeight - TrayGap);
    }

    public void HideToTray()
    {
        ShowInTaskbar = false;
        Hide();
    }

    public void ShowFromTray()
    {
        ShowInTaskbar = true;
        Show();
        PlaceNearTray();
        Activate();
    }

    private void UpdatePrivilegeBadge()
    {
        PrivilegeText.Text = App.Monitor.IsElevated ? "管理员" : "标准权限";
        ElevateButton.Visibility = App.Monitor.IsElevated ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BuildRefreshButtons()
    {
        List<uint> rates;
        try
        {
            rates = Display.RefreshRates();
        }
        catch (InvalidOperationException)
        {
            rates = new List<uint>();
        }
        if (rates.Count == 0)
            rates = new List<uint> { 60, 120, 165 };
        RefreshPanel.Children.Clear();
        for (var i = 0; i < rates.Count; i++)
        {
            var button = new ToggleButton
            {
                Style = (Style)FindResource("SegmentSmall"),
                Content = $"{rates[i]} Hz",
                Tag = rates[i],
                Margin = new Thickness(i == 0 ? 0 : 6, 0, i == rates.Count - 1 ? 0 : 6, 0),
            };
            button.Click += Refresh_Click;
            RefreshPanel.Children.Add(button);
        }
    }

    private static string Temp(int? value) => value?.ToString() ?? "--";

    private static string Watts(double? value) => value is { } w ? w.ToString("F1") : "--";

    private static string OverlayName(PowerOverlay? overlay) => overlay switch
    {
        PowerOverlay.BetterBattery => "最佳能效",
        PowerOverlay.BestPerformance => "最佳性能",
        PowerOverlay.Balanced => "平衡",
        _ => "--",
    };

    private static string PanelName(DisplayAdapterVendor? vendor) => vendor switch
    {
        DisplayAdapterVendor.Nvidia => "独显",
        DisplayAdapterVendor.Intel => "核显",
        _ => "未知",
    };

    private static string Safe(Func<string> action)
    {
        try
        {
            return action();
        }
        catch (Exception)
        {
            return "--";
        }
    }

    /// <summary>读不到独显时的原因, 按固件报告的连接状态区分。</summary>
    private static string GpuMissingText(HardwareSnapshot s) => s.Dgpu switch
    {
        DgpuState.Ejecting => "弹出中",
        DgpuState.Inserting => "接入中",
        DgpuState.Off when s.BiosAvailable => "不在位 (已弹出)",
        _ when !s.BiosAvailable => "状态读不到",
        _ => s.NvidiaLibraryLoaded ? "重新连接中…" : "驱动库不可用",
    };

    private void Render(HardwareSnapshot s)
    {
        _latest = s;
        if (_firmware is null || FirmwareText.Text == "BIOS --")
        {
            _firmware = Safe(Bios.FirmwareVersion);
            FirmwareText.Text = $"BIOS {_firmware}";
        }
        var fans = s.Fan0Rpm is null && s.Fan1Rpm is null ? "风扇 --" : $"风扇 {s.Fan0Rpm ?? 0} / {s.Fan1Rpm ?? 0} RPM";
        CpuLine.Text = $"CPU    {Temp(s.CpuTemperature)}°C  ·  {Watts(s.CpuPackageWatts)} W  ·  {fans}";
        GpuLine.Text = s.Nvidia is { } gpu
            ? $"4060   {gpu.TemperatureC}°C  ·  {gpu.PowerWatts:F1} W  ·  P{gpu.PerfState} {gpu.GraphicsClockMhz} MHz  ·  负载 {gpu.GpuUtilization}%"
            : $"4060   {GpuMissingText(s)}";
        BatteryLine.Text = s.Battery is { } battery
            ? $"电池    {battery.Percent:F0}%  ·  {(battery.OnAc ? "接适配器" : "电池供电")}{(battery.OnAc && s.AcWatts is > 0 ? $" ({s.AcWatts} W)" : string.Empty)}  ·  整机 {(battery.Discharging ? battery.SystemWatts.ToString("F1") : "--")} W  ·  续航 {(battery.RuntimeLeft is { } left ? $"{(int)left.TotalHours} 小时 {left.Minutes:00} 分" : "--")}"
            : "电池    --";
        StateLine.Text = $"固件 {s.ModeText}{(s.ModeSwitching ? "(切换中)" : "")} · 独显 {s.DgpuText} · 滑块 {OverlayName(s.Overlay)} · 方案 {s.ActiveScheme ?? "--"} · 内屏 {PanelName(s.InternalPanelVendor)}";

        var detected = GpuModeController.Detect(s);
        if (App.GpuModes.SwitchingTo is { } target)
        {
            GpuModeText.Text = $"切换中: 正在切到{GpuSwitchPlan.Name(target)}";
            GpuHint.Text = _gpuProgress ?? "正在切换…";
        }
        else
        {
            GpuModeText.Text = $"当前: {(detected is { } mode ? GpuSwitchPlan.Name(mode) : "切换中或未知")}";
            GpuHint.Text = detected switch
            {
                GpuMode.Hybrid => "独显保持可用, 内屏由核显输出。4060 空闲时功耗偏高, 不需要它时用「集显」更省电。",
                GpuMode.Eco => "独显已弹出, 整机功耗最低。需要独显时点「混合」, 接入一般只需几秒。",
                GpuMode.DgpuDirect => "内屏由独显输出, 延迟最低。",
                _ => "独显状态与内屏显示源不在三种模式之内, 点任一模式可归位。",
            };
        }
        PanelText.Text = $"内屏 {s.RefreshHz} Hz · 由 {PanelName(s.InternalPanelVendor)} 输出";
        var adjustable = s.Nvidia is { PowerLimitAdjustable: true };
        if (s.Nvidia is { EnforcedLimitMilliwatts: > 0 } seen && _enforcedLimitAtStart == 0)
            _enforcedLimitAtStart = seen.EnforcedLimitMilliwatts;
        PowerSlider.Visibility = adjustable ? Visibility.Visible : Visibility.Collapsed;
        if (!adjustable)
            PowerText.Text = s.Nvidia is { EnforcedLimitMilliwatts: > 0 } shown ? $"{shown.EnforcedLimitWatts:F0} W" : "--";
        GpuLockText.Text = s.Nvidia is { } n
            ? $"P0 固有范围 {n.P0MinClockMhz}~{n.P0MaxClockMhz} MHz · {(n.LockedMaxMhz > 0 ? $"已锁定 {n.LockedMinMhz}~{n.LockedMaxMhz} MHz" : "未锁定")} · "
                + (adjustable
                    ? $"功耗墙 {n.EnforcedLimitWatts:F0} W (可调 {n.PowerLimitMinMilliwatts / 1000.0:F0}~{n.PowerLimitMaxMilliwatts / 1000.0:F0} W)"
                    : $"功耗墙 {n.EnforcedLimitWatts:F0} W, 由整机电源管理分配、不可调")
            : "独显不在位; 频率上限会在它重新在位后下发";
        WatchGpuReturn(s);
        ChargeText.Text = s.Charge is { } charge ? $"当前阈值: 低于 {charge.Start}% 开始充, 到 {charge.Stop}% 停止" : "当前阈值: --";
        BatteryDetail.Text = s.Battery is { } b
            ? $"{b.RemainingMilliwattHours / 1000.0:F1} / {b.FullChargedMilliwattHours / 1000.0:F1} Wh · 健康度 {b.Health:F1}%"
            : string.Empty;

        SyncSelections(s, detected);
        if (!_tierSummaryWritten && App.Modes.CurrentTier is null)
            ShowInheritedTierSummary(s);
        RenderFan(s);
        // 列出进程的系统调用有时要等独显被移除结束才返回 (见过 160 秒), 所以放在线程池上, 同一时间最多一个在途,
        // 没有新的结果时沿用上一次的。独显弹出或接入的途中不发起查询
        if ((DateTime.Now - _lastManagerCheck).TotalSeconds >= 5 && _managerQuery is null && s.Dgpu is not (DgpuState.Ejecting or DgpuState.Inserting))
        {
            _lastManagerCheck = DateTime.Now;
            _managerQuery = System.Threading.Tasks.Task.Run(() => App.RunningManagerProcesses().ToArray());
        }
        if (_managerQuery is { IsCompleted: true } done)
        {
            try
            {
                _managerProcesses = done.Result;
            }
            catch (Exception)
            {
                _managerProcesses = Array.Empty<string>();
            }
            _managerQuery = null;
        }
        ManagerBadge.Visibility = _managerProcesses.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (s.Battery is { OnAc: var onAc } && _lastOnAc is { } previous && previous != onAc)
        {
            ApplyBatteryRefresh(onAc);
            _ = ApplyPowerTierAsync(onAc);
        }
        if (s.Battery is { } power)
            _lastOnAc = power.OnAc;
        NoteExternalModeChange(s);
        _tray.SetTooltip($"H-Helper · {TierName()}\nCPU {Temp(s.CpuTemperature)}°C  4060 {(s.Nvidia is { } g ? g.PowerWatts.ToString("F1") + " W" : "不在位")}");
        // 同一个错误每秒都会出现在快照里, 只在内容变化时记一次
        if (!ActionGate.DryRun && s.BiosError is { } biosError && biosError != _lastBiosError)
            AppendLog($"BIOS 通道: {biosError}");
        _lastBiosError = s.BiosError;
    }

    private string? _lastBiosError;

    private string TierName() => (App.Modes.CurrentTier ?? _shownTier) is { } tier ? PerformanceModes.Default(tier).Name : "自动";

    private const string NoAutoTier = "不自动";

    private static string[] PowerTierChoices(bool onAc) =>
        onAc ? [NoAutoTier, "静音", "均衡", "性能", "Turbo"] : [NoAutoTier, "静音", "均衡", "性能"];

    private static string PowerTierLabel(PerformanceTier? tier) => tier is { } value ? PerformanceModes.Default(value).Name : NoAutoTier;

    private static PerformanceTier? PowerTierFromLabel(string label) =>
        PerformanceModes.Defaults.FirstOrDefault(p => p.Name == label)?.Tier;

    /// <summary>
    /// 选定某个供电方式下的档位后立即应用, 前提是当前正处在该供电方式下;
    /// 否则留到供电方式变化时再应用。
    /// </summary>
    private async void PowerTier_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || AcTierBox.SelectedItem is not string ac || BatteryTierBox.SelectedItem is not string battery)
            return;
        App.Config.AcTier = PowerTierFromLabel(ac);
        App.Config.BatteryTier = PowerTierFromLabel(battery);
SaveConfig();
        if (_latest?.Battery is { OnAc: var onAc })
            await ApplyPowerTierAsync(onAc);
    }

    /// <summary>供电方式变化时切到该方式下设定的档位; 当前档位已经是它时不重复下发。</summary>
    private async Task ApplyPowerTierAsync(bool onAc)
    {
        var tier = onAc ? App.Config.AcTier : App.Config.BatteryTier;
        if (tier is not { } target || App.Modes.CurrentTier == target)
            return;
        AppendLog($"{(onAc ? "已接回适配器" : "已改为电池供电")}: 按设置切到「{PerformanceModes.Default(target).Name}」档");
        await ApplyTierAsync(target);
    }

    /// <summary>
    /// 固件性能模式被 Fn+P 或别的程序改掉时记进日志一次。
    /// 档位按钮随后显示的是硬件当前状态对应的档位, 不说明会让人以为它是 H-Helper 切过去的。
    /// </summary>
    private void NoteExternalModeChange(HardwareSnapshot s)
    {
        if (s.PerformanceMode is not { } actual || App.Modes.RequestedFirmware is not { } requested || requested == actual)
        {
            _notifiedExternalMode = null;
            return;
        }
        if (App.Modes.Busy || _notifiedExternalMode == actual)
            return;
        // 面板手里的读数可能采集于本工具自己切换之前, 提示前按固件当前的状态核对
        FirmwareMode? live;
        try
        {
            live = Bios.ReadFirmwareMode();
        }
        catch (Exception)
        {
            live = null;
        }
        if (live is not { } currentMode || currentMode == App.Modes.RequestedFirmware)
            return;
        _notifiedExternalMode = currentMode;
        var tier = App.Modes.CurrentTier is { } current
            ? $"「{PerformanceModes.Default(current).Name}」档的固件部分已不生效, "
            : string.Empty;
        AppendLog($"固件性能模式变成了{currentMode.Name()}, 不是 H-Helper 切换的(Fn+P 或其它程序); {tier}点任一档位可重新应用");
    }

    private FirmwareMode? _notifiedExternalMode;

    /// <summary>面板与托盘上显示的档位: H-Helper 下发的, 没有下发过时按硬件当前的状态识别。</summary>
    private PerformanceTier? _shownTier;

    /// <summary>显卡切换过程中最近的一条进度说明, 切换进行中显示在显卡模式卡片里。</summary>
    private string? _gpuProgress;

    /// <summary>档位说明已经写入过下发结果。此后它归下发结果所有, 不跟着硬件当前状态改写。</summary>
    private bool _tierSummaryWritten;

    private void SyncSelections(HardwareSnapshot s, GpuMode? detected)
    {
        // 固件切换途中的读数还在旧档位与新档位之间, 不拿来识别
        if (!s.ModeSwitching && !App.Modes.Busy)
            _shownTier = App.Modes.Detect(s);
        foreach (var button in Descendants<ToggleButton>(Panel))
        {
            var tag = button.Tag?.ToString();
            // 纯数字的标记也能被 Enum.TryParse 解析成功, 刷新率与充电上限的按钮要先按数字判断
            if (uint.TryParse(tag, out var number))
                button.IsChecked = button.Parent == RefreshPanel ? s.RefreshHz == number : s.Charge?.Stop == number;
            else if (Enum.TryParse<PerformanceTier>(tag, out var tier))
                button.IsChecked = _shownTier == tier;
            else if (Enum.TryParse<GpuMode>(tag, out var mode))
                // 切换进行中显示目标: 独显接回之后、内屏切过去之前, 硬件短暂处于混合模式
                button.IsChecked = (App.GpuModes.SwitchingTo ?? detected) == mode;
        }
    }

    /// <summary>打开面板后还没有下发过档位: 说明电脑现在处于哪个档位的状态, 以及它与 H-Helper 下发的关系。</summary>
    private void ShowInheritedTierSummary(HardwareSnapshot s)
    {
        const string tail = "点任一档位就按那一档整档下发。";
        TierSummary.Text = _shownTier is { } tier
            ? $"现在处于「{App.Modes.Resolve(tier).Name}」档的状态(不是 H-Helper 下发的)。{tail}"
            : s.PerformanceMode is { } mode
                ? $"现在的状态不属于任何档位(固件{mode.Name()})。{tail}"
                : "读不到固件的性能模式, 判断不了当前处于哪一档; 原因见日志";
    }

    /// <summary>
    /// 自定义风扇: 选中的档位、固件当前选中的表, 以及这个选择现在是否在生效。
    /// 面板手里的读数采集于补发之前时, 会与设置短暂不一致。
    /// </summary>
    private void RenderFan(HardwareSnapshot s)
    {
        var level = App.Modes.CustomFan;
        var table = $"曲线表 {(s.FanTable is { } current ? $"0x{current:X2}" : "--")}";
        _syncingControls = true;
        FanAutoButton.IsChecked = level is null;
        foreach (var button in FanLevelPanel.Children.OfType<ToggleButton>())
            button.IsChecked = level is not null && button.Tag as string == "Fan:" + level;
        _syncingControls = false;
        if (level is not { } chosen)
        {
            FanHint.Text = $"不手动指定, 固件当前选中的是{table}" + (_managerProcesses.Length > 0 ? "; 荣耀电脑管家的智能风扇会按场景改写它" : string.Empty);
            return;
        }
        var wanted = chosen.ForAdapter(s.AcWatts);
        FanHint.Text = s.PerformanceMode != FirmwareMode.Hunter
            ? $"已记住{chosen.Name()}, 进入 HUNTER 模式后下发; 固件当前选中的是{table}"
            : s.FanTable == wanted.Table()
                ? $"{wanted.Name()}({table})生效中"
                : $"{wanted.Name()}已下发, 固件当前选中的是{table}, 与设置不一致";
    }

    private async void FanLevel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag } && tag.StartsWith("Fan:") && Enum.TryParse<FanLevel>(tag[4..], out var level))
            await SetCustomFanAsync(level);
    }

    private async void FanAuto_Click(object sender, RoutedEventArgs e) => await SetCustomFanAsync(null);

    private async Task SetCustomFanAsync(FanLevel? level)
    {
        ApplyResult result;
        try
        {
            result = await App.Modes.SetCustomFanAsync(level);
        }
        catch (Exception e)
        {
            AppendLog($"自定义风扇没有设置成功: {e.Message}");
            return;
        }
        if (result.Outcome == ApplyOutcome.Failed)
            AppendLog($"自定义风扇没有完全成功: {string.Join("、", result.FailedSteps ?? Array.Empty<string>())}。详见日志");
        if (result.FirmwareNote is { } note)
            AppendLog($"自定义风扇: {note}");
        if (_latest is { } snapshot)
            RenderFan(snapshot);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var nested in Descendants<T>(child))
                yield return nested;
        }
    }

    // ---- 事件 ----

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!App.Config.CloseToTray)
            return;
        e.Cancel = true;
        HideToTray();
    }

    /// <summary>供电方式变化时按配置切换内屏刷新率: 改用电池后降档, 接回适配器后恢复降之前的值。</summary>
    private void ApplyBatteryRefresh(bool onAc)
    {
        if (ActionGate.DryRun || App.Config.BatteryRefreshRate == 0)
            return;
        // 查显示配置有时要等驱动切换内屏的走线或移除显卡结束才返回, 所以放在线程池上做, 结果交回界面的线程记进日志。
        // 供电抖动时几次变化排成一队: 并发时恢复的动作读不到下降前的值, 接回适配器后刷新率停在低档
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await _batteryRefreshQueue.WaitAsync();
            try
            {
                SwitchRefreshForPower(onAc);
            }
            catch (Exception e)
            {
                _pendingUi.Enqueue(() => AppendLog($"刷新率自动切换失败: {e.Message}"));
            }
            finally
            {
                _batteryRefreshQueue.Release();
            }
        });
    }

    /// <summary>在持有 <see cref="_batteryRefreshQueue"/> 时调用: 下降前的值只在这里读写。</summary>
    private void SwitchRefreshForPower(bool onAc)
    {
        // 排在前面的任务还在等显示接口时供电可能又变了; 现在的供电与这次变化对不上的不用再做, 后面有对应的任务
        if (Battery.Read() is { OnAc: var now } && now != onAc)
            return;
        var current = Display.CurrentRefreshRate();
        if (!onAc)
        {
            var before = current > 0 && current != App.Config.BatteryRefreshRate ? current : _refreshBeforeBattery;
            var step = Display.SetRefreshRate(App.Config.BatteryRefreshRate);
            _refreshBeforeBattery = before;
            _pendingUi.Enqueue(() => AppendLog($"已改为电池供电: {StepText(step)}"));
        }
        else if (_refreshBeforeBattery is { } restore)
        {
            var step = Display.SetRefreshRate(restore);
            // 没有恢复成功时保留下降前的值, 下次回到交流供电还会再试
            if (step.Ok)
                _refreshBeforeBattery = null;
            _pendingUi.Enqueue(() => AppendLog($"已接回适配器: {StepText(step)}"));
        }
    }

    private static string StepText(ActionStep step) => step.Ok ? step.Detail ?? step.Title : $"{step.Title} 未生效 ← {step.Detail}";

    private void Minimize_Click(object sender, RoutedEventArgs e) => HideToTray();

    private void Exit_Click(object sender, RoutedEventArgs e) => App.ExitApplication();

    private async void Tier_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag } && Enum.TryParse<PerformanceTier>(tag, out var tier))
            await ApplyTierAsync(tier);
    }

    private async Task ApplyTierAsync(PerformanceTier tier)
    {
        var profile = App.Modes.Resolve(tier);
        ApplyResult result;
        try
        {
            result = await App.Modes.ApplyAsync(tier, profile, _latest?.Battery);
        }
        catch (Exception e)
        {
            // 供电变化时的自动切档与启动恢复没有人在等结果, 失败必须记进日志
            AppendLog($"「{profile.Name}」没有应用成功: {e.Message}");
            ShowSummary($"「{profile.Name}」没有应用成功: {e.Message}。详见日志", (Brush)FindResource("Danger"));
            return;
        }
        if (result.Outcome == ApplyOutcome.Ignored)
        {
            AppendLog("距上一次下发不到 1 秒, 这次没有执行; 稍后再点一次本档位");
            return;
        }
        // 本档的频率上限已经下发(本档不限制时, 旧的锁定已被解除), 滑条跟着走; 独显不在位时滑条保留下发的目标值
        _syncingControls = true;
        ClockSlider.Value = ClockScale.ToPosition(profile.GpuClockMaxMhz);
        _syncingControls = false;
        ShowTierResult(profile, result);
        if (_latest is { } snapshot)
            SyncSelections(snapshot, GpuModeController.Detect(snapshot));
    }

    /// <summary>档位说明: 这档包含什么, 以及固件档位有没有切换成功。没有完全生效时用醒目的颜色。</summary>
    private void ShowTierResult(TierProfile profile, ApplyResult result)
    {
        var settings = $"电源滑块 {OverlayName(profile.Overlay)}, 能效偏好 {profile.Windows.EnergyPreference?.ToString() ?? "不控制"}, 风扇表 {(profile.FanTable is { } table ? $"0x{table:X2}" : "不控制")}";
        string head;
        Brush? emphasis = null;
        switch (result.Outcome)
        {
            case ApplyOutcome.Partial:
                head = $"「{profile.Name}」只应用了一部分: 固件的性能模式没有切换, {result.FirmwareNote}。处理器设置、电源滑块与频率上限已按本档下发";
                emphasis = (Brush)FindResource("Warn");
                break;
            case ApplyOutcome.Failed:
                head = $"「{profile.Name}」已下发, 但有步骤没有成功: {string.Join("、", result.FailedSteps ?? Array.Empty<string>())}。详见日志";
                emphasis = (Brush)FindResource("Danger");
                break;
            case ApplyOutcome.DryRun:
                head = $"演练「{profile.Name}」: {profile.Summary}";
                break;
            case ApplyOutcome.Ignored:
                return;
            default:
                head = profile.Firmware switch
                {
                    FirmwareMode.Hunter => $"「{profile.Name}」已应用: 固件性能模式为 HUNTER 模式, 整机与显卡的功耗预算为最高档",
                    FirmwareMode.None => $"「{profile.Name}」已应用: 本档不改固件的性能模式",
                    _ => $"「{profile.Name}」已应用: 固件性能模式为{profile.Firmware.Name()}",
                };
                break;
        }
        ShowSummary($"{head}。{settings}。", emphasis);
    }

    private void ShowSummary(string text, Brush? emphasis)
    {
        _tierSummaryWritten = true;
        TierSummary.Text = text;
        if (emphasis is null)
            TierSummary.ClearValue(TextBlock.ForegroundProperty);
        else
            TierSummary.Foreground = emphasis;
    }

    /// <summary>交还给固件管理, 结果写进档位说明与日志; 面板按钮与托盘菜单共用。</summary>
    public async Task RestoreAutomaticAsync()
    {
        ApplyResult result;
        try
        {
            result = await App.Modes.RestoreAutomaticAsync();
        }
        catch (Exception e)
        {
            AppendLog($"恢复自动没有完成: {e.Message}");
            ShowSummary($"恢复自动没有完成: {e.Message}。详见日志", (Brush)FindResource("Danger"));
            return;
        }
        var failed = string.Join("、", result.FailedSteps ?? Array.Empty<string>());
        switch (result.Outcome)
        {
            case ApplyOutcome.DryRun:
                ShowSummary("演练「恢复自动」: 切到固件的智能模式, 解除 4060 频率锁定。处理器电源设置、电源滑块与档位里的风扇表保持不变", null);
                break;
            case ApplyOutcome.Failed:
                ShowSummary($"恢复自动没有完全完成: {failed}。详见日志", (Brush)FindResource("Danger"));
                break;
            case ApplyOutcome.Partial:
                ShowSummary($"恢复自动只应用了一部分: 固件的性能模式没有切换, {result.FirmwareNote}。4060 频率锁定已解除(独显不在位时无需解除)", (Brush)FindResource("Warn"));
                break;
            default:
                ShowSummary("已交还给固件管理: 固件智能模式, 4060 频率锁定已解除(独显不在位时无需解除)。处理器电源设置、电源滑块与档位里的风扇表保持最后一次档位下发的值, 手动选的风扇档位交还给固件的默认表", null);
                break;
        }
        if (_latest is { } current)
            SyncSelections(current, GpuModeController.Detect(current));
    }

    private async void GpuMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag } || !Enum.TryParse<GpuMode>(tag, out var mode) || _latest is null)
            return;
        // 面板手里的快照可能采集于切换完成之前, 切换进行中再点会按过期的状态判断
        if (App.GpuModes.Busy)
        {
            AppendLog("上一次显卡切换还在进行, 等它结束后再点");
            return;
        }
        GpuResult.Visibility = Visibility.Collapsed;
        var plan = App.GpuModes.Plan(mode, _latest);
        if (plan.AlreadyThere)
        {
            AppendLog($"已经是 {plan.TargetName} 模式");
            return;
        }
        if (!ActionGate.DryRun && App.Config.ConfirmGpuSwitch)
        {
            var confirm = new ConfirmWindow($"切换到 {plan.TargetName}", plan.Steps, plan.Warnings) { Owner = this };
            if (confirm.ShowDialog() != true)
                return;
        }
        else if (!ActionGate.DryRun)
        {
            foreach (var step in plan.Steps)
                AppendLog($"将执行: {step}");
        }
        var outcome = await App.GpuModes.SwitchAsync(mode, _latest);
        if (outcome is GpuSwitchOutcome.Partial or GpuSwitchOutcome.Failed && App.GpuModes.LastFailure is { } failure)
        {
            GpuResult.Text = failure;
            GpuResult.Visibility = Visibility.Visible;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: uint hz })
            return;
        // 查显示配置有时要等驱动切换内屏的走线或移除显卡结束才返回, 不能占着界面的线程
        var step = await System.Threading.Tasks.Task.Run(() => Display.SetRefreshRate(hz));
        if (!step.Ok)
            AppendLog($"刷新率 {hz} Hz 没有设置成功: {StepText(step)}");
    }

    private async void Charge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag } || !int.TryParse(tag, out var limit))
            return;
        var step = await System.Threading.Tasks.Task.Run(() => limit switch
        {
            70 => Bios.SetChargeMode(1, 40, 70),
            90 => Bios.SetChargeMode(2, 70, 90),
            _ => Bios.SetChargeMode(3, 95, 100),
        });
        if (!step.Ok)
            AppendLog($"充电上限 {limit}% 没有设置成功: {StepText(step)}");
    }

    private async void CustomTier_Click(object sender, RoutedEventArgs e)
    {
        var tier = App.Modes.CurrentTier ?? PerformanceTier.Balanced;
        var dialog = new CustomTierWindow(tier) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            SaveConfig();
            await ApplyTierAsync(tier);
        }
    }

    private async void RestoreAuto_Click(object sender, RoutedEventArgs e) => await RestoreAutomaticAsync();

    /// <summary>
    /// 独显重新可访问后, 把滑条表示的频率上限与功耗墙重新下发: 设备重新枚举时驱动会丢弃之前下发的设置。
    /// </summary>
    private void WatchGpuReturn(HardwareSnapshot s)
    {
        if (!s.NvidiaLibraryLoaded)
            return;
        if (s.Nvidia is null)
        {
            _gpuMissing = true;
            _gpuReturnAttempts = GpuReturnAttempts;
            return;
        }
        if (!_gpuMissing)
            return;
        _gpuMissing = false;
        _gpuReturn.Start();
    }

    private void OnGpuReturned()
    {
        if (_latest?.Nvidia is null)
        {
            // 还没稳定下来, 等它下一次出现
            _gpuMissing = true;
            return;
        }
        if (App.Monitor.Nvidia is not { } nvidia)
            return;
        var failed = false;
        if (ClockScale.ToMhz((int)ClockSlider.Value) is { } mhz && !nvidia.IsClockLocked)
        {
            var step = nvidia.SetLockedClocks(mhz);
            AppendLog($"独显重新在位: {StepText(step)}");
            failed = !step.Ok;
        }
        if (nvidia.PowerLimitAdjustable && (int)PowerSlider.Value is >= 5 and var watts)
        {
            var step = nvidia.SetPowerLimit(watts);
            if (!step.Ok)
                AppendLog($"独显重新在位: {StepText(step)}");
            failed |= !step.Ok;
        }
        if (!failed)
            return;
        // 读数能读到了, 驱动接受设置还要再晚几秒; 放弃之后上限就一直不恢复, 所以隔几秒再试
        if (--_gpuReturnAttempts > 0)
            _gpuMissing = true;
        else
            AppendLog("独显接回后频率上限或功耗墙没有下发成功, 不再自动重试: 拖一下滑条重新下发");
    }

    private void ResetGpu_Click(object sender, RoutedEventArgs e)
    {
        if (App.Monitor.Nvidia is null)
        {
            AppendLog("NVIDIA 驱动库不可用, 无法下发");
            return;
        }
        var nvidia = App.Monitor.Nvidia;
        var restoreLimit = nvidia.PowerLimitAdjustable && (int)PowerSlider.Value >= 5;
        _syncingControls = true;
        ClockSlider.Value = 0;
        PowerSlider.Value = nvidia.PowerLimitAdjustable ? _enforcedLimitAtStart / 1000.0 : 0;
        _syncingControls = false;
        nvidia.ResetLockedClocks();
        if (restoreLimit)
            nvidia.SetPowerLimit(_enforcedLimitAtStart / 1000);
    }

    private void ClockSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ClockText is null)
            return;
        var mhz = ClockScale.ToMhz((int)e.NewValue);
        ClockText.Text = mhz is { } value ? $"≤ {value} MHz" : "不锁定";
        QueueGpuLimit();
    }

    private void PowerSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PowerText is null)
            return;
        var watts = (int)e.NewValue;
        PowerText.Text = watts < 5 ? "保持默认" : $"{watts} W";
        QueueGpuLimit();
    }

    private void QueueGpuLimit()
    {
        if (_syncingControls)
            return;
        _sliderDebounce.Stop();
        _sliderDebounce.Start();
    }

    private void ApplyGpuLimits()
    {
        if (App.Monitor.Nvidia is not { } nvidia)
        {
            AppendLog("NVIDIA 驱动库不可用, 无法下发频率与功耗墙");
            return;
        }
        if (ClockScale.ToMhz((int)ClockSlider.Value) is { } mhz)
            nvidia.SetLockedClocks(mhz);
        else
            nvidia.ResetLockedClocks();
        if (nvidia.PowerLimitAdjustable && (int)PowerSlider.Value is >= 5 and var watts)
            nvidia.SetPowerLimit(watts);
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        var enabled = AutoStartCheck.IsChecked == true;
        if (!Startup.SetEnabled(enabled, out var error))
        {
            AppendLog($"设置开机自启失败: {error}");
            _syncingControls = true;
            AutoStartCheck.IsChecked = !enabled;
            _syncingControls = false;
        }
    }

    private void RestoreTier_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        App.Config.RestoreTierOnStart = RestoreTierCheck.IsChecked == true;
SaveConfig();
    }

    private void ConfirmGpu_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        App.Config.ConfirmGpuSwitch = ConfirmGpuCheck.IsChecked == true;
SaveConfig();
    }

    private void BatteryRefresh_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        if (BatteryRefreshCheck.IsChecked == true)
        {
            List<uint> rates;
            try
            {
                rates = Display.RefreshRates();
            }
            catch (InvalidOperationException)
            {
                rates = new List<uint>();
            }
            App.Config.BatteryRefreshRate = rates.Count > 0 ? rates.Min() : 60;
        }
        else
        {
            App.Config.BatteryRefreshRate = 0;
        }
SaveConfig();
        if (_latest?.Battery is { OnAc: false } && App.Config.BatteryRefreshRate > 0)
            ApplyBatteryRefresh(false);
    }

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        if (App.RestartElevated(ActionGate.DryRun, false))
            App.ExitApplication();
        else
            AppendLog("提权被取消或失败; 未提权时读不到 CPU 封装功耗");
    }

    // ---- 驱动更新页 ----

    private async void DriverCheck_Click(object sender, RoutedEventArgs e) => await CheckDriversAsync();

    private void DriverAutoCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        App.Config.CheckDriversOnStart = DriverAutoCheck.IsChecked == true;
        SaveConfig();
    }

    /// <summary>切换面板的两页: 性能设置, 或驱动更新。</summary>
    private void ShowPage(bool drivers)
    {
        PerformanceTab.IsChecked = !drivers;
        DriverTab.IsChecked = drivers;
        PerformancePage.Visibility = drivers ? Visibility.Collapsed : Visibility.Visible;
        DriverPage.Visibility = drivers ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowDriverPage() => ShowPage(true);

    private void Tab_Click(object sender, RoutedEventArgs e) => ShowPage(ReferenceEquals(sender, DriverTab));

    private void DriverBadge_Click(object sender, MouseButtonEventArgs e) => ShowDriverPage();

    /// <summary>本机每一项驱动的状态, 不联网。固态硬盘的固件版本只用来显示。</summary>
    private static (IReadOnlyList<DriverState> States, MachineInfo Machine) ReadLocalDrivers()
    {
        var machine = MachineInfo.Read();
        return (machine.WithDisplayVersions(DriverStateReader.Read()), machine);
    }

    /// <summary>面板启动后先列出本机每一项的版本, 这时不联网; 查过服务器之后再标出哪些可更新。</summary>
    private async Task LoadDriverStatesAsync()
    {
        try
        {
            var (states, _) = await System.Threading.Tasks.Task.Run(ReadLocalDrivers);
            _driverStates = states;
            if (_driverCheck is null && !_driverBusy)
                RenderDriverList(states, null);
        }
        catch (Exception e)
        {
            AppendLog("读取本机驱动状态失败: " + e.Message);
        }
    }

    /// <summary>向更新服务器查一遍, 刷新驱动更新页。</summary>
    private async Task CheckDriversAsync()
    {
        if (_driverBusy)
            return;
        _driverBusy = true;
        DriverCheckButton.IsEnabled = false;
        DriverSummary.Text = "正在检查…";
        try
        {
            var (states, result) = await System.Threading.Tasks.Task.Run(() =>
            {
                var (local, machine) = ReadLocalDrivers();
                return (local, DriverUpdateCheck.RunAsync(local, machine).GetAwaiter().GetResult());
            });
            _driverStates = states;
            _driverCheck = result;
            AppendLog($"驱动检查: 服务器有 {result.Offered.Count} 项, 可更新 {result.Updates.Count} 项");
            RenderDriverList(states, result);
        }
        catch (Exception e)
        {
            AppendLog("驱动检查失败: " + e.Message);
            DriverSummary.Text = "检查失败";
            ShowDriverHint(e.Message, danger: true);
        }
        finally
        {
            _driverBusy = false;
            DriverCheckButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 列出本机在位的每一项。还没有查询结果时状态都是“未检查”; 有结果时, 有新版本的项给出「更新」按钮,
    /// 没有可装的新版本的项标“已更新”。
    /// </summary>
    private void RenderDriverList(IReadOnlyList<DriverState> states, DriverCheckResult? result)
    {
        DriverListPanel.Children.Clear();
        _driverRows.Clear();
        var mono = (FontFamily)FindResource("MonoFont");
        var accent = (Brush)FindResource("Accent");
        var muted = (Brush)FindResource("Muted");
        var blue = (Brush)FindResource("Blue");
        var iconBrush = new SolidColorBrush(Color.FromRgb(0x1C, 0x2A, 0x4A));
        var separatorBrush = new SolidColorBrush(Color.FromRgb(0x1E, 0x27, 0x3C));
        var updates = result?.Updates.ToDictionary(update => update.State.Entry.Id) ?? new Dictionary<int, DriverUpdate>();
        var unreadable = result?.Unreadable.Select(state => state.Entry.Id).ToHashSet() ?? new HashSet<int>();

        for (var index = 0; index < states.Count; index++)
        {
            var state = states[index];
            updates.TryGetValue(state.Entry.Id, out var update);
            var firmware = state.Entry.Kind == DriverKind.Firmware;

            var row = new Grid { Height = 36, ToolTip = state.Entry.Package };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Background = iconBrush, VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = state.Entry.Short, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = blue,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            var name = new TextBlock { Text = state.Entry.Label, VerticalAlignment = VerticalAlignment.Center };
            var version = new TextBlock { FontFamily = mono, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            if (update is not null)
            {
                version.Inlines.Add(new Run(state.Version.Length > 0 ? state.Version : "未安装"));
                version.Inlines.Add(new Run(" → "));
                version.Inlines.Add(new Run(update.Offer.Version) { Foreground = (Brush)FindResource("Warn") });
            }
            else if (state.DisplayVersion.Length > 0)
            {
                version.Text = state.DisplayVersion;
                version.Foreground = muted;
            }
            else
            {
                version.Text = "—";
                version.Foreground = muted;
            }

            // 状态位: 换成按钮或文字时只替换这个容器的内容
            var slot = new Border { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0) };
            FrameworkElement status;
            if (update is not null && !firmware)
            {
                var button = new Button { Content = "更新", Height = 26, Padding = new Thickness(12, 0, 12, 0), FontSize = 12, Tag = update };
                button.Click += DriverUpdate_Click;
                status = button;
            }
            else if (update is not null)
            {
                // 固件的更新包怎么安装没有确认过, 这里只提示
                status = new TextBlock { Text = "固件, 需用官方工具", FontSize = 12, Foreground = (Brush)FindResource("Warn"), VerticalAlignment = VerticalAlignment.Center };
            }
            else if (result is null)
            {
                status = new TextBlock { Text = "未检查", FontSize = 12.5, Foreground = muted, VerticalAlignment = VerticalAlignment.Center };
            }
            else if (unreadable.Contains(state.Entry.Id))
            {
                status = new TextBlock { Text = "未比较", FontSize = 12.5, Foreground = muted, VerticalAlignment = VerticalAlignment.Center, ToolTip = "本机读不到这一项的当前版本, 没法判断有没有新版本" };
            }
            else
            {
                status = new TextBlock { Text = "已更新", FontSize = 12.5, Foreground = accent, VerticalAlignment = VerticalAlignment.Center };
            }
            slot.Child = status;

            Grid.SetColumn(name, 1);
            Grid.SetColumn(version, 2);
            Grid.SetColumn(slot, 3);
            row.Children.Add(icon);
            row.Children.Add(name);
            row.Children.Add(version);
            row.Children.Add(slot);
            if (index < states.Count - 1)
            {
                var line = new Border { Height = 1, Background = separatorBrush, VerticalAlignment = VerticalAlignment.Bottom };
                Grid.SetColumnSpan(line, 4);
                row.Children.Add(line);
            }
            DriverListPanel.Children.Add(row);
            _driverRows.Add(new DriverRow(state, version, slot));
        }

        var count = result?.Updates.Count ?? 0;
        // 没有查询结果时不动摘要: 列表里每一项已经写着“未检查”, 标题行保留“稍后自动检查”或“未检查”
        if (result is not null)
            DriverSummary.Text = $"共 {states.Count} 项, {(count > 0 ? $"{count} 项可更新" : "没有可更新的")}";
        DriverSummary.Foreground = (Brush)FindResource(count > 0 ? "Warn" : "Muted");
        DriverBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DriverBadgeText.Text = $"{count} 项驱动可更新";
        if (_driverRebootPending)
            ShowDriverHint("有驱动要重启后生效", danger: false, warning: true);
        else if (result is { Unreadable.Count: > 0 })
            ShowDriverHint("未比较(服务器有包): " + string.Join("、", result.Unreadable.Select(state => state.Entry.Label)), danger: false);
        else
            DriverHint.Visibility = Visibility.Collapsed;
    }

    private void ShowDriverHint(string text, bool danger, bool warning = false)
    {
        DriverHint.Text = text;
        DriverHint.Foreground = (Brush)FindResource(danger ? "Danger" : warning ? "Warn" : "Muted");
        DriverHint.Visibility = Visibility.Visible;
    }

    private async void DriverUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_driverBusy || sender is not Button { Tag: DriverUpdate update } button)
            return;
        var row = _driverRows.FirstOrDefault(item => item.State.Entry.Id == update.State.Entry.Id);
        _driverBusy = true;
        DriverCheckButton.IsEnabled = false;
        var refresh = false;
        try
        {
            var progress = new Progress<DriverProgress>(state => button.Content = state.Total > 0 ? $"{state.Text} {state.Done * 100 / state.Total}%" : state.Text);
            var package = await System.Threading.Tasks.Task.Run(() => DriverDownload.FetchAsync(update, progress));
            AppendLog($"驱动下载: {update.State.Entry.Label} {update.Offer.Version}, {package.Size:N0} 字节, 签名校验通过");
            button.Content = "安装…";
            var (step, outcome) = await DriverInstaller.RunAsync(update, package);
            if (!step.Ok)
            {
                ShowDriverHint(step.Detail ?? "没有装上", danger: true);
                return;
            }
            // 演练不运行安装程序, 所以没有结果; 流程走到底就算走通
            if (step.State == StepState.DryRun)
            {
                ShowDriverHint($"演练: 没有运行 {update.State.Entry.Label} 的安装程序", danger: false);
                return;
            }
            if (outcome is null)
            {
                ShowDriverHint("没有装上", danger: true);
                return;
            }
            refresh = true;
            _driverRebootPending |= outcome.RebootRequired;
            ShowDriverHint(outcome.AlreadyCurrent
                ? $"{update.State.Entry.Label} 已是这一版本{(outcome.RebootRequired ? ", 要重启后生效" : string.Empty)}"
                : $"已安装 {update.State.Entry.Label} {update.Offer.Version}{(outcome.RebootRequired ? ", 要重启后生效" : string.Empty)}", danger: false, warning: outcome.RebootRequired);
        }
        catch (Exception error)
        {
            AppendLog("驱动更新失败: " + error.Message);
            ShowDriverHint(error.Message, danger: true);
        }
        finally
        {
            if (row is not null)
            {
                button.Content = "更新";
                button.IsEnabled = true;
            }
            _driverBusy = false;
            DriverCheckButton.IsEnabled = true;
        }
        if (refresh)
            await CheckDriversAsync();
    }
}
