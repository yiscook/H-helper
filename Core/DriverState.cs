using System.Globalization;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HHelper.Core;

/// <summary>一台在位的设备与它正在使用的驱动。</summary>
internal sealed record PresentDevice(string InstanceId, string[] HardwareIds, string DriverVersion, string DriverProvider, string Description);

/// <summary>一项驱动在本机上的状态。</summary>
public sealed record DriverState(DriverEntry Entry, bool Present, string Version)
{
    /// <summary>驱动更新页上显示的版本。一般就是 Version; 固件的版本另有所指时由机型信息补上。</summary>
    public string DisplayVersion { get; init; } = Version;

    /// <summary>显示的版本不是本机这一项的版本号时, 说明它是什么, 例如“USB 设备描述里的版本”; 没有时为 null。</summary>
    public string? DisplayVersionNote { get; init; }

    /// <summary>请求里报给服务器的版本: 读不到时是 0。</summary>
    public string RequestVersion => Version.Length > 0 ? Version : "0";

    /// <summary>
    /// 能不能判断新旧。设备驱动与应用读不到版本按未安装处理, 服务器有包就可以装;
    /// 固件读不到版本时没有依据判断服务器上的包是比本机新还是旧, 不报为可更新。
    /// </summary>
    public bool Comparable => Version.Length > 0 || Entry.Kind != DriverKind.Firmware;
}

public static class DriverStateReader
{
    private const uint DigcfPresent = 0x2, DigcfAllClasses = 0x4;
    private const uint ErrorInsufficientBuffer = 122;

    private static readonly DevPropKey HardwareIdsKey = new(new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0), 3);
    private static readonly DevPropKey FriendlyNameKey = new(new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0), 14);
    private static readonly DevPropKey DriverVersionKey = new(new Guid(0xa8b865dd, 0x2e3d, 0x4094, 0xad, 0x97, 0xe5, 0x93, 0xa7, 0x0c, 0x75, 0xd6), 3);
    private static readonly DevPropKey DriverProviderKey = new(new Guid(0xa8b865dd, 0x2e3d, 0x4094, 0xad, 0x97, 0xe5, 0x93, 0xa7, 0x0c, 0x75, 0xd6), 9);

    private static readonly char[] Separators = { '.', '(', ')', ' ', '_' };

    /// <summary>枚举在位的设备, 取每台的硬件 ID 与正在使用的驱动。</summary>
    private static IReadOnlyList<PresentDevice> PresentDevices()
    {
        var set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DigcfPresent | DigcfAllClasses);
        if (set == new IntPtr(-1))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "枚举设备失败");
        var devices = new List<PresentDevice>();
        try
        {
            for (uint index = 0; ; index++)
            {
                var info = new DevInfoData { Size = (uint)Marshal.SizeOf<DevInfoData>() };
                if (!SetupDiEnumDeviceInfo(set, index, ref info))
                    break;
                var id = new char[1024];
                CM_Get_Device_IDW(info.DevInst, id, (uint)id.Length, 0);
                var hardwareIds = ReadStringList(set, ref info, HardwareIdsKey);
                if (hardwareIds.Length == 0)
                    continue;
                devices.Add(new PresentDevice(new string(id, 0, Array.IndexOf(id, '\0')), hardwareIds,
                    ReadStringList(set, ref info, DriverVersionKey).FirstOrDefault() ?? string.Empty,
                    ReadStringList(set, ref info, DriverProviderKey).FirstOrDefault() ?? string.Empty,
                    ReadStringList(set, ref info, FriendlyNameKey).FirstOrDefault() ?? string.Empty));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        return devices;
    }

    /// <summary>
    /// 读出清单里每一项在本机的状态。同一个编号有多条时, 只留硬件在位的那一条;
    /// 读的是设备正在使用的驱动, 不是驱动库里版本最高的包: 驱动库里有比设备所用版本更新的包时, 仍以设备所用的为准。
    /// </summary>
    public static IReadOnlyList<DriverState> Read()
    {
        var devices = PresentDevices();
        var states = new List<DriverState>();
        foreach (var group in DriverCatalog.All.GroupBy(entry => entry.Id))
        {
            var entry = group.FirstOrDefault(e => e.HardwareIdList.Length == 0 || e.HardwareIdList.Any(id => devices.Any(d => d.HardwareIds.Any(h => Matches(h, id)))));
            if (entry is not null)
            {
                var state = new DriverState(entry, true, ReadVersion(entry, devices));
                // 固件的版本记录不在时, 页面上显示 USB 设备描述里的设备版本
                if (state.Version.Length == 0 && entry.Kind == DriverKind.Firmware && UsbDeviceVersion(entry, devices) is { } deviceVersion)
                    state = state with { DisplayVersion = deviceVersion, DisplayVersionNote = "USB 设备描述里的版本" };
                states.Add(state);
            }
        }
        return states;
    }

    /// <summary>
    /// USB 设备描述里的设备版本: 硬件 ID 里 REV_ 后面的四位十六进制, 高字节是主版本, 低字节是两个十进制位。
    /// 摄像头这类设备的固件升级后它会变。它不是固件包的版本号, 只用来显示, 不参与比较。设备不在或找不到时为 null。
    /// </summary>
    private static string? UsbDeviceVersion(DriverEntry entry, IReadOnlyList<PresentDevice> devices)
    {
        const string marker = "&REV_";
        foreach (var hardwareId in devices.SelectMany(device => device.HardwareIds))
        {
            var at = hardwareId.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (at < 0 || at + marker.Length + 4 > hardwareId.Length || !entry.HardwareIdList.Any(id => Matches(hardwareId, id)))
                continue;
            var text = hardwareId.Substring(at + marker.Length, 4);
            if (!ushort.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
                return null;
            var high = (value >> 4) & 0xF;
            var low = value & 0xF;
            return high <= 9 && low <= 9 ? $"{value >> 8}.{high}{low}" : $"0x{text}";
        }
        return null;
    }

    /// <summary>
    /// 按小数点分段比较版本, 每段按数值比; 段数不同时缺的一段按 0, 不是数字的段最小。
    /// 固件与应用的版本段数不一 (如 1.15、1.0.0.09), 不能按字符串比。
    /// </summary>
    public static int CompareVersions(string left, string right)
    {
        var a = left.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var b = right.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var difference = Part(a, i) - Part(b, i);
            if (difference != 0)
                return difference > 0 ? 1 : -1;
        }
        return 0;

        static long Part(string[] parts, int index) =>
            index < parts.Length && long.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1;
    }

    /// <summary>设备的硬件 ID 是否对上清单里的 ID: 清单里的是设备硬件 ID 的开头, 或去掉总线前缀后的开头 (音频设备带 HDAUDIO\ 前缀, 清单里没有)。</summary>
    private static bool Matches(string hardwareId, string entryId)
    {
        if (hardwareId.StartsWith(entryId, StringComparison.OrdinalIgnoreCase))
            return true;
        var slash = hardwareId.IndexOf('\\');
        return slash >= 0 && hardwareId.AsSpan(slash + 1).StartsWith(entryId, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadVersion(DriverEntry entry, IReadOnlyList<PresentDevice> devices) => entry.Source switch
    {
        VersionSource.Device => DeviceVersion(entry, devices),
        VersionSource.Uninstall => ReadValue(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + entry.SourceArg, "DisplayVersion"),
        VersionSource.Onekey => ReadValue(@"SOFTWARE\Wow6432Node\Onekey", "OneKeyVersion", entry.SourceArg),
        VersionSource.Bios => ReadValue(@"HARDWARE\DESCRIPTION\System\BIOS", "BIOSVersion"),
        VersionSource.PdFirmware => Bios.PdFirmwareVersion(),
        _ => string.Empty,
    };

    /// <summary>
    /// 按清单里的顺序逐个硬件 ID 找, 第一个有有效驱动的硬件 ID 为准, 它对上多台设备时取最大的版本。
    /// 设备用的是 Windows 自带的驱动 (提供商 Microsoft) 时不算: 那是通用驱动, 不代表厂商驱动的版本。
    /// </summary>
    private static string DeviceVersion(DriverEntry entry, IReadOnlyList<PresentDevice> devices)
    {
        foreach (var id in entry.HardwareIdList)
        {
            string? best = null;
            foreach (var device in devices)
            {
                if (device.DriverVersion.Length == 0 || string.Equals(device.DriverProvider, "Microsoft", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!device.HardwareIds.Any(h => Matches(h, id)))
                    continue;
                if (best is null || CompareVersions(device.DriverVersion, best) > 0)
                    best = device.DriverVersion;
            }
            if (best is not null)
                return best;
        }
        return string.Empty;
    }

    private static string ReadValue(string path, string name, string fallback = "")
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key?.GetValue(name) as string ?? fallback;
    }

    private static string[] ReadStringList(IntPtr set, ref DevInfoData info, DevPropKey key)
    {
        if (SetupDiGetDevicePropertyW(set, ref info, ref key, out _, null, 0, out var required, 0) || required == 0)
            return Array.Empty<string>();
        var buffer = new byte[required];
        if (!SetupDiGetDevicePropertyW(set, ref info, ref key, out _, buffer, (uint)buffer.Length, out required, 0))
            return Array.Empty<string>();
        return Encoding.Unicode.GetString(buffer, 0, (int)required).Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevInfoData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid FormatId;
        public uint Id;

        public DevPropKey(Guid formatId, uint id)
        {
            FormatId = formatId;
            Id = id;
        }
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string? enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref DevInfoData data);

    [DllImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref DevInfoData info, ref DevPropKey key, out uint type, byte[]? buffer, uint size, out uint required, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_IDW(uint devInst, [Out] char[] buffer, uint size, uint flags);
}
