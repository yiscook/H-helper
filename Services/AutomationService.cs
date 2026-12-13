using HHelper.Core;

namespace HHelper.Services;

/// <summary>跟着硬件状态自动做的事: 供电方式变化时切到设定的档位, 把内屏的刷新率降下来或恢复。</summary>
public sealed class AutomationService(HHelperHost host)
{
    /// <summary>刷新率的切换排成一队, 同一时间只有一个在跑: 供电抖动时并发的话, 恢复的动作读不到下降前的值。</summary>
    private readonly SemaphoreSlim _refreshQueue = new(1, 1);
    private bool? _lastOnAc;

    /// <summary>改用电池前内屏的刷新率; 只在持有 _refreshQueue 时读写。</summary>
    private uint? _refreshBeforeBattery;

    /// <summary>每来一份快照调用一次, 在采集线程上。</summary>
    public void Observe(HardwareSnapshot snapshot)
    {
        if (snapshot.Battery is not { OnAc: var onAc })
            return;
        if (_lastOnAc is { } previous && previous != onAc)
            OnPowerChanged(onAc);
        _lastOnAc = onAc;
    }

    /// <summary>供电方式变化时按设置动作: 切到该供电方式下设定的档位, 并降下或恢复内屏刷新率。</summary>
    public void OnPowerChanged(bool onAc)
    {
        _ = host.Tiers.ApplyForPowerAsync(onAc);
        _ = SwitchRefreshForPowerAsync(onAc);
    }

    /// <summary>按配置切换内屏刷新率: 改用电池后降档, 接回适配器后恢复降之前的值。没有启用、或演练模式下不做。</summary>
    public async Task SwitchRefreshForPowerAsync(bool onAc)
    {
        if (ActionGate.DryRun || host.Config.BatteryRefreshRate == 0)
            return;
        await _refreshQueue.WaitAsync().ConfigureAwait(false);
        try
        {
            // 排在前面的任务还在等显示接口时供电可能又变了; 现在的供电与这次变化对不上的不用再做, 后面有对应的任务
            if (Battery.Read() is { OnAc: var now } && now != onAc)
                return;
            var current = Display.CurrentRefreshRate();
            ActionStep step;
            string log;
            if (!onAc)
            {
                if (current > 0 && current != host.Config.BatteryRefreshRate)
                    _refreshBeforeBattery = current;
                step = Display.SetRefreshRate(host.Config.BatteryRefreshRate);
                log = $"已改为电池供电: {StepResults.Text(step)}";
            }
            else if (_refreshBeforeBattery is { } restore)
            {
                step = Display.SetRefreshRate(restore);
                // 没有恢复成功时保留下降前的值, 下次回到交流供电还会再试
                if (step.Ok)
                    _refreshBeforeBattery = null;
                log = $"已接回适配器: {StepResults.Text(step)}";
            }
            else
            {
                return;
            }
            host.Raise(new OpEvent(OpEventKind.Notice, log));
        }
        catch (Exception e)
        {
            host.Raise(new OpEvent(OpEventKind.Notice, $"刷新率自动切换失败: {e.Message}"));
        }
        finally
        {
            _refreshQueue.Release();
        }
    }
}
