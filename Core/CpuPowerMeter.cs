using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HHelper.Core;

/// <summary>
/// CPU 封装功耗与功耗墙的读取, 经厂商的 OS2SOC 驱动完成。
/// 设备接口只对 SYSTEM 与管理员开放, 非管理员进程无法使用本类。
/// 驱动按需启动: 设备不在时这里会登记并启动它, 所以读功耗的进程要是管理员。
/// </summary>
public sealed class CpuPowerMeter : IDisposable
{
    private const string DevicePath = @"\\.\OS2SOC";

    private const uint IoctlGetCpuPower = 0x224058;
    private const uint IoctlGetPlxByMsr = 0x224050;
    private const uint IoctlReadMsr = 0x224080;

    /// <summary>
    /// 驱动读取 MSR 时没有异常保护, 读到本 CPU 不实现的寄存器会触发蓝屏。
    /// 以下寄存器均已在 Meteor Lake 上确认可读, 新增前必须先确认存在。
    /// </summary>
    private const uint MsrRaplPowerUnit = 0x606;

    private const int ErrorAccessDenied = 5, ErrorFileNotFound = 2, ErrorPathNotFound = 3;

    /// <summary>驱动服务名。荣耀电脑管家登记的也是这个名字, 所以装着它时用的是它那一份驱动文件。</summary>
    public const string DriverService = "OS2SOC";

    private const string DriverFileName = "OS2SOC.sys";

    /// <summary>随 H-Helper 带上的驱动文件, 与主程序在同一个目录。</summary>
    public static string DriverFile => Path.Combine(AppContext.BaseDirectory, DriverFileName);

    private readonly SafeFileHandle _device;
    private bool _disposed;
    private uint _lastEnergy;
    private DateTime _lastSample;
    private double? _powerUnit;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);

    private CpuPowerMeter(SafeFileHandle device)
    {
        _device = device;
    }

    public static bool IsElevated
    {
        get
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>最近一次打开失败的原因, 成功时为 null。调用方据此说明 CPU 封装功耗为什么读不到。</summary>
    public static string? OpenFailure { get; private set; }

    /// <summary>最近一次打开时为了让驱动就位做过的事; 设备本来就在时为 null。</summary>
    public static string? LoadNote { get; private set; }

    /// <summary>非管理员或驱动加载不了时返回 null。</summary>
    public static CpuPowerMeter? TryOpen()
    {
        OpenFailure = null;
        LoadNote = null;
        var device = OpenDevice(1);
        // 设备对象要等驱动加载之后才有, 报的是找不到文件或路径
        if (device.IsInvalid && Marshal.GetLastWin32Error() is ErrorFileNotFound or ErrorPathNotFound)
        {
            device.Dispose();
            if (LoadDriver() is { } failure)
            {
                OpenFailure = failure;
                return null;
            }
            device = OpenDevice(5);
        }
        if (device.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            device.Dispose();
            OpenFailure = error == ErrorAccessDenied
                ? "OS2SOC 驱动设备拒绝访问: 它可能已被别的程序占用(例如另一个开着的 H-Helper 窗口)"
                : $"无法打开 OS2SOC 驱动设备: {new Win32Exception(error).Message}";
            return null;
        }
        var meter = new CpuPowerMeter(device);
        try
        {
            meter.Request(IoctlGetCpuPower, null, 8);
            return meter;
        }
        catch (IOException e)
        {
            meter.Dispose();
            OpenFailure = $"OS2SOC 驱动没有响应: {e.Message}";
            return null;
        }
    }

    /// <summary>驱动刚启动时设备对象未必马上就有, 所以给几次机会。</summary>
    private static SafeFileHandle OpenDevice(int attempts)
    {
        SafeFileHandle device;
        for (var attempt = 1; ; attempt++)
        {
            device = CreateFileW(DevicePath, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (!device.IsInvalid || attempt >= attempts)
                return device;
            device.Dispose();
            Thread.Sleep(100);
        }
    }

    /// <summary>
    /// 让驱动就位: 没登记就登记, 登记的文件已经不在(荣耀电脑管家卸载之后)就改用 H-Helper 带的那份, 没启动就启动。
    /// 返回 null 表示已就位, 否则是做不到的原因。
    /// </summary>
    private static string? LoadDriver()
    {
        try
        {
            var own = DriverFile;
            var registered = KernelDriver.ImageFile(DriverService);
            var file = registered is not null && File.Exists(registered) ? registered : own;
            var done = new List<string>();
            if (file == own)
            {
                if (!File.Exists(own))
                    return $"没法自己加载 OS2SOC 驱动, H-Helper 目录里没有 {DriverFileName} (重新运行 H-Helper 的安装包; 用免安装版时把荣耀电脑管家的 {DriverFileName} 复制到 {AppContext.BaseDirectory})";
                // 接下来要以管理员身份把这个文件装进内核, 先确认它是荣耀签发的原文件
                var signature = Authenticode.Verify(own);
                if (!signature.SignedBy(Authenticode.Honor))
                    return $"没法自己加载 OS2SOC 驱动, H-Helper 目录里的 {DriverFileName} 不是荣耀签发的驱动文件 ({signature.Error ?? "签名者不是荣耀"}; 重新运行 H-Helper 的安装包)";
                KernelDriver.Register(DriverService, own);
                done.Add(registered is null ? "已登记驱动服务" : "驱动服务原来指向的文件已不在, 已改为 H-Helper 带的那份");
            }
            if (!KernelDriver.IsRunning(DriverService))
            {
                KernelDriver.Start(DriverService);
                done.Add("已启动");
            }
            LoadNote = done.Count == 0 ? null : $"CPU 封装功耗: {string.Join(", ", done)} {DriverService}, 驱动文件 {file}";
            return null;
        }
        catch (Exception e)
        {
            return $"没法自己加载 OS2SOC 驱动: {e.Message}";
        }
    }

    private byte[] Request(uint code, byte[]? input, int outputSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var output = new byte[outputSize];
        if (!DeviceIoControl(_device, code, input, input?.Length ?? 0, output, outputSize, out var returned, IntPtr.Zero))
            throw new IOException($"OS2SOC 请求 0x{code:X} 失败: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        if (returned < outputSize)
            throw new IOException($"OS2SOC 请求 0x{code:X} 返回 {returned} 字节, 期望 {outputSize}");
        return output;
    }

    /// <summary>当前 PL1/PL2(整数瓦), 读自 MSR_PKG_POWER_LIMIT。</summary>
    public (uint Pl1, uint Pl2) ReadPowerLimits()
    {
        var b = Request(IoctlGetPlxByMsr, null, 8);
        return (BitConverter.ToUInt32(b, 0), BitConverter.ToUInt32(b, 4));
    }

    private double EnergyUnit()
    {
        if (_powerUnit is { } unit)
            return unit;
        var raw = BitConverter.ToUInt64(Request(IoctlReadMsr, BitConverter.GetBytes(MsrRaplPowerUnit), 8), 0);
        var computed = 1.0 / (1UL << (int)((raw >> 8) & 0x1F));
        _powerUnit = computed;
        return computed;
    }

    /// <summary>
    /// 自上一次调用以来 CPU 封装的平均功耗。首次调用只建立基线并返回 null。
    /// 能量计数器是 32 位, 需处理回绕。
    /// </summary>
    public double? ReadAverageWatts()
    {
        var b = Request(IoctlGetCpuPower, null, 8);
        var energy = BitConverter.ToUInt32(b, 4);
        var now = DateTime.UtcNow;
        if (_lastSample == default)
        {
            (_lastEnergy, _lastSample) = (energy, now);
            return null;
        }
        var delta = (uint)(energy - _lastEnergy);
        var seconds = (now - _lastSample).TotalSeconds;
        (_lastEnergy, _lastSample) = (energy, now);
        return seconds > 0 ? delta * EnergyUnit() / seconds : null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _device.Dispose();
    }
}
