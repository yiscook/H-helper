using System.IO;
using System.Windows;
using System.Windows.Media;
using HHelper.Config;

namespace HHelper.UI;

/// <summary>
/// 调色板与重点色的切换。控件样式全部用 DynamicResource 引用颜色键, 换主题时只替换调色板字典与三个重点色键。
/// </summary>
public static class ThemeManager
{
    /// <summary>重点色预设的名字, 下标与 <see cref="AppConfig.AccentPreset"/> 对应。</summary>
    public static readonly string[] PresetNames = ["蓝", "青", "绿", "红", "紫"];

    /// <summary>预设色: 深色主题用的一档。</summary>
    public static readonly Color[] PresetDark =
    [
        Color.FromRgb(0x4C, 0x9A, 0xFF),
        Color.FromRgb(0x2C, 0xC8, 0xC0),
        Color.FromRgb(0x56, 0xC2, 0x71),
        Color.FromRgb(0xE0, 0x56, 0x7F),
        Color.FromRgb(0xA7, 0x8B, 0xFA),
    ];

    /// <summary>预设色: 浅色主题用的一档。</summary>
    public static readonly Color[] PresetLight =
    [
        Color.FromRgb(0x1F, 0x6F, 0xEB),
        Color.FromRgb(0x0B, 0x8A, 0x84),
        Color.FromRgb(0x1F, 0x8A, 0x45),
        Color.FromRgb(0xC8, 0x32, 0x6A),
        Color.FromRgb(0x6D, 0x4B, 0xD8),
    ];

    /// <summary>当前生效的是不是深色。</summary>
    public static bool IsDark { get; private set; }

    /// <summary>当前生效的重点色。</summary>
    public static Color Accent { get; private set; }

    /// <summary>按配置换上对应的调色板与重点色。可在界面线程上重复调用。</summary>
    public static void Apply(AppConfig config)
    {
        var dark = config.Theme switch
        {
            ThemeChoice.Light => false,
            ThemeChoice.Dark => true,
            _ => !SystemUsesLight(),
        };
        IsDark = dark;

        var resources = Application.Current.Resources;
        var palette = new ResourceDictionary { Source = new Uri($"UI/Palette.{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative) };
        var merged = resources.MergedDictionaries;
        // 调色板字典固定排在样式字典之后: 样式字典里没有同名键, 顺序只影响查找耗时
        if (merged.Count > 0 && merged[^1].Source?.OriginalString.Contains("Palette.", StringComparison.Ordinal) == true)
            merged[^1] = palette;
        else
            merged.Add(palette);

        Accent = ResolveAccent(config, dark);
        resources["Accent"] = Frozen(Accent);
        resources["AccentFg"] = Frozen(ForegroundFor(Accent));
        resources["AccentSoft"] = Frozen(Color.FromArgb(0x24, Accent.R, Accent.G, Accent.B));
    }

    /// <summary>这个配置在指定主题下用的重点色: 预设之外的值按自定义颜色算。</summary>
    public static Color ResolveAccent(AppConfig config, bool dark)
    {
        if (config.AccentPreset >= 0 && config.AccentPreset < PresetDark.Length)
            return dark ? PresetDark[config.AccentPreset] : PresetLight[config.AccentPreset];
        return ParseColor(config.AccentCustom) ?? (dark ? PresetDark[0] : PresetLight[0]);
    }

    /// <summary>填充色上的文字取黑或白, 取对比度高的那个。</summary>
    public static Color ForegroundFor(Color accent)
        => Luminance(accent) > 0.19 ? Color.FromRgb(0x10, 0x11, 0x14) : Colors.White;

    /// <summary>解析 #RRGGBB 或 #AARRGGBB; 认不出来时返回 null。</summary>
    public static Color? ParseColor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var value = text.Trim();
        if (value.Length is not (7 or 9) || value[0] != '#')
            return null;
        return value[1..].All(Uri.IsHexDigit) && ColorConverter.ConvertFromString(value) is Color color ? color : null;
    }

    /// <summary>系统当前是不是让应用用浅色。</summary>
    public static bool SystemUsesLight()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // 读不到这个值时按浅色处理, 与 Windows 的默认一致
            return key?.GetValue("AppsUseLightTheme") is not int flag || flag != 0;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var x = value / 255.0;
            return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }
}
