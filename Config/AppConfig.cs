using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using HHelper.Modes;

namespace HHelper.Config;

/// <summary>外观的三种取值: 跟随系统、固定浅色、固定深色。</summary>
public enum ThemeChoice
{
    System,
    Light,
    Dark,
}

/// <summary>应用配置, 保存在 %LocalAppData%\H-Helper\config.json。</summary>
public sealed class AppConfig
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>为 false 时不落盘, 供只读的流程演练使用。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Persist { get; set; } = true;

    public PerformanceTier? LastTier { get; set; }

    /// <summary>手动选择的风扇档位, null 表示不手动指定。只在固件处于 HUNTER 模式时下发, 见 ModeController。</summary>
    public FanLevel? CustomFan { get; set; }

    public Dictionary<PerformanceTier, TierOverrides> TierOverrides { get; set; } = new();

    /// <summary>启动时恢复上次使用的档位。</summary>
    public bool RestoreTierOnStart { get; set; }

    public bool StartMinimized { get; set; } = true;

    /// <summary>关闭窗口时收到托盘而不是退出。</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>切换显卡模式前弹出确认。</summary>
    public bool ConfirmGpuSwitch { get; set; } = true;

    /// <summary>
    /// 电池供电时把内屏降到这个刷新率(0 表示不管理), 接回适配器后恢复为降之前的值。
    /// 锁屏或安全桌面期间无法切换显示模式, 这段时间内的切换请求会失败并记进日志, 不会在解锁后补做。
    /// </summary>
    public uint BatteryRefreshRate { get; set; }

    /// <summary>面板启动后向荣耀的更新服务器查一次驱动更新。请求里带设备序列号, 关掉后只在点“检查更新”时才查。</summary>
    public bool CheckDriversOnStart { get; set; } = true;

    /// <summary>接适配器时自动切换到这个档位; null 表示不自动切换。</summary>
    public PerformanceTier? AcTier { get; set; }

    /// <summary>用电池供电时自动切换到这个档位; null 表示不自动切换。HUNTER 模式在电池供电下进不去, 所以电池侧不提供 Turbo 档。</summary>
    public PerformanceTier? BatteryTier { get; set; }

    /// <summary>外观: 跟随系统、固定浅色或固定深色。</summary>
    public ThemeChoice Theme { get; set; } = ThemeChoice.System;

    /// <summary>重点色预设的下标; 0 到 4 是预设, 其它值表示用 <see cref="AccentCustom"/>。</summary>
    public int AccentPreset { get; set; }

    /// <summary>自定义重点色, #RRGGBB 或 #AARRGGBB; 认不出来时退回第一个预设。</summary>
    public string AccentCustom { get; set; } = "#1F6FEB";

    /// <summary>加载配置时遇到的问题(文件被别的程序占用、目录建不了); 没有时为 null。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LoadNote { get; private set; }

    /// <summary>最近一次保存失败的原因; 没有时为 null。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SaveError { get; private set; }

    private static readonly object SaveGate = new();

    private static string? _folder;

    public static string Folder
    {
        get
        {
            if (_folder is null)
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "H-Helper");
                System.IO.Directory.CreateDirectory(dir);
                _folder = dir;
            }
            return _folder;
        }
    }

    public static string FilePath => Path.Combine(Folder, "config.json");

    public static AppConfig Load()
    {
        string path;
        try
        {
            path = FilePath;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new AppConfig { LoadNote = $"配置目录建不了 ({e.Message}), 本次运行使用默认设置, 改动不会被保存" };
        }
        if (!File.Exists(path))
            return new AppConfig();
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 读不了就不动原文件: 本次运行用默认设置, 保存时会再报一次原因
            return new AppConfig { LoadNote = $"配置文件被别的程序占用, 读不出来 ({e.Message}), 本次运行使用默认设置" };
        }
        try
        {
            var config = JsonSerializer.Deserialize<AppConfig>(text, Json) ?? new AppConfig();
            // 枚举可以按数字写入, 手改配置文件时会出现定义以外的值; 档位留着的话查不到对应的档, 主窗口建不起来
            config.CustomFan = Defined(config.CustomFan);
            config.LastTier = Defined(config.LastTier);
            config.AcTier = Defined(config.AcTier);
            config.BatteryTier = Defined(config.BatteryTier);
            config.Theme = Defined<ThemeChoice>(config.Theme) ?? ThemeChoice.System;
            config.AccentCustom ??= "#1F6FEB";
            config.TierOverrides ??= new();
            // 整组自定义是整组生效的, 其中的固件模式或电源滑块不认识时没法只丢掉一项
            foreach (var tier in config.TierOverrides
                .Where(pair => !Enum.IsDefined(pair.Key) || pair.Value is null || !Enum.IsDefined(pair.Value.Firmware) || !Enum.IsDefined(pair.Value.Overlay))
                .Select(pair => pair.Key).ToArray())
                config.TierOverrides.Remove(tier);
            return config;
        }
        catch (JsonException)
        {
            var backup = path + ".corrupt";
            try
            {
                File.Copy(path, backup, true);
            }
            catch (IOException)
            {
            }
            return new AppConfig();
        }
    }

    private static T? Defined<T>(T? value) where T : struct, Enum
        => value is { } defined && Enum.IsDefined(defined) ? value : null;

    /// <summary>
    /// 先写临时文件再替换, 避免写入中途退出留下半截配置。
    /// 写不进去时不抛异常, 返回 false, 原因在 <see cref="SaveError"/>; 调用方据此提示, 已下发的设置不算失败。
    /// </summary>
    public bool Save()
    {
        if (!Persist)
            return true;
        lock (SaveGate)
        {
            var path = FilePath;
            var temp = path + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
                if (File.Exists(path))
                    File.Replace(temp, path, null);
                else
                    File.Move(temp, path);
                SaveError = null;
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SaveError = e.Message;
                try
                {
                    File.Delete(temp);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                }
                return false;
            }
        }
    }
}
