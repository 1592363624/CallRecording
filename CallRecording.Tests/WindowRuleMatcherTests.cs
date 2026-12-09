using CallRecording.Models;
using Xunit;

namespace CallRecording.Tests;

/// <summary>
/// 窗口规则匹配测试：旧版三字段 Contains 语义、正则精确匹配、排除规则、尺寸范围
/// 都必须在同一份匹配器里成立，钩子路径与补扫路径才不会分叉。
/// </summary>
public class WindowRuleMatcherTests
{
    private static WindowDescriptor WeChatCall(int width = 360, int height = 640) => new()
    {
        ProcessName = "Weixin",
        ClassName = "Qt51514QWindowIcon",
        Title = "微信音视频通话",
        ClientWidth = width,
        ClientHeight = height,
        HasClientSize = true
    };

    [Fact]
    public void Matches_LegacyThreeFields()
    {
        var rule = new MonitoredWindow
        {
            ProcessName = "WeChat|Weixin",
            ClassName = "AudioWnd|Qt51514QWindowIcon",
            Title = "语音|微信音视频通话"
        };

        Assert.True(WindowRuleMatcher.Matches(rule, WeChatCall(), out _));
    }

    [Fact]
    public void Matches_EmptyField_IsWildcard()
    {
        var rule = new MonitoredWindow { ProcessName = "Weixin" };

        Assert.True(WindowRuleMatcher.Matches(rule, WeChatCall(), out _));
    }

    [Fact]
    public void Matches_Regex_RequiresExactTitle()
    {
        var rule = new MonitoredWindow
        {
            ProcessName = "QQ",
            Title = "语音",
            TitleRegex = "^语音通话$"
        };

        var call = new WindowDescriptor
        {
            ProcessName = "QQ",
            ClassName = "Chrome_RenderWidgetHostHWND",
            Title = "语音通话",
            HasClientSize = false
        };

        var chat = new WindowDescriptor
        {
            ProcessName = "QQ",
            ClassName = "Chrome_RenderWidgetHostHWND",
            Title = "语音聊天",
            HasClientSize = false
        };

        Assert.True(WindowRuleMatcher.Matches(rule, call, out _));
        Assert.False(WindowRuleMatcher.Matches(rule, chat, out _));
    }

    [Fact]
    public void Matches_ExcludeRegex_Wins()
    {
        var rule = new MonitoredWindow
        {
            ProcessName = "Weixin",
            ExcludeTitleRegex = "文件传输|聊天"
        };

        var call = WeChatCall();
        var chat = new WindowDescriptor
        {
            ProcessName = "Weixin",
            ClassName = "Qt51514QWindowIcon",
            Title = "微信聊天",
            HasClientSize = true,
            ClientWidth = 360,
            ClientHeight = 640
        };

        Assert.True(WindowRuleMatcher.Matches(rule, call, out _));
        Assert.False(WindowRuleMatcher.Matches(rule, chat, out _));
    }

    [Fact]
    public void Matches_ExactSize_WhenEnabled()
    {
        var rule = new MonitoredWindow
        {
            ProcessName = "Weixin",
            Width = 360,
            Height = 640,
            SizeCheckEnabled = true
        };

        Assert.True(WindowRuleMatcher.Matches(rule, WeChatCall(360, 640), out _));
        Assert.False(WindowRuleMatcher.Matches(rule, WeChatCall(400, 640), out string reason));
        Assert.Contains("尺寸不匹配", reason);
    }

    [Fact]
    public void Matches_SizeRange()
    {
        var rule = new MonitoredWindow
        {
            ProcessName = "Weixin",
            MinClientWidth = 300,
            MaxClientWidth = 500,
            MinClientHeight = 500,
            MaxClientHeight = 900
        };

        Assert.True(WindowRuleMatcher.Matches(rule, WeChatCall(360, 640), out _));
        Assert.False(WindowRuleMatcher.Matches(rule, WeChatCall(600, 640), out _));
    }

    [Fact]
    public void HasAdvancedConditions_DetectsRegexAndRanges()
    {
        Assert.False(WindowRuleMatcher.HasAdvancedConditions(new MonitoredWindow { ProcessName = "Weixin" }));
        Assert.True(WindowRuleMatcher.HasAdvancedConditions(new MonitoredWindow { TitleRegex = "^语音通话$" }));
        Assert.True(WindowRuleMatcher.HasAdvancedConditions(new MonitoredWindow { MinClientWidth = 300 }));
    }
}
