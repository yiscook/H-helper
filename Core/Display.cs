using System.Runtime.InteropServices;

namespace HHelper.Core;

public enum DisplayAdapterVendor
{
    Nvidia,
    Intel,
    Other,
}

/// <summary>一条显示路径: 某个显卡的显示源连接到某个显示输出。</summary>
public sealed record DisplayPathInfo(
    DisplayAdapterVendor Vendor,
    string SourceDeviceName,
    uint SourceId,
    uint TargetId,
    string TargetName,
    uint OutputTechnology,
    bool TargetAvailable,
    bool IsActive,
    uint Width,
    uint Height,
    uint RefreshMilliHz)
{
    public string VendorName => Vendor switch { DisplayAdapterVendor.Nvidia => "独显", DisplayAdapterVendor.Intel => "核显", _ => "其它显卡" };

    public string ModeText => Width > 0 ? $"{Width}×{Height} @ {RefreshMilliHz / 1000.0:F0} Hz" : "无显示模式";

    public string TechnologyText => OutputTechnology switch
    {
        0x80000000 => "内置面板",
        6 => "LVDS",
        11 => "嵌入式 DP",
        5 => "HDMI",
        10 => "DP",
        _ => $"输出类型 0x{OutputTechnology:X}",
    };

    public override string ToString() =>
        $"源 {SourceDeviceName} → {VendorName} 目标 0x{TargetId:X} {TechnologyText}{(IsActive ? " [激活]" : string.Empty)}{(TargetAvailable ? string.Empty : " [不可用]")} {ModeText}";
}

[StructLayout(LayoutKind.Sequential)]
internal struct Luid
{
    public uint LowPart;
    public int HighPart;

    public readonly long Value => ((long)HighPart << 32) | LowPart;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Rational
{
    public uint Numerator;
    public uint Denominator;

    public readonly uint MilliHz => Denominator == 0 ? 0 : (uint)(Numerator * 1000UL / Denominator);
}

[StructLayout(LayoutKind.Sequential)]
internal struct VideoSignalInfo
{
    public ulong PixelRate;
    public Rational HSyncFreq;
    public Rational VSyncFreq;
    public uint ActiveWidth;
    public uint ActiveHeight;
    public uint TotalWidth;
    public uint TotalHeight;
    public uint AdditionalSignalInfo;
    public uint ScanLineOrdering;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SourceMode
{
    public uint Width;
    public uint Height;
    public uint PixelFormat;
    public int PositionX;
    public int PositionY;
}

// 联合体大小取三类模式信息中最大者(目标模式 48 字节)
[StructLayout(LayoutKind.Explicit, Size = 48)]
internal struct ModeUnion
{
    [FieldOffset(0)] public VideoSignalInfo TargetMode;

    [FieldOffset(0)] public SourceMode SourceMode;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ModeInfo
{
    public uint InfoType;
    public uint Id;
    public Luid AdapterId;
    public ModeUnion Union;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PathSourceInfo
{
    public Luid AdapterId;
    public uint Id;
    public int ModeInfoIndex;
    public uint StatusFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PathTargetInfo
{
    public Luid AdapterId;
    public uint Id;
    public int ModeInfoIndex;
    public uint OutputTechnology;
    public uint Rotation;
    public uint Scaling;
    public Rational RefreshRate;
    public uint ScanLineOrdering;
    public int TargetAvailable;
    public uint StatusFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PathInfo
{
    public PathSourceInfo Source;
    public PathTargetInfo Target;
    public uint Flags;

    public readonly bool IsActive => (Flags & DisplayNative.PathActive) != 0;

    public readonly bool VirtualMode => (Flags & DisplayNative.PathSupportVirtualMode) != 0;

    public readonly (long Adapter, uint Target) Key => (Target.AdapterId.Value, Target.Id);
}

[StructLayout(LayoutKind.Sequential)]
internal struct DeviceInfoHeader
{
    public uint Type;
    public uint Size;
    public Luid AdapterId;
    public uint Id;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct SourceDeviceName
{
    public DeviceInfoHeader Header;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ViewGdiDeviceName;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct AdapterName
{
    public DeviceInfoHeader Header;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string AdapterDevicePath;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct DevMode
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
    public ushort SpecVersion, DriverVersion, Size, DriverExtra;
    public uint Fields;
    public int PositionX, PositionY, DisplayOrientation, DisplayFixedOutput;
    public short Color, Duplex, YResolution, TTOption, Collate;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
    public ushort LogPixels;
    public uint BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
    public uint ICMMethod, ICMIntent, MediaType, DitherType, Reserved1, Reserved2;
    public uint PanningWidth, PanningHeight;
}

internal static class DisplayNative
{
    public const uint QueryAllPaths = 0x1, QueryActivePaths = 0x2, QueryVirtualModeAware = 0x10;


    public const uint PathActive = 0x1, PathSupportVirtualMode = 0x8;
    public const uint ModeSource = 1, ModeTarget = 2, ModeDesktopImage = 3;
    public const uint InfoSourceName = 1, InfoAdapterName = 4;
    public const uint CdsUpdateRegistry = 0x1, CdsTest = 0x2;

    [DllImport("user32.dll")]
    internal static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    internal static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths, ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topologyId);

    [DllImport("user32.dll")]
    internal static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName request);

    [DllImport("user32.dll")]
    internal static extern int DisplayConfigGetDeviceInfo(ref AdapterName request);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref DevMode devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int ChangeDisplaySettingsExW(string? deviceName, ref DevMode devMode, IntPtr hwnd, uint flags, IntPtr parameter);
    // 正数是显示配置查询的 ERROR_ 码, 负数是提交显示模式的 DISP_CHANGE_ 码

    internal static string DescribeError(int code) => code switch
    {
        -1 => "显示模式没有提交成功 (锁屏或安全桌面期间会这样)",
        -2 => "显示模式不受支持",
        -3 => "显示模式没有写入注册表",
        -4 => "标志无效",
        -5 => "参数无效",
        -6 => "这种双显示输出的显示模式不受支持",
        5 => "拒绝访问",
        _ => $"错误码 {code}",
    };
}

/// <summary>显示拓扑查询与刷新率切换。内屏连到哪块显卡由切换芯片与显卡驱动决定, 这里只读取。</summary>
public static class Display
{
    private const int EnumCurrentSettings = -1;
    private const int NoIndex = 0xFFFF;
    private const uint QueryAll = DisplayNative.QueryAllPaths | DisplayNative.QueryVirtualModeAware;
    private const uint QueryActive = DisplayNative.QueryActivePaths | DisplayNative.QueryVirtualModeAware;

    private sealed class RawPath
    {
        public required PathInfo Path { get; init; }
        public required string SourceName { get; init; }
        public required string AdapterPath { get; init; }

        public DisplayAdapterVendor Vendor => VendorOf(AdapterPath);

        public (long Adapter, uint Target) Key => Path.Key;

        public (int Clone, int Source) SourceModes => Path.VirtualMode
            ? ((int)(Path.Source.ModeInfoIndex & 0xFFFF), (int)((uint)Path.Source.ModeInfoIndex >> 16))
            : (NoIndex, Path.Source.ModeInfoIndex);

        public (int Desktop, int Target) TargetModes => Path.VirtualMode
            ? ((int)(Path.Target.ModeInfoIndex & 0xFFFF), (int)((uint)Path.Target.ModeInfoIndex >> 16))
            : (NoIndex, Path.Target.ModeInfoIndex);
    }

    private static bool HasIndex(int index) => index >= 0 && index != NoIndex;

    private static DisplayAdapterVendor VendorOf(string adapterPath) => adapterPath.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)
        ? DisplayAdapterVendor.Nvidia
        : adapterPath.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ? DisplayAdapterVendor.Intel : DisplayAdapterVendor.Other;

    private static (List<RawPath> Paths, ModeInfo[] Modes) Query(uint flags)
    {
        var code = DisplayNative.GetDisplayConfigBufferSizes(flags, out var pathCount, out var modeCount);
        if (code != 0)
            throw new InvalidOperationException($"查询显示配置大小失败: {DisplayNative.DescribeError(code)} (0x{code:X})");
        var paths = new PathInfo[pathCount];
        var modes = new ModeInfo[modeCount];
        code = DisplayNative.QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
        if (code != 0)
            throw new InvalidOperationException($"查询显示配置失败: {DisplayNative.DescribeError(code)} (0x{code:X})");
        return (paths.Take((int)pathCount).Select(Describe).ToList(), modes.Take((int)modeCount).ToArray());
    }

    private static RawPath Describe(PathInfo path)
    {
        var source = new SourceDeviceName
        {
            Header = new DeviceInfoHeader { Type = DisplayNative.InfoSourceName, Size = (uint)Marshal.SizeOf<SourceDeviceName>(), AdapterId = path.Source.AdapterId, Id = path.Source.Id },
            ViewGdiDeviceName = string.Empty,
        };
        var adapter = new AdapterName
        {
            Header = new DeviceInfoHeader { Type = DisplayNative.InfoAdapterName, Size = (uint)Marshal.SizeOf<AdapterName>(), AdapterId = path.Source.AdapterId, Id = path.Source.Id },
            AdapterDevicePath = string.Empty,
        };
        DisplayNative.DisplayConfigGetDeviceInfo(ref source);
        DisplayNative.DisplayConfigGetDeviceInfo(ref adapter);
        return new RawPath { Path = path, SourceName = source.ViewGdiDeviceName, AdapterPath = adapter.AdapterDevicePath };
    }

    private static ModeInfo ModeAt(ModeInfo[] modes, int index) => HasIndex(index) && index < modes.Length ? modes[index] : default;

    private static (uint Width, uint Height, uint Refresh) ResolveMode(RawPath raw, ModeInfo[] modes)
    {
        var sourceMode = ModeAt(modes, raw.SourceModes.Source);
        var targetMode = ModeAt(modes, raw.TargetModes.Target);
        uint width = 0, height = 0, refresh = 0;
        if (sourceMode.InfoType == DisplayNative.ModeSource)
        {
            width = sourceMode.Union.SourceMode.Width;
            height = sourceMode.Union.SourceMode.Height;
        }
        if (targetMode.InfoType == DisplayNative.ModeTarget)
        {
            refresh = targetMode.Union.TargetMode.VSyncFreq.MilliHz;
            if (width == 0)
            {
                width = targetMode.Union.TargetMode.ActiveWidth;
                height = targetMode.Union.TargetMode.ActiveHeight;
            }
        }
        return (width, height, refresh);
    }

    private static DisplayPathInfo ToInfo(RawPath raw, ModeInfo[] modes)
    {
        var (width, height, refresh) = ResolveMode(raw, modes);
        return new DisplayPathInfo(raw.Vendor, raw.SourceName, raw.Path.Source.Id, raw.Path.Target.Id,
            $"输出 0x{raw.Path.Target.Id:X}", raw.Path.Target.OutputTechnology, raw.Path.Target.TargetAvailable != 0,
            raw.Path.IsActive, width, height, refresh);
    }

    private static bool IsPanelTechnology(uint technology) => technology is 0x80000000 or 6 or 11 or 13;

    /// <summary>
    /// 找出属于内屏的显示目标。同一块内屏在不同显卡上以不同目标出现, 输出类型也可能不同
    /// (核显侧为内置面板, 经切换芯片后为普通 DP), 因此按"内置面板类输出类型"与"当前唯一激活的显示目标"两条规则识别。
    /// </summary>
    private static HashSet<(long Adapter, uint Target)> InternalKeys(List<RawPath> paths)
    {
        var keys = new HashSet<(long Adapter, uint Target)>();
        foreach (var path in paths.Where(p => IsPanelTechnology(p.Path.Target.OutputTechnology)))
            keys.Add(path.Key);
        var active = paths.Where(p => p.Path.IsActive).Select(p => p.Key).Distinct().ToList();
        if (active.Count == 1)
            keys.Add(active[0]);
        return keys;
    }

    /// <summary>读取显示路径, 默认包含未激活的候选路径。只读取, 不改变显示配置。</summary>
    public static List<DisplayPathInfo> QueryPaths(bool includeInactive = true)
    {
        var (paths, modes) = Query(includeInactive ? QueryAll : QueryActive);
        return paths.Select(p => ToInfo(p, modes)).ToList();
    }

    private sealed record Topology(List<RawPath> Paths, ModeInfo[] Modes, HashSet<(long Adapter, uint Target)> Internal, List<RawPath> ActiveInternal);

    private static Topology ReadTopology()
    {
        var (paths, modes) = Query(QueryAll);
        var internalKeys = InternalKeys(paths);
        var active = paths.Where(p => p.Path.IsActive).ToList();
        return new Topology(paths, modes, internalKeys, active.Where(p => internalKeys.Contains(p.Key)).ToList());
    }

    /// <summary>内屏当前由哪个显卡输出; 没有激活的内屏路径时为 null。</summary>
    public static DisplayAdapterVendor? InternalPanelVendor()
    {
        var vendors = ReadTopology().ActiveInternal.Select(p => p.Vendor).Where(v => v != DisplayAdapterVendor.Other).Distinct().ToList();
        return vendors.Count == 1 ? vendors[0] : null;
    }

    /// <summary>
    /// 同上, 供反复读取的场合。独显正在弹出或接入时不查显示配置, 返回 null: 显卡被系统移除的途中, 查询要等到移除结束才返回
    /// (见过两分半钟), 会把轮询和命令行拖住。调用方这时沿用上一次的值。
    /// </summary>
    public static DisplayAdapterVendor? InternalPanelVendor(DgpuState dgpu) =>
        dgpu is DgpuState.Ejecting or DgpuState.Inserting ? null : InternalPanelVendor();

    /// <summary>同 <see cref="CurrentRefreshRate()"/>; 独显正在弹出或接入时不查显示配置, 返回 0。</summary>
    public static uint CurrentRefreshRate(DgpuState dgpu) =>
        dgpu is DgpuState.Ejecting or DgpuState.Inserting ? 0 : CurrentRefreshRate();

    private static RawPath? ActiveMainDisplay(List<RawPath> paths) =>
        paths.FirstOrDefault(p => p.Path.IsActive && p.SourceName.Length > 0 && p.Vendor != DisplayAdapterVendor.Other);

    /// <summary>内屏在当前分辨率下可选的刷新率(从小到大), 以内屏当前的激活路径为准。</summary>
    public static List<uint> RefreshRates()
    {
        var (paths, modes) = Query(QueryActive);
        var active = ActiveMainDisplay(paths);
        if (active is null)
            return new List<uint>();
        var (width, height, _) = ResolveMode(active, modes);
        var rates = new SortedSet<uint>();
        var mode = NewDevMode();
        for (var i = 0; DisplayNative.EnumDisplaySettingsW(active.SourceName, i, ref mode); i++)
        {
            if (mode.PelsWidth == width && mode.PelsHeight == height && mode.DisplayFrequency > 1 && mode.BitsPerPel >= 32)
                rates.Add(mode.DisplayFrequency);
        }
        return rates.ToList();
    }

    public static uint CurrentRefreshRate()
    {
        var (paths, modes) = Query(QueryActive);
        var active = ActiveMainDisplay(paths);
        // 面板标称 120 Hz 的显示模式实际是 119.9x Hz, 取整到标称值才能与刷新率按钮对上
        return active is null ? 0 : (ResolveMode(active, modes).Refresh + 500) / 1000;
    }

    private static DevMode NewDevMode() =>
        new() { DeviceName = new string('\0', 32), FormName = new string('\0', 32), Size = (ushort)Marshal.SizeOf<DevMode>() };

    /// <summary>
    /// 当前会话能否提交显示模式变更。锁屏或安全桌面期间, 用户桌面的进程提交任何显示模式(包括原样提交当前模式)都会被拒,
    /// 这与所要切换的刷新率是否可用无关。只做校验, 不改变显示配置。
    /// </summary>
    public static (bool Allowed, string Reason) CanChangeDisplayMode()
    {
        var (paths, _) = Query(QueryActive);
        var active = ActiveMainDisplay(paths);
        if (active is null)
            return (false, "没有激活的内屏显示路径");
        var current = NewDevMode();
        if (!DisplayNative.EnumDisplaySettingsW(active.SourceName, EnumCurrentSettings, ref current))
            return (false, "读取内屏当前显示模式失败");
        var code = DisplayNative.ChangeDisplaySettingsExW(active.SourceName, ref current, IntPtr.Zero, DisplayNative.CdsTest, IntPtr.Zero);
        return code == 0 ? (true, string.Empty) : (false, $"校验返回 {DisplayNative.DescribeError(code)} (0x{code:X})");
    }

    /// <summary>切换内屏刷新率, 分辨率与缩放不变。</summary>
    public static ActionStep SetRefreshRate(uint hz)
    {
        return ActionGate.Run($"内屏刷新率 = {hz} Hz", $"ChangeDisplaySettingsEx(内屏, {hz} Hz, CDS_UPDATEREGISTRY)", () =>
        {
            var (paths, _) = Query(QueryActive);
            var active = ActiveMainDisplay(paths) ?? throw new InvalidOperationException("没有找到激活的内屏显示路径");
            var current = NewDevMode();
            if (!DisplayNative.EnumDisplaySettingsW(active.SourceName, EnumCurrentSettings, ref current))
                throw new InvalidOperationException("读取内屏当前显示模式失败");
            current.DisplayFrequency = hz;
            var code = DisplayNative.ChangeDisplaySettingsExW(active.SourceName, ref current, IntPtr.Zero, DisplayNative.CdsUpdateRegistry, IntPtr.Zero);
            if (code != 0)
            {
                var (allowed, reason) = CanChangeDisplayMode();
                throw new InvalidOperationException(!allowed
                    ? $"当前会话无法变更显示模式, 解锁后在桌面重试 ({reason})"
                    : $"切换刷新率失败: {DisplayNative.DescribeError(code)} (0x{code:X})");
            }
            return $"{hz} Hz";
        });
    }

    public static List<string> DebugDump()
    {
        var (paths, modes) = Query(QueryAll);
        var lines = new List<string>
        {
            $"路径结构大小 {Marshal.SizeOf<PathInfo>()}  模式结构大小 {Marshal.SizeOf<ModeInfo>()}  路径 {paths.Count} 条  模式 {modes.Length} 条",
        };
        for (var i = 0; i < Math.Min(3, paths.Count); i++)
        {
            ReadOnlySpan<PathInfo> one = new[] { paths[i].Path };
            lines.Add($"路径 {i} (激活={paths[i].Path.IsActive}): {Convert.ToHexString(MemoryMarshal.AsBytes(one))}");
        }
        for (var i = 0; i < Math.Min(4, modes.Length); i++)
            lines.Add($"模式 {i}: {Convert.ToHexString(MemoryMarshal.AsBytes(modes.AsSpan(i, 1)))}");
        return lines;
    }
}
