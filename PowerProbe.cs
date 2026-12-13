using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using HHelper.Core;

namespace HHelper;

/// <summary>
/// 功耗对比测量: 在几档 Windows 处理器电源设置之间逐档切换, 每档稳定后采样一段时间, 比较各部件功耗。
/// 只改处理器电源设置, 结束时恢复为测量前的值。电池供电且负载固定时运行, 整机放电功率即各档的续航口径。
/// </summary>
public static class PowerProbe
{
    private const int SettleSeconds = 5;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly string[] CounterNames =
        { "% C1 Time", "% C3 Time", "% C6 Time", "% C7 Time", "% C8 Time", "% C10 Time", "% Processor Performance", "% of Maximum Frequency", "% Processor Utility" };

    private sealed record Stage(string Name, ProcessorSettings Target);

    private sealed record Sample(double? cpuWatts, int? cpuTemp, int? fan0, int? fan1, double? gpuWatts, bool onAc, double systemWatts, IReadOnlyDictionary<string, float> Counters)
    {
        public float Counter(string name) => Counters.GetValueOrDefault(name);
    }

    /// <summary>返回 false 表示测量中途异常、没有管理员权限或报告没能写出; 已恢复的设置不受影响。</summary>
    public static bool Run(string outputPath, int seconds)
    {
        var passed = true;
        var report = new StringBuilder();
        var samplesPath = outputPath + ".samples.csv";
        var samples = new StringBuilder("time,stage,cpu_w,cpu_temp,fan0,fan1,gpu_w,on_ac,system_w," + string.Join(",", CounterNames.Select(n => n.Trim('%', ' ').Replace(' ', '_').ToLowerInvariant())) + "\n");
        void Flush()
        {
            File.WriteAllText(outputPath, report.ToString(), new UTF8Encoding(true));
            File.WriteAllText(samplesPath, samples.ToString(), new UTF8Encoding(true));
        }

        report.AppendLine($"H-Helper 功耗对比测量  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        report.AppendLine($"每档采样 {seconds} 秒(切换后先稳定 {SettleSeconds} 秒), 每秒一个样本, 明细见 {Path.GetFileName(samplesPath)}");
        Flush();
        if (!CpuPowerMeter.IsElevated)
        {
            report.AppendLine("需要管理员权限才能读取 CPU 封装功耗: 以管理员身份重新运行本命令。");
            Flush();
            return false;
        }

        ActionGate.DryRun = false;
        var log = new List<string>();
        ActionGate.StepRaised += step => log.Add($"    [{step.StateText}] {step.Title}" + (step.Detail is null ? string.Empty : $"  ← {step.Detail}"));

        var battery = Battery.Read();
        report.AppendLine(battery is { OnAc: true }
            ? "供电: 接适配器。整机功率无法直接读出, 以 CPU 封装功耗与 4060 功耗为准; 拔掉适配器后再测可得整机放电功率。"
            : "供电: 电池。整机一栏是电池放电功率, 可直接换算续航倍数(续航与放电功率成反比)。");
        report.AppendLine($"电源方案: {PowerSettings.SchemeName(PowerSettings.ActiveScheme())}   电源滑块: {PowerSettings.GetOverlay()}");
        report.AppendLine(TimerResolution.Describe());
        try
        {
            var panel = Display.InternalPanelVendor() switch { DisplayAdapterVendor.Nvidia => "独显", DisplayAdapterVendor.Intel => "核显", _ => "未知显卡" };
            report.AppendLine($"固件性能模式: {Bios.ReadFirmwareMode()?.Name() ?? "读取不到"}   档位寄存器: {DescribeOdv(Bios.ReadAllOdv())}   独显: {Bios.ReadDgpuState()}   内屏 {Display.CurrentRefreshRate()} Hz, 由{panel}输出");
        }
        catch (Exception e)
        {
            report.AppendLine($"BIOS 与显示状态读取失败: {e.Message}");
        }
        var original = PowerSettings.ReadAll();
        int Of(string key) => (int)original.First(v => v.Def.Key == key).Ac;
        report.AppendLine("测量前的处理器设置(交流/电池): " + string.Join(", ", original.Select(v => $"{v.Def.Key}={v.Ac}/{v.Dc}")));
        report.AppendLine();
        Flush();

        var idle = new ProcessorSettings { MinProcessorState = 0, MinProcessorStateECore = 0 };
        var noBoost = new ProcessorSettings { MinProcessorState = 0, MinProcessorStateECore = 0, PerfBoostMode = 0 };
        var stages = new List<Stage> { new("基线(测量前的设置)", new ProcessorSettings()) };
        if (Of("MinState") > 0 || Of("MinState1") > 0)
            stages.Add(new Stage("最小处理器状态 0%", idle));
        stages.Add(new Stage(Of("BoostMode") == 0 ? "睿频禁用(基线已是禁用, 应与上一档相同)" : "睿频禁用", noBoost));
        stages.Add(new Stage("睿频禁用 + 能效偏好 70", new ProcessorSettings { MinProcessorState = 0, MinProcessorStateECore = 0, PerfBoostMode = 0, EnergyPreference = 70, EnergyPreferenceECore = 70 }));

        NvmlLibrary? nvml = null;
        try
        {
            using var meter = CpuPowerMeter.TryOpen();
            try
            {
                nvml = NvmlLibrary.TryLoad();
            }
            catch (Exception e)
            {
                report.AppendLine($"nvml.dll 加载失败, 4060 功耗不记录: {e.Message}");
            }
            using var counters = new Counters();
            if (meter is null)
                report.AppendLine("无法打开 OS2SOC 驱动设备, CPU 封装功耗不可用; 余下各项仍会记录。");
            if (counters.Read().Count == 0)
                report.AppendLine("性能计数器不可用, C-state 驻留与频率占比不记录。");

            for (var index = 0; index < stages.Count; index++)
            {
                var stage = stages[index];
                log.Clear();
                PowerSettings.Apply(stage.Target);
                Thread.Sleep(TimeSpan.FromSeconds(SettleSeconds));
                var taken = new List<Sample>();
                for (var i = 0; i < seconds; i++)
                {
                    var sample = Take(meter, nvml, counters);
                    taken.Add(sample);
                    samples.AppendLine(string.Join(",", new[] { DateTime.Now.ToString("HH:mm:ss"), $"S{index + 1}", Number(sample.cpuWatts), sample.cpuTemp?.ToString() ?? "",
                        sample.fan0?.ToString() ?? "", sample.fan1?.ToString() ?? "", Number(sample.gpuWatts), sample.onAc ? "1" : "0", Number(sample.systemWatts) }
                        .Concat(CounterNames.Select(n => Number(sample.Counter(n))))));
                    Flush();
                    Thread.Sleep(1000);
                }

                // 采样后目标值若已变化, 说明期间有其它程序(如荣耀电脑管家的性能服务)重新下发了策略
                var stable = Matches(stage.Target);
                if (!stable)
                    PowerSettings.Apply(stage.Target);
                report.AppendLine($"S{index + 1} {stage.Name}");
                report.AppendLine($"    CPU 封装 {Mean(taken.Select(s => s.cpuWatts))} W   4060 {Mean(taken.Select(s => s.gpuWatts))} W   整机 {Mean(taken.Select(s => s.onAc ? (double?)null : s.systemWatts))} W   CPU {Mean(taken.Select(s => s.cpuTemp))} °C   风扇 {Mean(taken.Select(s => s.fan0))} / {Mean(taken.Select(s => s.fan1))} RPM");
                report.AppendLine("    " + string.Join("   ", CounterNames.Select(n => $"{n} {Mean(taken.Select(s => s.Counter(n)))}%")));
                report.AppendLine(stable
                    ? "    本档设置在采样期间保持不变"
                    : "    注意: 本档设置在采样期间被其它程序改写, 已重新写入; 本档数据混有两种设置, 仅供参考");
                foreach (var step in log)
                    report.AppendLine(step);
                report.AppendLine();
                Flush();
            }
        }
        catch (Exception e)
        {
            passed = false;
            report.AppendLine($"测量中断: {e.Message}");
        }
        finally
        {
            Restore(original, report);
            ActionGate.DryRun = true;
            nvml?.Dispose();
            try
            {
                Flush();
            }
            catch (Exception e)
            {
                // 写不进报告不能盖掉测量中断的原因, 也不能跳过恢复: 设置此时已经恢复
                passed = false;
                try
                {
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "h-helper-power-probe.txt"), "报告写不进去: " + e.Message + Environment.NewLine + report);
                }
                catch (Exception)
                {
                }
            }
        }
        return passed;
    }

    private static bool Matches(ProcessorSettings target)
    {
        var now = PowerSettings.ReadAll().ToDictionary(v => v.Def.Key, v => v);
        // 写入是交流与电池两侧同时写, 两侧都要核对
        return PowerSettings.ToDictionary(target).All(pair => pair.Value is not { } wanted
            || now.GetValueOrDefault(pair.Key) is { Ac: var ac, Dc: var dc } && ac == wanted && dc == wanted);
    }

    private static Sample Take(CpuPowerMeter? meter, NvmlLibrary? nvml, Counters counters)
    {
        double? cpuWatts = null;
        int? cpuTemp = null, fan0 = null, fan1 = null;
        try
        {
            cpuWatts = meter?.ReadAverageWatts();
            cpuTemp = Bios.Temperature(0);
            fan0 = Bios.Fan(0)?.Rpm;
            fan1 = Bios.Fan(1)?.Rpm;
        }
        catch (Exception)
        {
        }
        NvGpuState? gpu = null;
        nvml?.TrySample(out gpu);
        var battery = Battery.Read();
        return new Sample(cpuWatts, cpuTemp, fan0, fan1, gpu?.PowerWatts, battery?.OnAc ?? true, battery?.SystemWatts ?? 0, counters.Read());
    }

    private static void Restore(List<SettingValues> original, StringBuilder report)
    {
        report.AppendLine("恢复测量前的设置:");
        var restored = true;
        foreach (var value in original)
        {
            try
            {
                var step = PowerSettings.Restore(value.Def, value.Ac, value.Dc);
                if (!step.Ok)
                    throw new InvalidOperationException(step.Detail);
                var after = PowerSettings.Read(value.Def);
                var ok = after.Ac == value.Ac && after.Dc == value.Dc;
                restored &= ok;
                report.AppendLine($"    {(ok ? "已恢复" : "未恢复")} {value.Def.Name}: {after.Ac}/{after.Dc} (测量前 {value.Ac}/{value.Dc})");
            }
            catch (Exception e)
            {
                restored = false;
                report.AppendLine($"    恢复 {value.Def.Name} 失败: {e.Message}");
            }
        }
        report.AppendLine(restored
            ? "全部设置已恢复为测量前的值。"
            : "有设置未能恢复: 在 H-Helper 主面板点「恢复自动」, 或在电源选项中手动改回上面括号里的数值。");
    }

    private static string DescribeOdv(byte[] odv) =>
        string.Join(" ", new[] { 1, 2, 7 }.Select(i => $"ODV{i}={(odv.Length > i && odv[i] != 0xFF ? odv[i].ToString() : "--")}"));

    private static string Mean(IEnumerable<double?> values)
    {
        var list = values.Where(v => v is not null).Select(v => v!.Value).ToList();
        return list.Count == 0 ? "--" : list.Average().ToString("F1", Invariant);
    }

    private static string Mean(IEnumerable<int?> values) => Mean(values.Select(v => v is { } number ? (double?)number : null));

    private static string Mean(IEnumerable<float> values) => Mean(values.Select(v => (double?)v));

    private static string Number(double? value) => value?.ToString("F2", Invariant) ?? "";

    private static string Number(float value) => value.ToString("F2", Invariant);

    private sealed class Counters : IDisposable
    {
        private readonly Dictionary<string, PerformanceCounter> _counters = new();

        public Counters()
        {
            foreach (var name in CounterNames)
            {
                try
                {
                    _counters[name] = new PerformanceCounter("Processor Information", name, "_Total");
                }
                catch (Exception)
                {
                    // 本机没有这个计数器时不记录
                }
            }
        }

        public IReadOnlyDictionary<string, float> Read()
        {
            var values = new Dictionary<string, float>();
            foreach (var (name, counter) in _counters)
            {
                // 计数器所属的类别或实例中途不在时读数会抛出; 这一项按缺失处理, 不断开测量
                try
                {
                    values[name] = counter.NextValue();
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
            }
            return values;
        }

        public void Dispose()
        {
            foreach (var counter in _counters.Values)
                counter.Dispose();
        }
    }
}
