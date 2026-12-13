using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace HHelper.Core;

/// <summary>安装程序跑完后的结果。AlreadyCurrent: 本机已是包里的版本, 安装程序没有报成功。</summary>
public sealed record DriverInstallOutcome(int ExitCode, bool RebootRequired, bool AlreadyCurrent = false);

public static class DriverInstaller
{
    /// <summary>安装程序允许运行的时间, 与荣耀电脑管家相同。</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(20);

    /// <summary>仍在运行的安装程序, 按驱动编号记。超时的安装程序不会被结束, 同一项在它结束之前不能再启动一个。</summary>
    private static readonly ConcurrentDictionary<int, Process> Running = new();

    /// <summary>
    /// 运行包里的安装程序, 不带参数, 以管理员身份; 经演练闸门, 演练模式下不运行。
    /// 固件的更新包没有见过实物, 安装方式没有确认过, 不在这里装。
    /// </summary>
    public static async Task<(ActionStep Step, DriverInstallOutcome? Outcome)> RunAsync(DriverUpdate update, DriverPackage package, CancellationToken token = default)
    {
        if (update.State.Entry.Kind == DriverKind.Firmware)
            throw new NotSupportedException($"{update.State.Entry.Label}是固件, 它的更新包怎么安装没有确认过; 这类更新请用荣耀官方工具安装");
        if (Running.TryGetValue(update.Offer.Id, out var running))
        {
            if (!running.HasExited)
                throw new InvalidOperationException($"{update.State.Entry.Label}的上一次安装还在运行, 等它结束后再试");
            Running.TryRemove(update.Offer.Id, out _);
            running.Dispose();
        }
        DriverInstallOutcome? outcome = null;
        var step = await ActionGate.RunAsync($"安装驱动 {update.State.Entry.Label} {update.Offer.Version}", "演练: 不运行安装程序", async () =>
        {
            outcome = await InstallAsync(update, package, token).ConfigureAwait(false);
            return outcome.AlreadyCurrent ? $"本机已是这一版本 (安装程序退出码 {outcome.ExitCode})"
                : outcome.RebootRequired ? "安装程序要求重启后生效" : "安装程序正常结束";
        }).ConfigureAwait(false);
        return (step, outcome);
    }

    private static async Task<DriverInstallOutcome> InstallAsync(DriverUpdate update, DriverPackage package, CancellationToken token)
    {
        var id = update.Offer.Id;
        var installer = package.Installer;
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
        Running[id] = process;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Timeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (!token.IsCancellationRequested)
            {
                // 不结束它: 装驱动的中途被打断比等它跑完更糟。它记在运行中的清单里, 结束之前这一项不能再装
                throw new InvalidOperationException($"安装程序运行超过 {(int)Timeout.TotalMinutes} 分钟还没有结束, 它仍在运行。等它结束后重新检查驱动", e);
            }
            // 3010 与 1641: 成功, 需要重启
            var failed = process.ExitCode is not (0 or 3010 or 1641);
            // 本机已是包里的版本时, 安装脚本里的工具没有设备可更新, 返回非零, 脚本照样把它当失败上报。
            // 这时不按失败算: 本机确实已是这一版本, 退出码留在结果里
            var alreadyCurrent = failed && update.State.Version == update.Offer.Version;
            if (failed && !alreadyCurrent)
                throw new InvalidOperationException($"安装程序以退出码 {process.ExitCode} 结束。重新检查驱动, 版本没有变化时再装一次; 仍然失败就不要反复安装");
            return new DriverInstallOutcome(process.ExitCode, package.NeedReboot || (!alreadyCurrent && process.ExitCode != 0), alreadyCurrent);
        }
        finally
        {
            // 进程结束了才放手; 超时留下的那一个留给下一次安装收拾
            if (process.HasExited && Running.TryRemove(new KeyValuePair<int, Process>(id, process)))
                process.Dispose();
        }
    }
}
