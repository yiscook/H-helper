using System.IO;
using HHelper.Core;
using HHelper.Services;

namespace HHelper;

/// <summary>
/// 命令行的驱动管理, 结果写入文本文件:
///   --driver-check [输出文件] [--offline]     读出本机各项的状态并询问更新服务器, 不下载不安装; 带 --offline 时只读本机状态
///   --driver-fetch 编号 [输出文件]            下载并校验服务器给这一项的包, 不安装
///   --driver-install 编号 [输出文件]          下载、校验并安装; 带 --dry 时只演练安装这一步
/// </summary>
public static class DriverCommand
{
    /// <summary>返回 false 表示没有完成, 原因在输出文件里。</summary>
    public static bool Run(string[] args, HHelperHost host)
    {
        var check = args.Contains("--driver-check");
        var install = args.Contains("--driver-install");
        var name = install ? "--driver-install" : args.Contains("--driver-fetch") ? "--driver-fetch" : "--driver-check";
        var index = Array.IndexOf(args, name);
        var values = args.Skip(index + 1).TakeWhile(arg => !arg.StartsWith("--")).ToArray();
        var first = install || name == "--driver-fetch" ? 1 : 0;
        var output = values.Length > first ? values[first] : Path.Combine(AppContext.BaseDirectory, name.TrimStart('-') + ".txt");
        var lines = new List<string>();
        var succeeded = true;
        host.Events += message =>
        {
            if (message.Record is { } step)
                lines.Add("  " + CommandReport.StepLine(step));
        };

        try
        {
            var local = host.Drivers.ReadLocalAsync().GetAwaiter().GetResult();
            var machine = local.Machine;
            lines.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {name}{(ActionGate.DryRun ? "  演练模式" : string.Empty)}");
            lines.Add($"  机型 {machine.Product} (清单 {DriverCatalog.Model})   SKU {machine.Sku}   序列号 {(machine.SerialNumber is null ? "读不到" : "已读到")}");
            var states = local.States;
            if (name == "--driver-check")
            {
                lines.Add($"  本机状态 {states.Count} 项:");
                foreach (var state in states)
                    lines.Add($"    {state.Entry.Id,-3} {state.Entry.Package,-20} {(state.Version.Length > 0 ? state.Version : "(读不到)")}");
                if (args.Contains("--offline"))
                    return Save();
            }

            var result = host.Drivers.CheckAsync(local).GetAwaiter().GetResult();
            if (name == "--driver-check")
            {
                lines.Add($"  请求 ({states.Count} 项合成一条): {host.Drivers.RequestText(local)}");
                lines.Add($"  服务器回 {result.Result.Offered.Count} 项, 可更新 {result.Result.Updates.Count} 项");
                foreach (var update in result.Result.Updates)
                    lines.Add($"    可更新: {update.Offer.Id,-3} {update.State.Entry.Package,-20} {(update.State.Version.Length > 0 ? update.State.Version : "(未安装)")} → {update.Offer.Version}   版本 ID {update.Offer.VersionId}   {update.Offer.BaseUri}update.zip");
                foreach (var state in result.Result.Unreadable)
                    lines.Add($"    {state.Entry.Id,-3} {state.Entry.Package,-20} 服务器有包, 本机读不到它的版本, 没有比较");
                foreach (var offer in result.Result.Offered)
                    lines.Add($"    服务器有包: {offer.Id,-3} {offer.Version,-18} 版本 ID {offer.VersionId}");
                return Save();
            }

            var id = int.TryParse(values.FirstOrDefault(), out var number) ? number : throw new ArgumentException($"要在 {name} 后面写驱动的编号, 如 {name} 16");
            var chosen = new DriverUpdate(states.First(state => state.Entry.Id == id),
                result.Result.Offered.FirstOrDefault(item => item.Id == id) ?? throw new InvalidOperationException($"服务器没有给 {id} 号驱动的包。用 --driver-check 查看服务器给了哪些项"));
            lines.Add($"  {chosen.State.Entry.Package} {chosen.Offer.Version}  版本 ID {chosen.Offer.VersionId}");
            lines.Add("  正在下载并校验…");
            Save();
            var package = host.Drivers.FetchAsync(chosen).GetAwaiter().GetResult();
            var signature = Authenticode.Verify(package.Installer);
            lines.Add($"  包: {package.Size:N0} 字节, 安装程序 {Path.GetFileName(package.Installer)}, 清单里的大小与 SHA-256 一致");
            lines.Add($"  签名: {(signature.Valid ? "有效" : "无效")}, 组织 {signature.Organization}, 公用名 {signature.CommonName}{(package.NeedReboot ? ", 装完需要重启" : string.Empty)}");
            if (!install)
                return Save();

            var installed = host.Drivers.InstallAsync(chosen, package).GetAwaiter().GetResult();
            if (!installed.Step.Ok)
            {
                succeeded = false;
                return Save();
            }
            if (installed.Step.State == StepState.DryRun)
            {
                lines.Add("  演练: 安装程序没有运行, 本机的驱动没有变化");
                return Save();
            }
            if (installed.Outcome is null)
            {
                succeeded = false;
                return Save();
            }
            var current = host.Drivers.ReadLocalAsync().GetAwaiter().GetResult().States.First(state => state.Entry.Id == id).Version;
            lines.Add(current == chosen.Offer.Version
                ? $"  本机版本已是 {current}{(installed.Outcome.RebootRequired ? ", 重启后生效" : string.Empty)}"
                : $"  本机版本仍是 {(current.Length > 0 ? current : "读不到")}: 需要重启后才生效, 或者安装没有改动它");
            return Save();
        }
        catch (Exception e)
        {
            lines.Add("  失败: " + e.Message);
            succeeded = false;
            return Save();
        }

        bool Save()
        {
            CommandReport.Write(output, lines);
            return succeeded;
        }
    }
}
