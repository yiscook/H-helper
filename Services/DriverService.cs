using HHelper.Core;

namespace HHelper.Services;

/// <summary>本机每一项驱动的状态与机型信息。机型信息里带设备序列号, 不要写进对外的东西。</summary>
public sealed record LocalDrivers(IReadOnlyList<DriverState> States, MachineInfo Machine);

/// <summary>一次检查: 更新服务器的答复与检查时本机的状态。</summary>
public sealed record DriverCheck(DriverCheckResult Result, LocalDrivers Local);

/// <summary>驱动更新: 读本机状态、查更新服务器、取包、安装。</summary>
public sealed class DriverService(Action<OpEvent> raise)
{
    /// <summary>这次运行里装过要重启才生效的驱动。</summary>
    public bool RebootPending { get; private set; }

    /// <summary>
    /// 把本机状态与检查结果整理成驱动更新页要显示的内容: 每一项的状态、可更新的数量、底部的一句提示。
    /// 没有检查结果时每一项都是“未检查”。
    /// </summary>
    public DriverPage Describe(IReadOnlyList<DriverState> states, DriverCheckResult? result)
    {
        var updates = result?.Updates.ToDictionary(update => update.State.Entry.Id) ?? new Dictionary<int, DriverUpdate>();
        var unreadable = result?.Unreadable.Select(state => state.Entry.Id).ToHashSet() ?? new HashSet<int>();
        var items = states.Select(state =>
        {
            updates.TryGetValue(state.Entry.Id, out var update);
            var status = update is not null
                ? state.Entry.Kind == DriverKind.Firmware ? DriverItemStatus.FirmwareUpdate : DriverItemStatus.UpdateAvailable
                : result is null ? DriverItemStatus.Unchecked
                : unreadable.Contains(state.Entry.Id) ? DriverItemStatus.Unreadable
                // 固件的版本读不到, 也没有可以显示的版本时, 没有依据说它是“已更新”
                : state.Entry.Kind == DriverKind.Firmware && state.DisplayVersion.Length == 0 ? DriverItemStatus.VersionUnknown
                : DriverItemStatus.UpToDate;
            return new DriverItem(state, status, update);
        }).ToList();
        // 要重启的提示排在前面: 它比没比较的那些项要紧
        DriverNotice? notice = RebootPending
            ? new DriverNotice(DriverHintKind.Warning, "有驱动要重启后生效")
            : result is { Unreadable.Count: > 0 }
                ? new DriverNotice(DriverHintKind.Info, "未比较(服务器有包): " + string.Join("、", result.Unreadable.Select(state => state.Entry.Label)))
                : null;
        return new DriverPage(items, result?.Updates.Count ?? 0, result is not null, notice);
    }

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
        return await CheckAsync(local, token).ConfigureAwait(false);
    }

    /// <summary>同上, 本机状态已经读过时用这个, 不读第二遍。</summary>
    public async Task<DriverCheck> CheckAsync(LocalDrivers local, CancellationToken token = default)
        => new DriverCheck(await DriverUpdateCheck.RunAsync(local.States, local.Machine, token).ConfigureAwait(false), local);

    /// <summary>发给更新服务器的请求, 设备标识换成省略号; 用来看报了哪些项。</summary>
    public string RequestText(LocalDrivers local)
    {
        // 设备标识不写进输出
        var request = DriverUpdateCheck.BuildRequest(local.States, local.Machine);
        if (local.Machine.SerialNumber is { } serial)
            request = request.Replace(serial, "…").Replace(local.Machine.Udid, "…");
        return request;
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
            RebootPending |= outcome.RebootRequired;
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

/// <summary>驱动更新页上一项的状态。</summary>
public enum DriverItemStatus
{
    /// <summary>还没有检查过更新。</summary>
    Unchecked,
    /// <summary>有新版本的驱动, 可以在这里安装。</summary>
    UpdateAvailable,
    /// <summary>有新版本的固件: 安装包怎么安装没有确认过, 只提示。</summary>
    FirmwareUpdate,
    /// <summary>服务器有包, 本机读不到这一项的当前版本, 没法比较。</summary>
    Unreadable,
    /// <summary>固件的版本读不到, 也没有可以显示的版本: 本机没有它的版本记录。</summary>
    VersionUnknown,
    /// <summary>没有新版本。</summary>
    UpToDate,
}

/// <summary>驱动更新页底部一句提示的级别。</summary>
public enum DriverHintKind
{
    Info,
    Warning,
    Danger,
}

/// <summary>驱动更新页底部的一句提示。</summary>
public sealed record DriverNotice(DriverHintKind Kind, string Text);

/// <summary>驱动更新页上的一项。</summary>
public sealed record DriverItem(DriverState State, DriverItemStatus Status, DriverUpdate? Update = null)
{
    /// <summary>给版本一栏前一半的文字: 有更新时取 Version (空时写“未安装”); 否则取 DisplayVersion; 两者都没有时, 固件类写“读不到”, 其余写“—”。</summary>
    public string LocalText => Update is not null
        ? State.Version.Length > 0 ? State.Version : "未安装"
        : State.DisplayVersion.Length > 0 ? State.DisplayVersion
        : State.Entry.Kind == DriverKind.Firmware ? "读不到" : "—";

    /// <summary>版本一栏的后一半: 服务器给的新版本, 显示成“本机版本 → 新版本”; 没有更新时为 null。</summary>
    public string? OfferText => Update?.Offer.Version;

    /// <summary>状态一栏的文字。可以安装时为 null, 界面在这里放「更新」按钮。</summary>
    public string? StatusText => Status switch
    {
        DriverItemStatus.FirmwareUpdate => "固件, 需用官方工具",
        DriverItemStatus.Unchecked => "未检查",
        DriverItemStatus.Unreadable => "未比较",
        DriverItemStatus.VersionUnknown => "读不到",
        DriverItemStatus.UpToDate => "已更新",
        _ => null,
    };

    /// <summary>状态文字的补充说明, 鼠标悬停时显示; 没有时为 null。</summary>
    public string? StatusTip => Status switch
    {
        DriverItemStatus.Unreadable => "本机读不到这一项的当前版本, 没法判断有没有新版本",
        DriverItemStatus.VersionUnknown => "本机没有这项固件的版本记录, 读不到; 荣耀电脑管家也读不到",
        DriverItemStatus.UpToDate when State.DisplayVersionNote is { } note => $"显示的 {State.DisplayVersion} 是{note}, 不是固件包的版本号",
        _ => null,
    };
}

/// <summary>驱动更新页要显示的内容, 由 DriverService.Describe 给出。</summary>
public sealed record DriverPage(IReadOnlyList<DriverItem> Items, int UpdateCount, bool Checked, DriverNotice? Notice)
{
    /// <summary>标题行的汇总; 没有检查过更新时为 null, 界面保留原来写的那一句。</summary>
    public string? Summary => Checked ? $"共 {Items.Count} 项, {(UpdateCount > 0 ? $"{UpdateCount} 项可更新" : "没有可更新的")}" : null;

    /// <summary>标题栏徽标的文字, 例如“2 项驱动可更新”; 没有可更新项时为 null, 界面不显示徽标。</summary>
    public string? BadgeText => UpdateCount > 0 ? $"{UpdateCount} 项驱动可更新" : null;
}
