using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace HHelper.Core;

public enum PowerOverlay
{
    BetterBattery,
    Balanced,
    BestPerformance,
}

/// <summary>一项处理器电源设置的标识与取值范围。子组均为处理器子组。</summary>
public sealed record SettingDef(string Key, string Name, Guid Setting, int Min, int Max)
{
    public static readonly Guid Subgroup = new("{54533251-82BE-4824-96C1-47B60B740D00}");

    public bool IsPercent => Key is not ("SchedPolicy" or "BoostMode" or "Epp" or "Epp1");

    // 取值名称沿用 Windows 电源设置里的叫法(powercfg /qh 的“可能的设置友好名称”), 便于与系统自己的显示对照
    public string Describe(int value) => Key switch
    {
        "SchedPolicy" => value == 5 ? "自动" : value == 2 ? "首选高性能处理器" : value == 0 ? "所有处理器" : $"策略 {value}",
        "BoostMode" => value switch
        {
            0 => "禁用",
            1 => "启用",
            2 => "高性能",
            3 => "高效启用",
            4 => "高性能高效启用",
            5 => "积极且有保障",
            6 => "高效、积极且有保障",
            _ => $"模式 {value}",
        },
        _ => IsPercent ? $"{value}%" : value.ToString(),
    };
}

/// <summary>处理器电源设置的目标值。null 表示该项保持系统当前值, 不由本工具改写。</summary>
public sealed record ProcessorSettings
{
    public int? EnergyPreference { get; init; }
    public int? EnergyPreferenceECore { get; init; }
    public int? MinProcessorState { get; init; }
    public int? MinProcessorStateECore { get; init; }
    public int? MaxProcessorState { get; init; }
    public int? PerfBoostPolicy { get; init; }
    public int? PerfBoostMode { get; init; }
    public int? CoreParkingMinCores { get; init; }
    public int? CoreParkingMaxCores { get; init; }
    public int? CoreParkingMinCoresECore { get; init; }
    public int? CoreParkingMaxCoresECore { get; init; }
    public int? SchedPolicy { get; init; }
}

/// <summary>一条电源设置在交流与电池两种供电下的当前值。</summary>
public sealed record SettingValues(SettingDef Def, uint Ac, uint Dc);

internal static class PowerNative
{
    [DllImport("powrprof.dll")]
    internal static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerSetActiveScheme(IntPtr root, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerReadFriendlyName(IntPtr root, ref Guid scheme, IntPtr subgroup, IntPtr setting, IntPtr buffer, ref uint bufferSize);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, uint value);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, uint value);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerGetEffectiveOverlayScheme(out Guid overlay);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerGetActualOverlayScheme(out Guid overlay);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerSetActiveOverlayScheme(ref Guid overlay);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr LocalFree(IntPtr memory);
}

/// <summary>Windows 电源设置的读写。所有写入都落在当前活动电源方案上, 并同时写交流与电池两组值。</summary>
public static class PowerSettings
{
    public static readonly Guid OverlayBetterBattery = new("{961CC777-2547-4F9D-8174-7D86181B8A7A}");
    public static readonly Guid OverlayBalanced = new("{00000000-0000-0000-0000-000000000000}");
    public static readonly Guid OverlayBestPerformance = new("{DED574B5-45A0-4F42-8737-46345C09C238}");

    private static readonly SettingDef Epp = new("Epp", "能效偏好(性能核)", new Guid("{36687F9E-E3A5-4DBF-B1DC-15EB381C6863}"), 0, 100);
    private static readonly SettingDef Epp1 = new("Epp1", "能效偏好(能效核)", new Guid("{36687F9E-E3A5-4DBF-B1DC-15EB381C6864}"), 0, 100);
    private static readonly SettingDef MinState = new("MinState", "最小处理器状态(性能核)", new Guid("{893DEE8E-2BEF-41E0-89C6-B55D0929964C}"), 0, 100);
    private static readonly SettingDef MinState1 = new("MinState1", "最小处理器状态(能效核)", new Guid("{893DEE8E-2BEF-41E0-89C6-B55D0929964D}"), 0, 100);
    private static readonly SettingDef MaxState = new("MaxState", "最大处理器状态", new Guid("{BC5038F7-23E0-4960-96DA-33ABAF5935EC}"), 0, 100);
    private static readonly SettingDef BoostPolicy = new("BoostPolicy", "性能提升策略", new Guid("{45BCC044-D885-43E2-8605-EE0EC6E96B59}"), 0, 100);
    // 睿频模式: 本机的电源设置只有 0~6 七个取值, 7 不提供
    private static readonly SettingDef BoostMode = new("BoostMode", "睿频模式", new Guid("{BE337238-0D82-4146-A960-4F3749D470C7}"), 0, 6);
    private static readonly SettingDef CpMin = new("CpMin", "核心停放下限(性能核)", new Guid("{0CC5B647-C1DF-4637-891A-DEC35C318583}"), 0, 100);
    private static readonly SettingDef CpMax = new("CpMax", "核心停放上限(性能核)", new Guid("{0CC5B647-C1DF-4637-891A-DEC35C318584}"), 0, 100);
    private static readonly SettingDef CpMax1 = new("CpMax1", "核心停放上限(能效核)", new Guid("{EA062031-0E34-4FF1-9B6D-EB1059334028}"), 0, 100);
    private static readonly SettingDef CpMin1 = new("CpMin1", "核心停放下限(能效核)", new Guid("{EA062031-0E34-4FF1-9B6D-EB1059334029}"), 0, 100);
    private static readonly SettingDef SchedPolicy = new("SchedPolicy", "线程调度策略", new Guid("{93B8B6DC-0698-4D1C-9EE4-0644E900C85D}"), 0, 5);

    /// <summary>全部受控设置, 顺序即界面的显示顺序。</summary>
    public static readonly SettingDef[] All = { Epp, Epp1, MinState, MinState1, MaxState, BoostPolicy, BoostMode, CpMin, CpMax, CpMin1, CpMax1, SchedPolicy };

    public static Guid ActiveScheme()
    {
        var hr = PowerNative.PowerGetActiveScheme(IntPtr.Zero, out var pointer);
        if (hr != 0)
            throw new InvalidOperationException($"读取活动电源方案失败 (0x{hr:X})");
        try
        {
            return Marshal.PtrToStructure<Guid>(pointer);
        }
        finally
        {
            PowerNative.LocalFree(pointer);
        }
    }

    /// <summary>缓冲为空地问方案的名字时, 本机回 0 并给出需要的字节数; 文档写的是回这个值。两种都当作问到了。</summary>
    private const uint ErrorMoreData = 234;

    /// <summary>电源方案的名字。Windows 自带的三个方案是固定的; 厂商添加的方案从系统读一次后记住, 它们的 GUID 随厂商软件的重装而变。</summary>
    private static readonly ConcurrentDictionary<Guid, string> SchemeNames = new();

    public static string SchemeName(Guid scheme) => SchemeNames.GetOrAdd(scheme, ReadSchemeName);

    private static string ReadSchemeName(Guid scheme)
    {
        if (scheme == new Guid("{381B4222-F694-41F0-9685-FF5BB260DF2E}"))
            return "平衡";
        if (scheme == new Guid("{8C5E7FDA-E8BF-4A96-9A85-A6E23A8C635C}"))
            return "高性能";
        if (scheme == new Guid("{A1841308-3541-4FAB-BC81-F71556F20B4A}"))
            return "节能";
        var size = 0u;
        var asked = PowerNative.PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
        if (size < 2 || asked != 0 && asked != ErrorMoreData)
            return scheme.ToString();
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            var result = PowerNative.PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size);
            var name = result == 0 ? Marshal.PtrToStringUni(buffer) : null;
            return string.IsNullOrWhiteSpace(name) ? scheme.ToString() : name;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void Check(uint hr, string what)
    {
        if (hr != 0)
            throw new InvalidOperationException($"{what}失败 (0x{hr:X})");
    }

    public static SettingValues Read(SettingDef def)
    {
        var scheme = ActiveScheme();
        var subgroup = SettingDef.Subgroup;
        var setting = def.Setting;
        Check(PowerNative.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out var ac), $"读取 {def.Name}(交流)");
        Check(PowerNative.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out var dc), $"读取 {def.Name}(电池)");
        return new SettingValues(def, ac, dc);
    }

    public static List<SettingValues> ReadAll() => All.Select(Read).ToList();

    private static int? GetValue(ProcessorSettings target, SettingDef def)
    {
        return def.Key switch
        {
            "Epp" => target.EnergyPreference,
            "Epp1" => target.EnergyPreferenceECore,
            "MinState" => target.MinProcessorState,
            "MinState1" => target.MinProcessorStateECore,
            "MaxState" => target.MaxProcessorState,
            "BoostPolicy" => target.PerfBoostPolicy,
            "BoostMode" => target.PerfBoostMode,
            "CpMin" => target.CoreParkingMinCores,
            "CpMax" => target.CoreParkingMaxCores,
            "CpMin1" => target.CoreParkingMinCoresECore,
            "CpMax1" => target.CoreParkingMaxCoresECore,
            "SchedPolicy" => target.SchedPolicy,
            _ => null,
        };
    }

    /// <summary>
    /// 把一组处理器设置写入当前活动电源方案(交流与电池同时写), 最后重新应用方案使其立即生效。
    /// 已经等于目标值的项不重复写入。
    /// </summary>
    public static List<ActionStep> Apply(ProcessorSettings target)
    {
        var steps = new List<ActionStep>();
        var scheme = ActiveScheme();
        var subgroup = SettingDef.Subgroup;
        foreach (var def in All)
        {
            var wanted = GetValue(target, def);
            if (wanted is null)
                continue;
            var value = Math.Clamp(wanted.Value, def.Min, def.Max);
            var current = Read(def);
            var text = $"{def.Name} = {def.Describe(value)}";
            if (current.Ac == value && current.Dc == value)
                continue;
            var setting = def.Setting;
            steps.Add(ActionGate.Run(text, $"{def.Key} ← {value} (方案 {SchemeName(scheme)}, 交流与电池)", () =>
            {
                Check(PowerNative.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, (uint)value), $"写入 {def.Name}(交流)");
                Check(PowerNative.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, (uint)value), $"写入 {def.Name}(电池)");
                return $"{def.Key} = {value}";
            }));
        }
        if (steps.Count > 0)
        {
            steps.Add(ActionGate.Run("应用电源方案", "PowerSetActiveScheme", () =>
            {
                Check(PowerNative.PowerSetActiveScheme(IntPtr.Zero, ref scheme), "应用电源方案");
                return SchemeName(scheme);
            }));
        }
        return steps;
    }

    /// <summary>把一项设置的交流与电池值分别写回并应用方案, 用于恢复到先前读到的值。</summary>
    public static ActionStep Restore(SettingDef def, uint ac, uint dc)
    {
        return ActionGate.Run($"恢复 {def.Name}", $"{def.Key} ← {ac} / {dc} (交流与电池)", () =>
        {
            var scheme = ActiveScheme();
            var subgroup = SettingDef.Subgroup;
            var setting = def.Setting;
            Check(PowerNative.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, ac), $"恢复 {def.Name}(交流)");
            Check(PowerNative.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, dc), $"恢复 {def.Name}(电池)");
            Check(PowerNative.PowerSetActiveScheme(IntPtr.Zero, ref scheme), "应用电源方案");
            return $"{def.Key} = {ac} / {dc}";
        });
    }

    /// <summary>滑块当前所在的位置, 即系统采纳的值; 设置后回读的也是它。</summary>
    public static PowerOverlay GetOverlay()
    {
        Check(PowerNative.PowerGetActualOverlayScheme(out var overlay), "读取电源滑块");
        return ToOverlay(overlay);
    }

    /// <summary>
    /// 系统报告的生效位置。它与滑块所在位置可以不一致(例如滑块在“平衡”而生效位置是“最佳能效”),
    /// 不一致时档位里的滑块一项未必改变实际行为。读不到时为 null。
    /// </summary>
    public static PowerOverlay? GetEffectiveOverlay() =>
        PowerNative.PowerGetEffectiveOverlayScheme(out var overlay) == 0 ? ToOverlay(overlay) : null;

    public static PowerOverlay ToOverlay(Guid overlay) => overlay switch
    {
        var g when g == OverlayBestPerformance => PowerOverlay.BestPerformance,
        var g when g == OverlayBetterBattery => PowerOverlay.BetterBattery,
        _ => PowerOverlay.Balanced,
    };

    public static Guid FromOverlay(PowerOverlay overlay) => overlay switch
    {
        PowerOverlay.BestPerformance => OverlayBestPerformance,
        PowerOverlay.BetterBattery => OverlayBetterBattery,
        _ => OverlayBalanced,
    };

    public static string OverlayName(PowerOverlay overlay) => overlay switch
    {
        PowerOverlay.BestPerformance => "最佳性能",
        PowerOverlay.BetterBattery => "最佳能效",
        _ => "平衡",
    };

    /// <summary>
    /// 设置后稍等再回读电源滑块, 与刚设置的值一致才算生效: 处理器设置写完要重新应用电源方案,
    /// 这一步和别的程序都可能把滑块改回去。
    /// </summary>
    public static bool StaysAt(PowerOverlay overlay)
    {
        System.Threading.Thread.Sleep(400);
        try
        {
            return GetOverlay() == overlay;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static ActionStep SetOverlay(PowerOverlay overlay)
    {
        var name = OverlayName(overlay);
        return ActionGate.Run($"电源滑块: {name}", $"PowerSetActiveOverlayScheme({overlay})", () =>
        {
            var guid = FromOverlay(overlay);
            Check(PowerNative.PowerSetActiveOverlayScheme(ref guid), "设置电源滑块");
            return name;
        });
    }

    /// <summary>把一组设置转换为键值字典(含全部键, 未控制的项为 null), 用于配置持久化与合并。</summary>
    public static Dictionary<string, int?> ToDictionary(ProcessorSettings settings)
    {
        var result = new Dictionary<string, int?>();
        foreach (var def in All)
            result[def.Key] = GetValue(settings, def);
        return result;
    }

    /// <summary>从键值字典恢复一组设置; 缺失或值为 null 的键表示不控制。</summary>
    public static ProcessorSettings FromDictionary(IReadOnlyDictionary<string, int?> values)
    {
        int? Get(string key) => values.TryGetValue(key, out var v) ? v : null;
        return new ProcessorSettings
        {
            EnergyPreference = Get("Epp"),
            EnergyPreferenceECore = Get("Epp1"),
            MinProcessorState = Get("MinState"),
            MinProcessorStateECore = Get("MinState1"),
            MaxProcessorState = Get("MaxState"),
            PerfBoostPolicy = Get("BoostPolicy"),
            PerfBoostMode = Get("BoostMode"),
            CoreParkingMinCores = Get("CpMin"),
            CoreParkingMaxCores = Get("CpMax"),
            CoreParkingMinCoresECore = Get("CpMin1"),
            CoreParkingMaxCoresECore = Get("CpMax1"),
            SchedPolicy = Get("SchedPolicy"),
        };
    }
}
