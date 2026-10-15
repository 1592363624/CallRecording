using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CallRecording.Helpers;

/// <summary>
/// Win11 窗口圆角 / 系统背衬（Mica）互操作。
/// 全部按「拿不到就静默跳过」处理：Windows 10 上属性调用失败不影响任何功能，
/// 因此不需要额外的版本判断分支，也不会让窗口在无支持系统上变成黑屏。
/// </summary>
public static class WindowEffects
{
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;

    // DWMWA_SYSTEMBACKDROP_TYPE 的取值：0 默认 / 1 自动 / 2  none / 3 Mica / 4 Acrylic
    private const int DWMSBT_NONE = 2;
    private const int DWMSBT_MAINWINDOW = 3;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>是否启用 Win11 圆角（默认 true，Windows 10 上该属性不存在，调用失败即无效果）。</summary>
    public static readonly DependencyProperty RoundedCornersProperty =
        DependencyProperty.RegisterAttached(
            "RoundedCorners", typeof(bool), typeof(WindowEffects),
            new PropertyMetadata(true, OnChanged));

    public static bool GetRoundedCorners(DependencyObject o) => (bool)o.GetValue(RoundedCornersProperty);
    public static void SetRoundedCorners(DependencyObject o, bool v) => o.SetValue(RoundedCornersProperty, v);

    /// <summary>是否在 Win11 上申请 Mica 背衬。默认 false：深色主题自绘表面更可控，
    /// 打开后壁纸颜色会透进窗口，可能影响正文对比度。</summary>
    public static readonly DependencyProperty MicaProperty =
        DependencyProperty.RegisterAttached(
            "Mica", typeof(bool), typeof(WindowEffects),
            new PropertyMetadata(false, OnChanged));

    public static bool GetMica(DependencyObject o) => (bool)o.GetValue(MicaProperty);
    public static void SetMica(DependencyObject o, bool v) => o.SetValue(MicaProperty, v);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Window w) return;

        if (w.IsLoaded || w.IsInitialized)
        {
            Apply(w);
        }
        else
        {
            w.SourceInitialized += (_, _) => Apply(w);
        }
    }

    private static void Apply(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (GetRoundedCorners(w))
        {
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }

        // 背衬只在显式开启时申请；关闭时也要写回 None，否则切换后仍保留 Mica
        int backdrop = GetMica(w) ? DWMSBT_MAINWINDOW : DWMSBT_NONE;
        DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
    }
}
