namespace HHelper.Core;

/// <summary>驱动在荣耀电脑管家驱动清单里的类别, 决定当前版本从哪里读、怎样安装。</summary>
public enum DriverKind
{
    /// <summary>按硬件 ID 找到设备。</summary>
    Device = 1,
    /// <summary>固件: BIOS、固态硬盘、PD、触控板与摄像头的固件。</summary>
    Firmware = 2,
    /// <summary>带安装器的程序或驱动扩展。</summary>
    App = 3,
}

/// <summary>当前版本从哪里读。</summary>
public enum VersionSource
{
    /// <summary>设备正在使用的驱动。</summary>
    Device,
    /// <summary>卸载项 (SourceArg 是 Uninstall 下的键名)。</summary>
    Uninstall,
    /// <summary>一键还原的注册表值, 读不到时取清单里的默认版本。</summary>
    Onekey,
    /// <summary>系统固件版本。</summary>
    Bios,
    /// <summary>PD 控制器的固件版本, 走 BIOS 方法。</summary>
    PdFirmware,
    /// <summary>没有读到版本的办法。</summary>
    None,
}

/// <summary>
/// 驱动清单里的一项。同一个编号有多条时, 只有硬件在位的那条参与检查。
/// Label 与 Short 用在驱动更新页: 名称取自管家驱动页面的中文资源 (res\values\zh_CN.res 的 IDS_DRVUP_*_NAME), Short 是图标位里的缩写。
/// </summary>
public sealed record DriverEntry(int Id, string Label, string Short, string Package, DriverKind Kind, VersionSource Source, string HardwareIds = "", string PackageType = "", string SourceArg = "")
{
    public string[] HardwareIdList => HardwareIds.Split(';', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>
/// 驱动清单, 取自荣耀电脑管家 DriverList.xml 的 DarwinA 一节。更新服务器按包名识别每一项, 按机型代号决定有哪些包;
/// 清单只适用于这一个机型, 换机型后要整表替换。
/// </summary>
public static class DriverCatalog
{
    /// <summary>管家清单里的机型代号, 也是更新服务器认识的机型名。</summary>
    public const string Model = "DarwinA";

    /// <summary>这个机型在 SMBIOS 里的产品名 (SystemProductName), 用来确认清单适用。</summary>
    public const string ProductName = "DRA-XX";

    private static readonly DriverEntry[] Entries =
    {
        new(1, "Chipset 驱动", "CS", "Chipset", DriverKind.Device, VersionSource.Device, @"PCI\VEN_8086&DEV_7E22"),
        new(2, "MEI 驱动", "MEI", "ME", DriverKind.Device, VersionSource.Device, @"PCI\VEN_8086&DEV_7E70"),
        new(4, "SerialIO 驱动", "SIO", "SerialIO", DriverKind.Device, VersionSource.Device, @"ACPI\VEN_INTC&DEV_1083"),
        new(6, "DPTF 驱动", "DPTF", "DPTF", DriverKind.Device, VersionSource.Device, @"ACPI\VEN_INTC&DEV_1062;ACPI\VEN_INTC&DEV_1042;PCI\VEN_8086&DEV_7D03"),
        new(3, "显卡驱动", "GPU", "Graphics", DriverKind.Device, VersionSource.Device, @"PCI\VEN_8086&DEV_7D55;PCI\VEN_8086&DEV_7DD5"),
        new(65, "ISST 驱动", "ISST", "ISST", DriverKind.Device, VersionSource.Device, @"PCI\VEN_8086&DEV_7E28"),
        new(14, "音频驱动", "AUD", "RealtekAudio", DriverKind.Device, VersionSource.Device, @"FUNC_01&VEN_10EC&DEV_0256"),
        new(15, "WLAN 驱动", "WL", "WiFi", DriverKind.Device, VersionSource.Device, @"PCI\VEN_8086&DEV_7E40"),
        new(25, "独立显卡驱动", "dGPU", "nVIDIAGraphics", DriverKind.Device, VersionSource.Device, @"PCI\VEN_10DE&DEV_28A0;PCI\VEN_10DE&DEV_28A1"),
        new(16, "蓝牙驱动", "BT", "BT", DriverKind.Device, VersionSource.Device, @"USB\VID_8087&PID_0026"),
        new(12, "WDT 驱动", "WDT", "WDT", DriverKind.Device, VersionSource.Device, @"ACPI\VEN_WDT&DEV_0001"),
        new(18, "指纹驱动", "FP", "GoodixFingerPrint", DriverKind.Device, VersionSource.Device, @"USB\VID_27C6&PID_5F10", "VID_27C6&PID_5F10"),
        new(18, "指纹驱动", "FP", "FPCFingerPrint", DriverKind.Device, VersionSource.Device, @"USB\VID_10A5&PID_A921", "VID_10A5&PID_A921"),
        new(18, "指纹驱动", "FP", "EgistecFingerPrint", DriverKind.Device, VersionSource.Device, @"USB\VID_1C7A&PID_05AA", "VID_1C7A&PID_05AA"),
        new(41, "Monitor 驱动", "MON", "Monitor", DriverKind.Device, VersionSource.Device, @"MONITOR\TMA2024;MONITOR\BOE3814"),
        new(23, "BIOS 固件", "BIOS", "BIOS", DriverKind.Firmware, VersionSource.Bios),
        new(27, "SSD 固件", "SSD", "SSD", DriverKind.Firmware, VersionSource.None),
        new(26, "热键驱动", "OSD", "OSD", DriverKind.App, VersionSource.Uninstall, SourceArg: "Osd"),
        new(39, "OneKey 驱动", "OK", "Onekey", DriverKind.App, VersionSource.Onekey, SourceArg: "1.0.0.09"),
        new(45, "PD 固件", "PD", "PD", DriverKind.Firmware, VersionSource.PdFirmware),
        new(52, "NFC 驱动", "NFC", "NFC", DriverKind.Device, VersionSource.Device, @"ACPI\VEN_NTAG&DEV_0001"),
        new(51, "触控板固件", "TP", "BetterlifeTouchPad", DriverKind.Firmware, VersionSource.Uninstall, @"HID\VID_347D", SourceArg: "TouchPad"),
        new(51, "触控板固件", "TP", "FocalTouchPad", DriverKind.Firmware, VersionSource.Uninstall, @"HID\VID_2808", SourceArg: "TouchPad"),
        new(53, "GNA 驱动", "GNA", "GNA", DriverKind.Device, VersionSource.Device, @"PCI\VEN_8086&DEV_7E4C&SUBSYS_204D1EE7"),
        new(73, "iPMT 驱动", "PMT", "iPMT", DriverKind.Device, VersionSource.Device, @"PCI\VEN_8086&DEV_7D0D&SUBSYS_204D1EE7"),
        new(74, "iVPU 驱动", "NPU", "iVPU", DriverKind.Device, VersionSource.Device, @"PCI\VEN_8086&DEV_7D1D&SUBSYS_204D1EE7"),
        new(62, "SensorHub 驱动", "ISH", "ISH", DriverKind.Device, VersionSource.Device, @"PCI\VEN_8086&DEV_7E45"),
        // 管家读这一项的办法没有查清; 摄像头设备当前的驱动版本与它报的一致
        new(76, "Honor Camera 驱动", "CAM", "Honor Camera", DriverKind.App, VersionSource.Device, @"USB\VID_3277&PID_009F"),
        new(78, "MSFT MEP 驱动", "MEP", "MSFT MEP", DriverKind.Device, VersionSource.Device, @"SWC\MEP_VEN_8086_DEV_7D1D"),
        new(81, "摄像头固件", "CFW", "SenseTekcamerafw", DriverKind.Firmware, VersionSource.Uninstall, @"USB\VID_3277&PID_009F", SourceArg: "Camerafw"),
        new(81, "摄像头固件", "CFW", "LSNcamerafw", DriverKind.Firmware, VersionSource.Uninstall, @"USB\VID_5959&PID_0106", SourceArg: "Camerafw"),
    };

    public static IReadOnlyList<DriverEntry> All { get; } = Array.AsReadOnly(Entries);
}
