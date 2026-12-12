using System.Runtime.InteropServices;

namespace HHelper.Core;

/// <summary>系统计时器分辨率的只读查询。</summary>
public static class TimerResolution
{
    /// <summary>Windows 桌面系统的默认分辨率 15.6 ms, 以 100 纳秒为单位。</summary>
    public const uint Default100Ns = 156250;

    // 计时器分辨率全系统生效: 任一进程请求更高精度后, 在它退出或撤销请求之前, 所有进程都按该精度被唤醒
    [DllImport("ntdll.dll")]
    private static extern int NtQueryTimerResolution(out uint maximum, out uint minimum, out uint current);

    /// <summary>当前分辨率, 单位 100 纳秒; 查询失败时为 null。</summary>
    public static uint? Current100Ns() => NtQueryTimerResolution(out _, out _, out var current) == 0 ? current : null;

    public static string Describe()
    {
        if (Current100Ns() is not { } current)
            return "系统计时器分辨率读取失败";
        var text = $"系统计时器分辨率 {current / 10000.0:F1} ms";
        return current >= Default100Ns
            ? $"{text} (默认值)"
            : $"{text} (空闲时应为 15.6 ms: 有后台进程在高频唤醒处理器, 会抬高空闲功耗, 运行 powercfg /energy 可查明来源)";
    }
}
