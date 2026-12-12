using System.IO;
using System.Text;
using HHelper.Core;
using HHelper.Modes;

namespace HHelper;

/// <summary>命令行设置自定义风扇档位: 不创建托盘与面板, 步骤与结果写入文本文件。演练还是真实执行由调用方设定。</summary>
public static class FanCommand
{
    /// <summary>返回 false 表示参数不认识、没有下发或没有完全成功, 原因在输出文件里。</summary>
    public static bool Run(string[] args)
    {
        var index = Array.IndexOf(args, "--fan-level");
        var name = index + 1 < args.Length && !args[index + 1].StartsWith("--") ? args[index + 1] : string.Empty;
        var output = index + 2 < args.Length && !args[index + 2].StartsWith("--") ? args[index + 2] : Path.Combine(AppContext.BaseDirectory, "fan-level.txt");
        var lines = new List<string>();
        var succeeded = false;
        using var monitor = new HardwareMonitor();
        try
        {
            var level = Parse(name);
            var watts = Bios.AcWatts();
            var effective = level?.ForAdapter(watts);
            lines.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  自定义风扇 → {(level is { } chosen ? chosen.Name() : "自动")}  {(ActionGate.DryRun ? "演练模式" : "真实执行")}");
            lines.Add($"  设置前: 固件{Bios.ReadFirmwareMode()?.Name() ?? "性能模式读取不到"}, EC 选中的智能风扇表 {TableText(Bios.ReadFanTable())}");
            if (effective is { } fan)
                lines.Add($"  将下发: 智能风扇表 0x{fan.Table():X2}{(fan != level ? $" (适配器功率 {watts} W)" : string.Empty)}; 固件处于 HUNTER 模式时才下发");
            var modes = new ModeController(monitor, App.Config);
            ActionGate.StepRaised += step => lines.Add($"  [{step.StateText}] {step.Title}" + (string.IsNullOrEmpty(step.Detail) || step.Detail == step.Title ? string.Empty : $"  ← {step.Detail}"));
            modes.Notice += text => lines.Add("  " + text);
            var result = modes.SetCustomFanAsync(level).GetAwaiter().GetResult();
            var note = result.FirmwareNote is null ? string.Empty : "  (" + result.FirmwareNote + ")";
            var failed = result.FailedSteps is { Count: > 0 } steps ? "  没有成功的步骤: " + string.Join("、", steps) : string.Empty;
            lines.Add($"  结果: {result.Outcome switch { ApplyOutcome.Applied => "已设置", ApplyOutcome.DryRun => "演练完成, 未写入", _ => "没有完全成功" }}{note}{failed}");
            succeeded = result.Outcome is ApplyOutcome.Applied or ApplyOutcome.DryRun;
            if (!ActionGate.DryRun)
                lines.Add($"  设置后: EC 选中的智能风扇表 {TableText(Bios.ReadFanTable())}");
        }
        catch (Exception e)
        {
            lines.Add("  失败: " + e.Message);
        }
        File.WriteAllText(output, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(true));
        return succeeded;
    }

    private static string TableText(byte? table) => table is { } value ? $"0x{value:X2}" : "读取不到";

    private static FanLevel? Parse(string name) => name.ToLowerInvariant() switch
    {
        "auto" or "自动" => null,
        "1" or "silent" or "最静" => FanLevel.Silent,
        "2" or "quiet" => FanLevel.Quiet,
        "3" or "balanced" or "均衡" => FanLevel.Balanced,
        "4" or "performance" => FanLevel.Performance,
        "5" or "full" or "全速" => FanLevel.Full,
        _ => throw new ArgumentException($"不认识的风扇档位「{name}」, 可用的档位: auto(自动) / 1 / 2 / 3 / 4 / 5"),
    };
}
