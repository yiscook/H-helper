using HHelper.Config;
using HHelper.Core;
using HHelper.Modes;

namespace HHelper.Services;

/// <summary>性能档位与自定义风扇: 整档下发、交还给固件、选手动风扇档。</summary>
public sealed class TierService
{
    private readonly ModeController _modes;
    private readonly AppConfig _config;
    private readonly Action<OpEvent> _raise;

    internal TierService(ModeController modes, AppConfig config, Action<OpEvent> raise)
    {
        _modes = modes;
        _config = config;
        _raise = raise;
    }

    /// <summary>H-Helper 最近一次成功下发的档位; 开机后还没有下发过时为 null。</summary>
    public PerformanceTier? Current => _modes.CurrentTier;

    /// <summary>有档位正在下发。</summary>
    public bool Busy => _modes.Busy;

    /// <summary>手动选择的风扇档位, null 表示不手动指定。</summary>
    public FanLevel? CustomFan => _modes.CustomFan;

    /// <summary>本工具最近一次切换成功的固件性能模式; 用来分辨固件模式是不是被别的程序改掉的。</summary>
    public FirmwareMode? RequestedFirmware => _modes.RequestedFirmware;

    /// <summary>整档下发会把独显的频率上限与功耗墙写进驱动, 那之后由它记住这两个目标, 独显接回后按目标重新下发。由 host 接上。</summary>
    public GpuLimitService? GpuLimits { get; set; }

    /// <summary>一个档位生效的内容: 默认值叠上用户的自定义。</summary>
    public TierProfile Resolve(PerformanceTier tier) => _modes.Resolve(tier);

    /// <summary>按硬件当前的状态识别所处的档位; 读不到时为 null。</summary>
    public PerformanceTier? Detect(HardwareSnapshot snapshot) => _modes.Detect(snapshot);

    /// <summary>
    /// 整档下发: 固件的性能模式、电源滑块、处理器电源设置、独显的频率上限与功耗墙、风扇表。
    /// 跳过表示距上一次下发不到 1 秒, 这次没有执行。
    /// </summary>
    public async Task<OpResult<TierProfile>> ApplyAsync(PerformanceTier tier, BatteryState? battery = null)
    {
        var profile = _modes.Resolve(tier);
        try
        {
            var result = await _modes.ApplyAsync(tier, profile, battery).ConfigureAwait(false);
            if (result.Outcome != Outcome.Skipped)
                GpuLimits?.Remember(profile.GpuClockMaxMhz, profile.GpuPowerLimitWatts);
            return OpResult<TierProfile>.With(result.Outcome, Describe(profile, result), profile, result.FailedSteps, Notes(result.FirmwareNote));
        }
        catch (Exception e)
        {
            return OpResult<TierProfile>.With(Outcome.Failed, $"「{profile.Name}」没有应用成功: {e.Message}。详见日志", profile, cause: e.Message);
        }
    }

    /// <summary>只切换固件的性能模式, 其余设置不动。条件不满足时为 Skipped, 原因在 Message 里。</summary>
    public async Task<OpResult> SetFirmwareAsync(FirmwareMode mode, BatteryState? battery = null)
    {
        try
        {
            var note = await _modes.SetFirmwareAsync(mode, battery).ConfigureAwait(false);
            return note is null
                ? OpResult.Of(ActionGate.DryRun ? Outcome.DryRun : Outcome.Done, $"固件性能模式 → {mode.Name()}")
                : OpResult.Of(Outcome.Skipped, note);
        }
        catch (Exception e)
        {
            return OpResult.Of(Outcome.Failed, e.Message, cause: e.Message);
        }
    }

    /// <summary>供电方式变化时切到该方式下设定的档位; 没有设定、或当前已是这一档时不做。</summary>
    public async Task<OpResult<TierProfile>> ApplyForPowerAsync(bool onAc)
    {
        if ((onAc ? _config.AcTier : _config.BatteryTier) is not { } target || _modes.CurrentTier == target)
            return OpResult<TierProfile>.With(Outcome.Skipped, string.Empty, null);
        _raise(new OpEvent(OpEventKind.Notice, $"{(onAc ? "已接回适配器" : "已改为电池供电")}: 按设置切到「{PerformanceModes.Default(target).Name}」档"));
        return await ApplyAsync(target).ConfigureAwait(false);
    }

    /// <summary>
    /// 交还给固件管理: 切到智能模式, 解除独显的频率锁定, 手动选的风扇档位交还给固件的默认表。
    /// 处理器电源设置、电源滑块与档位里的风扇表保持最后一次档位下发的值。
    /// </summary>
    public async Task<OpResult> RestoreAutomaticAsync()
    {
        try
        {
            var result = await _modes.RestoreAutomaticAsync().ConfigureAwait(false);
            return OpResult.Of(result.Outcome, DescribeRestore(result), result.FailedSteps, Notes(result.FirmwareNote));
        }
        catch (Exception e)
        {
            return OpResult.Of(Outcome.Failed, $"恢复自动没有完成: {e.Message}。详见日志", cause: e.Message);
        }
    }

    /// <summary>选手动风扇档位; 传 null 表示不手动指定。固件处于 HUNTER 模式时立即下发, 否则记住, 进入 HUNTER 后下发。</summary>
    public async Task<OpResult> SetCustomFanAsync(FanLevel? level)
    {
        var chosen = level is { } picked ? $"自定义风扇 → {picked.Name()}" : "自定义风扇 → 自动";
        try
        {
            var result = await _modes.SetCustomFanAsync(level).ConfigureAwait(false);
            var notes = Notes(result.FirmwareNote);
            return result.Outcome switch
            {
                Outcome.Failed => OpResult.Of(Outcome.Failed,
                    $"自定义风扇没有完全成功: {string.Join("、", result.FailedSteps ?? Array.Empty<string>())}。详见日志", result.FailedSteps, notes),
                Outcome.DryRun => OpResult.Of(Outcome.DryRun, $"演练: {chosen}, 没有写入", notes: notes),
                _ => OpResult.Of(Outcome.Done, chosen, notes: notes),
            };
        }
        catch (Exception e)
        {
            return OpResult.Of(Outcome.Failed, $"自定义风扇没有设置成功: {e.Message}", cause: e.Message);
        }
    }

    /// <summary>自定义风扇卡片上的说明: 选了什么、现在有没有在生效。面板手里的读数采集于补发之前时, 会与设置短暂不一致。</summary>
    public string DescribeFan(HardwareSnapshot snapshot, bool managerRunning)
    {
        var table = $"曲线表 {(snapshot.FanTable is { } current ? $"0x{current:X2}" : "--")}";
        if (CustomFan is not { } chosen)
            return $"不手动指定, 固件当前选中的是{table}" + (managerRunning ? "; 荣耀电脑管家的智能风扇会按场景改写它" : string.Empty);
        var wanted = chosen.ForAdapter(snapshot.AcWatts);
        return snapshot.PerformanceMode != FirmwareMode.Hunter
            ? $"已记住{chosen.Name()}, 进入 HUNTER 模式后下发; 固件当前选中的是{table}"
            : snapshot.FanTable == wanted.Table()
                ? $"{wanted.Name()}({table})生效中"
                : $"{wanted.Name()}已下发, 固件当前选中的是{table}, 与设置不一致";
    }

    /// <summary>固件性能模式那一步的说明; 没有时为 null。</summary>
    private static IReadOnlyList<string>? Notes(string? firmwareNote) => firmwareNote is { } note ? new[] { note } : null;

    /// <summary>还没有下发过档位时, 说明电脑现在处于哪个档位的状态, 以及它与 H-Helper 下发的关系; shownTier 是按硬件识别出的档位。</summary>
    public string DescribeCurrent(HardwareSnapshot snapshot, PerformanceTier? shownTier)
    {
        const string tail = "点任一档位就按那一档整档下发。";
        return shownTier is { } tier
            ? $"现在处于「{Resolve(tier).Name}」档的状态(不是 H-Helper 下发的)。{tail}"
            : snapshot.PerformanceMode is { } mode
                ? $"现在的状态不属于任何档位(固件{mode.Name()})。{tail}"
                : "读不到固件的性能模式, 判断不了当前处于哪一档; 原因见日志";
    }

    /// <summary>
    /// 固件性能模式被 Fn+P 或别的程序改掉时给出提示, 每种模式只给一次; 没有被改掉时为 null。
    /// 档位按钮随后显示的是硬件当前状态对应的档位, 不说明会让人以为它是 H-Helper 切过去的。
    /// snapshot 是调用方手里的读数, 可能采集于本工具自己切换之前, 提示前按固件当前的状态核对。
    /// </summary>
    public string? ExternalModeChange(HardwareSnapshot snapshot)
    {
        if (snapshot.PerformanceMode is not { } actual || _modes.RequestedFirmware is not { } requested || requested == actual)
        {
            _notifiedExternalMode = null;
            return null;
        }
        if (_modes.Busy || _notifiedExternalMode == actual)
            return null;
        if (Bios.ReadFirmwareMode() is not { } currentMode || currentMode == _modes.RequestedFirmware)
            return null;
        _notifiedExternalMode = currentMode;
        var tier = _modes.CurrentTier is { } current ? $"「{PerformanceModes.Default(current).Name}」档的固件部分已不生效, " : string.Empty;
        return $"固件性能模式变成了{currentMode.Name()}, 不是 H-Helper 切换的(Fn+P 或其它程序); {tier}点任一档位可重新应用";
    }

    /// <summary>已经提示过的外部改动对应的固件模式; 与本工具请求的模式一致时清空。</summary>
    private FirmwareMode? _notifiedExternalMode;

    public static string OverlayName(PowerOverlay? overlay) => overlay switch
    {
        PowerOverlay.BetterBattery => "最佳能效",
        PowerOverlay.BestPerformance => "最佳性能",
        PowerOverlay.Balanced => "平衡",
        _ => "--",
    };

    /// <summary>档位说明: 这一档包含什么, 以及固件的性能模式有没有切换成功。</summary>
    private static string Describe(TierProfile profile, ApplyResult result)
    {
        var failed = string.Join("、", result.FailedSteps ?? Array.Empty<string>());
        string head;
        switch (result.Outcome)
        {
            case Outcome.Partial:
                return $"「{profile.Name}」只应用了一部分: 固件的性能模式没有切换, {result.FirmwareNote}。处理器设置、电源滑块与频率上限已按本档下发。{Settings(profile)}。";
            case Outcome.Failed:
                return $"「{profile.Name}」已下发, 但有步骤没有成功: {failed}。详见日志";
            case Outcome.DryRun:
                return $"演练「{profile.Name}」: {profile.Summary}";
            case Outcome.Skipped:
                return "距上一次下发不到 1 秒, 这次没有执行; 稍后再点一次本档位";
            default:
                head = profile.Firmware switch
                {
                    FirmwareMode.Hunter => $"「{profile.Name}」已应用: 固件性能模式为 HUNTER 模式, 整机与显卡的功耗预算为最高档",
                    FirmwareMode.None => $"「{profile.Name}」已应用: 本档不改固件的性能模式",
                    _ => $"「{profile.Name}」已应用: 固件性能模式为{profile.Firmware.Name()}",
                };
                return $"{head}。{Settings(profile)}。";
        }
    }

    private static string Settings(TierProfile profile)
        => $"电源滑块 {OverlayName(profile.Overlay)}, 能效偏好 {profile.Windows.EnergyPreference?.ToString() ?? "不控制"}, 风扇表 {(profile.FanTable is { } table ? $"0x{table:X2}" : "不控制")}";

    private static string DescribeRestore(ApplyResult result)
    {
        var failed = string.Join("、", result.FailedSteps ?? Array.Empty<string>());
        return result.Outcome switch
        {
            Outcome.DryRun => "演练「恢复自动」: 切到固件的智能模式, 解除 4060 频率锁定。处理器电源设置、电源滑块与档位里的风扇表保持不变",
            Outcome.Failed => $"恢复自动没有完全完成: {failed}。详见日志",
            Outcome.Partial => $"恢复自动只应用了一部分: 固件的性能模式没有切换, {result.FirmwareNote}。4060 频率锁定已解除(独显不在位时无需解除)",
            Outcome.Skipped => "距上一次下发不到 1 秒, 这次没有执行; 稍后再点一次「恢复自动」",
            _ => "已交还给固件管理: 固件智能模式, 4060 频率锁定已解除(独显不在位时无需解除)。处理器电源设置、电源滑块与档位里的风扇表保持最后一次档位下发的值, 手动选的风扇档位交还给固件的默认表",
        };
    }
}
