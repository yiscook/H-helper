using System.IO;
using System.Text;
using HHelper.Core;
using HHelper.Modes;

namespace HHelper;

/// <summary>
/// 命令行切换显卡模式: 不创建托盘与面板, 步骤与结果写入文本文件。演练还是真实执行由调用方设定。
/// 独显被系统移除的途中, 进程要到移除结束才消失 (两三分钟), 即使结果早已写出; 调用方以结果文件为准, 等进程时留足余量。
/// </summary>
public static class GpuCommand
{
    /// <summary>返回 false 表示参数不认识、没有切换或只完成了一部分, 原因在输出文件里。</summary>
    public static bool Run(string[] args)
    {
        var index = Array.IndexOf(args, "--gpu-mode");
        var name = index + 1 < args.Length && !args[index + 1].StartsWith("--") ? args[index + 1] : string.Empty;
        var output = index + 2 < args.Length && !args[index + 2].StartsWith("--") ? args[index + 2] : Path.Combine(AppContext.BaseDirectory, "gpu-mode.txt");
        var lines = new List<string>();
        var succeeded = false;
        ActionGate.StepRaised += step => lines.Add($"  {DateTime.Now:HH:mm:ss} [{step.StateText}] {step.Title}" + (string.IsNullOrEmpty(step.Detail) || step.Detail == step.Title ? string.Empty : $"  ← {step.Detail}"));
        try
        {
            var target = name.ToLowerInvariant() switch
            {
                "eco" or "igpu" or "集显" => GpuMode.Eco,
                "hybrid" or "混合" => GpuMode.Hybrid,
                "direct" or "dgpu" or "独显" or "独显直出" => GpuMode.DgpuDirect,
                _ => throw new ArgumentException($"不认识的显卡模式「{name}」, 可用的模式: eco(集显) / hybrid(混合) / direct(独显直出)"),
            };
            lines.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  显卡模式 → {GpuSwitchPlan.Name(target)}  {(ActionGate.DryRun ? "演练模式" : "真实执行")}");
            var controller = new GpuModeController();
            controller.Progress += text => lines.Add($"  {DateTime.Now:HH:mm:ss} {text}");
            if (SnapshotWithin(StateReadSeconds) is not { } snapshot)
                throw new TimeoutException($"{StateReadSeconds} 秒内没有读到当前状态: 独显弹出或接入的途中, 有的读数要等它结束才有。等一会儿再试");
            lines.Add($"  切换前: {Describe(snapshot)}");
            var plan = controller.Plan(target, snapshot);
            foreach (var step in plan.Steps)
                lines.Add("  将执行: " + step);
            var outcome = controller.SwitchAsync(target, snapshot).GetAwaiter().GetResult();
            succeeded = outcome is GpuSwitchOutcome.Done or GpuSwitchOutcome.DryRun;
            lines.Add($"  结果: {outcome switch { GpuSwitchOutcome.Done => "已切换", GpuSwitchOutcome.Partial => "只完成了一部分(见上面的提示)", GpuSwitchOutcome.DryRun => "演练完成, 未写入", _ => "没有切换, 见上面的提示" }}");
            if (!ActionGate.DryRun)
                lines.Add($"  切换后: {(SnapshotWithin(StateReadSeconds) is { } after ? Describe(after) : $"状态 {StateReadSeconds} 秒内没有读到 (独显弹出或接入的途中, 有的读数要等它结束才有)")}");
        }
        catch (Exception e)
        {
            lines.Add("  失败: " + e.Message);
        }
        File.WriteAllText(output, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(true));
        return succeeded;
    }

    /// <summary>切换前后各读一次状态的时限 (秒)。</summary>
    private const int StateReadSeconds = 10;

    /// <summary>限时读一次状态, 到时没有读到返回 null: 设备变化的途中有的系统调用迟迟不返回, 任务不等它。</summary>
    private static HardwareSnapshot? SnapshotWithin(int seconds)
    {
        var read = Task.Run(Snapshot);
        try
        {
            return read.WaitAsync(TimeSpan.FromSeconds(seconds)).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>只取判断显卡模式所需的几项状态; 独显弹出或接入的途中读不到内屏归属与刷新率。</summary>
    private static HardwareSnapshot Snapshot()
    {
        var dgpu = Bios.ReadDgpuState();
        return new HardwareSnapshot(DateTime.Now, true, null, Bios.Temperature(0), Bios.Temperature(1), null, null, Bios.ReadFanTable(), Array.Empty<byte>(), Bios.ReadFirmwareMode(), dgpu, null, null,
            Bios.AcWatts(), Battery.Read(), null, false, null, null, null, null, Display.InternalPanelVendor(dgpu), Display.CurrentRefreshRate(dgpu));
    }

    private static string Describe(HardwareSnapshot s) =>
        $"独显 {s.DgpuText}  内屏 {(s.InternalPanelVendor switch { DisplayAdapterVendor.Intel => "核显", DisplayAdapterVendor.Nvidia => "独显", _ => "未知" })}输出";
}
