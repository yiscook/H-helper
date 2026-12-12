using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HHelper.Core;

/// <summary>
/// CPU 封装功耗与功耗墙的读取, 经厂商的 OS2SOC 驱动完成。
/// 设备接口只对 SYSTEM 与管理员开放, 非管理员进程无法使用本类。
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

    /// <summary>非管理员或驱动未安装时返回 null。</summary>
    public static CpuPowerMeter? TryOpen()
    {
        var device = CreateFileW(DevicePath, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
        var error = device.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        if (device.IsInvalid)
        {
            device.Dispose();
            OpenFailure = error == 5
                ? "OS2SOC 驱动设备拒绝访问: 它可能已被别的程序占用(例如另一个开着的 H-Helper 窗口)"
                : $"无法打开 OS2SOC 驱动设备: {new Win32Exception(error).Message}";
            return null;
        }
        var meter = new CpuPowerMeter(device);
        try
        {
            meter.Request(IoctlGetCpuPower, null, 8);
            OpenFailure = null;
            return meter;
        }
        catch (IOException e)
        {
            meter.Dispose();
            OpenFailure = $"OS2SOC 驱动没有响应: {e.Message}";
            return null;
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
