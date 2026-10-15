using System.Windows;
using System.Windows.Media;

namespace CallRecording.Controls;

/// <summary>
/// 矢量图标宿主。用它替代 MaterialDesign 的 PackIcon：
/// 继承自 Control 是为了拿到 <see cref="Control.Foreground"/> —— 该属性在 WPF 中是
/// 可继承的，所以图标放进任何按钮/列表项里都会自动跟随文字颜色，不需要逐个绑定。
/// </summary>
public class Icon : System.Windows.Controls.Control
{
    static Icon()
    {
        DefaultStyleKeyProperty.OverrideMetadata(
            typeof(Icon), new FrameworkPropertyMetadata(typeof(Icon)));
    }

    /// <summary>24x24 视图空间内的 Geometry，见 Themes/Icons.xaml。</summary>
    public static readonly DependencyProperty DataProperty =
        DependencyProperty.Register(
            nameof(Data), typeof(Geometry), typeof(Icon),
            new PropertyMetadata(null));

    public Geometry? Data
    {
        get => (Geometry?)GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    /// <summary>true 时按前景色填充（实心图标，如播放三角），false 时按 1.6 描边（线性图标）。</summary>
    public static readonly DependencyProperty FilledProperty =
        DependencyProperty.Register(
            nameof(Filled), typeof(bool), typeof(Icon),
            new PropertyMetadata(false));

    public bool Filled
    {
        get => (bool)GetValue(FilledProperty);
        set => SetValue(FilledProperty, value);
    }
}
