using HHelper.Core;

namespace HHelper.Services;

/// <summary>内屏刷新率。查显示配置有时要等驱动切换内屏的走线或移除显卡结束才返回, 所以放在线程池上做。</summary>
public sealed class DisplayService
{
    /// <summary>内屏当前的刷新率; 读不到时为 0。</summary>
    public uint CurrentRefreshRate() => Display.CurrentRefreshRate();

    /// <summary>内屏当前分辨率下可选的刷新率, 从小到大; 读不到时为空。</summary>
    public IReadOnlyList<uint> RefreshRates()
    {
        try
        {
            return Display.RefreshRates();
        }
        catch (InvalidOperationException)
        {
            return Array.Empty<uint>();
        }
    }

    /// <summary>切换内屏刷新率, 分辨率与缩放不变。锁屏或安全桌面期间系统不接受。</summary>
    public Task<OpResult> SetRefreshRateAsync(uint hz)
        => Task.Run(() => StepResults.From(Display.SetRefreshRate(hz), $"刷新率 {hz} Hz", $"刷新率 {hz} Hz 没有设置成功"));
}
