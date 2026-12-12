namespace HHelper.Core;

/// <summary>
/// 4060 频率上限在滑条上的刻度。滑条反向显示(最大刻度在左): 最左端是可锁定的最低频率, 往右频率升高,
/// 刻度 0(最右端)表示不锁定。这样越往右限制越松, 与音量、亮度一类的滑条方向一致。
/// </summary>
public static class ClockScale
{
    /// <summary>驱动接受锁定的最低核心频率; 显卡不在位、查不到它的空闲频率时也用它作为下限。</summary>
    public const int LowestMhz = 210;

    public const int HighestMhz = 3105;

    public const int StepMhz = 15;

    /// <summary>滑条的最大刻度: 0 是不锁定, 1..Maximum 是频率从高到低。</summary>
    public const int Maximum = (HighestMhz - LowestMhz) / StepMhz + 1;

    /// <summary>Maximum 的 double 形式, 供 XAML 的 x:Static 赋给滑条(XAML 不做整数到 double 的转换)。</summary>
    public static double MaxPosition => Maximum;

    public static int? ToMhz(int position) =>
        position <= 0 ? null : Math.Clamp(HighestMhz - StepMhz * (position - 1), LowestMhz, HighestMhz);

    public static int ToPosition(int? mhz) =>
        mhz is not { } value ? 0 : 1 + (HighestMhz - Math.Clamp(value, LowestMhz, HighestMhz)) / StepMhz;
}
