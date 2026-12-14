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
using HHelper.Services;
using HHelper.Tray;

namespace HHelper.UI;

public partial class MainWindow : Window
{
    private const int TrayGap = 10;
    /// <summary>留给界面快照的日志行数上限。</summary>
    private const int MaxLogEntries = 400;

    private readonly TrayIcon _tray;
    /// <summary>日志行的文本。面板不显示日志; 界面快照不写日志文件, 只能从这里取。</summary>
    private readonly List<string> _log = new();
    private readonly DispatcherTimer _sliderDebounce;
    private HardwareSnapshot? _latest;
    private string? _firmware;
    private bool _syncingControls;
    private int _enforcedLimitAtStart;
    private DateTime _lastManagerCheck = DateTime.MinValue;
    private string[] _managerProcesses = Array.Empty<string>();
    /// <summary>在途的管家进程查询; 读到结果后清空。</summary>
    private System.Threading.Tasks.Task<string[]>? _managerQuery;

    /// <summary>驱动更新页里的一行: 这一项在本机的状态, 以及版本栏与状态栏的控件。</summary>
    private sealed record DriverRow(DriverState State, TextBlock Version, Border Status);

    private readonly List<DriverRow> _driverRows = new();
    private IReadOnlyList<DriverState> _driverStates = Array.Empty<DriverState>();
    /// <summary>最近一次向更新服务器查到的结果; 没查过时为 null。</summary>
    private DriverCheckResult? _driverCheck;
    /// <summary>驱动的检查、下载或安装正在进行。</summary>
    private bool _driverBusy;
    /// <summary>后台线程送来的最新快照; 后台线程只写, 界面的线程取走后清空。</summary>
    private HardwareSnapshot? _pendingSnapshot;

    /// <summary>后台线程要界面做的事, 按放下的先后顺序执行。</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _pendingUi = new();

    /// <summary>界面线程取走后台线程送来的东西的窗口定时器。</summary>
    private const uint PumpTimerId = 1;
    private const uint PumpMilliseconds = 200;
    private const int WmTimer = 0x0113;
    private const int WmSettingChange = 0x001A;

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

    /// <summary>
    /// WM_TIMER: 定时器消息由界面线程自己的消息循环在空闲时给出, 不需要别的线程来唤醒。
    /// WM_SETTINGCHANGE: 系统主题变了, 跟随系统时换调色板。
    /// </summary>
    private IntPtr PumpHook(IntPtr window, int message, IntPtr wparam, IntPtr lparam, ref bool handled)
    {
        if (message == WmTimer && (uint)wparam == PumpTimerId)
        {
            if (Interlocked.Exchange(ref _pendingSnapshot, null) is { } snapshot)
                Render(snapshot);
            while (_pendingUi.TryDequeue(out var action))
                action();
        }
        else if (message == WmSettingChange && System.Runtime.InteropServices.Marshal.PtrToStringUni(lparam) == "ImmersiveColorSet")
        {
            ThemeManager.Apply(App.Host!.Config);
            SyncAccentSwatches();
        }
        return IntPtr.Zero;
    }

    /// <summary>界面首次布局完成, 此后窗口位置才可用。</summary>
    public event Action? Ready;

    public MainWindow(TrayIcon tray)
    {
        InitializeComponent();
        _tray = tray;
        AppendLog(ActionGate.DryRun
            ? "演练模式: 所有写操作只记录不执行。"
            : "档位、显卡模式、自定义风扇、刷新率、充电上限与频率上限的改动会直接下发到硬件。");
        if (LogBook.Enabled)
            AppendLog($"日志文件: {LogBook.FilePath}");
        if (App.Host!.Config.LoadNote is { } loadNote)
            AppendLog(loadNote);

        BuildAccentSwatches();
        SyncAccentSwatches();
        _syncingControls = true;
        AutoStartCheck.IsChecked = App.Host!.Settings.AutoStart;
        StartMinimizedCheck.IsChecked = App.Host.Config.StartMinimized;
        CloseToTrayCheck.IsChecked = App.Host.Config.CloseToTray;
        RestoreTierCheck.IsChecked = App.Host.Config.RestoreTierOnStart;
        ConfirmGpuCheck.IsChecked = App.Host.Config.ConfirmGpuSwitch;
        BatteryRefreshCheck.IsChecked = App.Host.Config.BatteryRefreshRate > 0;
        DriverAutoCheck.IsChecked = App.Host.Config.CheckDriversOnStart;
        DriverAutoCheckSetting.IsChecked = App.Host.Config.CheckDriversOnStart;
        DriverSummary.Text = App.Host.Config.CheckDriversOnStart ? "稍后自动检查" : "未检查";
        AcTierBox.ItemsSource = PowerTierChoices(onAc: true);
        BatteryTierBox.ItemsSource = PowerTierChoices(onAc: false);
        AcTierBox.SelectedItem = PowerTierLabel(App.Host.Config.AcTier);
        BatteryTierBox.SelectedItem = PowerTierLabel(App.Host.Config.BatteryTier);
        _syncingControls = false;
        SyncThemeButtons();

        // 界面只经 host 做操作。后端的消息从后台线程来时, 由界面线程的定时器 (PumpHook) 取走: 独显被系统移除的途中,
        // 从后台线程唤醒界面线程的调用要到移除结束才返回, 面板的采集线程会被它拖住
        App.Host!.Events += message =>
        {
            if (Dispatcher.CheckAccess())
                OnBackendEvent(message);
            else
                _pendingUi.Enqueue(() => OnBackendEvent(message));
        };
        App.Host.Monitor.Updated += snapshot => Volatile.Write(ref _pendingSnapshot, snapshot);
        foreach (var note in App.Host.Monitor.StartupNotes)
            AppendLog(note);
        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) => KillTimer(new System.Windows.Interop.WindowInteropHelper(this).Handle, PumpTimerId);

        _sliderDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _sliderDebounce.Tick += (_, _) =>
        {
            _sliderDebounce.Stop();
            ApplyGpuLimits();
        };

        if (TimerResolution.Current100Ns() is { } resolution && resolution < TimerResolution.Default100Ns)
            AppendLog(TimerResolution.Describe());

        _ = LoadDriverStatesAsync();
        BuildRefreshButtons();
        UpdatePrivilegeBadge();

        ContentRendered += (_, _) =>
        {
            PlaceNearTray();
            Ready?.Invoke();
            if (App.Host!.Config.RestoreTierOnStart && App.Host.Config.LastTier is { } tier && !ActionGate.DryRun)
                _ = ApplyTierAsync(tier);
            // 快照模式不写日志文件, 只渲染界面, 也不联网; 启动后等硬件监控先稳定下来再查
            if (LogBook.Enabled && App.Host.Config.CheckDriversOnStart)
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

    /// <summary>后端的一条消息到了界面线程: 记进日志; 显卡切换的进度同时留给显卡模式卡片显示。</summary>
    private void OnBackendEvent(OpEvent message)
    {
        if (message.Kind == OpEventKind.Progress)
            _gpuProgress = message.Text;
        var mark = message.Step switch
        {
            StepState.DryRun => "演练",
            StepState.Failed => "失败",
            _ => "信息",
        };
        AppendToLog(mark, message.Text);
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
            await App.Host!.GpuModes.SwitchAsync(GpuMode.Hybrid, snapshot);
        // 驱动更新页用本机的真实版本加编的查询结果渲染一遍: 演示不联网
        if ((await App.Host!.Drivers.ReadLocalAsync()).States is var demoStates)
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
        var elevated = App.Host!.Monitor.IsElevated;
        PrivilegeText.Text = elevated ? "管理员" : "标准权限";
        ElevateButton.Visibility = elevated ? Visibility.Collapsed : Visibility.Visible;
        PrivilegeHint.Text = elevated ? "已以管理员身份运行" : "标准权限下读不到 CPU 封装功耗，多数写操作会失败";
    }

    private void BuildRefreshButtons()
    {
        // 读不到内屏可选的刷新率时给出本机内屏的三档
        IReadOnlyList<uint> rates = App.Host!.Display.RefreshRates();
        if (rates.Count == 0)
            rates = new List<uint> { 60, 120, 165 };
        RefreshPanel.Children.Clear();
        RefreshPanel.Columns = rates.Count;
        foreach (var rate in rates)
        {
            var button = new ToggleButton
            {
                Style = (Style)FindResource("Segment"),
                Content = $"{rate} Hz",
                Tag = rate,
            };
            button.Click += Refresh_Click;
            RefreshPanel.Children.Add(button);
        }
    }

    private static string Temp(int? value) => value?.ToString() ?? "--";

    private static string Watts(double? value) => value is { } w ? w.ToString("F1") : "--";

    /// <summary>把若干段文字拼进状态栏的一格: 分隔点用次要色, 其余用正文色。</summary>
    private static void Fill(TextBlock target, params (string Text, bool Muted)[] parts)
    {
        var muted = (Brush)target.FindResource("Fg3");
        target.Inlines.Clear();
        foreach (var (text, isMuted) in parts)
        {
            var run = new Run(text);
            if (isMuted)
                run.Foreground = muted;
            target.Inlines.Add(run);
        }
    }

    private void Render(HardwareSnapshot s)
    {
        _latest = s;
        if (_firmware is null || FirmwareText.Text == "BIOS --")
        {
            _firmware = App.Host!.FirmwareVersion() ?? "--";
            FirmwareText.Text = $"BIOS {_firmware}";
        }

        // ── 状态条 ──
        var fans = s.Fan0Rpm is null && s.Fan1Rpm is null ? "风扇 --" : $"风扇 {s.Fan0Rpm ?? 0}/{s.Fan1Rpm ?? 0}";
        Fill(CpuTele, ($"{Temp(s.CpuTemperature)}°C", false), (" · ", true), ($"{Watts(s.CpuPackageWatts)} W", false), (" · ", true), (fans, false));
        if (s.Nvidia is { } gpu)
            Fill(GpuTele, ($"{gpu.TemperatureC}°C", false), (" · ", true), ($"{gpu.PowerWatts:F1} W", false), (" · ", true),
                ($"P{gpu.PerfState} {gpu.GraphicsClockMhz} MHz", false), (" · ", true), ($"{gpu.GpuUtilization}%", false));
        else
            Fill(GpuTele, (s.GpuMissingText, false));
        if (s.Battery is { } battery)
        {
            var parts = new List<(string, bool)> { ($"{battery.Percent:F0}%", false), (" · ", true) };
            if (battery.OnAc)
            {
                parts.Add(("接适配器", false));
                if (s.AcWatts is > 0)
                    parts.Add(($" {s.AcWatts} W", false));
            }
            else
            {
                parts.Add(("电池供电", false));
                parts.Add((" · ", true));
                parts.Add(($"整机 {battery.SystemWatts:F1} W", false));
                if (battery.RuntimeLeft is { } left)
                    parts.Add((" · ", true));
                if (battery.RuntimeLeft is { } span)
                    parts.Add(($"续航 {(int)span.TotalHours} 小时 {span.Minutes:00} 分", false));
            }
            Fill(BatteryTele, parts.ToArray());
        }
        else
            Fill(BatteryTele, ("--", false));
        Fill(StateTele,
            (s.ModeText + (s.ModeSwitching ? "(切换中)" : ""), false), (" · ", true),
            ($"独显{s.DgpuText}", false), (" · ", true),
            (TierService.OverlayName(s.Overlay), false));
        StateTele.ToolTip = $"电源方案 {s.ActiveScheme ?? "--"} · 电源滑块 {TierService.OverlayName(s.Overlay)} · 内屏由{s.InternalPanelText}输出";

        // ── 显卡模式 ──
        var detected = GpuModeService.Detect(s);
        if (App.Host!.GpuModes.SwitchingTo is { } target)
        {
            GpuModeText.Text = $"切换中：正在切到{GpuSwitchPlan.Name(target)}";
            if (_gpuFailure is null)
                SetNote(GpuDot, GpuHint, _gpuProgress ?? "正在切换…", Tone.Plain);
        }
        else
        {
            GpuModeText.Text = $"当前：{(detected is { } mode ? GpuSwitchPlan.Name(mode) : "切换中或未知")}";
            if (_gpuFailure is null)
                SetNote(GpuDot, GpuHint, detected switch
                {
                    GpuMode.Hybrid => "独显保持可用，内屏由核显输出。4060 空闲时功耗偏高，不需要它时用「集显」更省电。",
                    GpuMode.Eco => "独显已弹出，整机功耗最低。需要独显时点「混合」，接入一般只需几秒。",
                    GpuMode.DgpuDirect => "内屏由独显输出，延迟最低。",
                    _ => "独显状态与内屏显示源不在三种模式之内，点任一模式可归位。",
                }, Tone.Plain);
        }

        // ── 屏幕刷新率 ──
        if (_refreshFailure is null)
            SetNote(RefreshDot, PanelText, $"内屏 {s.RefreshHz} Hz · 由 {s.InternalPanelText} 输出。锁屏期间系统不接受变更，解锁后再点。", Tone.Plain);

        // ── 4060 限制 ──
        var adjustable = s.Nvidia is { PowerLimitAdjustable: true };
        if (s.Nvidia is { EnforcedLimitMilliwatts: > 0 } seen && _enforcedLimitAtStart == 0)
            _enforcedLimitAtStart = seen.EnforcedLimitMilliwatts;
        PowerSlider.Visibility = adjustable ? Visibility.Visible : Visibility.Collapsed;
        PowerNote.Visibility = adjustable ? Visibility.Collapsed : Visibility.Visible;
        if (!adjustable)
            PowerText.Text = s.Nvidia is { EnforcedLimitMilliwatts: > 0 } shown ? $"{shown.EnforcedLimitWatts:F0} W" : "--";
        GpuLockText.Text = s.Nvidia is { } n
            ? $"P0 固有范围 {n.P0MinClockMhz}~{n.P0MaxClockMhz} MHz · {(n.LockedMaxMhz > 0 ? $"已锁定 {n.LockedMinMhz}~{n.LockedMaxMhz} MHz" : "未锁定")}"
            : "独显不在位；频率上限会在它重新在位后下发";

        // ── 充电上限 ──
        var chargeParts = new List<string>();
        if (s.Charge is { } charge)
            chargeParts.Add($"{charge.Start}% 起充、{charge.Stop}% 停充");
        if (s.Battery is { } b)
            chargeParts.Add($"{b.RemainingMilliwattHours / 1000.0:F1} / {b.FullChargedMilliwattHours / 1000.0:F1} Wh · 健康度 {b.Health:F1}%");
        ChargeText.Text = chargeParts.Count > 0 ? string.Join(" · ", chargeParts) : "写入 BIOS，断电重启后仍有效";

        SyncSelections(s, detected);
        if (!_tierSummaryWritten && App.Host.Tiers.Current is null)
            SetNote(TierDot, TierSummary, App.Host.Tiers.DescribeCurrent(s, _shownTier), Tone.Plain);
        RenderFan(s);
        // 列出进程的系统调用有时要等独显被移除结束才返回 (见过 160 秒), 所以放在线程池上, 同一时间最多一个在途,
        // 没有新的结果时沿用上一次的。独显弹出或接入的途中不发起查询
        if ((DateTime.Now - _lastManagerCheck).TotalSeconds >= 5 && _managerQuery is null && s.Dgpu is not (DgpuState.Ejecting or DgpuState.Inserting))
        {
            _lastManagerCheck = DateTime.Now;
            _managerQuery = System.Threading.Tasks.Task.Run(() => HHelperHost.RunningManagerProcesses().ToArray());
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
        NoteExternalModeChange(s);
        _tray.SetTooltip($"H-Helper · {TierName()}\nCPU {Temp(s.CpuTemperature)}°C  4060 {(s.Nvidia is { } g ? g.PowerWatts.ToString("F1") + " W" : "不在位")}");
        // 同一个错误每秒都会出现在快照里, 只在内容变化时记一次
        if (!ActionGate.DryRun && s.BiosError is { } biosError && biosError != _lastBiosError)
            AppendLog($"BIOS 通道: {biosError}");
        _lastBiosError = s.BiosError;
    }

    private string? _lastBiosError;

    private string TierName() => (App.Host!.Tiers.Current ?? _shownTier) is { } tier ? PerformanceModes.Default(tier).Name : "自动";

    private const string NoAutoTier = "不自动切换";

    private static string[] PowerTierChoices(bool onAc) =>
        onAc ? [NoAutoTier, "静音", "均衡", "性能", "Turbo"] : [NoAutoTier, "静音", "均衡", "性能"];

    private static string PowerTierLabel(PerformanceTier? tier) => tier is { } value ? PerformanceModes.Default(value).Name : NoAutoTier;

    private static PerformanceTier? PowerTierFromLabel(string label) =>
        PerformanceModes.Defaults.FirstOrDefault(p => p.Name == label)?.Tier;

    /// <summary>说明文字的语气: 决定文字与前面那个圆点的颜色。</summary>
    private enum Tone { Plain, Ok, Warn, Danger }

    private static void SetNote(Border dot, TextBlock text, string content, Tone tone)
    {
        text.Text = content;
        text.Style = (Style)text.FindResource(tone switch { Tone.Ok => "NoteOk", Tone.Warn => "NoteWarn", Tone.Danger => "NoteDanger", _ => "Note" });
        dot.Style = (Style)dot.FindResource(tone switch { Tone.Ok => "DotOk", Tone.Warn => "DotWarn", Tone.Danger => "DotDanger", _ => "Dot" });
    }

    private static Tone ToneFor(Outcome outcome) => outcome switch
    {
        Outcome.Done => Tone.Ok,
        Outcome.Partial => Tone.Warn,
        Outcome.Failed => Tone.Danger,
        _ => Tone.Plain,
    };

    /// <summary>
    /// 选定某个供电方式下的档位后立即应用, 前提是当前正处在该供电方式下;
    /// 否则留到供电方式变化时再应用。
    /// </summary>
    private async void PowerTier_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || AcTierBox.SelectedItem is not string ac || BatteryTierBox.SelectedItem is not string battery)
            return;
        var host = App.Host!;
        var saved = host.Settings.Update(settings =>
        {
            settings.AcTier = PowerTierFromLabel(ac);
            settings.BatteryTier = PowerTierFromLabel(battery);
        });
        if (!saved.Ok)
            AppendLog(saved.Message);
        if (_latest?.Battery is { OnAc: var onAc })
            await host.Tiers.ApplyForPowerAsync(onAc);
    }

    /// <summary>固件性能模式被别的程序改掉时, 把后端给的提示显示在档位说明里。</summary>
    private void NoteExternalModeChange(HardwareSnapshot s)
    {
        if (App.Host!.Tiers.ExternalModeChange(s) is { } note)
        {
            AppendLog(note);
            SetNote(TierDot, TierSummary, note, Tone.Warn);
        }
    }

    /// <summary>面板与托盘上显示的档位: H-Helper 下发的, 没有下发过时按硬件当前的状态识别。</summary>
    private PerformanceTier? _shownTier;

    /// <summary>显卡切换过程中最近的一条进度说明, 切换进行中显示在显卡模式卡片里。</summary>
    private string? _gpuProgress;
    /// <summary>显卡切换没有成功时的原因; 一直显示到下一次点显卡模式。</summary>
    private string? _gpuFailure;
    /// <summary>刷新率切换没有成功时的原因; 一直显示到下一次点刷新率。</summary>
    private string? _refreshFailure;

    /// <summary>档位说明已经写入过下发结果。此后它归下发结果所有, 不跟着硬件当前状态改写。</summary>
    private bool _tierSummaryWritten;

    private void SyncSelections(HardwareSnapshot s, GpuMode? detected)
    {
        // 固件切换途中的读数还在旧档位与新档位之间, 不拿来识别
        if (!s.ModeSwitching && !App.Host!.Tiers.Busy)
            _shownTier = App.Host.Tiers.Detect(s);
        // 切换进行中显示目标: 独显接回之后、内屏切过去之前, 硬件短暂处于混合模式
        var shownMode = App.Host!.GpuModes.SwitchingTo ?? detected;
        foreach (var card in TierPanel.Children.OfType<ToggleButton>())
            card.IsChecked = Enum.TryParse<PerformanceTier>(card.Tag as string, out var tier) && _shownTier == tier;
        foreach (var row in ModePanel.Children.OfType<ToggleButton>())
            row.IsChecked = Enum.TryParse<GpuMode>(row.Tag as string, out var mode) && shownMode == mode;
        foreach (var button in RefreshPanel.Children.OfType<ToggleButton>())
            button.IsChecked = button.Tag is uint hz && s.RefreshHz == hz;
        foreach (var button in ChargePanel.Children.OfType<ToggleButton>())
            button.IsChecked = button.Tag is int limit && s.Charge?.Stop == limit;
    }

    /// <summary>
    /// 自定义风扇: 选中的档位、固件当前选中的表, 以及这个选择现在是否在生效。
    /// 面板手里的读数采集于补发之前时, 会与设置短暂不一致。
    /// </summary>
    private void RenderFan(HardwareSnapshot s)
    {
        var host = App.Host!;
        var level = host.Tiers.CustomFan;
        _syncingControls = true;
        foreach (var button in FanLevelPanel.Children.OfType<ToggleButton>())
            button.IsChecked = button.Tag as string == (level is null ? "Fan:Auto" : "Fan:" + level);
        _syncingControls = false;
        FanHint.Text = host.Tiers.DescribeFan(s, _managerProcesses.Length > 0);
    }

    private async void FanLevel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag } && tag.StartsWith("Fan:") && Enum.TryParse<FanLevel>(tag[4..], out var level))
            await SetCustomFanAsync(level);
    }

    private async void FanAuto_Click(object sender, RoutedEventArgs e) => await SetCustomFanAsync(null);

    /// <summary>选手动风扇档位, 面板按钮与托盘菜单共用; 结果写进日志。</summary>
    public async Task SetCustomFanAsync(FanLevel? level)
    {
        var result = await App.Host!.Tiers.SetCustomFanAsync(level);
        foreach (var note in result.Notes)
            AppendLog("自定义风扇: " + note);
        if (!result.Ok)
            AppendLog(result.Message);
        if (_latest is { } snapshot)
            RenderFan(snapshot);
    }

    // ---- 窗口 ----

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!App.Host!.Config.CloseToTray)
            return;
        e.Cancel = true;
        HideToTray();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => HideToTray();

    private void Exit_Click(object sender, RoutedEventArgs e) => App.ExitApplication();

    // ---- 性能档位 ----

    private async void Tier_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag } && Enum.TryParse<PerformanceTier>(tag, out var tier))
            await ApplyTierAsync(tier);
    }

    /// <summary>整档下发, 结果写进档位说明; 面板按钮、托盘菜单与供电变化时的自动切换共用。</summary>
    public async Task ApplyTierAsync(PerformanceTier tier)
    {
        var host = App.Host!;
        var result = await host.Tiers.ApplyAsync(tier, _latest?.Battery);
        if (result.Outcome == Outcome.Skipped)
        {
            AppendLog(result.Message);
            return;
        }
        var profile = result.Value ?? host.Tiers.Resolve(tier);
        // 本档的频率上限已经下发(本档不限制时, 旧的锁定已被解除), 滑条跟着走; 独显不在位时滑条保留下发的目标值
        _syncingControls = true;
        ClockSlider.Value = ClockScale.ToPosition(profile.GpuClockMaxMhz);
        _syncingControls = false;
        SetNote(TierDot, TierSummary, result.Message, ToneFor(result.Outcome));
        _tierSummaryWritten = true;
        if (_latest is { } snapshot)
            SyncSelections(snapshot, GpuModeService.Detect(snapshot));
    }

    /// <summary>交还给固件管理, 结果写进档位说明; 面板按钮与托盘菜单共用。</summary>
    public async Task RestoreAutomaticAsync()
    {
        var result = await App.Host!.Tiers.RestoreAutomaticAsync();
        SetNote(TierDot, TierSummary, result.Message, ToneFor(result.Outcome));
        _tierSummaryWritten = true;
        if (_latest is { } current)
            SyncSelections(current, GpuModeService.Detect(current));
    }

    private async void CustomTier_Click(object sender, RoutedEventArgs e)
    {
        var tier = App.Host!.Tiers.Current ?? PerformanceTier.Balanced;
        var dialog = new CustomTierWindow(tier) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            if (dialog.Saved is { Ok: false } saved)
                AppendLog(saved.Message);
            await ApplyTierAsync(tier);
        }
    }

    private async void RestoreAuto_Click(object sender, RoutedEventArgs e) => await RestoreAutomaticAsync();

    // ---- 显卡模式 ----

    private async void GpuMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag } || !Enum.TryParse<GpuMode>(tag, out var mode) || _latest is null)
            return;
        var host = App.Host!;
        // 面板手里的快照可能采集于切换完成之前, 切换进行中再点会按过期的状态判断
        if (host.GpuModes.Busy)
        {
            AppendLog("上一次显卡切换还在进行, 等它结束后再点");
            return;
        }
        _gpuFailure = null;
        var plan = host.GpuModes.Plan(mode, _latest);
        if (plan.AlreadyThere)
        {
            AppendLog($"已经是 {plan.TargetName} 模式");
            return;
        }
        if (!ActionGate.DryRun && App.Host!.Config.ConfirmGpuSwitch)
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
        var result = await host.GpuModes.SwitchAsync(mode, _latest);
        if (!result.Ok)
        {
            _gpuFailure = result.Message;
            SetNote(GpuDot, GpuHint, result.Message, ToneFor(result.Outcome));
        }
    }

    // ---- 屏幕刷新率与充电上限 ----

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: uint hz })
            return;
        _refreshFailure = null;
        var result = await App.Host!.Display.SetRefreshRateAsync(hz);
        if (result.Ok)
            return;
        _refreshFailure = result.Message;
        AppendLog(result.Message);
        SetNote(RefreshDot, PanelText, result.Message, ToneFor(result.Outcome));
    }

    private async void Charge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag } || !tag.StartsWith("Charge:") || !int.TryParse(tag.AsSpan("Charge:".Length), out var limit))
            return;
        var result = await App.Host!.Charge.SetLimitAsync(limit);
        if (!result.Ok)
            AppendLog(result.Message);
    }

    // ---- 4060 限制 ----

    private async void ResetGpu_Click(object sender, RoutedEventArgs e)
    {
        var host = App.Host!;
        var adjustable = host.Monitor.Nvidia is { PowerLimitAdjustable: true };
        var restoreLimit = adjustable && host.GpuLimits.PowerLimitWatts is >= 5;
        _syncingControls = true;
        ClockSlider.Value = 0;
        PowerSlider.Value = adjustable ? _enforcedLimitAtStart / 1000.0 : 0;
        _syncingControls = false;
        var result = await host.GpuLimits.SetAsync(null, restoreLimit ? _enforcedLimitAtStart / 1000 : null);
        if (!result.Ok)
            AppendLog(result.Message);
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

    private async void ApplyGpuLimits()
    {
        var host = App.Host!;
        var watts = host.Monitor.Nvidia is { PowerLimitAdjustable: true } && (int)PowerSlider.Value >= 5 ? (int)PowerSlider.Value : (int?)null;
        var result = await host.GpuLimits.SetAsync(ClockScale.ToMhz((int)ClockSlider.Value), watts);
        if (!result.Ok)
            AppendLog(result.Message);
    }

    // ---- 设置页 ----

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        var enabled = AutoStartCheck.IsChecked == true;
        var result = App.Host!.Settings.SetAutoStart(enabled);
        if (result.Ok)
            return;
        AppendLog(result.Message);
        _syncingControls = true;
        AutoStartCheck.IsChecked = !enabled;
        _syncingControls = false;
    }

    private void StartMinimized_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        var saved = App.Host!.Settings.Update(settings => settings.StartMinimized = StartMinimizedCheck.IsChecked == true);
        if (!saved.Ok)
            AppendLog(saved.Message);
    }

    private void CloseToTray_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        var saved = App.Host!.Settings.Update(settings => settings.CloseToTray = CloseToTrayCheck.IsChecked == true);
        if (!saved.Ok)
            AppendLog(saved.Message);
    }

    private void RestoreTier_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        var saved = App.Host!.Settings.Update(settings => settings.RestoreTierOnStart = RestoreTierCheck.IsChecked == true);
        if (!saved.Ok)
            AppendLog(saved.Message);
    }

    private void ConfirmGpu_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        var saved = App.Host!.Settings.Update(settings => settings.ConfirmGpuSwitch = ConfirmGpuCheck.IsChecked == true);
        if (!saved.Ok)
            AppendLog(saved.Message);
    }

    private void BatteryRefresh_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        var host = App.Host!;
        var saved = host.Settings.SetBatteryRefresh(BatteryRefreshCheck.IsChecked == true, host.Display.RefreshRates());
        if (!saved.Ok)
            AppendLog(saved.Message);
        if (_latest?.Battery is { OnAc: false } && host.Config.BatteryRefreshRate > 0)
            _ = host.Automation.SwitchRefreshForPowerAsync(false);
    }

    /// <summary>驱动页与设置页各有一个开关, 改一处两处一起动。</summary>
    private void DriverAutoCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        var enabled = (sender as CheckBox)?.IsChecked == true;
        var saved = App.Host!.Settings.Update(settings => settings.CheckDriversOnStart = enabled);
        if (!saved.Ok)
            AppendLog(saved.Message);
        _syncingControls = true;
        DriverAutoCheck.IsChecked = enabled;
        DriverAutoCheckSetting.IsChecked = enabled;
        _syncingControls = false;
        if (_driverCheck is null && !_driverBusy)
            DriverSummary.Text = enabled ? "稍后自动检查" : "未检查";
    }

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        if (App.RestartElevated(ActionGate.DryRun, false))
            App.ExitApplication();
        else
            AppendLog("提权被取消或失败; 未提权时读不到 CPU 封装功耗");
    }

    // ---- 外观 ----

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag } || !tag.StartsWith("Theme:") || !Enum.TryParse<ThemeChoice>(tag.AsSpan("Theme:".Length), out var mode))
            return;
        var saved = App.Host!.Settings.Update(settings => settings.Theme = mode);
        if (!saved.Ok)
            AppendLog(saved.Message);
        ThemeManager.Apply(App.Host.Config);
        SyncThemeButtons();
        SyncAccentSwatches();
    }

    private void SyncThemeButtons()
    {
        var mode = App.Host!.Config.Theme;
        foreach (var button in ThemePanel.Children.OfType<ToggleButton>())
            button.IsChecked = button.Tag as string == "Theme:" + mode;
    }

    private void BuildAccentSwatches()
    {
        AccentPanel.Children.Clear();
        for (var index = 0; index < ThemeManager.PresetNames.Length; index++)
        {
            var swatch = new ToggleButton
            {
                Style = (Style)FindResource("Swatch"),
                Tag = index,
                ToolTip = ThemeManager.PresetNames[index],
            };
            swatch.Click += Accent_Click;
            AccentPanel.Children.Add(swatch);
        }
    }

    /// <summary>色块的颜色跟着主题走, 选中状态跟着配置走。</summary>
    private void SyncAccentSwatches()
    {
        var dark = ThemeManager.IsDark;
        var index = 0;
        foreach (var swatch in AccentPanel.Children.OfType<ToggleButton>())
        {
            swatch.Background = new SolidColorBrush(dark ? ThemeManager.PresetDark[index] : ThemeManager.PresetLight[index]);
            swatch.IsChecked = App.Host!.Config.AccentPreset == index;
            index++;
        }
    }

    private void Accent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: int preset })
            return;
        var saved = App.Host!.Settings.Update(settings => settings.AccentPreset = preset);
        if (!saved.Ok)
            AppendLog(saved.Message);
        ThemeManager.Apply(App.Host.Config);
        SyncAccentSwatches();
    }

    private void AccentCustom_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ColorPickerWindow(ThemeManager.Accent) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;
        var saved = App.Host!.Settings.Update(settings =>
        {
            settings.AccentPreset = -1;
            settings.AccentCustom = dialog.ColorHex;
        });
        if (!saved.Ok)
            AppendLog(saved.Message);
        ThemeManager.Apply(App.Host.Config);
        SyncAccentSwatches();
    }

    // ---- 页签 ----

    /// <summary>切换页签: performance(默认)、drivers、settings。</summary>
    public void ShowTab(string? tab)
    {
        var page = tab switch { "drivers" => 1, "settings" => 2, _ => 0 };
        PerformanceTab.IsChecked = page == 0;
        DriverTab.IsChecked = page == 1;
        SettingsTab.IsChecked = page == 2;
        PerformancePage.Visibility = page == 0 ? Visibility.Visible : Visibility.Collapsed;
        DriverPage.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowDriverPage() => ShowTab("drivers");

    private void Tab_Click(object sender, RoutedEventArgs e) => ShowTab((sender as ToggleButton)?.Tag as string);

    // ---- 驱动更新页 ----

    private async void DriverCheck_Click(object sender, RoutedEventArgs e) => await CheckDriversAsync();

    /// <summary>面板启动后先列出本机每一项的版本, 这时不联网; 查过服务器之后再标出哪些可更新。</summary>
    private async Task LoadDriverStatesAsync()
    {
        try
        {
            var states = (await App.Host!.Drivers.ReadLocalAsync()).States;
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
            var (result, local) = await App.Host!.Drivers.CheckAsync();
            var states = local.States;
            _driverStates = states;
            _driverCheck = result;
            AppendLog($"驱动检查: 服务器有 {result.Offered.Count} 项, 可更新 {result.Updates.Count} 项");
            RenderDriverList(states, result);
        }
        catch (Exception e)
        {
            AppendLog("驱动检查失败: " + e.Message);
            DriverSummary.Text = "检查失败";
            ShowDriverHint(new DriverNotice(DriverHintKind.Danger, e.Message));
        }
        finally
        {
            _driverBusy = false;
            DriverCheckButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 列出本机在位的每一项。每一项显示什么由后端给出 (Drivers.Describe): 有新版本的驱动给出「更新」按钮,
    /// 固件类只提示, 其余按检查结果标“未检查”“未比较”或“已更新”。
    /// </summary>
    private void RenderDriverList(IReadOnlyList<DriverState> states, DriverCheckResult? result)
    {
        DriverListPanel.Children.Clear();
        _driverRows.Clear();
        var page = App.Host!.Drivers.Describe(states, result);
        var line = (Brush)FindResource("Line");
        var fg = (Brush)FindResource("Fg");
        var fg2 = (Brush)FindResource("Fg2");
        var fg3 = (Brush)FindResource("Fg3");

        for (var index = 0; index < page.Items.Count; index++)
        {
            var item = page.Items[index];
            var row = new Grid { Height = 34, ToolTip = item.State.Entry.Package };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });

            var name = new TextBlock { Text = item.State.Entry.Label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            var version = new TextBlock { Style = (Style)FindResource("Mono"), Margin = new Thickness(12, 0, 0, 0) };
            version.Inlines.Add(new Run(item.LocalText) { Foreground = fg2 });
            if (item.OfferText is { } offer)
            {
                version.Inlines.Add(new Run(" → ") { Foreground = fg3 });
                version.Inlines.Add(new Run(offer) { Foreground = fg });
            }

            // 状态栏: 换成按钮或文字时只替换这个容器的内容
            var slot = new Border { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
            if (item.Status == DriverItemStatus.UpdateAvailable && item.Update is { } update)
            {
                var button = new Button { Content = "更新", Style = (Style)FindResource("GhostSmall"), Tag = update, HorizontalAlignment = HorizontalAlignment.Left };
                button.Click += DriverUpdate_Click;
                slot.Child = button;
            }
            else
            {
                var dotStyle = (Style)FindResource(item.Status switch
                {
                    DriverItemStatus.UpToDate => "DotOk",
                    DriverItemStatus.FirmwareUpdate => "DotWarn",
                    _ => "Dot",
                });
                var textStyle = (Style)FindResource(item.Status switch
                {
                    DriverItemStatus.FirmwareUpdate => "NoteWarn",
                    DriverItemStatus.UpToDate => "Label",
                    _ => "CardSide",
                });
                slot.Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    ToolTip = item.StatusTip,
                    Children =
                    {
                        new Border { Style = dotStyle, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) },
                        new TextBlock { Text = item.StatusText ?? string.Empty, Style = textStyle, Margin = new Thickness(0) },
                    },
                };
            }

            Grid.SetColumn(version, 1);
            Grid.SetColumn(slot, 2);
            row.Children.Add(name);
            row.Children.Add(version);
            row.Children.Add(slot);
            if (index < page.Items.Count - 1)
            {
                var separator = new Border { Height = 1, Background = line, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 12, 0) };
                Grid.SetColumnSpan(separator, 3);
                row.Children.Add(separator);
            }
            DriverListPanel.Children.Add(row);
            _driverRows.Add(new DriverRow(item.State, version, slot));
        }

        // 没有查询结果时不动摘要: 列表里每一项已经写着“未检查”, 标题行保留“稍后自动检查”或“未检查”
        if (page.Summary is { } summary)
            DriverSummary.Text = summary;
        DriverBadge.Visibility = page.UpdateCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        DriverBadgeText.Text = page.UpdateCount.ToString();
        DriverBadge.ToolTip = page.BadgeText;
        if (page.Notice is { } notice)
            ShowDriverHint(notice);
        else
        {
            DriverDot.Visibility = Visibility.Collapsed;
            DriverHint.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>驱动更新页底部的一句提示: 装完的结果、要重启、没法比较的项。</summary>
    private void ShowDriverHint(DriverNotice notice)
    {
        var tone = notice.Kind switch
        {
            DriverHintKind.Danger => Tone.Danger,
            DriverHintKind.Warning => Tone.Warn,
            _ => Tone.Plain,
        };
        SetNote(DriverDot, DriverHint, notice.Text, tone);
        DriverDot.Visibility = Visibility.Visible;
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
            var result = await App.Host!.Drivers.UpdateAsync(update, progress);
            if (result.Outcome == Outcome.Failed)
            {
                ShowDriverHint(new DriverNotice(DriverHintKind.Danger, result.Message));
                return;
            }
            if (result.Outcome == Outcome.DryRun)
            {
                // 演练不运行安装程序, 所以没有结果; 流程走到底就算走通
                ShowDriverHint(new DriverNotice(DriverHintKind.Info, result.Message));
                return;
            }
            refresh = true;
            var outcome = result.Value;
            ShowDriverHint(new DriverNotice(outcome?.RebootRequired == true ? DriverHintKind.Warning : DriverHintKind.Info, result.Message));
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
