using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HHelper.Core;
using HHelper.Modes;

namespace HHelper.UI;

/// <summary>带深色外框的无边框对话框基类: Esc 取消, 按住空白处可拖动。</summary>
public abstract class DarkDialog : Window
{
    protected DarkDialog(double width)
    {
        Width = width;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                DialogResult = false;
        };
    }

    protected static T Res<T>(string key) => (T)Application.Current.FindResource(key);

    protected Border Frame(UIElement content)
    {
        var frame = new Border
        {
            Background = Res<Brush>("Bg"),
            CornerRadius = new CornerRadius(16),
            BorderBrush = Res<Brush>("Stroke"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(26, 20, 26, 20),
            Child = content,
        };
        frame.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is Border or TextBlock or Grid or StackPanel)
                DragMove();
        };
        return frame;
    }

    protected TextBlock TitleOf(string text) => new()
    {
        Text = text,
        FontSize = 18,
        FontWeight = FontWeights.Bold,
        Margin = new Thickness(0, 0, 0, 10),
    };

    protected TextBlock Note(string text) => new()
    {
        Text = text,
        Foreground = Res<Brush>("Muted"),
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
    };

    protected StackPanel Buttons(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(0, 0, buttons.Last() == button ? 0 : 10, 0);
            panel.Children.Add(button);
        }
        return panel;
    }

    protected Button MakeButton(string text, double width, bool isDefault = false, bool isCancel = false) => new()
    {
        Content = text,
        Width = width,
        IsDefault = isDefault,
        IsCancel = isCancel,
    };
}

/// <summary>操作确认对话框: 列出将要执行的动作与风险。ShowDialog 返回 true 表示继续执行。</summary>
public sealed class ConfirmWindow : DarkDialog
{
    public ConfirmWindow(string title, IReadOnlyList<string> steps, IReadOnlyList<string> warnings) : base(580)
    {
        var panel = new StackPanel();
        panel.Children.Add(TitleOf(title));
        panel.Children.Add(Heading("将执行以下动作"));
        foreach (var step in steps)
            panel.Children.Add(Bullet(step, Res<Brush>("Text")));
        if (warnings.Count > 0)
        {
            panel.Children.Add(Heading("注意"));
            foreach (var warning in warnings)
                panel.Children.Add(Bullet(warning, Res<Brush>("Warn")));
        }
        var cancel = MakeButton("取消", 96, isCancel: true);
        var ok = MakeButton("继续", 120, isDefault: true);
        ok.Click += (_, _) => DialogResult = true;
        panel.Children.Add(Buttons(cancel, ok));
        Content = Frame(panel);
    }

    private static TextBlock Heading(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        FontWeight = FontWeights.SemiBold,
        Foreground = Res<Brush>("Muted"),
        Margin = new Thickness(0, 8, 0, 4),
    };

    private static TextBlock Bullet(string text, Brush brush) => new()
    {
        Text = "•  " + text,
        Foreground = brush,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(4, 2, 0, 2),
    };
}

/// <summary>单个档位的高级设置。保存的是该档位的整组自定义值。</summary>
public sealed class CustomTierWindow : DarkDialog
{
    private sealed record Choice(string Label, object? Value);

    private const double SliderMaxWidth = 300;

    private readonly PerformanceTier _tier;
    private readonly TierProfile _defaults;
    private readonly Grid _grid = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly List<ComboBox> _combos = new();
    private readonly List<(Slider Slider, string Key)> _windowsSliders = new();
    private Slider _clockSlider = null!;
    private Slider? _powerSlider;

    public CustomTierWindow(PerformanceTier tier) : base(640)
    {
        _tier = tier;
        _defaults = PerformanceModes.Default(tier);
        Title = $"{_defaults.Name} 档位自定义";
        MaxHeight = SystemParameters.WorkArea.Height - 40;

        var current = App.Host!.Tiers.Resolve(tier);
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });

        AddHeading("固件与系统");
        AddCombo("固件性能模式", new[]
        {
            new Choice("HUNTER 模式", FirmwareMode.Hunter),
            new Choice("高能模式", FirmwareMode.High),
            new Choice("智能模式", FirmwareMode.Smart),
            new Choice("不改固件模式", FirmwareMode.None),
        }, current.Firmware);
        AddCombo("Windows 电源滑块", new[]
        {
            new Choice("最佳能效", PowerOverlay.BetterBattery),
            new Choice("平衡", PowerOverlay.Balanced),
            new Choice("最佳性能", PowerOverlay.BestPerformance),
            new Choice("不控制", null),
        }, current.Overlay);

        AddHeading("处理器电源设置");
        AddWindowsSlider("能效偏好 · 性能核", "Epp", current.Windows.EnergyPreference);
        AddWindowsSlider("能效偏好 · 能效核", "Epp1", current.Windows.EnergyPreferenceECore);
        AddWindowsSlider("最小处理器状态 %", "MinState", current.Windows.MinProcessorState);
        AddWindowsSlider("性能提升策略 %", "BoostPolicy", current.Windows.PerfBoostPolicy);
        var boostMode = PowerSettings.All.First(def => def.Key == "BoostMode");
        AddCombo("睿频模式", new[] { new Choice("不控制", null) }
            .Concat(Enumerable.Range(boostMode.Min, boostMode.Max - boostMode.Min + 1).Select(value => new Choice(boostMode.Describe(value), value))).ToArray(),
            current.Windows.PerfBoostMode);
        AddCombo("线程调度策略", new[]
        {
            new Choice("自动", 5),
            new Choice("首选高性能处理器", 2),
            new Choice("所有处理器", 0),
            new Choice("不控制", null),
        }, current.Windows.SchedPolicy);

        AddHeading("独显 (4060)");
        AddClockSlider(current.GpuClockMaxMhz);
        if (App.Host!.Monitor.Nvidia is { PowerLimitAdjustable: true })
            AddNamedSlider("功耗墙 W", 0, 115, current.GpuPowerLimitWatts ?? 0, "保持默认", v => $"{v} W", out _powerSlider);
        else
            AddNote("功耗墙: 本机显卡的功耗预算由整机电源管理分配, 驱动不接受客户端设置, 不可调");

        AddHeading("风扇");
        AddCombo("智能风扇曲线", new[] { new Choice("不控制", null) }
            .Concat(Enumerable.Range(0xA0, 0xE).Select(t => new Choice(FanTableLabel(t), t))).ToArray(), current.FanTable);

        var scroll = new ScrollViewer
        {
            Content = _grid,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = SystemParameters.WorkArea.Height - 260,
        };

        var panel = new StackPanel();
        panel.Children.Add(TitleOf($"{_defaults.Name} 档位"));
        panel.Children.Add(Note("能效偏好数值越大越省电(0 偏性能, 100 偏节能)。睿频模式选「禁用」可明显降低轻载功耗, 但性能会降到基频。" +
            "保存后这组值成为该档位的自定义配置; 点「恢复档位默认」并保存则撤销自定义。"));
        panel.Children.Add(scroll);

        var reset = MakeButton("恢复档位默认", 130);
        reset.Click += (_, _) => ResetToDefaults();
        var cancel = MakeButton("取消", 86, isCancel: true);
        var save = MakeButton("保存并应用", 130, isDefault: true);
        save.Click += (_, _) => Save();
        panel.Children.Add(Buttons(reset, cancel, save));
        Content = Frame(panel);
    }

    private void AddHeading(string text)
    {
        var row = NewRow();
        var block = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res<Brush>("Accent"),
            Margin = new Thickness(0, 14, 0, 4),
        };
        Grid.SetRow(block, row);
        Grid.SetColumnSpan(block, 3);
        _grid.Children.Add(block);
    }

    private int NewRow()
    {
        _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        return _grid.RowDefinitions.Count - 1;
    }

    private TextBlock Caption(string text, int row)
    {
        var caption = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 12, 6) };
        Grid.SetRow(caption, row);
        _grid.Children.Add(caption);
        return caption;
    }

    private void AddCombo(string label, Choice[] options, object? current)
    {
        var row = NewRow();
        Caption(label, row);
        var combo = new ComboBox { ItemsSource = options, DisplayMemberPath = nameof(Choice.Label) };
        Select(combo, current);
        Grid.SetRow(combo, row);
        Grid.SetColumn(combo, 1);
        Grid.SetColumnSpan(combo, 2);
        _grid.Children.Add(combo);
        _combos.Add(combo);
    }

    private (Slider Slider, TextBlock Value) AddSliderCore(int row, int min, int max, int value, Func<int, string> format)
    {
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Value = value,
            MaxWidth = SliderMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var text = new TextBlock
        {
            Text = format(value),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            FontFamily = Res<FontFamily>("MonoFont"),
        };
        slider.ValueChanged += (_, e) => text.Text = format((int)e.NewValue);
        Grid.SetRow(slider, row);
        Grid.SetColumn(slider, 1);
        Grid.SetRow(text, row);
        Grid.SetColumn(text, 2);
        _grid.Children.Add(slider);
        _grid.Children.Add(text);
        return (slider, text);
    }

    private void AddWindowsSlider(string label, string key, int? value)
    {
        var row = NewRow();
        Caption(label, row);
        var (slider, _) = AddSliderCore(row, 0, 100, value ?? 0, v => v.ToString());
        _windowsSliders.Add((slider, key));
    }

    private void AddNamedSlider(string label, int min, int max, int value, string zeroText, Func<int, string> format, out Slider slider)
    {
        var row = NewRow();
        Caption(label, row);
        (slider, _) = AddSliderCore(row, min, max, value, v => v <= min ? zeroText : format(v));
    }

    /// <summary>4060 频率上限, 方向与主面板的滑条一致: 最左端是最低可锁频率, 最右端是不锁定。</summary>
    private void AddClockSlider(int? mhz)
    {
        var row = NewRow();
        Caption("频率上限", row);
        (var slider, _) = AddSliderCore(row, 0, ClockScale.Maximum, ClockScale.ToPosition(mhz), v => ClockScale.ToMhz(v) is { } value ? $"≤ {value} MHz" : "不锁定");
        slider.IsDirectionReversed = true;
        _clockSlider = slider;
    }

    private void AddNote(string text)
    {
        var row = NewRow();
        var note = Note(text);
        Grid.SetRow(note, row);
        Grid.SetColumnSpan(note, 3);
        _grid.Children.Add(note);
    }

    // 下拉框的登记顺序与构造顺序一致
    private const int ComboFirmware = 0, ComboOverlay = 1, ComboBoostMode = 2, ComboSchedPolicy = 3, ComboFanTable = 4;

    private void ResetToDefaults()
    {
        Select(_combos[ComboFirmware], _defaults.Firmware);
        Select(_combos[ComboOverlay], _defaults.Overlay);
        Select(_combos[ComboBoostMode], _defaults.Windows.PerfBoostMode);
        Select(_combos[ComboSchedPolicy], _defaults.Windows.SchedPolicy);
        Select(_combos[ComboFanTable], _defaults.FanTable);
        var windows = PowerSettings.ToDictionary(_defaults.Windows);
        foreach (var (slider, key) in _windowsSliders)
            slider.Value = windows.GetValueOrDefault(key) ?? 0;
        _clockSlider.Value = ClockScale.ToPosition(_defaults.GpuClockMaxMhz);
        if (_powerSlider is not null)
            _powerSlider.Value = _defaults.GpuPowerLimitWatts ?? 0;
    }

    /// <summary>按值选中下拉项; 找不到时退到"不控制"项, 没有该项则退到最后一项。</summary>
    /// <summary>表号在荣耀电脑管家的“自定义风扇”五档里时, 把档位名一并标出来。</summary>
    private static string FanTableLabel(int table)
    {
        var level = Array.FindIndex(Enum.GetValues<FanLevel>(), fan => fan.Table() == table);
        return $"曲线表 0x{table:X2}" + (level >= 0 ? $" (自定义风扇{((FanLevel)level).Name()})" : string.Empty);
    }

    private static void Select(ComboBox combo, object? value)
    {
        var options = (Choice[])combo.ItemsSource;
        var index = Array.FindIndex(options, o => o.Value is null ? value is null : o.Value.Equals(value));
        if (index < 0)
            index = Array.FindIndex(options, o => o.Value is null);
        combo.SelectedIndex = index >= 0 ? index : options.Length - 1;
    }

    private void Save()
    {
        var values = _combos.Select(c => (c.SelectedItem as Choice)?.Value).ToList();
        var firmware = values[ComboFirmware] is null ? FirmwareMode.None : (FirmwareMode)values[ComboFirmware]!;
        var overlay = values[ComboOverlay];
        var windows = PowerSettings.ToDictionary(_defaults.Windows);
        foreach (var (slider, key) in _windowsSliders)
            windows[key] = (int)slider.Value;
        windows["BoostMode"] = values[ComboBoostMode] is null ? null : (int)values[ComboBoostMode]!;
        windows["SchedPolicy"] = values[ComboSchedPolicy] is null ? null : (int)values[ComboSchedPolicy]!;

        var fanTable = values[ComboFanTable];
        var overrides = new TierOverrides
        {
            Firmware = firmware,
            ManageOverlay = overlay is not null,
            Overlay = overlay is null ? default : (PowerOverlay)overlay!,
            Windows = windows,
            GpuClockMaxMhz = ClockScale.ToMhz((int)_clockSlider.Value),
            GpuPowerLimitWatts = _powerSlider is null || _powerSlider.Value <= 0 ? null : (int)_powerSlider.Value,
            FanTable = fanTable is null ? null : (byte)(int)fanTable!,
        };

        Saved = App.Host!.Settings.Update(settings =>
        {
            if (_defaults.Matches(overrides))
                settings.TierOverrides.Remove(_tier);
            else
                settings.TierOverrides[_tier] = overrides;
        });
        DialogResult = true;
    }

    /// <summary>保存的结果; 对话框没有被确认时为 null。</summary>
    public OpResult? Saved { get; private set; }
}
