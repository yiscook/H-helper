using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HHelper.Core;

/// <summary>电池与供电状态的一次采样。功率单位 mW, 容量 mWh, 电压 mV。</summary>
public sealed record BatteryState(
    bool OnAc,
    bool Charging,
    bool Discharging,
    int ChargeMilliwatts,
    int DischargeMilliwatts,
    int RemainingMilliwattHours,
    int VoltageMillivolts,
    int FullChargedMilliwattHours,
    int DesignedMilliwattHours)
{
    /// <summary>剩余电量百分比(相对满充容量)。</summary>
    public double Percent => FullChargedMilliwattHours > 0 ? 100.0 * RemainingMilliwattHours / FullChargedMilliwattHours : 0;

    /// <summary>电池健康度(满充/设计容量)。</summary>
    public double Health => DesignedMilliwattHours > 0 ? 100.0 * FullChargedMilliwattHours / DesignedMilliwattHours : 0;

    /// <summary>按当前放电功率估算的剩余续航; 不在放电时为 null。</summary>
    public TimeSpan? RuntimeLeft => Discharging && DischargeMilliwatts > 0
        ? TimeSpan.FromHours((double)RemainingMilliwattHours / DischargeMilliwatts) : null;

    /// <summary>电池供电时的整机功率, 即续航的真正口径。</summary>
    public double SystemWatts => Discharging ? DischargeMilliwatts / 1000.0 : 0;
}

/// <summary>
/// 电池状态查询。固件经电池设备直接报告实时的充放电功率与容量; 设备读不到时(没有电池类、容量是不带单位的相对值)退回到 WMI。
/// 界面每秒读一次: 每次走 WMI 都要唤起 WMI 服务, 空闲时是一笔没必要的开销。
/// </summary>
public static class Battery
{
    private const string Scope = @"root\wmi";
    private const string StatusQuery = "SELECT PowerOnline, Charging, Discharging, ChargeRate, DischargeRate, RemainingCapacity, Voltage FROM BatteryStatus";
    private const string FullQuery = "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity";
    private const string StaticQuery = "SELECT DesignedCapacity FROM BatteryStaticData";

    private static BatteryDevice? _device;
    private static bool _deviceRejected;
    private static int _fullCharged, _designed;
    private static DateTime _capacityReadAt = DateTime.MinValue;
    private static readonly object Gate = new();

    /// <summary>查询失败时返回 null; 本机没有电池类或 WMI 服务不可用都属于这种情况。</summary>
    public static BatteryState? Read()
    {
        try
        {
            if (!_deviceRejected)
            {
                lock (Gate)
                {
                    _device ??= BatteryDevice.Open();
                    if (_device?.Read() is { } state)
                        return state;
                    // 设备读不出可用的数据: 每秒重试它没有意义, 之后只用 WMI
                    _device?.Dispose();
                    _device = null;
                    _deviceRejected = true;
                }
            }
        }
        catch (Exception)
        {
        }
        return ReadThroughWmi();
    }

    /// <summary>经 WMI 的读取; 设备读取不可用时用它, 自检里也拿它对照。</summary>
    public static BatteryState? ReadThroughWmi()
    {
        try
        {
            if (DateTime.UtcNow - _capacityReadAt > TimeSpan.FromMinutes(10))
                ReadCapacities();
            using var searcher = new ManagementObjectSearcher(Scope, StatusQuery);
            using var results = searcher.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    var remaining = ToInt(item["RemainingCapacity"]);
                    var full = _fullCharged > 0 ? _fullCharged : remaining;
                    return new BatteryState(
                        ToBool(item["PowerOnline"]),
                        ToBool(item["Charging"]),
                        ToBool(item["Discharging"]),
                        ToInt(item["ChargeRate"]),
                        ToInt(item["DischargeRate"]),
                        remaining,
                        ToInt(item["Voltage"]),
                        full,
                        _designed > 0 ? _designed : full);
                }
            }
        }
        catch (Exception)
        {
        }
        return null;
    }

    private static void ReadCapacities()
    {
        try
        {
            using var full = new ManagementObjectSearcher(Scope, FullQuery);
            foreach (ManagementObject item in full.Get())
            {
                using (item)
                    _fullCharged = Math.Max(_fullCharged, ToInt(item["FullChargedCapacity"]));
            }
            using var stat = new ManagementObjectSearcher(Scope, StaticQuery);
            foreach (ManagementObject item in stat.Get())
            {
                using (item)
                    _designed = Math.Max(_designed, ToInt(item["DesignedCapacity"]));
            }
            _capacityReadAt = DateTime.UtcNow;
        }
        catch (Exception)
        {
        }
    }

    public static string Describe(BatteryState state)
    {
        var source = state.OnAc ? "接适配器" : "电池供电";
        var activity = state.Charging ? $"充电 {state.ChargeMilliwatts / 1000.0:F1} W" : state.Discharging ? $"放电 {state.DischargeMilliwatts / 1000.0:F1} W" : "未充放";
        return $"{source} {state.Percent:F0}% ({state.RemainingMilliwattHours / 1000.0:F1}/{state.FullChargedMilliwattHours / 1000.0:F1} Wh) {activity}";
    }

    private static bool ToBool(object? value) => value is not null && Convert.ToInt32(value) != 0;

    private static int ToInt(object? value) => value is null ? 0 : Convert.ToInt32(value);
}

/// <summary>电池设备: 固件经它报告实时的充放电功率与容量。系统没有 \\.\Battery0 这样的固定链接, 只能按接口类枚举。</summary>
internal sealed class BatteryDevice : IDisposable
{
    private const uint QueryTag = 0x00294040, QueryInformation = 0x00294044, QueryStatus = 0x0029404C;
    /// <summary>BATTERY_INFORMATION.Capabilities 里的这一位表示容量是不带单位的相对值, 不能当成 mWh。</summary>
    private const uint CapacityRelative = 0x40000000;
    // PowerState 的位: 接着外部电源、放电、充电
    private const uint LineOn = 1, Discharging = 2, Charging = 4;
    private static readonly IntPtr InvalidHandle = new(-1);
    private static readonly Guid BatteryClass = new(0x72631E54, 0x78A4, 0x11D0, 0xBC, 0xF7, 0x00, 0xAA, 0x00, 0xB7, 0xB3, 0x2A);

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint Flags;
        public nuint Reserved;
    }

    /// <summary>SP_DEVICE_INTERFACE_DETAIL_DATA_W: 只有 cbSize 与路径两项, 路径从第 4 字节起。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DetailData
    {
        public uint Size;
        public char Path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Query
    {
        public uint Tag, Level;
        public int AtRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public uint Capabilities;
        public byte Technology, Reserved0, Reserved1, Reserved2, Chemistry0, Chemistry1, Chemistry2, Chemistry3;
        public uint DesignedCapacity, FullChargedCapacity, CriticalBias, CycleCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaitStatus
    {
        public uint Tag, Timeout, PowerState, LowCapacity, HighCapacity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint PowerState, Capacity, Voltage;
        public int Rate;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr devices, IntPtr info, ref Guid classGuid, uint index, ref InterfaceData data);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetInterfaceDetail(IntPtr devices, ref InterfaceData data, IntPtr detail, uint size, out uint required, IntPtr info);

    [DllImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr devices);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref uint input, int inputSize, out uint output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref Query input, int inputSize, out Information output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref WaitStatus input, int inputSize, out Status output, int outputSize, out int returned, IntPtr overlapped);

    private readonly SafeFileHandle _device;
    private bool _capacityRead;
    private int _fullCharged, _designed;

    private BatteryDevice(SafeFileHandle device) => _device = device;

    /// <summary>打开第一个在位的电池设备; 没有或打不开时为 null。</summary>
    public static BatteryDevice? Open()
    {
        const uint present = 0x2, deviceInterface = 0x10;
        var guid = BatteryClass;
        var devices = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, present | deviceInterface);
        if (devices == InvalidHandle)
            return null;
        try
        {
            var data = new InterfaceData { Size = (uint)Marshal.SizeOf<InterfaceData>() };
            for (var index = 0u; SetupDiEnumDeviceInterfaces(devices, IntPtr.Zero, ref guid, index, ref data); index++)
            {
                SetupDiGetInterfaceDetail(devices, ref data, IntPtr.Zero, 0, out var size, IntPtr.Zero);
                var buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    Marshal.StructureToPtr(new DetailData { Size = (uint)Marshal.SizeOf<DetailData>() }, buffer, false);
                    if (!SetupDiGetInterfaceDetail(devices, ref data, buffer, size, out _, IntPtr.Zero))
                        continue;
                    var handle = CreateFileW(Marshal.PtrToStringUni(buffer + 4) ?? string.Empty, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                    if (handle.IsInvalid)
                        handle.Dispose();
                    else
                        return new BatteryDevice(handle);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devices);
        }
        return null;
    }

    /// <summary>读不到时为 null(电池被取下、请求被拒绝、容量不是 mWh)。</summary>
    public BatteryState? Read()
    {
        var zero = 0u;
        if (!DeviceIoControl(_device, QueryTag, ref zero, 4, out var tag, 4, out _, IntPtr.Zero) || tag == 0)
            return null;
        if (!_capacityRead)
        {
            var query = new Query { Tag = tag };
            var size = Marshal.SizeOf<Information>();
            if (!DeviceIoControl(_device, QueryInformation, ref query, Marshal.SizeOf<Query>(), out var information, size, out var returned, IntPtr.Zero)
                || returned < size || (information.Capabilities & CapacityRelative) != 0)
                return null;
            _designed = (int)information.DesignedCapacity;
            _fullCharged = (int)information.FullChargedCapacity;
            _capacityRead = true;
        }
        // 速率的符号随机型而异, 充放电按 PowerState 的位判断
        var wait = new WaitStatus { Tag = tag };
        if (!DeviceIoControl(_device, QueryStatus, ref wait, Marshal.SizeOf<WaitStatus>(), out var status, Marshal.SizeOf<Status>(), out _, IntPtr.Zero))
            return null;
        var rate = Math.Abs(status.Rate);
        var charging = (status.PowerState & Charging) != 0;
        var discharging = (status.PowerState & Discharging) != 0;
        var remaining = (int)status.Capacity;
        return new BatteryState((status.PowerState & LineOn) != 0, charging, discharging, charging ? rate : 0, discharging ? rate : 0,
            remaining, (int)status.Voltage, _fullCharged > 0 ? _fullCharged : remaining, _designed > 0 ? _designed : _fullCharged);
    }

    public void Dispose() => _device.Dispose();
}
