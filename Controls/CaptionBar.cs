using System.Windows;
using System.Windows.Controls;

namespace CallRecording.Controls;

/// <summary>
/// 自绘标题栏。窗口用了 WindowChrome 把客户区铺满整窗，系统标题栏不再存在，
/// 所以标题文字与最小化 / 最大化 / 关闭按钮要自己画。
/// <see cref="Content"/> 是标题栏左侧的插槽（页面标题、录制状态胶囊等），留空则只显示窗口标题。
///
/// 三个窗口按钮是在 OnApplyTemplate 里直接挂 Click 处理的，没有用
/// SystemCommands.MinimizeWindowCommand 那套命令：实测
/// SystemCommands.CloseWindowCommand.CanExecute(null, window) 对一个
/// ResizeMode=CanResize、WindowStyle=SingleBorderWindow 的正常窗口也返回 False，
/// ButtonBase 于是把三个按钮全部置为禁用态，点了完全没反应。
/// 直接调 Window 的 API 没有这层命令路由，行为是确定的。
/// </summary>
public class CaptionBar : ContentControl
{
    private Button? _minimize;
    private Button? _maximize;
    private Button? _close;

    static CaptionBar()
    {
        DefaultStyleKeyProperty.OverrideMetadata(
            typeof(CaptionBar), new FrameworkPropertyMetadata(typeof(CaptionBar)));
    }

    /// <summary>是否显示最大化按钮。小型工具窗口（音频预览）关掉它更合理。</summary>
    public static readonly DependencyProperty ShowMaximizeProperty =
        DependencyProperty.Register(
            nameof(ShowMaximize), typeof(bool), typeof(CaptionBar), new PropertyMetadata(true));

    public bool ShowMaximize
    {
        get => (bool)GetValue(ShowMaximizeProperty);
        set => SetValue(ShowMaximizeProperty, value);
    }

    /// <summary>是否在左侧插槽前显示窗口 Title。</summary>
    public static readonly DependencyProperty ShowTitleProperty =
        DependencyProperty.Register(
            nameof(ShowTitle), typeof(bool), typeof(CaptionBar), new PropertyMetadata(true));

    public bool ShowTitle
    {
        get => (bool)GetValue(ShowTitleProperty);
        set => SetValue(ShowTitleProperty, value);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        Detach();

        _minimize = GetTemplateChild("PART_MinimizeButton") as Button;
        _maximize = GetTemplateChild("PART_MaximizeButton") as Button;
        _close = GetTemplateChild("PART_CloseButton") as Button;

        if (_minimize is not null) _minimize.Click += OnMinimizeClick;
        if (_maximize is not null) _maximize.Click += OnMaximizeClick;
        if (_close is not null) _close.Click += OnCloseClick;
    }

    private void Detach()
    {
        if (_minimize is not null) _minimize.Click -= OnMinimizeClick;
        if (_maximize is not null) _maximize.Click -= OnMaximizeClick;
        if (_close is not null) _close.Click -= OnCloseClick;
    }

    /// <summary>
    /// 用 Window.GetWindow 而不是 TemplateBinding/AncestorType 绑定，
    /// 因为标题栏可能被放在任何层级的内容里（主窗口、独立窗口、以后可能的对话框）。
    /// </summary>
    private Window? Host => Window.GetWindow(this);

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        var window = Host;
        if (window is null) return;
        window.WindowState = WindowState.Minimized;
    }

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        var window = Host;
        if (window is null || !ShowMaximize) return;

        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        // 主窗口的 Closing 里已经把关闭改成了隐藏，这里只管照常请求关闭
        Host?.Close();
    }
}
