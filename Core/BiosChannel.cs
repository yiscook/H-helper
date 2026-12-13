using System.ComponentModel;
using System.Runtime.InteropServices;

namespace HHelper.Core;

/// <summary>BIOS 方法的一次调用结果。Status 是 BIOS 返回的状态字节(0 成功), Data 是完整结果缓冲: 偏移 0 为状态字节, 数据从偏移 1 开始。</summary>
public sealed record BiosResult(byte Status, byte[] Data)
{
    public bool Ok => Status == 0;

    /// <summary>偏移 0 是状态字节; 数据区从偏移 1 开始。</summary>
    public byte Byte(int offset) => offset < Data.Length ? Data[offset] : (byte)0;

    public ushort UInt16(int offset) => offset + 1 < Data.Length ? BitConverter.ToUInt16(Data, offset) : (ushort)0;

    public override string ToString() =>
        $"STAT={Status} [{Convert.ToHexString(Data.AsSpan(0, Math.Min(Data.Length, 16)))}]";
}

/// <summary>
/// 经内核 WMI 接口直接调用 BIOS 的 ACPI-WMI 方法(不经过 WMI 服务)。
/// 输入是 [主功能号, 子功能号, 参数...], 传给 AML 的 WMAA(实例号, 方法号, 输入缓冲)。
/// </summary>
internal static class BiosChannel
{
    private static readonly Guid BlockGuid = new("{ABBC0F5B-8EA1-11D1-A000-C90629100000}");

    /// <summary>_WDG 登记的两个静态实例中的第一个; 实例名是设备实例路径, 不是 WMI 对象路径。</summary>
    private const string InstanceName = @"ACPI\PNP0C14\HWMI_0";

    /// <summary>BIOS 方法的输入缓冲固定为 64 字节, 不足部分补零。</summary>
    private const int InputSize = 0x40;

    /// <summary>AML 返回 Package(2){Buffer(4), Buffer(0x100)}: 前 4 字节保留, 其后是 256 字节的结果缓冲。</summary>
    private const int OutputSize = 0x104;

    private static readonly SemaphoreSlim Gate = new(1, 1);

    // advapi32 只导出带后缀的 WmiExecuteMethodA / WmiExecuteMethodW, 按方法名查找会绑定到 A 入口,
    // A 入口把 UTF-16 实例名按多字节字符串解析(在第一个 00 处截断), 导致内核找不到实例。
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint WmiOpenBlock(ref Guid guid, int desiredAccess, out IntPtr handle);

    [DllImport("advapi32.dll", EntryPoint = "WmiExecuteMethodW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint WmiExecuteMethod(IntPtr handle, [MarshalAs(UnmanagedType.LPWStr)] string instancePath, int methodId,
        int inBufferSize, byte[] inBuffer, ref int outBufferSize, [Out] byte[] outBuffer);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint WmiCloseBlock(IntPtr handle);

    /// <summary>打开数据块失败后, 这段时间内的调用直接报通道不可用, 过了再试。</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>打开失败后恢复重试的时刻 (UTC); 没有失败过, 或失败后已重新打开成功时为 0。</summary>
    private static long _retryAtTicks;

    /// <summary>通道此刻能不能用。打开失败后有一段时间不可用, 过了自动再试, 所以一次失败不会让本次运行一直读不到。</summary>
    public static bool Available
    {
        get
        {
            var retryAt = Volatile.Read(ref _retryAtTicks);
            return retryAt == 0 || DateTime.UtcNow.Ticks >= retryAt;
        }
    }

    /// <summary>最近一次打开数据块失败的原因。</summary>
    public static string? UnavailableReason { get; private set; }

    /// <summary>执行一次 BIOS 方法。BIOS 返回非 0 状态时结果对象的 Ok 为 false, 不抛异常。</summary>
    public static async Task<BiosResult> ExecuteAsync(byte mfid, byte sfid, ReadOnlyMemory<byte> args, CancellationToken cancellation)
    {
        await Gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return Execute(mfid, sfid, args.Span);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static BiosResult Execute(byte mfid, byte sfid, ReadOnlySpan<byte> args)
    {
        if (!Available)
            throw new InvalidOperationException($"BIOS 方法通道暂不可用(稍后自动重试): {UnavailableReason}");

        var input = new byte[InputSize];
        input[0] = mfid;
        input[1] = sfid;
        args[..Math.Min(args.Length, InputSize - 2)].CopyTo(input.AsSpan(2));

        var guid = BlockGuid;
        var hr = WmiOpenBlock(ref guid, 0, out var handle);
        if (hr != 0)
        {
            UnavailableReason = $"WmiOpenBlock 失败 ({new Win32Exception((int)hr).Message}, 0x{hr:X})";
            Volatile.Write(ref _retryAtTicks, DateTime.UtcNow.Add(RetryDelay).Ticks);
            throw new Win32Exception((int)hr, UnavailableReason);
        }
        if (Volatile.Read(ref _retryAtTicks) != 0)
            Volatile.Write(ref _retryAtTicks, 0);
        try
        {
            var output = new byte[OutputSize];
            var size = OutputSize;
            hr = WmiExecuteMethod(handle, InstanceName, 1, input.Length, input, ref size, output);
            if (hr != 0)
                throw new Win32Exception((int)hr, $"执行 BIOS 方法 [{mfid:X2} {sfid:X2}] 失败 (0x{hr:X})");
            // 结果缓冲与 AML 约定一致: 偏移 0 是状态字节, 数据从偏移 1 开始
            return new BiosResult(output[4], size >= 5 ? output[4..size] : []);
        }
        finally
        {
            WmiCloseBlock(handle);
        }
    }
}
