using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using HHelper.Config;
using HHelper.Core;
using HHelper.Modes;
using HHelper.Tray;
using HHelper.UI;

namespace HHelper;

public partial class App : Application
{
    /// <summary>
    /// 荣耀电脑管家的性能进程; 它们与本工具下发同一批硬件设置, 同时运行时会互相覆盖。
    /// 管家的主服务不在此列: 它自己不下发这些设置。
    /// </summary>
    private static readonly string[] ManagerProcesses = { "HnPerfPowerNexus", "HnPerformanceCenter", "HnPerfPowerTool" };

    private Mutex? _single;
    private TrayIcon? _tray;
    private MainWindow? _window;

    public static HardwareMonitor Monitor { get; private set; } = null!;

    public static AppConfig Config { get; private set; } = null!;

    public static ModeController Modes { get; private set; } = null!;

    public static GpuModeController GpuModes { get; private set; } = null!;

    /// <summary>最近一次硬件快照。</summary>
    public static HardwareSnapshot? Latest { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        if (args.Contains("--power-probe"))
        {
            var index = Array.IndexOf(args, "--power-probe");
            var secondsIndex = Array.IndexOf(args, "--seconds");
            var seconds = secondsIndex >= 0 && secondsIndex + 1 < args.Length && int.TryParse(args[secondsIndex + 1], out var parsed) ? Math.Clamp(parsed, 5, 600) : 20;
            var output = index + 1 < args.Length && !args[index + 1].StartsWith("--") ? args[index + 1] : Path.Combine(AppContext.BaseDirectory, "power-probe.txt");
            Shutdown(Command(() => PowerProbe.Run(output, seconds)));
            return;
        }

        if (args.Contains("--verify-reversible"))
        {
            Shutdown(Command(() => WriteVerify.Run(ArgumentAfter(args, "--verify-reversible") ?? Path.Combine(AppContext.BaseDirectory, "verify.txt"))));
            return;
        }

        if (args.Contains("--selfcheck"))
        {
            Shutdown(Command(() => SelfCheck.Run(ArgumentAfter(args, "--selfcheck"))));
            return;
        }

        if (args.Contains("--driver-check") || args.Contains("--driver-fetch") || args.Contains("--driver-install"))
        {
            // 询问更新服务器, 按开关决定是否下载、安装; 这次运行不改动配置文件, 记录也不写入日志文件
            Config = AppConfig.Load();
            ActionGate.DryRun = args.Contains("--dry");
            Config.Persist = false;
            LogBook.Enabled = false;
            Shutdown(Command(() => DriverCommand.Run(args)));
            return;
        }

        if (args.Contains("--apply-tier"))
        {
            // 不带 --dry 就是真实执行; 这次运行不改动配置文件, 记录也不写入日志文件
            Config = AppConfig.Load();
            ActionGate.DryRun = args.Contains("--dry");
            Config.Persist = false;
            LogBook.Enabled = false;
            Shutdown(Command(() => TierCommand.Run(args)));
            return;
        }

        if (args.Contains("--gpu-mode"))
        {
            // 不带 --dry 就是真实执行; 这次运行不改动配置文件, 记录也不写入日志文件
            Config = AppConfig.Load();
            ActionGate.DryRun = args.Contains("--dry");
            Config.Persist = false;
            LogBook.Enabled = false;
            CommandOffUiThread(() => GpuCommand.Run(args));
            return;
        }

        if (args.Contains("--fan-level"))
        {
            // 不带 --dry 就是真实执行; 这次运行不改动配置文件, 记录也不写入日志文件
            Config = AppConfig.Load();
            ActionGate.DryRun = args.Contains("--dry");
            Config.Persist = false;
            LogBook.Enabled = false;
            Shutdown(Command(() => FanCommand.Run(args)));
            return;
        }

        _single = new Mutex(true, "HHelper.SingleInstance", out var created);
        if (!created)
        {
            Shutdown();
            return;
        }

        var snapshotIndex = Array.IndexOf(args, "--snapshot");
        // 输出路径紧跟在这个开关后面。缺了路径不能按平常的界面启动: 那次运行既不保存设置也不写日志
        if (snapshotIndex >= 0 && ArgumentAfter(args, "--snapshot") is null)
        {
            MessageBox.Show("用法: H-Helper.exe --snapshot <图片路径.png> [--demo] [--tab drivers]\n\n补上快照图片的输出路径后重新运行。", "H-Helper 缺少快照的输出路径", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, eventArgs) =>
        {
            // 快照模式下没有人在窗口前, 错误直接落盘
            if (snapshotIndex >= 0 && args.Length > snapshotIndex + 1)
                File.AppendAllText(args[snapshotIndex + 1] + ".log", "未处理的错误: " + eventArgs.Exception + Environment.NewLine);
            else
                MessageBox.Show(eventArgs.Exception.Message, "H-Helper 发生未处理的错误", MessageBoxButton.OK, MessageBoxImage.Error);
            eventArgs.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, eventArgs) => eventArgs.SetObserved();

        Config = AppConfig.Load();
        ActionGate.DryRun = args.Contains("--dry");
        // 快照只是渲染界面: 演练流程里改动的档位不写入用户配置, 记录也不写入日志文件
        if (snapshotIndex >= 0)
        {
            Config.Persist = false;
            LogBook.Enabled = false;
        }

        Monitor = new HardwareMonitor();
        // 长驻实例才记下没有解除的频率锁定: 命令行任务结束时锁定是有意保留的
        if (Monitor.Nvidia is { } nvidia)
            nvidia.LockMarkerPath = Path.Combine(AppConfig.Folder, "clock-lock.txt");
        Monitor.Updated += snapshot => Latest = snapshot;
        Modes = new ModeController(Monitor, Config);
        GpuModes = new GpuModeController();
        Monitor.Start();

        _tray = new TrayIcon();
        _tray.LeftClick += ToggleWindow;
        _tray.MenuBuilder = BuildMenu;
        _tray.Command += OnTrayCommand;

        // 主窗口建不起来时必须退出, 否则程序只剩托盘图标挂在后台
        try
        {
            _window = new MainWindow(_tray);
        }
        catch (Exception error)
        {
            if (snapshotIndex >= 0 && args.Length > snapshotIndex + 1)
                File.WriteAllText(args[snapshotIndex + 1] + ".log", "主窗口创建失败: " + error);
            else
                MessageBox.Show(error.Message, "H-Helper 无法创建主窗口", MessageBoxButton.OK, MessageBoxImage.Error);
            _tray.Dispose();
            Shutdown();
            return;
        }
        _window.Ready += () =>
        {
            if (snapshotIndex >= 0 && args.Length > snapshotIndex + 1)
            {
                // 界面快照: 等几轮监控数据把界面填满后, 把窗口自身渲染成图片并退出
                var rounds = 0;
                var demo = args.Contains("--demo");
                var running = false;
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                timer.Tick += async (_, _) =>
                {
                    if (running || ++rounds < 5)
                        return;
                    running = true;
                    timer.Stop();
                    try
                    {
                        var report = new List<string>();
                        if (ArgumentAfter(args, "--tab") == "drivers")
                            _window.ShowDriverPage();
                        if (demo)
                            await _window.RunDemoAsync();
                        if (demo && App.Latest is { })
                        {
                            var folder = Path.GetDirectoryName(Path.GetFullPath(args[snapshotIndex + 1]))!;
                            var confirm = new ConfirmWindow("切换到 混合(独显在位, 内屏走核显)", new[] { "内屏显示输出 → 核显 (屏幕黑屏 1~2 秒)" }, new[] { "桌面与所有窗口将改由核显合成; 依赖独显直出的功能(如独显 G-SYNC)失效" });
                            report.Add("confirm " + UI.MainWindow.RenderDialogToPng(confirm, Path.Combine(folder, "ui_confirm.png")));
                            var custom = new CustomTierWindow(PerformanceTier.Balanced);
                            report.Add("custom " + UI.MainWindow.RenderDialogToPng(custom, Path.Combine(folder, "ui_custom.png")));
                        }
                        report.Insert(0, _window.RenderToPng(args[snapshotIndex + 1]));
                        File.WriteAllText(args[snapshotIndex + 1] + ".log", string.Join(Environment.NewLine, report) + Environment.NewLine + string.Join(Environment.NewLine, _window.LogLines));
                    }
                    catch (Exception e)
                    {
                        File.WriteAllText(args[snapshotIndex + 1] + ".log", "快照失败: " + e);
                    }
                    ExitApplication();
                };
                timer.Start();
                return;
            }
            if (args.Contains("--minimized") || (Config.StartMinimized && !args.Contains("--show")))
            {
                _window.HideToTray();
                _tray.SetTooltip("H-Helper 已在后台运行, 单击图标打开");
            }
            if (ArgumentAfter(args, "--tab") == "drivers")
                _window.ShowDriverPage();
        };
        _window.Show();
    }

    /// <summary>命令行开关后面紧跟的值(输出文件等); 后面没有值、或者紧跟的是另一个开关时为 null。</summary>
    private static string? ArgumentAfter(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length && !args[index + 1].StartsWith("--") ? args[index + 1] : null;
    }

    /// <summary>
    /// 在线程池线程上执行命令行任务, 由那个线程结束进程; 界面的线程不参与, 停在一个不会触发的等待里。
    /// 界面的线程带着消息队列: 独显被系统移除的途中, 它一从等待中被唤醒就去处理窗口消息, 到移除结束才返回,
    /// 在它上面等任务, 结果会晚两三分钟写出。Shutdown 只能由界面的线程调用, 所以这里不走界面的退出流程。
    /// </summary>
    private void CommandOffUiThread(Func<bool> task)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var code = 2;
            try
            {
                code = Command(task);
            }
            finally
            {
                TerminateProcess(new IntPtr(-1), (uint)code);
            }
        });
        using var never = new ManualResetEvent(false);
        never.WaitOne();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    /// <summary>
    /// 运行一个命令行任务并给出退出码: 0 成功, 1 没有完全成功, 2 任务抛出了异常。
    /// 命令行分支在全局异常处理器注册之前运行, 异常只能在这里接住并写到程序目录下。
    /// </summary>
    private static int Command(Func<bool> task)
    {
        try
        {
            return task() ? 0 : 1;
        }
        catch (Exception e)
        {
            try
            {
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "command-error.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  命令没有完成: {e}{Environment.NewLine}");
            }
            catch (Exception)
            {
                // 连原因都写不下来时只剩非零的退出码
            }
            return 2;
        }
    }

    private void ToggleWindow()
    {
        if (_window is null)
            return;
        if (_window.IsVisible && _window.WindowState == WindowState.Normal)
            _window.HideToTray();
        else
            _window.ShowFromTray();
    }

    private IReadOnlyList<TrayMenuItem> BuildMenu()
    {
        var items = new List<TrayMenuItem> { new("打开 H-Helper", 1) };
        // 没有下发过档位时, 勾选按硬件当前的状态识别, 与面板一致
        var shown = Modes.CurrentTier ?? (Latest is { } latest && !latest.ModeSwitching && !Modes.Busy ? Modes.Detect(latest) : null);
        var tiers = PerformanceModes.Defaults.Select(p => new TrayMenuItem(p.Name, 100 + (int)p.Tier, shown == p.Tier)).ToList();
        items.Add(new TrayMenuItem("性能档位", 2, false, tiers));
        var fans = new List<TrayMenuItem> { new("自动", FanAutoCommand, Modes.CustomFan is null) };
        fans.AddRange(Enum.GetValues<FanLevel>().Select(level => new TrayMenuItem(level.Name(), FanAutoCommand + 1 + (int)level, Modes.CustomFan == level)));
        items.Add(new TrayMenuItem("自定义风扇", 4, false, fans));
        items.Add(new TrayMenuItem("恢复自动(切到智能模式)", 3));
        items.Add(new TrayMenuItem("", 0));
        items.Add(new TrayMenuItem("退出", 9));
        return items;
    }

    private async void OnTrayCommand(int id)
    {
        switch (id)
        {
            case 1:
                _window?.ShowFromTray();
                break;
            case 3:
                if (_window is { } window)
                    await window.RestoreAutomaticAsync();
                else
                    await Modes.RestoreAutomaticAsync();
                break;
            case 9:
                ExitApplication();
                break;
        }
        if (id >= 100 && id < 110)
            await Modes.ApplyAsync((PerformanceTier)(id - 100), battery: Latest?.Battery);
        if (id >= FanAutoCommand && id <= FanAutoCommand + 1 + (int)FanLevel.Full)
            await Modes.SetCustomFanAsync(id == FanAutoCommand ? null : (FanLevel)(id - FanAutoCommand - 1));
    }

    /// <summary>托盘菜单里“自定义风扇 → 自动”的命令号, 五个档位依次排在它后面。</summary>
    private const int FanAutoCommand = 200;

    public static IEnumerable<string> RunningManagerProcesses() =>
        ManagerProcesses.Where(name => Process.GetProcessesByName(name).Length > 0);

    public static void ExitApplication()
    {
        var monitor = Monitor;
        // 锁定频率写在驱动里, 本工具退出后不会自行解除
        if (monitor is not null && !ActionGate.DryRun && monitor.Nvidia is { } nvidia)
        {
            if (nvidia.IsClockLocked)
                nvidia.ResetLockedClocks();
            else
                nvidia.ForgetLock();
        }
        if (Current is App app)
        {
            app._tray?.Dispose();
            app._single?.ReleaseMutex();
        }
        monitor?.Dispose();
        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 窗口直接关闭(没有收到托盘)时不经过 ExitApplication, 图标要在这里移除, 否则会留在托盘里直到鼠标划过
        if (Current is App app)
            app._tray?.Dispose();
        Monitor?.Dispose();
        base.OnExit(e);
    }

    /// <summary>以管理员身份重新启动自身, dryRun 为 true 时新实例沿用 --dry; 用户在系统提权对话框中取消时返回 false。</summary>
    public static bool RestartElevated(bool dryRun, bool minimized)
    {
        var exe = Environment.ProcessPath;
        if (exe is null)
            return false;
        var arguments = (dryRun ? "--dry " : "") + (minimized ? " --minimized" : " --show");
        try
        {
            var start = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
            };
            Process.Start(start);
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
