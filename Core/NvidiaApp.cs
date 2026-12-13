using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using Microsoft.Win32;

namespace HHelper.Core;

/// <summary>NVIDIA App 里的显示模式, 决定内屏连到核显还是独显。</summary>
public enum NvidiaDisplayMode
{
    /// <summary>由驱动按应用的需要自动切换。</summary>
    Automatic,
    /// <summary>内屏由核显输出。</summary>
    Optimus,
    /// <summary>内屏由独显输出。</summary>
    NvidiaGpu,
}

/// <summary>
/// 操作 NVIDIA App 的界面来切换显示模式。内屏走线的切换优先走 NvCpl 的驱动接口, 这里是驱动接口不可用时的后备途径。
/// 通过界面的无障碍接口替用户操作 NVIDIA App 的“系统 → 显示器模式”对话框;
/// 控件按无障碍树里的类型、样式类名和显示文字定位, 文字同时匹配中英文。
/// </summary>
public static class NvidiaApp
{
    private const string ProcessName = "NVIDIA App";
    private const string AppId = @"shell:AppsFolder\com.nvidia.nvapp";
    private static readonly TimeSpan LaunchTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(20);

    public static string Label(NvidiaDisplayMode mode) => mode switch
    {
        NvidiaDisplayMode.Automatic => "自动",
        NvidiaDisplayMode.Optimus => "Optimus",
        _ => "NVIDIA GPU",
    };

    public static bool IsInstalled()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\NVIDIA Corporation\Global\NvApp");
        return key?.GetValue("Installed") is int installed && installed != 0;
    }

    /// <summary>
    /// 把 NVIDIA App 的显示模式设为指定值, 等到 applied 成立后返回切换前的值; applied 到超时仍不成立时抛出异常。
    /// NVIDIA App 没有开着窗口时会被启动, 操作结束后关闭; 原本就开着时保持不动。
    /// </summary>
    public static NvidiaDisplayMode? SetDisplayMode(NvidiaDisplayMode target, Func<bool> applied, TimeSpan timeout, Action<string> progress)
    {
        if (!IsInstalled())
            throw new InvalidOperationException("本机没有安装 NVIDIA App");
        var hadWindow = Process.GetProcessesByName(ProcessName).Any(p => p.MainWindowHandle != 0);
        Process? started = null;
        try
        {
            var (root, picker) = OpenDisplayModePicker(progress, out started);
            var before = ParseMode(Name(picker));
            if (before == target)
            {
                progress($"NVIDIA App 的显示模式已经是“{Label(target)}”");
            }
            else
            {
                Invoke(picker);
                progress($"NVIDIA App 的显示模式: {Describe(before)} → “{Label(target)}”");
                var option = Wait(root, all => First(all, e => IsOption(e) && ParseMode(Name(e)) == target), "显示器模式的选项");
                Invoke(option);
                // 选项只是对话框里的预选, 点了“应用”驱动才开始切换
                var apply = Wait(root, all => First(all, e => e.Current.ControlType == ControlType.Button && Class(e).Contains("apply-button")), "对话框的“应用”");
                Invoke(apply);
            }
            var deadline = DateTime.UtcNow + timeout;
            while (!Safe(applied))
            {
                if (DateTime.UtcNow >= deadline)
                        throw new InvalidOperationException($"NVIDIA App 已选了显示模式, 但内屏的显示输出没有在 {timeout.TotalSeconds:F0} 秒内变化; 有全屏运行的游戏或视频时先退出, 再到 NVIDIA App → 系统 → 显示器模式 里重新选一次");
                Thread.Sleep(500);
            }
            return before;
        }
        finally
        {
            if (!hadWindow)
                CloseOpenedWindows(started);
        }
    }

    /// <summary>
    /// 操作前没有开着窗口, 所以现在的窗口都是这次操作打开的。这次启动的进程关掉窗口后不退出就结束它;
    /// 别的进程只关窗口: 被唤醒的旧实例要留在后台, 操作期间新起来的渲染进程不是本工具启动的。
    /// </summary>
    private static void CloseOpenedWindows(Process? started)
    {
        try
        {
            foreach (var process in Process.GetProcessesByName(ProcessName))
            {
                try
                {
                    process.CloseMainWindow();
                }
                finally
                {
                    process.Dispose();
                }
            }
            if (started is { HasExited: false } && !started.WaitForExit(5000))
                started.Kill();
        }
        catch (Exception)
        {
            // 窗口关不掉不影响切换的结果
        }
        finally
        {
            started?.Dispose();
        }
    }

    /// <summary>启动或唤醒 NVIDIA App, 进入“系统”页, 展开显示模式面板, 返回“显示器模式”右侧的按钮; 这次启动了进程时由 started 带回。</summary>
    private static (AutomationElement Root, AutomationElement Picker) OpenDisplayModePicker(Action<string> progress, out Process? started)
    {
        started = null;
        if (!Process.GetProcessesByName(ProcessName).Any(p => p.MainWindowHandle != 0))
        {
            progress("正在打开 NVIDIA App…");
            var path = ExecutablePath();
            started = Process.Start(new ProcessStartInfo(path ?? AppId) { UseShellExecute = true });
        }
        var deadline = DateTime.UtcNow + LaunchTimeout;
        AutomationElement? root = null;
        while (root is null)
        {
            var process = Process.GetProcessesByName(ProcessName).FirstOrDefault(p => p.MainWindowHandle != 0);
            if (process is not null)
            {
                try
                {
                    root = AutomationElement.FromHandle(process.MainWindowHandle);
                }
                catch (ElementNotAvailableException)
                {
                    root = null;
                }
                process.Dispose();
            }
            if (root is null)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new InvalidOperationException("NVIDIA App 的窗口没有出现");
                Thread.Sleep(500);
            }
        }
        // 页面的无障碍树在有人查询之后才暴露出来, 所以每一项都要等它出现, 读一次找不到不算找不到
        var system = Wait(root, all => First(all, e => e.Current.ControlType == ControlType.Button && Name(e) is "系统" or "System"), "“系统”");
        Invoke(system);
        var header = Wait(root, all => First(all, e => Class(e).Contains("mat-expansion-panel-header")
            && (Name(e).Contains("显示模式") || Name(e).Contains("Display mode"))), "“显示模式”");
        if (header.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var raw) && raw is ExpandCollapsePattern panel
            && panel.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
        {
            panel.Expand();
            // 折叠面板展开的过程中界面在重排, 这时读到的控件状态已经失效
            Thread.Sleep(1000);
        }
        var picker = Wait(root, all => PickerAfterLabel(all), "“显示器模式”");
        return (root, picker);
    }

    private static AutomationElement? PickerAfterLabel(AutomationElementCollection all)
    {
        var seen = false;
        foreach (AutomationElement element in all)
        {
            if (Name(element) is "显示器模式" or "Display mode" or "Display Mode")
            {
                seen = true;
            }
            else if (seen && element.Current.ControlType == ControlType.Button && Class(element).Contains("font-body2"))
            {
                return element;
            }
        }
        return null;
    }

    private static bool IsOption(AutomationElement element)
    {
        var type = element.Current.ControlType;
        return type == ControlType.ListItem || type == ControlType.MenuItem || type == ControlType.RadioButton
            || Class(element).Contains("mdc-evolution-chip");
    }

    private static NvidiaDisplayMode? ParseMode(string text) => text switch
    {
        "" => null,
        _ when text.Contains("NVIDIA GPU", StringComparison.OrdinalIgnoreCase) => NvidiaDisplayMode.NvidiaGpu,
        _ when text.Equals("Optimus", StringComparison.OrdinalIgnoreCase) => NvidiaDisplayMode.Optimus,
        _ when text.Contains("自动") || text.StartsWith("Automatic", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Auto", StringComparison.OrdinalIgnoreCase) => NvidiaDisplayMode.Automatic,
        _ => null,
    };

    private static string Describe(NvidiaDisplayMode? mode) => mode is { } value ? $"“{Label(value)}”" : "无法识别的值";

    private static bool Safe(Func<bool> condition)
    {
        try
        {
            return condition();
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static AutomationElement Wait(AutomationElement root, Func<AutomationElementCollection, AutomationElement?> find, string what)
    {
        var deadline = DateTime.UtcNow + PageTimeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var all = root.FindAll(TreeScope.Subtree, Condition.TrueCondition);
                if (find(all) is { } hit)
                    return hit;
            }
            catch (ElementNotAvailableException)
            {
            }
            Thread.Sleep(500);
        }
        throw new InvalidOperationException($"NVIDIA App 里没有找到{what}, 它的界面可能已经变了; 请手动在 NVIDIA App → 系统 → 显示器模式 里切换");
    }

    private static AutomationElement? First(AutomationElementCollection all, Func<AutomationElement, bool> match)
    {
        foreach (AutomationElement element in all)
        {
            if (match(element))
                return element;
        }
        return null;
    }

    private static void Invoke(AutomationElement element)
    {
        if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke) && invoke is InvokePattern pattern)
            pattern.Invoke();
        else if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select) && select is SelectionItemPattern selection)
            selection.Select();
        else
            throw new InvalidOperationException($"NVIDIA App 里的“{Name(element)}”无法点击; 请手动在 NVIDIA App → 系统 → 显示器模式 里切换");
    }

    private static string Name(AutomationElement element) => element.Current.Name ?? string.Empty;

    private static string Class(AutomationElement element) => element.Current.ClassName ?? string.Empty;

    private static string? ExecutablePath()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\NVIDIA Corporation\Global\NvApp");
        return key?.GetValue("FullPath") is string path && File.Exists(path) ? path : null;
    }
}
