using System.Text.RegularExpressions;

namespace CallRecording.Models;

/// <summary>
/// 一次窗口判定的输入快照。全部是普通值，不持有窗口句柄或 COM 对象，
/// 因此可以在后台线程安全使用，也方便单元测试。
/// </summary>
public sealed class WindowDescriptor
{
    public string ProcessName { get; init; } = "";
    public string ProcessPath { get; init; } = "";
    public string ClassName { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>客户区短边（已按长边/短边归一，竖屏窗口也不会反转）</summary>
    public int ClientWidth { get; init; }
    /// <summary>客户区长边</summary>
    public int ClientHeight { get; init; }
    /// <summary>是否成功读到客户区尺寸；读不到时跳过尺寸类条件，避免把窗口误判成不匹配</summary>
    public bool HasClientSize { get; init; }
    public bool IsVisible { get; init; } = true;
}

/// <summary>
/// 监控窗口规则匹配器。
/// 钩子路径与启动补扫路径共用这一份判定，避免两套规则各写一遍后逐渐分叉。
/// 空字段表示该维度不参与过滤；同一字段用 '|' 分隔多个候选项时命中任意一个即可。
/// </summary>
public static class WindowRuleMatcher
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    public static bool Matches(MonitoredWindow rule, WindowDescriptor window, out string reason)
    {
        reason = string.Empty;
        if (rule == null || window == null) return false;

        if (!MatchAlternatives(rule.ProcessName, window.ProcessName, StringComparison.OrdinalIgnoreCase))
        {
            reason = "进程名不匹配";
            return false;
        }

        if (!MatchAlternatives(rule.ClassName, window.ClassName, StringComparison.Ordinal))
        {
            reason = "窗口类名不匹配";
            return false;
        }

        if (!MatchAlternatives(rule.Title, window.Title, StringComparison.Ordinal))
        {
            reason = "窗口标题不匹配";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.ProcessPath)
            && !window.ProcessPath.Contains(rule.ProcessPath, StringComparison.OrdinalIgnoreCase))
        {
            reason = "进程路径不匹配";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.ExcludeTitleRegex) && SafeRegexMatch(rule.ExcludeTitleRegex, window.Title))
        {
            reason = "命中标题排除规则";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.TitleRegex) && !SafeRegexMatch(rule.TitleRegex, window.Title))
        {
            reason = "标题正则不匹配";
            return false;
        }

        // 尺寸条件只在成功读到客户区时生效：读不到尺寸时保持旧行为，不因此否掉窗口
        if (!window.HasClientSize)
        {
            reason = "命中（未读到客户区尺寸，尺寸条件已跳过）";
            return true;
        }

        // 尺寸范围使用归一化后的短边/长边，避免横竖屏切换时规则失效
        if (rule.MinClientWidth.HasValue && window.ClientWidth < rule.MinClientWidth.Value)
        {
            reason = $"客户区宽度小于 {rule.MinClientWidth.Value}";
            return false;
        }

        if (rule.MaxClientWidth.HasValue && window.ClientWidth > rule.MaxClientWidth.Value)
        {
            reason = $"客户区宽度大于 {rule.MaxClientWidth.Value}";
            return false;
        }

        if (rule.MinClientHeight.HasValue && window.ClientHeight < rule.MinClientHeight.Value)
        {
            reason = $"客户区高度小于 {rule.MinClientHeight.Value}";
            return false;
        }

        if (rule.MaxClientHeight.HasValue && window.ClientHeight > rule.MaxClientHeight.Value)
        {
            reason = $"客户区高度大于 {rule.MaxClientHeight.Value}";
            return false;
        }

        // 兼容旧版“精确尺寸校准”语义
        if (rule.SizeCheckEnabled && rule.Width.HasValue && rule.Height.HasValue)
        {
            if (window.ClientWidth != rule.Width.Value || window.ClientHeight != rule.Height.Value)
            {
                reason = $"客户区尺寸不匹配（实际 {window.ClientWidth}x{window.ClientHeight}，配置 {rule.Width}x{rule.Height}）";
                return false;
            }
        }

        reason = "命中";
        return true;
    }

    /// <summary>
    /// 规则是否使用了旧版预筛选无法表达的字段（正则/进程路径/尺寸范围）。
    /// </summary>
    public static bool HasAdvancedConditions(MonitoredWindow rule)
    {
        return rule != null
               && (!string.IsNullOrWhiteSpace(rule.TitleRegex)
                   || !string.IsNullOrWhiteSpace(rule.ExcludeTitleRegex)
                   || !string.IsNullOrWhiteSpace(rule.ProcessPath)
                   || rule.MinClientWidth.HasValue
                   || rule.MaxClientWidth.HasValue
                   || rule.MinClientHeight.HasValue
                   || rule.MaxClientHeight.HasValue);
    }

    /// <summary>
    /// 是否必须让底层钩子放弃字面量预筛选：
    /// 只有“高级条件 + 没有任何字面量字段”的规则才需要全量事件；
    /// 像 QQ 这种既有 ProcessName/Title 又有 TitleRegex 的规则，仍可由预筛选把候选窗口送上来。
    /// </summary>
    public static bool NeedsFullScan(MonitoredWindow rule)
    {
        if (!HasAdvancedConditions(rule)) return false;

        bool hasLiteralField = !string.IsNullOrWhiteSpace(rule.ProcessName)
                               || !string.IsNullOrWhiteSpace(rule.ClassName)
                               || !string.IsNullOrWhiteSpace(rule.Title);
        return !hasLiteralField;
    }

    private static bool MatchAlternatives(string? raw, string actual, StringComparison comparison)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;

        foreach (string candidate in raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (actual.Contains(candidate, comparison)) return true;
        }

        return false;
    }

    private static bool SafeRegexMatch(string pattern, string input)
    {
        try
        {
            return Regex.IsMatch(input, pattern, RegexOptions.CultureInvariant, RegexTimeout);
        }
        catch (ArgumentException)
        {
            // 用户写错的正则不能让录音判定崩掉：按“不匹配”处理
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            // 灾难性回溯保护：超时按不匹配处理
            return false;
        }
    }
}
