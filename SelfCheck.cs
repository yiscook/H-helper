using System.Diagnostics;
using System.IO;
using System.Text;
using HHelper.Config;
using HHelper.Core;
using HHelper.Modes;
using HHelper.Services;

namespace HHelper;

/// <summary>
/// 命令行自检: 读取全部硬件状态, 并在演练模式下把四个性能档位、自定义风扇的五档、三种显卡模式、充电上限各走一遍操作流程。
/// 全程不写任何硬件与系统设置, 结果写入文本文件; 唯一的例外是读 CPU 封装功耗: OS2SOC 驱动没加载时会登记并启动它。
/// </summary>
public static class SelfCheck
{
    /// <summary>一次操作的结局; 没有成功时写原因。</summary>
    private static string OutcomeText(OpResult result)
        => result.Outcome == Outcome.Failed ? $"失败: {result.Message}" : result.Outcome.ToString();

    /// <summary>一步写操作的结局, 写法与步骤行里方括号中的相同。</summary>
    private static string StepOutcome(OpResult result) => result.Outcome switch
    {
        Outcome.Done => "已执行",
        Outcome.DryRun => "演练",
        _ => "失败",
    };

    private static OpResult Collect(Task<OpResult> task)
    {
        try
        {
            return task.GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            return OpResult.Of(Outcome.Failed, e.Message, new[] { e.Message });
        }
    }

    private static OpResult<T> Collect<T>(Task<OpResult<T>> task)
    {
        try
        {
            return task.GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            return OpResult<T>.With(Outcome.Failed, e.Message, default, new[] { e.Message });
        }
    }

    private static string Guard(Func<string> action)
    {
        try
        {
            return action();
        }
        catch (Exception e)
        {
            return $"失败: {e.Message}";
        }
    }

    private static T Guard<T>(Func<T> action, T fallback)
    {
        try
        {
            return action();
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private static string DescribeDriver()
    {
        var file = KernelDriver.ImageFile(CpuPowerMeter.DriverService);
        if (file is null)
            return "驱动服务没有登记";
        // 登记这个文件的可能是荣耀电脑管家, 也可能是 H-Helper 的另一份拷贝, 只凭路径分不出是谁
        var source = string.Equals(file, CpuPowerMeter.DriverFile, StringComparison.OrdinalIgnoreCase) ? "本目录的" : "程序目录之外的";
        return $"驱动文件: {file}   版本 {FileVersionInfo.GetVersionInfo(file).FileVersion}   {source}";
    }

    private static string Describe(OpResult result) => result.Outcome switch
    {
        Outcome.Partial => $"{result.Outcome}: 固件的性能模式没有切换, {result.Notes.FirstOrDefault()}",
        Outcome.Failed => $"{result.Outcome}: {(result.Details.Count > 0 ? string.Join("、", result.Details) : result.Message)}",
        Outcome.DryRun => "演练完成, 未写入",
        _ => result.Outcome.ToString(),
    };

    /// <summary>返回 false 表示自检中途异常或报告没能写出; 已经读到的部分仍会写进报告文件。</summary>
    public static bool Run(string? outputPath)
    {
        ActionGate.DryRun = true;
        var report = new StringBuilder();
        var steps = new List<ActionStep>();
        var target = outputPath ?? Path.Combine(AppContext.BaseDirectory, "selfcheck.txt");
        var complete = true;

        // 每开始新的一节就把前面的内容落盘: 后面任何一步出问题, 已读到的部分不会丢
        void Flush(bool final)
        {
            try
            {
                File.WriteAllText(target, report.ToString(), new UTF8Encoding(true));
            }
            catch (Exception e) when (!final)
            {
                Line($"(报告暂时写不进 {target}: {e.Message}; 结束时再试一次)");
            }
        }

        void Section(string title)
        {
            Flush(false);
            report.AppendLine().AppendLine($"== {title}").AppendLine(new string('-', 64));
        }

        void Line(string text) => report.AppendLine("  " + text);

        try
        {
            Section("运行环境");
            Line($"时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            Line($"管理员权限: {(CpuPowerMeter.IsElevated ? "是" : "否")}");
            Line($"演练模式: {ActionGate.DryRun}");
            var managers = HHelperHost.RunningManagerProcesses().ToList();
            Line($"管家性能进程: {(managers.Count == 0 ? "未运行" : string.Join(", ", managers))}");
            Line(TimerResolution.Describe());

            Section("BIOS 方法通道");
            Line(Guard(() => $"固件版本: {Bios.FirmwareVersion()}"));
            Line(Guard(() => $"CPU 温度: {Bios.Temperature(0)}°C   独显温度: {Bios.Temperature(1)}°C"));
            Line(Guard(() => $"风扇: {Bios.Fan(0)}   {Bios.Fan(1)}"));
            var odv = Guard(() => string.Join(" ", Bios.ReadAllOdv().Select((v, i) => $"ODV{i}={(v == 0xFF ? "--" : v.ToString())}")));
            Line(odv);
            Line(Guard(() => $"独显状态 DGST: {Bios.ReadDgpuState()}   BIOS 显卡模式 GSMD: {Bios.ReadGpuStaticMode()}   图形类型: {Bios.ReadGraphicsType()}"));
            Line(Guard(() => $"固件性能模式 GTUB: {Bios.ReadFirmwareMode()?.Name() ?? "读取不到"}   风扇状态 GFRS: {Bios.ReadFanState()}   智能风扇表号 GSFV: {(Bios.ReadFanTable() is { } fanTable ? $"0x{fanTable:X2}" : "读取不到")}"));
            Line(Guard(() => $"充电阈值 GBTT: {Bios.ChargeThresholds()}   充电模式 GBCM: {Bios.ChargeMode()}"));
            Line(Guard(() => Bios.Charger() is { } charger
                ? $"电量百分比 GBAI(0): {Bios.BatteryInfo(0)}%   适配器: {charger.Millivolts} mV × {charger.Milliamps} mA = {charger.Millivolts * charger.Milliamps / 1_000_000} W (HUNTER 模式需要 {ModeController.HunterMinAcWatts} W, 读不到功率时放行)"
                : $"电量百分比 GBAI(0): {Bios.BatteryInfo(0)}%   适配器电压电流 GCVA: 读取不到"));

            Section("电池");
            var battery = Guard(() => Battery.Read() is { } b ? Battery.Describe(b) + $"   电压 {b.VoltageMillivolts} mV 健康度 {b.Health:F1}%" : "读取不到");
            Line(battery);
            // 与 WMI 的读数对照: 两种途径给出的供电方式、充放电状态与功率应当一致
            Line(Guard(() => Battery.ReadThroughWmi() is { } wmi ? "对照(WMI): " + Battery.Describe(wmi) : "对照(WMI): 读取不到"));

            Section("独显 (NVML)");
            NvmlLibrary? nvml = null;
            try
            {
                nvml = NvmlLibrary.TryLoad();
            }
            catch (Exception e)
            {
                Line($"加载失败: {e.Message}");
            }
            if (nvml is not null)
            {
                if (nvml.TrySample(out var state))
                {
                    Line($"{state.Name}: {state.PowerWatts:F2} W  {state.TemperatureC}°C  P{state.PerfState}  {state.GraphicsClockMhz}/{state.MemoryClockMhz} MHz");
                    Line($"P0 固有频率范围 {state.P0MinClockMhz}~{state.P0MaxClockMhz} MHz   功耗墙 {state.EnforcedLimitWatts:F0} W"
                        + (state.PowerLimitAdjustable
                            ? $" (可调 {state.PowerLimitMinMilliwatts / 1000.0:F0}~{state.PowerLimitMaxMilliwatts / 1000.0:F0} W, 默认 {state.PowerLimitDefaultMilliwatts / 1000.0:F0} W)"
                            : " (由整机电源管理分配, 不可调)"));
                }
                else
                {
                    Line("独显不在位或不可访问");
                }
            }
            else
            {
                Line("nvml.dll 不可用");
            }

            Section("显示");
            var paths = new List<DisplayPathInfo>();
            try
            {
                paths = Display.QueryPaths(true);
            }
            catch (Exception e)
            {
                Line($"查询显示路径失败: {e.Message}");
            }
            Line($"显示路径共 {paths.Count} 条 (全部显卡与虚拟显示器的组合), 其中:");
            foreach (var path in paths.Where(p => p.IsActive || (p.TargetAvailable && p.Vendor != DisplayAdapterVendor.Other)).Take(40))
                Line($"  {path}");
            var vendors = paths.Where(p => p.IsActive && p.Vendor != DisplayAdapterVendor.Other).Select(p => p.Vendor).Distinct().ToList();
            Line($"激活路径的显卡: {(vendors.Count == 0 ? "未知" : string.Join(" + ", vendors.Select(v => v == DisplayAdapterVendor.Nvidia ? "独显" : "核显")))}");
            Line(Guard(() => $"内屏由{(Display.InternalPanelVendor() switch { DisplayAdapterVendor.Nvidia => "独显", DisplayAdapterVendor.Intel => "核显", _ => "未知显卡" })}输出"));
            Line(Guard(() => $"内屏可选刷新率: {string.Join(" / ", Display.RefreshRates())} Hz   当前 {Display.CurrentRefreshRate()} Hz"));
            if (NvCpl.IsReady())
                Line(Guard(() => NvCpl.DescribeBlockingApps() is { } blocked ? blocked : "驱动报告: 没有程序会阻止切换内屏的显示输出"));
            Line(Guard(() => NvDrs.ReadExceptionApps() is { Count: > 0 } exceptions
                ? $"驱动的例外名单 {exceptions.Count} 条: {string.Join("、", exceptions)}"
                : "驱动的例外名单: 空的 (或这个版本的驱动读不到)"));
            foreach (var line in Guard(() => string.Join("\n  ", Display.DebugDump())).Split('\n'))
                Line(line.TrimEnd());

            Section("电源");
            var scheme = Guard(() => PowerSettings.ActiveScheme().ToString());
            var schemeName = PowerSettings.SchemeName(Guid.TryParse(scheme, out var g) ? g : Guid.Empty);
            Line($"活动电源方案: {schemeName} ({scheme})");
            Line(Guard(() => $"电源滑块: {PowerSettings.GetOverlay()}"));
            foreach (var def in PowerSettings.All)
            {
                var values = Guard(() =>
                {
                    var v = PowerSettings.Read(def);
                    return $"{v.Ac,4} (交流)  {v.Dc,4} (电池)   取值范围 {def.Min}~{def.Max}";
                });
                Line($"  {def.Name,-16} {values}");
            }

            Section("驱动更新 (不联网)");
            MachineInfo? machine = null;
            Line(Guard(() =>
            {
                machine = MachineInfo.Read();
                return $"机型 {machine.Product} (清单 {DriverCatalog.Model})   SKU {machine.Sku}   序列号 {(machine.SerialNumber is null ? "读不到" : "已读到, 报告里不写")}";
            }));
            var driverStates = Guard(() => DriverStateReader.Read(), (IReadOnlyList<DriverState>?)null) ?? Array.Empty<DriverState>();
            Line($"清单 {DriverCatalog.All.Count} 条, 本机在位 {driverStates.Count} 项 (读不到版本的固件没法判断有没有新版本):");
            foreach (var state in driverStates)
                Line($"  {state.Entry.Id,-3} {state.Entry.Package,-20} {(state.Version.Length > 0 ? state.Version : "(读不到)")}");
            Line(Guard(() => "比较版本: " + string.Join("   ", new[]
            {
                ("23.140.0.5", "23.40.0.2", "大于"),
                ("20.6.8.18", "20.6.8.6", "大于"),
                ("1.0.0.09", "1.0.0.9", "等于"),
                ("2.2.10200.11", "2.2.10204.8", "小于"),
            }.Select(item => $"{item.Item1} {item.Item3} {item.Item2}: {(DriverStateReader.CompareVersions(item.Item1, item.Item2) == (item.Item3 == "大于" ? 1 : item.Item3 == "等于" ? 0 : -1) ? "对" : "不对")}"))));
            Line(Guard(() =>
            {
                var sample = Path.Combine(Path.GetTempPath(), "H-Helper-unsigned-" + Guid.NewGuid().ToString("N") + ".exe");
                File.WriteAllBytes(sample, new byte[4096]);
                var signature = Authenticode.Verify(sample);
                File.Delete(sample);
                return signature.Valid ? "签名校验: 没有签名的文件被判为有效, 不对" : $"签名校验: 可用 (没有签名的文件被拒绝: {signature.Error})";
            }));

            Section("CPU 封装功耗 (OS2SOC, 需管理员; 驱动没加载时会登记并启动它)");
            var meter = CpuPowerMeter.TryOpen();
            if (meter is null)
            {
                Line(CpuPowerMeter.IsElevated ? CpuPowerMeter.OpenFailure ?? "驱动设备不可用" : "需要管理员权限, 跳过");
            }
            else
            {
                using (meter)
                {
                    if (CpuPowerMeter.LoadNote is { } loadNote)
                        Line(loadNote);
                    Line(Guard(DescribeDriver));
                    var limits = Guard(() => meter.ReadPowerLimits().ToString());
                    Line($"PL1/PL2: {limits}");
                    var samples = new List<double>();
                    try
                    {
                        meter.ReadAverageWatts();
                        for (var i = 0; i < 3; i++)
                        {
                            Thread.Sleep(1000);
                            if (meter.ReadAverageWatts() is { } watts)
                                samples.Add(watts);
                        }
                        Line($"封装功耗采样: {string.Join(" / ", samples.Select(w => w.ToString("F2"))) } W");
                    }
                    catch (Exception e)
                    {
                        Line($"封装功耗采样中断: {e.Message}; 已读到 {samples.Count} 个样本: {string.Join(" / ", samples.Select(w => w.ToString("F2")))} W");
                    }
                }
            }

            Section("操作流程演练 (不写任何设置)");
            using var host = HHelperHost.Create(new AppConfig { Persist = false });
            host.Events += message =>
            {
                if (message.Record is { } step)
                    steps.Add(step);
            };
            foreach (var tier in PerformanceModes.Defaults)
            {
                steps.Clear();
                var result = Collect(host.Tiers.ApplyAsync(tier.Tier, battery: Battery.Read()));
                Line($"档位 {tier.Name} → {Describe(result)}");
                foreach (var step in steps)
                    Line($"    [{step.StateText}] {step.Title}" + (step.Detail is null ? string.Empty : $"  ← {step.Detail}"));
            }

            steps.Clear();
            Line($"恢复自动 → {Describe(Collect(host.Tiers.RestoreAutomaticAsync()))}");
            foreach (var step in steps)
                Line($"    [{step.StateText}] {step.Title}" + (step.Detail is null ? string.Empty : $"  ← {step.Detail}"));

            foreach (var level in Enum.GetValues<FanLevel>())
            {
                steps.Clear();
                var fan = Collect(host.Tiers.SetCustomFanAsync(level));
                Line($"自定义风扇{level.Name()} → {Describe(fan)}{(fan.Notes.FirstOrDefault() is { } fanNote ? $" ({fanNote})" : string.Empty)}   表号 0x{level.Table():X2}");
                foreach (var step in steps)
                    Line($"    [{step.StateText}] {step.Title}" + (step.Detail is null ? string.Empty : $"  ← {step.Detail}"));
            }

            steps.Clear();
            Line($"自定义风扇 → 自动 → {Describe(Collect(host.Tiers.SetCustomFanAsync(null)))}");
            foreach (var step in steps)
                Line($"    [{step.StateText}] {step.Title}" + (step.Detail is null ? string.Empty : $"  ← {step.Detail}"));

            var snapshot = Guard(() => GpuModeService.ReadState(nvml is not null), (HardwareSnapshot?)null);
            if (snapshot is null)
                Line("显卡模式 → 读取不到当前状态, 这一部分跳过");
            foreach (var mode in Enum.GetValues<GpuMode>().Where(_ => snapshot is not null))
            {
                steps.Clear();
                var plan = host.GpuModes.Plan(mode, snapshot!);
                var outcome = OutcomeText(host.GpuModes.SwitchAsync(mode, snapshot!).GetAwaiter().GetResult());
                Line($"显卡模式 {GpuSwitchPlan.Name(mode)} → {outcome}{(plan.AlreadyThere ? " (已是该模式)" : string.Empty)}");
                foreach (var step in steps)
                    Line($"    [{step.StateText}] {step.Title}" + (step.Detail is null ? string.Empty : $"  ← {step.Detail}"));
            }

            steps.Clear();
            Line($"充电上限 90% → {StepOutcome(host.Charge.SetLimitAsync(90).GetAwaiter().GetResult())}");
            Line($"恢复充电 → {StepOutcome(host.Charge.SetLimitAsync(100).GetAwaiter().GetResult())}");
            Line($"刷新率 60 Hz → {StepOutcome(host.Display.SetRefreshRateAsync(60).GetAwaiter().GetResult())}");
            host.GpuLimits.SetAsync(1200, 30).GetAwaiter().GetResult();
            if (nvml is null || !nvml.PowerLimitAdjustable)
                Line("    功耗墙: 本机显卡的功耗预算由整机电源管理分配, 驱动不接受客户端设置");
            foreach (var step in steps)
                Line($"    [{step.StateText}] {step.Title}" + (step.Detail is null ? string.Empty : $"  ← {step.Detail}"));

            nvml?.Dispose();
        }
        catch (Exception e)
        {
            report.AppendLine().AppendLine("== 自检中断").AppendLine(new string('-', 64));
            Line($"{e.Message}; 没能写出完整报告, 可以重新运行一次 --selfcheck");
            complete = false;
        }
        Flush(true);
        return complete;
    }
}
