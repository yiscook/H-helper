using HHelper.Core;

namespace HHelper.Services;

/// <summary>
/// 独显的频率上限与功耗墙。记住最近一次下发的目标;
/// 独显被系统移除再接回后驱动会丢弃之前下发的设置, 那时把目标重新下发。
/// </summary>
public sealed class GpuLimitService(Func<NvmlLibrary?> library, Action<OpEvent> raise)
{
    /// <summary>独显接回后重新下发的次数, 每次隔 ReturnDelay。</summary>
    private const int ReturnAttempts = 3;
    private static readonly TimeSpan ReturnDelay = TimeSpan.FromMilliseconds(2500);

    private readonly object _gate = new();
    private int? _clockMaxMhz;
    private int? _powerLimitWatts;
    private bool _missing;

    /// <summary>最近一次下发的频率上限 (MHz), null 表示不限制。</summary>
    public int? ClockLimitMhz
    {
        get { lock (_gate) return _clockMaxMhz; }
    }

    /// <summary>最近一次下发的功耗墙 (W), null 表示保持驱动的默认值。</summary>
    public int? PowerLimitWatts
    {
        get { lock (_gate) return _powerLimitWatts; }
    }

    /// <summary>下发频率上限与功耗墙; 传 null 表示不限制、保持默认。</summary>
    public Task<OpResult> SetAsync(int? clockMaxMhz, int? powerLimitWatts)
    {
        lock (_gate)
        {
            _clockMaxMhz = clockMaxMhz;
            _powerLimitWatts = powerLimitWatts;
        }
        return Task.Run(() => Apply(clockMaxMhz, powerLimitWatts, reapply: false));
    }

    /// <summary>只记下目标、不下发: 整档下发时频率上限与功耗墙已经由那条路写进驱动, 这里跟上, 独显接回后按它重新下发。</summary>
    public void Remember(int? clockMaxMhz, int? powerLimitWatts)
    {
        lock (_gate)
        {
            _clockMaxMhz = clockMaxMhz;
            _powerLimitWatts = powerLimitWatts;
        }
    }

    /// <summary>
    /// 每来一份快照调用一次。独显的读数从有变成没有时记下来, 重新读得到后隔一会儿重新下发:
    /// 读数能读到了, 驱动接受设置还要再晚几秒。
    /// </summary>
    public void Observe(HardwareSnapshot snapshot)
    {
        if (!snapshot.NvidiaLibraryLoaded)
            return;
        int? mhz, watts;
        lock (_gate)
        {
            if (snapshot.Nvidia is null)
            {
                _missing = true;
                return;
            }
            var returned = _missing;
            _missing = false;
            mhz = _clockMaxMhz;
            watts = _powerLimitWatts;
            if (!returned || mhz is null && watts is null)
                return;
        }
        _ = ReapplyAfterReturnAsync(mhz, watts);
    }

    private async Task ReapplyAfterReturnAsync(int? mhz, int? watts)
    {
        await Task.Delay(ReturnDelay).ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            var result = Apply(mhz, watts, reapply: true);
            if (result.Ok)
                return;
            if (attempt >= ReturnAttempts)
            {
                raise(new OpEvent(OpEventKind.Notice, "独显接回后频率上限或功耗墙没有下发成功, 不再自动重试: 拖一下滑条重新下发"));
                return;
            }
            await Task.Delay(ReturnDelay).ConfigureAwait(false);
        }
    }

    /// <summary>reapply: 独显接回后的重新下发, 频率上限已经在生效时不重复下发, 解除锁定的事也不做。</summary>
    private OpResult Apply(int? clockMaxMhz, int? powerLimitWatts, bool reapply)
    {
        if (library() is not { } nvidia)
            return OpResult.Of(Outcome.Failed, "NVIDIA 驱动库不可用, 无法下发频率与功耗墙");
        var prefix = reapply ? "独显重新在位: " : "";
        var failed = false;
        if (clockMaxMhz is { } mhz && !(reapply && nvidia.IsClockLocked))
        {
            var step = nvidia.SetLockedClocks(mhz);
            if (reapply || !step.Ok)
                raise(new OpEvent(OpEventKind.Notice, prefix + StepResults.Text(step)));
            failed |= !step.Ok;
        }
        else if (clockMaxMhz is null && !reapply)
        {
            var step = nvidia.ResetLockedClocks();
            if (!step.Ok)
            {
                raise(new OpEvent(OpEventKind.Notice, "解除频率锁定: " + StepResults.Text(step)));
                failed = true;
            }
        }
        if (powerLimitWatts is { } watts && nvidia.PowerLimitAdjustable)
        {
            var step = nvidia.SetPowerLimit(watts);
            if (reapply || !step.Ok)
                raise(new OpEvent(OpEventKind.Notice, prefix + StepResults.Text(step)));
            failed |= !step.Ok;
        }
        return failed
            ? OpResult.Of(Outcome.Failed, "独显的频率上限或功耗墙没有下发成功, 详见日志")
            : OpResult.Of(ActionGate.DryRun ? Outcome.DryRun : Outcome.Done, "独显的频率上限与功耗墙已下发");
    }

    /// <summary>一个写步骤念给使用者听: 生效时是系统返回的说明, 没生效时带上原因。</summary>
    public static string Text(ActionStep step) => StepResults.Text(step);
}
