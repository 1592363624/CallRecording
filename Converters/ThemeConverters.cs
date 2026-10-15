using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace CallRecording.Converters;

/// <summary>
/// 日志行拆分。Logms 写入的是固定格式字符串
/// <c>yyyy-MM-dd HH:mm:ss - [标签] 正文</c>，界面要分列显示但不想改数据模型，
/// 因此在这里做纯展示层的拆分；任何不符合格式的字符串都整体落到正文列，不会丢信息。
/// </summary>
public class LogPartConverter : IValueConverter
{
    private const int TimestampLength = 19; // "yyyy-MM-dd HH:mm:ss"

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        string part = parameter as string ?? "body";
        if (value is not string s || string.IsNullOrEmpty(s))
            return part == "body" ? (object?)value ?? string.Empty : string.Empty;

        switch (part)
        {
            case "time":
                return s.Length >= TimestampLength ? s.Substring(0, TimestampLength) : string.Empty;

            case "tag":
                int open = s.IndexOf('[');
                int close = open < 0 ? -1 : s.IndexOf(']', open + 1);
                return open >= 0 && close > open ? s.Substring(open + 1, close - open - 1) : string.Empty;

            case "body":
                int c = s.IndexOf(']');
                if (c < 0) return s;
                int start = c + 1;
                while (start < s.Length && s[start] == ' ') start++;
                return s.Substring(start);

            default:
                return s;
        }
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 值等于 ConverterParameter 时可见，否则折叠。用于左侧导航切换页面，
/// 避免为此在 code-behind 里手写 SelectionChanged。
/// </summary>
public class EqualToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string a = value?.ToString() ?? string.Empty;
        string b = parameter?.ToString() ?? string.Empty;
        return string.Equals(a, b, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>值非空时可见。用于「有文字才渲染标签/内容」这类条件显示。</summary>
public class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // 非字符串（例如内容是面板/图形）一律视为有内容，只有 null 和空串才折叠
        if (value is null) return Visibility.Collapsed;
        if (value is string s) return string.IsNullOrEmpty(s.Trim()) ? Visibility.Collapsed : Visibility.Visible;
        return Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 把任意数值当成栅格权重（Star），用于「按数值比例自动铺满容器」的堆叠条。
/// 替代原来「乘一个固定像素宽度 Wt + 用 Margin 手动偏移」的写法 —— 那种写法既不会随窗口
/// 缩放，实测里第三段（录音占用）的左偏移等于前两段之和即 100% 宽度，会被整段推到可视区外。
/// </summary>
public class StarWeightConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double w = value switch
        {
            double d => d,
            long l => l,
            int i => i,
            _ => 0d
        };
        // Star 权重必须为正且有限；全 0 时给一个极小值，避免整列塌成 0 宽度导致除零告警
        if (!double.IsFinite(w) || w <= 0) w = 0.0001;
        return new GridLength(w, GridUnitType.Star);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 日志级别 → 前景画刷。输入是 Logms 写出的原始整行字符串，
/// 从 [标签] 和正文里挑关键词判断级别；识别不了就按 info 走，不会抛异常。
/// </summary>
public class LogLevelBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ErrorBrush = Make(0xFF, 0x6B, 0x6B);
    private static readonly SolidColorBrush WarnBrush = Make(0xFF, 0xC9, 0x4D);
    private static readonly SolidColorBrush OkBrush = Make(0x35, 0xD0, 0xA5);
    private static readonly SolidColorBrush InfoBrush = Make(0x8B, 0x97, 0xA9);

    private static SolidColorBrush Make(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        // 冻结后跨线程复用安全，也省掉每个可见行重新分配一个画刷对象
        brush.Freeze();
        return brush;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string s = value as string ?? string.Empty;
        if (s.Contains("错误") || s.Contains("失败") || s.Contains("异常") || s.Contains("Error")) return ErrorBrush;
        if (s.Contains("警告") || s.Contains("降级") || s.Contains("未匹配") || s.Contains("Warn")) return WarnBrush;
        if (s.Contains("成功") || s.Contains("已保存") || s.Contains("完成") || s.Contains("正常")) return OkBrush;
        return InfoBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
