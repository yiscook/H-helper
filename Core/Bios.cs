namespace HHelper.Core;

/// <summary>独显当前的连接状态(ACPI 方法 GTDG 的返回值)。</summary>
public enum DgpuState
{
    Off = 0,
    On = 1,
    Ejecting = 2,
    Inserting = 3,
    /// <summary>
    /// 在位, 与 On 的区别是 EC 字段 GPTP 非零或 MSFG 为 0xAA; 两种取值下都能弹出与接入。
    /// 内屏由核显输出、独显空闲时读到的也是它, 所以它不代表独显正被占用。
    /// </summary>
    OnBusy = 4,
    Unknown = 255,
}

/// <summary>
/// 固件的三种性能模式, 值是方法 STUB 的参数, 与荣耀电脑管家性能管理里的三个选项和 Fn+P 的三个档位一致。
/// </summary>
public enum FirmwareMode
{
    /// <summary>功耗由固件按负载调度。</summary>
    Smart = 0,
    /// <summary>持续的高性能档。</summary>
    High = 1,
    /// <summary>整机与显卡的功耗预算最高。</summary>
    Hunter = 3,
    /// <summary>档位配置里表示不切换固件的性能模式。</summary>
    None = -1,
}

public static class FirmwareModes
{
    public static string Name(this FirmwareMode mode) => mode switch
    {
        FirmwareMode.Smart => "智能模式",
        FirmwareMode.High => "高能模式",
        FirmwareMode.Hunter => "HUNTER 模式",
        _ => "不改固件模式",
    };

    /// <summary>
    /// 档位寄存器是否已跟上该模式。模式切换由 EC 异步完成: 开关先变, 档位寄存器随后才由档位事件写入。
    /// 读不到的寄存器记为 0xFF, 按"已跟上"处理。
    /// </summary>
    public static bool Followed(this FirmwareMode mode, byte[] odv)
    {
        var index = mode switch { FirmwareMode.High => 2, FirmwareMode.Hunter => 7, _ => 1 };
        return odv.ElementAtOrDefault(index) != 0;
    }
}

/// <summary>
/// BIOS 暴露的硬件控制接口。主功能号/子功能号对应 AML 中 WMI1.WMAA 的分派表。
/// 读方法不改变硬件状态; 写方法全部经由 <see cref="ActionGate"/>, 演练模式下不会下发。
/// </summary>
public static class Bios
{
    private const byte MfidSensor = 0x01, MfidTelemetry = 0x02, MfidPower = 0x03, MfidSystem = 0x04, MfidGraphic = 0x06, MfidFan = 0x07;

    private static BiosResult Read(byte mfid, byte sfid, params byte[] args) => BiosChannel.Execute(mfid, sfid, args);

    private static bool TryRead(out BiosResult result, byte mfid, byte sfid, params byte[] args)
    {
        try
        {
            result = Read(mfid, sfid, args);
            return result.Ok;
        }
        catch (Exception)
        {
            result = new BiosResult(0xFF, Array.Empty<byte>());
            return false;
        }
    }

    // ---- 读 ----

    public static string FirmwareVersion()
    {
        var r = Read(MfidSensor, 0x01);
        return r.Ok ? $"{r.UInt16(1)}.{r.UInt16(3)}" : "未知";
    }

    /// <summary>温度传感器: 0=CPU, 1=独显。返回摄氏度, 读取失败返回 null。</summary>
    public static int? Temperature(int sensor)
    {
        if (!TryRead(out var r, MfidTelemetry, 0x02, (byte)sensor) || r.Data.Length < 3)
            return null;
        var value = r.Byte(2);
        return r.Byte(1) == 1 ? -value : value;
    }

    /// <summary>风扇的实际转速与固件要它到达的目标转速。</summary>
    public static (int Rpm, int TargetRpm)? Fan(int index)
    {
        if (!TryRead(out var r, MfidTelemetry, 0x08, (byte)index) || r.Data.Length < 5)
            return null;
        return (r.UInt16(1), r.UInt16(3));
    }

    /// <summary>电池信息子项。0=电量百分比。</summary>
    public static int? BatteryInfo(int item)
    {
        if (!TryRead(out var r, MfidTelemetry, 0x0C, (byte)item) || r.Data.Length < 3)
            return null;
        return r.UInt16(1);
    }

    /// <summary>ODV 寄存器 0..8 的当前值, 由 Intel DTT/IPF 读取后决定平台功耗策略; 读取失败的寄存器记为 0xFF。</summary>
    public static byte[] ReadAllOdv()
    {
        var values = new byte[9];
        for (var i = 0; i < values.Length; i++)
            values[i] = ReadOdv(i) ?? 0xFF;
        return values;
    }

    public static byte? ReadOdv(int index)
    {
        if (!TryRead(out var r, MfidPower, 0x0E, (byte)index) || r.Data.Length < 2)
            return null;
        return r.Byte(1);
    }

    /// <summary>充电起充/停充阈值(百分比)。</summary>
    public static (int Start, int Stop)? ChargeThresholds()
    {
        if (!TryRead(out var r, MfidPower, 0x11) || r.Data.Length < 3)
            return null;
        return (r.Byte(1), r.Byte(2));
    }

    /// <summary>充电模式: (CHMD, ACTT, 起充, 停充)。</summary>
    public static (int Mode, int Active, int Start, int Stop)? ChargeMode()
    {
        if (!TryRead(out var r, MfidPower, 0x16) || r.Data.Length < 5)
            return null;
        return (r.Byte(1), r.Byte(2), r.Byte(3), r.Byte(4));
    }

    /// <summary>
    /// 充电器电压(毫伏)与电流(毫安), 对应固件的 GCVA(0x00) 与 GCVA(0x10); 读不到时为 null。
    /// 两者相乘除以一百万是适配器输入功率。
    /// </summary>
    public static (int Millivolts, int Milliamps)? Charger()
    {
        return ChargerValue(0x00) is { } millivolts && ChargerValue(0x10) is { } milliamps ? (millivolts, milliamps) : null;
    }

    /// <summary>适配器输入功率(W); 电压或电流读不到时为 null。</summary>
    public static int? AcWatts()
    {
        return Charger() is { } charger ? charger.Millivolts * charger.Milliamps / 1_000_000 : null;
    }

    private static int? ChargerValue(byte item)
    {
        if (!TryRead(out var r, MfidTelemetry, 0x09, item) || r.Data.Length < 4)
            return null;
        var value = r.UInt16(2);
        return r.Byte(1) == 1 ? -value : value;
    }

    public static DgpuState ReadDgpuState()
    {
        return TryRead(out var r, MfidGraphic, 0x2A) && r.Data.Length >= 2 ? (DgpuState)r.Byte(1) : DgpuState.Unknown;
    }

    /// <summary>
    /// BIOS 的显卡模式 GSMD (GGSM)。本机固定读 3, 不随内屏由哪块显卡输出而变;
    /// 管家的代码只在它为 3 时做独显的热插拔与显示模式切换, 其它取值没有在本机见过。
    /// </summary>
    public static int? ReadGpuStaticMode()
    {
        return TryRead(out var r, MfidGraphic, 0x2B) && r.Data.Length >= 2 ? r.Byte(1) : null;
    }

    /// <summary>图形类型: (PROJ, GFXT)。本机读 (1, 3); 固件只在 DGPF 为 2 或 4(机型支持独显管理)时给出 3。</summary>
    public static (int Project, int GraphicsType)? ReadGraphicsType()
    {
        return TryRead(out var r, MfidFan, 0x0A) && r.Data.Length >= 3 ? (r.Byte(1), r.Byte(2)) : null;
    }

    /// <summary>PD 控制器的固件版本, 形如 1.16; 读不到时为空串。第三个参数取什么, 结果都一样。</summary>
    public static string PdFirmwareVersion()
    {
        return TryRead(out var r, MfidGraphic, 0x0E, 1) && r.Data.Length >= 3 ? $"{r.Byte(1)}.{r.Byte(2)}" : string.Empty;
    }

    /// <summary>固件当前的性能模式(GTUB); 读不到或不是三种模式之一时为 null。</summary>
    public static FirmwareMode? ReadFirmwareMode()
    {
        if (!TryRead(out var r, MfidSystem, 0x0E) || r.Data.Length < 2)
            return null;
        return r.Byte(1) is 0 or 1 or 3 ? (FirmwareMode)r.Byte(1) : null;
    }

    public static int? ReadFanState()
    {
        return TryRead(out var r, MfidSystem, 0x06) && r.Data.Length >= 2 ? r.Byte(1) : null;
    }

    /// <summary>EC 当前选中的智能风扇曲线表号(GSFV), 即 <see cref="SetFanTable"/> 写入的值; 读不到时为 null。</summary>
    public static byte? ReadFanTable()
    {
        return TryRead(out var r, MfidFan, 0x0D) && r.Data.Length >= 2 ? r.Byte(1) : null;
    }

    // ---- 写(经演练闸门) ----

    private static ActionStep Write(string title, string detail, byte mfid, byte sfid, params byte[] args)
    {
        return ActionGate.Run(title, detail, () =>
        {
            var r = BiosChannel.Execute(mfid, sfid, args);
            if (!r.Ok)
                throw new InvalidOperationException($"BIOS 返回状态 {r.Status} (方法未实现或参数被拒绝)");
            return detail;
        });
    }

    /// <summary>
    /// 切换固件的性能模式(STUB), 与荣耀电脑管家、Fn+P 用的是同一个方法。
    /// 智能与高能只是向 EC 写入模式标志, 由 EC 校验后发出档位事件; HUNTER 由 BIOS 直接写入功耗预算, 不经过 EC 的校验,
    /// 调用方要先确认接适配器且功率足够。固件已处于目标模式时不会产生档位事件。
    /// </summary>
    public static ActionStep SetFirmwareMode(FirmwareMode mode)
    {
        if (mode == FirmwareMode.None)
            throw new ArgumentException("None 表示不切换模式", nameof(mode));
        return Write($"固件性能模式 → {mode.Name()}", $"STUB({(int)mode})", MfidSystem, 0x0F, (byte)mode);
    }

    /// <summary>
    /// 选择 EC 内置的智能风扇曲线表(IFCI)。BIOS 会回读 EC 的表号, 与写入值不一致时报告失败。
    /// 荣耀电脑管家的“自定义风扇”五档下发的也是这个方法, 只是表号不同。
    /// </summary>
    public static ActionStep SetFanTable(byte table)
    {
        return ActionGate.Run($"智能风扇表 = 0x{table:X2}", $"IFCI(0x{table:X2})", () =>
        {
            var r = BiosChannel.Execute(MfidFan, 0x08, new[] { table });
            if (!r.Ok)
                throw new InvalidOperationException($"BIOS 返回状态 {r.Status} (方法未实现或参数被拒绝)");
            if (r.Data.Length >= 2 && r.Byte(1) != table)
                throw new InvalidOperationException($"EC 回读的表号为 0x{r.Byte(1):X2}, 该风扇表在本机不存在");
            return $"IFCI(0x{table:X2})";
        });
    }

    /// <summary>
    /// 弹出或插回独显(HPDG 0/1)。固件只做 PCIe 层的移除与接入, 不检查内屏是否还由独显输出:
    /// 这种情况下同样可以弹出, 内屏的显示输出在移除过程中由 Windows 交还给核显。
    /// </summary>
    public static ActionStep SetDgpuPower(bool on)
    {
        var op = on ? (byte)1 : (byte)0;
        return Write(on ? "给独显上电并通知系统" : "弹出独显", $"HPDG(0xAA, {op})", MfidGraphic, 0x29, 0xAA, op);
    }

    /// <summary>设置充电起充/停充阈值(百分比), 不改变充电模式。</summary>
    public static ActionStep SetChargeThreshold(int start, int stop)
    {
        if (start is < 0 or > 100 || stop is < 0 or > 100 || start > stop)
            throw new ArgumentException("充电阈值须满足 0 ≤ 起充 ≤ 停充 ≤ 100");
        return Write($"充电阈值: 低于 {start}% 开始充, 到 {stop}% 停止", $"SBTT({start}, {stop})", MfidPower, 0x10, (byte)start, (byte)stop);
    }

    /// <summary>
    /// 同时写入充电模式与阈值。ACTT 的取值沿用厂商工具下发值(72)。
    /// 模式表(厂商工具): 1=(40,70) 2=(70,90) 3=(95,100) 4..6=(40,70); 0 表示关闭智能充电。
    /// </summary>
    public static ActionStep SetChargeMode(int mode, int start, int stop)
    {
        if (start is < 0 or > 100 || stop is < 0 or > 100 || start > stop)
            throw new ArgumentException("充电阈值须满足 0 ≤ 起充 ≤ 停充 ≤ 100");
        return Write($"充电模式 {mode}, 阈值 {start}%~{stop}%", $"SBCM({mode}, 72, {start}, {stop})",
            MfidPower, 0x15, (byte)mode, 72, (byte)start, (byte)stop);
    }
}
