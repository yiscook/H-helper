using HHelper.Core;

namespace HHelper.Modes;

public enum PerformanceTier
{
    Quiet,
    Balanced,
    Performance,
    Turbo,
}

/// <summary>
/// 一个性能档位下发的全部内容。null 表示该项不控制、沿用系统当前值。
/// 固件侧只有智能、高能、HUNTER 三种性能模式, 由 Firmware 指定; 处理器设置、独显与风扇在这之上细分。
/// </summary>
public sealed record TierProfile
{
    public required PerformanceTier Tier { get; init; }
    public required string Name { get; init; }
    public required string Summary { get; init; }
    public required FirmwareMode Firmware { get; init; }
    public PowerOverlay? Overlay { get; init; }
    public ProcessorSettings Windows { get; init; } = new();
    public int? GpuClockMaxMhz { get; init; }
    public int? GpuPowerLimitWatts { get; init; }
    public byte? FanTable { get; init; }

    /// <summary>
    /// 叠加整组覆盖。覆盖项一经存在即完整生效; 其 Windows 字典中缺失的键沿用档位默认值,
    /// 值为 null 的键表示该项不控制。
    /// </summary>
    public TierProfile WithOverrides(TierOverrides? overrides)
    {
        if (overrides is null)
            return this;
        var windows = PowerSettings.ToDictionary(Windows);
        if (overrides.Windows is not null)
        {
            foreach (var (key, value) in overrides.Windows)
                windows[key] = value;
        }
        return this with
        {
            Firmware = overrides.Firmware,
            Overlay = overrides.ManageOverlay ? overrides.Overlay : null,
            Windows = PowerSettings.FromDictionary(windows),
            GpuClockMaxMhz = overrides.GpuClockMaxMhz,
            GpuPowerLimitWatts = overrides.GpuPowerLimitWatts,
            FanTable = overrides.FanTable,
        };
    }

    /// <summary>整组覆盖与档位默认值完全相同时不需要保存。</summary>
    public bool Matches(TierOverrides overrides) =>
        Firmware == overrides.Firmware
        && Overlay == (overrides.ManageOverlay ? overrides.Overlay : null)
        && GpuClockMaxMhz == overrides.GpuClockMaxMhz && GpuPowerLimitWatts == overrides.GpuPowerLimitWatts && FanTable == overrides.FanTable
        && (overrides.Windows is null || overrides.Windows.All(kv => GetValue(Windows, kv.Key) == kv.Value));

    private static int? GetValue(ProcessorSettings settings, string key) => PowerSettings.ToDictionary(settings).GetValueOrDefault(key);
}

/// <summary>某个档位的整组自定义。Windows 字典的值为 null 表示该项不控制。</summary>
public sealed record TierOverrides
{
    public FirmwareMode Firmware { get; set; } = FirmwareMode.None;
    public bool ManageOverlay { get; set; }
    public PowerOverlay Overlay { get; set; }
    public Dictionary<string, int?>? Windows { get; set; }
    public int? GpuClockMaxMhz { get; set; }
    public int? GpuPowerLimitWatts { get; set; }
    public byte? FanTable { get; set; }
}

public static class PerformanceModes
{
    /// <summary>
    /// 默认档位。固件的三种性能模式里, 均衡与静音用智能模式(功耗由固件按负载调度), 性能用高能模式, Turbo 用 HUNTER 模式;
    /// 固件没有单独的静音模式, 静音与均衡的差别只在处理器电源设置上。
    /// Windows 处理器设置中 Turbo 沿用厂商高性能组合(能效偏好 0、最小状态 100%、提升策略 100%);
    /// 均衡沿用厂商恢复值的核心停放、最小状态与提升策略; 能效偏好取 Windows 平衡档的 50。
    /// </summary>
    public static readonly IReadOnlyList<TierProfile> Defaults =
    [
        new()
        {
            Tier = PerformanceTier.Quiet, Name = "静音", Summary = "固件智能模式, 处理器设置最省电、最安静",
            Firmware = FirmwareMode.Smart, Overlay = PowerOverlay.BetterBattery,
            Windows = new ProcessorSettings { EnergyPreference = 90, EnergyPreferenceECore = 90, MinProcessorState = 0, MinProcessorStateECore = 0, PerfBoostPolicy = 50, CoreParkingMinCores = 15, CoreParkingMaxCores = 15, CoreParkingMaxCoresECore = 100, CoreParkingMinCoresECore = 100, SchedPolicy = 5 },
        },
        new()
        {
            Tier = PerformanceTier.Balanced, Name = "均衡", Summary = "固件智能模式, 日常使用",
            Firmware = FirmwareMode.Smart, Overlay = PowerOverlay.Balanced,
            Windows = new ProcessorSettings { EnergyPreference = 50, EnergyPreferenceECore = 50, MinProcessorState = 5, MinProcessorStateECore = 5, PerfBoostPolicy = 80, CoreParkingMinCores = 15, CoreParkingMaxCores = 15, CoreParkingMaxCoresECore = 100, CoreParkingMinCoresECore = 100, SchedPolicy = 5 },
        },
        new()
        {
            Tier = PerformanceTier.Performance, Name = "性能", Summary = "固件高能模式, 全核可睿频",
            Firmware = FirmwareMode.High, Overlay = PowerOverlay.BestPerformance,
            Windows = new ProcessorSettings { EnergyPreference = 25, EnergyPreferenceECore = 25, MinProcessorState = 5, MinProcessorStateECore = 5, PerfBoostPolicy = 100, CoreParkingMinCores = 0, CoreParkingMaxCores = 0, CoreParkingMaxCoresECore = 100, CoreParkingMinCoresECore = 100, SchedPolicy = 2 },
        },
        new()
        {
            Tier = PerformanceTier.Turbo, Name = "Turbo", Summary = "固件 HUNTER 模式, 满功耗",
            Firmware = FirmwareMode.Hunter, Overlay = PowerOverlay.BestPerformance,
            Windows = new ProcessorSettings { EnergyPreference = 0, EnergyPreferenceECore = 0, MinProcessorState = 100, MinProcessorStateECore = 100, PerfBoostPolicy = 100, CoreParkingMinCores = 0, CoreParkingMaxCores = 0, CoreParkingMaxCoresECore = 100, CoreParkingMinCoresECore = 100, SchedPolicy = 2 },
        },
    ];

    public static TierProfile Default(PerformanceTier tier) => Defaults.First(p => p.Tier == tier);
}
