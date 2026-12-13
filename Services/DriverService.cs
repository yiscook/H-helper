using HHelper.Core;

namespace HHelper.Services;

/// <summary>本机每一项驱动的状态与机型信息。机型信息里带设备序列号, 不要写进对外的东西。</summary>
public sealed record LocalDrivers(IReadOnlyList<DriverState> States, MachineInfo Machine);

/// <summary>一次检查: 更新服务器的答复与检查时本机的状态。</summary>
public sealed record DriverCheck(DriverCheckResult Result, LocalDrivers Local);

/// <summary>驱动更新: 读本机状态、查更新服务器、取包、安装。</summary>
public sealed class DriverService(Action<OpEvent> raise)
{
    /// <summary>本机每一项驱动的状态, 不联网。固态硬盘的固件版本只用来显示。</summary>
    public Task<LocalDrivers> ReadLocalAsync() => Task.Run(() =>
    {
        var machine = MachineInfo.Read();
        return new LocalDrivers(machine.WithDisplayVersions(DriverStateReader.Read()), machine);
    });

    /// <summary>向更新服务器查一遍: 哪些有包、哪些可更新。请求里带设备序列号。</summary>
    public async Task<DriverCheck> CheckAsync(CancellationToken token = default)
    {
        var local = await ReadLocalAsync().ConfigureAwait(false);
        return new DriverCheck(await DriverUpdateCheck.RunAsync(local.States, local.Machine, token).ConfigureAwait(false), local);
    }

    /// <summary>取下这一项的包: 下载, 核对大小与 SHA-256, 解出安装程序并验签。演练模式下也照常下载。</summary>
    public Task<DriverPackage> FetchAsync(DriverUpdate update, IProgress<DriverProgress>? progress = null, CancellationToken token = default)
        => DriverDownload.FetchAsync(update, progress, token);

    /// <summary>运行包里的安装程序, 不带参数, 以管理员身份; 演练模式下不运行。固件类在这里是失败的一步, 原因在步骤里。</summary>
    public async Task<(ActionStep Step, DriverInstallOutcome? Outcome)> InstallAsync(DriverUpdate update, DriverPackage package, CancellationToken token = default)
    {
        try
        {
            return await DriverInstaller.RunAsync(update, package, token).ConfigureAwait(false);
        }
        catch (NotSupportedException e)
        {
            return (new ActionStep($"安装驱动 {update.State.Entry.Label} {update.Offer.Version}", e.Message, StepState.Failed), null);
        }
    }

    /// <summary>
    /// 下载、校验并安装这一项。Value 是安装程序的结果, 没有运行安装程序时为 null。
    /// 本机已是包里的版本时安装程序多半报不出成功, 这时结局仍是完成, 说明里写明已是这一版本。
    /// </summary>
    public async Task<OpResult<DriverInstallOutcome>> UpdateAsync(DriverUpdate update, IProgress<DriverProgress>? progress = null, CancellationToken token = default)
    {
        var label = update.State.Entry.Label;
        try
        {
            var package = await DriverDownload.FetchAsync(update, progress, token).ConfigureAwait(false);
            raise(new OpEvent(OpEventKind.Notice, $"驱动下载: {label} {update.Offer.Version}, {package.Size:N0} 字节, 签名校验通过"));
            progress?.Report(new DriverProgress("安装", 0, 0));
            var (step, outcome) = await DriverInstaller.RunAsync(update, package, token).ConfigureAwait(false);
            if (!step.Ok)
                return OpResult<DriverInstallOutcome>.With(Outcome.Failed, step.Detail ?? "没有装上", null);
            if (step.State == StepState.DryRun)
                return OpResult<DriverInstallOutcome>.With(Outcome.DryRun, $"演练: 没有运行 {label} 的安装程序", null);
            if (outcome is null)
                return OpResult<DriverInstallOutcome>.With(Outcome.Failed, "没有装上", null);
            var reboot = outcome.RebootRequired ? ", 要重启后生效" : string.Empty;
            return OpResult<DriverInstallOutcome>.With(Outcome.Done,
                outcome.AlreadyCurrent ? $"{label} 已是这一版本{reboot}" : $"已安装 {label} {update.Offer.Version}{reboot}", outcome);
        }
        catch (Exception e)
        {
            raise(new OpEvent(OpEventKind.Notice, "驱动更新失败: " + e.Message));
            return OpResult<DriverInstallOutcome>.With(Outcome.Failed, e.Message, null);
        }
    }
}
