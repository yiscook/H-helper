using HHelper.Core;

namespace HHelper.Services;

/// <summary>充电上限: 固件的充电模式与起充、停充阈值。</summary>
public sealed class ChargeService
{
    /// <summary>支持的三个档位与固件里对应的充电模式、起充与停充阈值。</summary>
    private static readonly Dictionary<int, (int Mode, int Start, int Stop)> Limits = new()
    {
        [70] = (1, 40, 70),
        [90] = (2, 70, 90),
        [100] = (3, 95, 100),
    };

    /// <summary>设置充电上限, 只认 70、90、100。写入的是 BIOS 的充电模式, 断电重启后仍然有效。</summary>
    public Task<OpResult> SetLimitAsync(int percent)
    {
        if (!Limits.TryGetValue(percent, out var limit))
            throw new ArgumentOutOfRangeException(nameof(percent), percent, "充电上限只支持 70、90、100");
        return Task.Run(() => StepResults.From(Bios.SetChargeMode(limit.Mode, limit.Start, limit.Stop), $"充电上限 {percent}%", $"充电上限 {percent}% 没有设置成功"));
    }
}
