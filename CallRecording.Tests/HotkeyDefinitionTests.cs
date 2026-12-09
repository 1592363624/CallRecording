using System.Windows.Forms;
using CallRecording.Models;
using Xunit;

namespace CallRecording.Tests;

/// <summary>
/// 快捷键解析/格式化测试。配置里既可能出现旧版 "Ctrl+End"，也可能出现界面上带空格的
/// "Ctrl + End"，解析必须都兼容，且不能把单独的修饰键当成有效主键。
/// </summary>
public class HotkeyDefinitionTests
{
    [Fact]
    public void Parse_SingleKey_ReturnsNoModifiers()
    {
        HotkeyDefinition? definition = HotkeyDefinition.TryParse("F9");

        Assert.NotNull(definition);
        Assert.Equal(Keys.F9, definition!.Key);
        Assert.False(definition.Ctrl);
        Assert.False(definition.Alt);
        Assert.False(definition.Shift);
        Assert.False(definition.Win);
    }

    [Theory]
    [InlineData("Ctrl+End", Keys.End, true, false, false, false)]
    [InlineData("Ctrl + End", Keys.End, true, false, false, false)]
    [InlineData("Alt+Shift+A", Keys.A, false, true, true, false)]
    [InlineData("Win + F10", Keys.F10, false, false, false, true)]
    public void Parse_Modifiers_AreRecognized(
        string text, Keys key, bool ctrl, bool alt, bool shift, bool win)
    {
        HotkeyDefinition? definition = HotkeyDefinition.TryParse(text);

        Assert.NotNull(definition);
        Assert.Equal(key, definition!.Key);
        Assert.Equal(ctrl, definition.Ctrl);
        Assert.Equal(alt, definition.Alt);
        Assert.Equal(shift, definition.Shift);
        Assert.Equal(win, definition.Win);
    }

    [Theory]
    [InlineData("")]
    [InlineData("NULL")]
    [InlineData("Ctrl")]
    [InlineData("Ctrl + Shift")]
    [InlineData("NotAKey")]
    public void Parse_InvalidOrModifierOnly_ReturnsNull(string text)
    {
        Assert.Null(HotkeyDefinition.TryParse(text));
    }

    [Fact]
    public void ToString_RoundTripsThroughParse()
    {
        var original = new HotkeyDefinition(Keys.End, ctrl: true);
        HotkeyDefinition? parsed = HotkeyDefinition.TryParse(original.ToString());

        Assert.NotNull(parsed);
        Assert.Equal(original, parsed);
    }
}
