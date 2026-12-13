using HHelper.Config;
using HHelper.Core;

namespace HHelper.Services;

/// <summary>设置: 配置文件与开机自启。后端里只有这里保存配置。</summary>
public sealed class SettingsService(AppConfig config)
{
    /// <summary>改一项或几项设置并保存; 写不进去时返回原因, 已经下发的设置不受影响。</summary>
    public OpResult Update(Action<AppConfig> change)
    {
        change(config);
        return config.Save()
            ? OpResult.Of(Outcome.Done, "设置已保存")
            : OpResult.Of(Outcome.Failed, $"设置没有保存到配置文件: {config.SaveError}");
    }

    /// <summary>保存已经改过的配置; 对话框直接改了配置对象之后用。</summary>
    public OpResult Save() => Update(_ => { });

    /// <summary>开机自启写的是当前用户的启动项。</summary>
    public bool AutoStart => Startup.IsEnabled();

    public OpResult SetAutoStart(bool enabled)
        => Startup.SetEnabled(enabled, out var error)
            ? OpResult.Of(Outcome.Done, enabled ? "已设置开机自启" : "已取消开机自启")
            : OpResult.Of(Outcome.Failed, $"设置开机自启失败: {error}");

    /// <summary>电池供电时把内屏降到可选的最低刷新率, 接回适配器后恢复; refreshRates 为空时用 60。关闭时不管理刷新率。</summary>
    public OpResult SetBatteryRefresh(bool enabled, IReadOnlyList<uint> refreshRates)
        => Update(settings => settings.BatteryRefreshRate = enabled ? (refreshRates.Count > 0 ? refreshRates.Min() : 60u) : 0u);
}
