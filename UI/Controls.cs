using System.Windows;
using System.Windows.Controls.Primitives;

namespace HHelper.UI;

/// <summary>带一行副标题的档位卡。副标题由 <see cref="Description"/> 给出, 模板按选中状态决定它的颜色。</summary>
public class TierCard : ToggleButton
{
    static TierCard() => DefaultStyleKeyProperty.OverrideMetadata(typeof(TierCard), new FrameworkPropertyMetadata(typeof(TierCard)));

    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.Register(nameof(Description), typeof(string), typeof(TierCard), new PropertyMetadata(string.Empty));

    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }
}

/// <summary>显卡模式的一行: 左边是模式名, 右边是一句说明。</summary>
public class ModeRow : ToggleButton
{
    static ModeRow() => DefaultStyleKeyProperty.OverrideMetadata(typeof(ModeRow), new FrameworkPropertyMetadata(typeof(ModeRow)));

    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.Register(nameof(Description), typeof(string), typeof(ModeRow), new PropertyMetadata(string.Empty));

    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }
}
