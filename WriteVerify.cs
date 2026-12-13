using System.IO;
using System.Text;
using HHelper.Core;

namespace HHelper;

/// <summary>
/// 可逆写功能的验证: 对电源设置、电源滑块、独显锁频、独显功耗墙、刷新率各做一次"记原值 → 改 → 回读 → 恢复 → 回读"。
/// 不涉及固件的性能模式、独显弹出/插入、内屏显示源与充电阈值。锁频与功耗墙在本机不可设置时只记录原因, 不做写入。
/// </summary>
public static class WriteVerify
{
    /// <summary>返回 false 表示有项目未通过、中途异常或报告没能写出。</summary>
    public static bool Run(string outputPath)
    {
        ActionGate.DryRun = false;
        var report = new StringBuilder();
        var steps = new List<string>();
        var passed = true;
        ActionGate.StepRaised += step => steps.Add($"      [{step.StateText}] {step.Title}" + (step.Detail is null ? string.Empty : $"  ← {step.Detail}"));

        // 每节结束都落盘: 某一步若导致进程崩溃, 前面的结果仍然保留
        void Flush() => File.WriteAllText(outputPath, report.ToString(), new UTF8Encoding(true));

        void Section(string title, Action body)
        {
            report.AppendLine().AppendLine($"== {title}").AppendLine(new string('-', 64));
            Flush();
            steps.Clear();
            try
            {
                body();
            }
            catch (Exception e)
            {
                passed = false;
                report.AppendLine($"  异常: {e.Message}");
            }
            foreach (var step in steps)
                report.AppendLine(step);
            Flush();
        }

        void Check(string name, bool ok, string detail)
        {
            passed &= ok;
            report.AppendLine($"  {(ok ? "通过" : "未通过")}  {name}: {detail}");
            steps.Add($"      {(ok ? "通过" : "未通过")} {name}: {detail}");
        }

        report.AppendLine($"H-Helper 可逆写功能验证  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        report.AppendLine($"管理员权限: {CpuPowerMeter.IsElevated}");

        Section("处理器电源设置 (能效偏好)", () =>
        {
            var def = PowerSettings.All[0];
            var before = PowerSettings.Read(def);
            report.AppendLine($"  原值: 交流 {before.Ac} / 电池 {before.Dc}");
            try
            {
                // 取两侧里较小的值挪一步; 已经在上限时往回挪, 否则没有可写的余地, 回读必然与原值相同
                var lower = (int)Math.Min(before.Ac, before.Dc);
                PowerSettings.Apply(new ProcessorSettings { EnergyPreference = lower >= def.Max ? lower - 1 : lower + 1 });
                var changed = PowerSettings.Read(def);
                Check("写入后回读", changed.Ac != before.Ac || changed.Dc != before.Dc, $"交流 {changed.Ac} / 电池 {changed.Dc}");
            }
            finally
            {
                // 恢复那一步也留在步骤记录里; 没恢复成功时下面回读那一项会报未通过
                passed &= PowerSettings.Restore(def, before.Ac, before.Dc).Ok;
            }
            var after = PowerSettings.Read(def);
            Check("恢复后回读", after.Ac == before.Ac && after.Dc == before.Dc, $"交流 {after.Ac} / 电池 {after.Dc}");
        });

        Section("电源滑块", () =>
        {
            var before = PowerSettings.GetOverlay();
            report.AppendLine($"  原值: {before}");
            var other = before == PowerOverlay.Balanced ? PowerOverlay.BetterBattery : PowerOverlay.Balanced;
            PowerOverlay? first = null, last = null;
            try
            {
                PowerSettings.SetOverlay(other);
                // 逐个时间点回读: 一开始就是原值说明系统没有采用, 过一会儿才变回去说明有别的程序在改
                var elapsed = 0;
                var readings = new List<string>();
                foreach (var wait in new[] { 0, 200, 800, 2000 })
                {
                    System.Threading.Thread.Sleep(wait);
                    elapsed += wait;
                    var value = PowerSettings.GetOverlay();
                    first ??= value;
                    last = value;
                    readings.Add($"+{elapsed} ms {value}");
                }
                report.AppendLine("  设置 " + other + " 后回读: " + string.Join(", ", readings));
                Check("切换后回读", last == other, last?.ToString() ?? "读不到");
                if (last != other)
                    report.AppendLine(first == other
                        ? "  说明: 设置成功, 随后被改回。有别的程序在改电源滑块(常见的是荣耀电脑管家的性能进程 HnPerfPowerNexus.exe、HnPerformanceCenter.exe), 结束它们后再运行本验证"
                        : "  说明: 设置调用成功, 系统却没有采用这个值。检查 Windows 的电源模式是否被策略或厂商软件接管");
            }
            finally
            {
                PowerSettings.SetOverlay(before);
            }
            Check("恢复后回读", PowerSettings.GetOverlay() == before, PowerSettings.GetOverlay().ToString());
        });

        Section("内屏刷新率", () =>
        {
            var before = Display.CurrentRefreshRate();
            var options = Display.RefreshRates();
            report.AppendLine($"  原值: {before} Hz, 可选: {string.Join(" / ", options)} Hz");
            var (allowed, reason) = Display.CanChangeDisplayMode();
            if (!allowed)
            {
                report.AppendLine($"  跳过: 当前会话无法变更显示模式 ({reason}); 需在解锁后的桌面会话中运行本验证");
                return;
            }
            try
            {
                // 逐个切换到其余每一档, 每切一档回读一次
                foreach (var target in options.Where(o => o != before))
                {
                    Display.SetRefreshRate(target);
                    Check($"切到 {target} Hz 后回读", Display.CurrentRefreshRate() == target, $"{Display.CurrentRefreshRate()} Hz");
                }
            }
            finally
            {
                if (before > 0)
                    Display.SetRefreshRate(before);
            }
            Check("恢复后回读", Display.CurrentRefreshRate() == before, $"{Display.CurrentRefreshRate()} Hz");
        });

        NvmlLibrary? nvml = null;
        try
        {
            nvml = NvmlLibrary.TryLoad();
        }
        catch (Exception e)
        {
            report.AppendLine().AppendLine("== 独显").AppendLine($"  nvml.dll 加载失败, 跳过: {e.Message}");
        }
        if (nvml is null)
        {
            report.AppendLine().AppendLine("== 独显").AppendLine("  nvml.dll 不可用, 跳过");
        }
        else
        {
            using (nvml)
            {
                if (!nvml.TrySample(out var before))
                {
                    report.AppendLine().AppendLine("== 独显").AppendLine("  独显不在位, 跳过");
                }
                else
                {
                    // 驱动没有查询锁定状态的接口, P0 范围与最大频率都不随锁定变化, 只能看空闲频率是否落进了锁定的范围
                    Section("4060 频率锁定 (下限 1000 ~ 上限 1200 MHz, 随即复位)", () =>
                    {
                        report.AppendLine($"  原值: 空闲 {before.GraphicsClockMhz} MHz / P{before.PerfState} / {before.PowerWatts:F1} W");
                        // 锁定与复位都不是立即生效, 读数要等它稳定
                        NvGpuState? Settled(Func<NvGpuState, bool> done)
                        {
                            for (var attempt = 0; attempt < 15; attempt++)
                            {
                                Thread.Sleep(300);
                                if (nvml.TrySample(out var sample) && sample is not null && done(sample))
                                    return sample;
                            }
                            nvml.TrySample(out var last);
                            return last;
                        }
                        string Describe(NvGpuState? sample) => sample is null ? "读不到" : $"空闲频率 {sample.GraphicsClockMhz} MHz / P{sample.PerfState} / {sample.PowerWatts:F1} W";
                        try
                        {
                            nvml.SetLockedClocks(1200, 1000);
                            var locked = Settled(sample => sample.GraphicsClockMhz is >= 1000 and <= 1200);
                            Check("锁定后回读", locked is { GraphicsClockMhz: >= 1000 and <= 1200 }, Describe(locked));
                        }
                        finally
                        {
                            nvml.ResetLockedClocks();
                        }
                        var reset = Settled(sample => Math.Abs(sample.GraphicsClockMhz - before.GraphicsClockMhz) <= 15);
                        Check("复位后回读", reset is not null && Math.Abs(reset.GraphicsClockMhz - before.GraphicsClockMhz) <= 15, Describe(reset));
                    });

                    Section("4060 功耗墙", () =>
                    {
                        if (!before.PowerLimitAdjustable)
                        {
                            report.AppendLine($"  本机不可设置: 当前生效 {before.EnforcedLimitWatts:F0} W 由整机电源管理分配, 驱动拒绝客户端设置; 未做任何写入");
                            return;
                        }
                        var original = before.EnforcedLimitMilliwatts;
                        var loweredWatts = (int)Math.Floor((original > 110_000 ? 110_000 : original - 5_000) / 1000.0);
                        report.AppendLine($"  原值: {before.EnforcedLimitWatts:F1} W, 可调 {before.PowerLimitMinMilliwatts / 1000.0:F0}~{before.PowerLimitMaxMilliwatts / 1000.0:F0} W");
                        try
                        {
                            var lowered = nvml.SetPowerLimit(loweredWatts);
                            Thread.Sleep(8000);
                            nvml.TrySample(out var changed);
                            Check("降限后回读", lowered.Ok && changed is not null && changed.EnforcedLimitMilliwatts <= loweredWatts * 1000, changed is null ? "读不到" : $"{changed.EnforcedLimitWatts:F1} W");
                        }
                        finally
                        {
                            var restored = nvml.SetPowerLimit(original / 1000);
                            report.AppendLine($"  恢复 {original / 1000.0:F1} W: {restored.StateText}");
                        }
                        nvml.TrySample(out var after);
                        // 生效值含动态功耗预算, 会随平台状态浮动, 恢复后允许 2 W 以内的偏差
                        Check("恢复后回读", after is not null && Math.Abs(after.EnforcedLimitMilliwatts - original) <= 2_000, after is null ? "读不到" : $"{after.EnforcedLimitWatts:F1} W");
                    });
                }
            }
        }

        ActionGate.DryRun = true;
        Flush();
        return passed;
    }
}
