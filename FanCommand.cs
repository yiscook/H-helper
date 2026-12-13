using System.IO;
using HHelper.Core;
using HHelper.Modes;
using HHelper.Services;

namespace HHelper;

/// <summary>命令行设置自定义风扇档位: 不创建托盘与面板, 步骤与结果写入文本文件。演练还是真实执行由调用方设定。</summary>
public static class FanCommand
{
    /// <summary>返回 false 表示参数不认识、没有下发或没有完全成功, 原因在输出文件里。</summary>
    public static bool Run(string[] args, HHelperHost host)
    {
        var index = Array.IndexOf(args, "--fan-level");
        var name = index + 1 < args.Length && !args[index + 1].StartsWith("--") ? args[index + 1] : string.Empty;
        var output = index + 2 < args.Length && !args[index + 2].StartsWith("--") ? args[index + 2] : Path.Combine(AppContext.BaseDirectory, "fan-level.txt");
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
            var level = Parse(name);
            var watts = Bios.AcWatts();
            var effective = level?.ForAdapter(watts);
            lines.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  自定义风扇 → {(level is { } chosen ? chosen.Name() : "自动")}  {(ActionGate.DryRun ? "演练模式" : "真实执行")}");
            lines.Add($"  设置前: 固件{Bios.ReadFirmwareMode()?.Name() ?? "性能模式读取不到"}, EC 选中的智能风扇表 {TableText(Bios.ReadFanTable())}");
            if (effective is { } fan)
                lines.Add($"  将下发: 智能风扇表 0x{fan.Table():X2}{(fan != level ? $" (适配器功率 {watts} W)" : string.Empty)}; 固件处于 HUNTER 模式时才下发");
            var result = host.Tiers.SetCustomFanAsync(level).GetAwaiter().GetResult();
            // 操作中途出了异常: 结果文件照旧写成“失败: 原因”, 不用服务层整理过的那句话
            if (result.Cause is { } cause)
                throw new InvalidOperationException(cause);
            var note = result.Notes.FirstOrDefault() is { } firmwareNote ? "  (" + firmwareNote + ")" : string.Empty;
            var failed = result.Details.Count > 0 ? "  没有成功的步骤: " + string.Join("、", result.Details) : string.Empty;
            lines.Add($"  结果: {result.Outcome switch { Outcome.Done => "已设置", Outcome.DryRun => "演练完成, 未写入", _ => "没有完全成功" }}{note}{failed}");
            succeeded = result.Outcome is Outcome.Done or Outcome.DryRun;
            if (!ActionGate.DryRun)
                lines.Add($"  设置后: EC 选中的智能风扇表 {TableText(Bios.ReadFanTable())}");
        }
        catch (Exception e)
        {
            lines.Add("  失败: " + e.Message);
        }
        CommandReport.Write(output, lines);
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
