using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace HHelper.Core;

/// <summary>安装程序跑完后的结果。</summary>
public sealed record DriverInstallOutcome(int ExitCode, bool RebootRequired);

public static class DriverInstaller
{
    /// <summary>安装程序允许运行的时间, 与荣耀电脑管家相同。</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(20);

    /// <summary>
    /// 运行包里的安装程序, 不带参数, 以管理员身份; 经演练闸门, 演练模式下不运行。
    /// 固件的更新包没有见过实物, 安装方式没有确认过, 不在这里装。
    /// </summary>
    public static async Task<(ActionStep Step, DriverInstallOutcome? Outcome)> RunAsync(DriverUpdate update, DriverPackage package, CancellationToken token = default)
    {
        if (update.State.Entry.Kind == DriverKind.Firmware)
            throw new NotSupportedException($"{update.State.Entry.Label}是固件, 它的更新包怎么安装没有确认过; 这类更新请用荣耀官方工具安装");
        DriverInstallOutcome? outcome = null;
        var step = await ActionGate.RunAsync($"安装驱动 {update.State.Entry.Label} {update.Offer.Version}", "演练: 不运行安装程序", async () =>
        {
            outcome = await InstallAsync(package.Installer, package.NeedReboot, token).ConfigureAwait(false);
            return outcome.RebootRequired ? "安装程序要求重启后生效" : "安装程序正常结束";
        }).ConfigureAwait(false);
        return (step, outcome);
    }

    private static async Task<DriverInstallOutcome> InstallAsync(string installer, bool packageWantsReboot, CancellationToken token)
    {
        Process process;
        try
        {
            process = Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(installer)! })
                ?? throw new InvalidOperationException("安装程序没有启动");
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("提权被取消, 没有安装", e);
        }
        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Timeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (!token.IsCancellationRequested)
            {
                // 不结束它: 装驱动的中途被打断比等它跑完更糟
                throw new InvalidOperationException($"安装程序运行超过 {(int)Timeout.TotalMinutes} 分钟还没有结束, 它仍在运行。等它结束后重新检查驱动", e);
            }
            // 3010 与 1641: 成功, 需要重启
            if (process.ExitCode is not (0 or 3010 or 1641))
                throw new InvalidOperationException($"安装程序以退出码 {process.ExitCode} 结束。重新检查驱动, 版本没有变化时再装一次; 仍然失败就不要反复安装");
            return new DriverInstallOutcome(process.ExitCode, packageWantsReboot || process.ExitCode != 0);
        }
    }
}
