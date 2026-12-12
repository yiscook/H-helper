using System.IO;
using System.Text;
using HHelper.Config;
using HHelper.Core;
using HHelper.Modes;

namespace HHelper;

/// <summary>命令行应用一个档位: 不创建托盘与面板, 步骤与结果写入文本文件。演练还是真实执行由调用方设定。</summary>
public static class TierCommand
{
    /// <summary>返回 false 表示参数不认识、档位没有下发或没有完全生效, 原因在输出文件里。</summary>
    public static bool Run(string[] args)
    {
        var index = Array.IndexOf(args, "--apply-tier");
        var name = index + 1 < args.Length && !args[index + 1].StartsWith("--") ? args[index + 1] : string.Empty;
        var output = index + 2 < args.Length && !args[index + 2].StartsWith("--") ? args[index + 2] : Path.Combine(AppContext.BaseDirectory, "apply-tier.txt");
        var firmwareOnly = args.Contains("--firmware-only");
        var lines = new List<string>();
        var succeeded = false;
        using var monitor = new HardwareMonitor();
        try
        {
            var profile = PerformanceModes.Defaults.FirstOrDefault(p => p.Name == name || string.Equals(p.Tier.ToString(), name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"不认识的档位「{name}」, 可用的档位: {string.Join(" / ", PerformanceModes.Defaults.Select(p => p.Name))}");
            lines.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  档位 {profile.Name}  {(ActionGate.DryRun ? "演练模式" : "真实执行")}{(firmwareOnly ? "  只切换固件的性能模式" : string.Empty)}");
            var modes = new ModeController(monitor, App.Config);
            ActionGate.StepRaised += step => lines.Add($"  [{step.StateText}] {step.Title}" + (string.IsNullOrEmpty(step.Detail) || step.Detail == step.Title ? string.Empty : $"  ← {step.Detail}"));
            modes.Notice += text => lines.Add("  " + text);
            BatteryState? battery = null;
            try
            {
                battery = Battery.Read();
            }
            catch (Exception)
            {
            }
            if (firmwareOnly)
            {
                var before = Bios.ReadFirmwareMode();
                var note = modes.SetFirmwareAsync(profile.Firmware, battery).GetAwaiter().GetResult();
                var outcome = ActionGate.DryRun ? "演练完成, 未写入" : before == profile.Firmware ? "固件本来就处于目标模式" : "已切换";
                lines.Add($"  结果: {(note is null ? outcome : "没有切换: " + note)}");
                succeeded = note is null;
            }
            else
            {
                var result = modes.ApplyAsync(profile.Tier, battery: battery).GetAwaiter().GetResult();
                var note = result.FirmwareNote is null ? string.Empty : $"  ({result.FirmwareNote})";
                var failed = result.FailedSteps is { Count: > 0 } steps ? "  没有成功的步骤: " + string.Join("、", steps) : string.Empty;
                lines.Add($"  结果: {result.Outcome}{note}{failed}");
                succeeded = result.Outcome is ApplyOutcome.Applied or ApplyOutcome.DryRun;
            }
            if (!ActionGate.DryRun)
                lines.Add($"  切换后的固件性能模式: {Bios.ReadFirmwareMode()?.Name() ?? "读取不到"}");
        }
        catch (Exception e)
        {
            lines.Add("  失败: " + e.Message);
        }
        File.WriteAllText(output, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(true));
        return succeeded;
    }
}
