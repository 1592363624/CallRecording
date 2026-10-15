using System.Windows;
using System.Windows.Media;

namespace CallRecording.Helpers;

/// <summary>
/// 原生控件的辅助附加属性：替代 MaterialDesign 的 HintAssist / LabelAssist。
/// 全部为纯 WPF 依赖属性，不引入任何第三方程序集。
/// </summary>
public static class FieldAssist
{
    /// <summary>输入框为空时显示的占位文字（WPF 的 TextBox 原生没有 Placeholder）。</summary>
    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.RegisterAttached(
            "Placeholder", typeof(string), typeof(FieldAssist),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.Inherits));

    public static void SetPlaceholder(DependencyObject element, string value) =>
        element.SetValue(PlaceholderProperty, value);

    public static string GetPlaceholder(DependencyObject element) =>
        (string)element.GetValue(PlaceholderProperty);

    /// <summary>
    /// 按钮内容前的图标几何（见 Themes/Icons.xaml）。为 null 时模板里整块折叠，
    /// 这样纯文字按钮不会被挤出一个空位，省掉每个按钮手写 StackPanel。
    /// </summary>
    public static readonly DependencyProperty LeadingIconProperty =
        DependencyProperty.RegisterAttached(
            "LeadingIcon", typeof(Geometry), typeof(FieldAssist),
            new PropertyMetadata(null));

    public static void SetLeadingIcon(DependencyObject element, Geometry? value) =>
        element.SetValue(LeadingIconProperty, value);

    public static Geometry? GetLeadingIcon(DependencyObject element) =>
        (Geometry?)element.GetValue(LeadingIconProperty);
}
