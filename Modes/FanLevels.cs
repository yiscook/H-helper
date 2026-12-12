namespace HHelper.Modes;

/// <summary>
/// 荣耀电脑管家“自定义风扇”的五档, 数值越小越安静。每档是 EC 内置的一张智能风扇曲线表:
/// 曲线本身在 EC 里, 这里只选表。表号取自管家 FanSpeedConfig.dat 中 DarwinA 机型(本机)的条目,
/// 管家的其它机型走的是另一个固件方法, 不适用这套表号。
/// </summary>
public enum FanLevel
{
    /// <summary>低转速、低噪音。</summary>
    Silent = 0,
    Quiet = 1,
    Balanced = 2,
    Performance = 3,
    /// <summary>高转速、高性能。它与不手动指定时管家下发的表是同一张。</summary>
    Full = 4,
}

public static class FanLevels
{
    private static readonly byte[] Tables = [0xAA, 0xAB, 0xAC, 0xAD, 0xA0];

    /// <summary>不手动指定时使用的表: 管家在默认场景与 HUNTER 场景下下发的都是它。</summary>
    public const byte DefaultTable = 0xA0;

    /// <summary>管家只在这两种适配器下把后两档按第三档下发。</summary>
    private static readonly int[] RestrictedAdapters = [135, 94];

    public static byte Table(this FanLevel level) => Tables[(int)level];

    public static string Name(this FanLevel level) => level switch
    {
        FanLevel.Silent => "第 1 档(最静)",
        FanLevel.Quiet => "第 2 档",
        FanLevel.Balanced => "第 3 档",
        FanLevel.Performance => "第 4 档",
        _ => "第 5 档(全速)",
    };

    /// <summary>
    /// 按适配器折算后的档位。适配器功率恰好是 135 W 或 94 W 时, 管家把第 4、5 档按第 3 档下发;
    /// 适配器功率只在充电过程中读得到, 读不到时不下调。
    /// </summary>
    public static FanLevel ForAdapter(this FanLevel level, int? acWatts) =>
        acWatts is { } watts && RestrictedAdapters.Contains(watts) && level > FanLevel.Balanced ? FanLevel.Balanced : level;
}
