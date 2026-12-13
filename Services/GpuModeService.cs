using HHelper.Core;
using HHelper.Modes;

namespace HHelper.Services;

/// <summary>
/// 显卡模式: 集显 (独显弹出)、混合、独显直出。
/// 切换之前先 Plan 看要做什么, 确认对话框由调用方在 Plan 之后自己处理。
/// </summary>
public sealed class GpuModeService
{
    private readonly GpuModeController _controller;

    internal GpuModeService(GpuModeController controller) => _controller = controller;

    /// <summary>有切换正在执行。面板手里的快照可能采集于上一次切换完成之前, 这时不能再发起切换。</summary>
    public bool Busy => _controller.Busy;

    /// <summary>正在切向的模式; 独显弹出中途也算在内。没有切换时为 null。</summary>
    public GpuMode? SwitchingTo => _controller.SwitchingTo;

    /// <summary>按硬件状态识别当前的显卡模式; 识别不出时为 null。</summary>
    public static GpuMode? Detect(HardwareSnapshot snapshot) => GpuModeController.Detect(snapshot);

    /// <summary>
    /// 只取判断显卡模式所需的几项状态。独显弹出或接入的途中, 查显示配置的系统调用迟迟不返回, 要限时的调用方放到别的线程上等。
    /// 读不到内屏归属与刷新率时抛 InvalidOperationException。
    /// </summary>
    public static HardwareSnapshot ReadState(bool nvmlLoaded = false)
    {
        var dgpu = Bios.ReadDgpuState();
        return new HardwareSnapshot(DateTime.Now, true, null, Bios.Temperature(0), Bios.Temperature(1), null, null, Bios.ReadFanTable(), Array.Empty<byte>(),
            Bios.ReadFirmwareMode(), dgpu, null, null, Bios.AcWatts(), Battery.Read(), null, nvmlLoaded, null, null, null, null,
            Display.InternalPanelVendor(dgpu), Display.CurrentRefreshRate(dgpu));
    }

    /// <summary>切换要做的步骤与风险, 只读。已经在目标模式时 AlreadyThere 为 true。</summary>
    public GpuSwitchPlan Plan(GpuMode target, HardwareSnapshot snapshot) => _controller.Plan(target, snapshot);

    /// <summary>执行切换。没有完成时的原因在 Message 里。Partial: 独显已在位, 内屏的显示输出要在 NVIDIA App 里切换。</summary>
    public async Task<OpResult> SwitchAsync(GpuMode target, HardwareSnapshot snapshot)
    {
        try
        {
            var outcome = await _controller.SwitchAsync(target, snapshot).ConfigureAwait(false);
            return outcome switch
            {
                Outcome.Done => OpResult.Of(Outcome.Done, $"已切换到 {GpuSwitchPlan.Name(target)}"),
                Outcome.DryRun => OpResult.Of(Outcome.DryRun, $"演练: 切换到 {GpuSwitchPlan.Name(target)}, 没有写入"),
                Outcome.Partial => OpResult.Of(Outcome.Partial, _controller.LastFailure ?? "只完成了一部分, 原因见日志"),
                _ => OpResult.Of(Outcome.Failed, _controller.LastFailure ?? "没有切换, 原因见日志"),
            };
        }
        catch (Exception e)
        {
            return OpResult.Of(Outcome.Failed, $"显卡模式没有切换: {e.Message}", cause: e.Message);
        }
    }
}
