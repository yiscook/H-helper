using System.IO;
using HHelper.Core;
using HHelper.Modes;
using HHelper.Services;

namespace HHelper;

/// <summary>命令行应用一个档位: 不创建托盘与面板, 步骤与结果写入文本文件。演练还是真实执行由调用方设定。</summary>
public static class TierCommand
{
    /// <summary>返回 false 表示参数不认识、档位没有下发或没有完全生效, 原因在输出文件里。</summary>
    public static bool Run(string[] args, HHelperHost host)
    {
        var index = Array.IndexOf(args, "--apply-tier");
        var name = index + 1 < args.Length && !args[index + 1].StartsWith("--") ? args[index + 1] : string.Empty;
        var output = index + 2 < args.Length && !args[index + 2].StartsWith("--") ? args[index + 2] : Path.Combine(AppContext.BaseDirectory, "apply-tier.txt");
        var firmwareOnly = args.Contains("--firmware-only");
        var lines = new List<string>();
        var succeeded = false;
        host.Events += message =>
        {
            if (message.Record is { } step)
                lines.Add("  " + CommandReport.StepLine(step));
            else if (message.Kind == OpEventKind.Notice)
                lines.Add("  " + message.Text);
        };
        try
        {
            var profile = PerformanceModes.Defaults.FirstOrDefault(p => p.Name == name || string.Equals(p.Tier.ToString(), name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"不认识的档位「{name}」, 可用的档位: {string.Join(" / ", PerformanceModes.Defaults.Select(p => p.Name))}");
            lines.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  档位 {profile.Name}  {(ActionGate.DryRun ? "演练模式" : "真实执行")}{(firmwareOnly ? "  只切换固件的性能模式" : string.Empty)}");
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
                var switched = host.Tiers.SetFirmwareAsync(profile.Firmware, battery).GetAwaiter().GetResult();
                if (switched.Outcome == Outcome.Failed)
                    throw new InvalidOperationException(switched.Message);
                var outcome = ActionGate.DryRun ? "演练完成, 未写入" : before == profile.Firmware ? "固件本来就处于目标模式" : "已切换";
                lines.Add($"  结果: {(switched.Outcome == Outcome.Skipped ? "没有切换: " + switched.Message : outcome)}");
                succeeded = switched.Outcome != Outcome.Skipped;
            }
            else
            {
                var result = host.Tiers.ApplyAsync(profile.Tier, battery: battery).GetAwaiter().GetResult();
                // 操作中途出了异常: 结果文件照旧写成“失败: 原因”, 不用服务层整理过的那句话
                if (result.Cause is { } cause)
                    throw new InvalidOperationException(cause);
                var note = result.Notes.FirstOrDefault() is { } firmwareNote ? $"  ({firmwareNote})" : string.Empty;
                var failed = result.Details.Count > 0 ? "  没有成功的步骤: " + string.Join("、", result.Details) : string.Empty;
                lines.Add($"  结果: {result.Outcome switch { Outcome.Done => "Applied", Outcome.Skipped => "Ignored", var other => other.ToString() }}{note}{failed}");
                succeeded = result.Outcome is Outcome.Done or Outcome.DryRun;
            }
            if (!ActionGate.DryRun)
                lines.Add($"  切换后的固件性能模式: {Bios.ReadFirmwareMode()?.Name() ?? "读取不到"}");
        }
        catch (Exception e)
        {
            lines.Add("  失败: " + e.Message);
        }
        CommandReport.Write(output, lines);
        return succeeded;
    }
}
