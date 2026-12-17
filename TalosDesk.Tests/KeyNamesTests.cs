using Avalonia.Input;
using TalosDesk;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 键位文本的解析。
///
/// 【★ 这里钉的是那个最坑的 bug】
/// <c>Enum.Parse(typeof(Key), "3")</c> **不抛异常** —— 纯数字字符串会按数值解析,
/// 而 3 正好是 <see cref="Key.Tab"/>。
///
/// 于是「Ctrl+3」(切 SFTP 视图)会静悄悄变成「Ctrl+Tab」(切标签页):
/// 快捷键绑上了,但按下去干的是别的事,用户完全看不出来。
///
/// 修法:数字和标点走白名单,查不到就拒绝,绝不落到 Enum 手里。
/// </summary>
public class KeyNamesTests
{
    [Theory]
    [InlineData("1", Key.D1)]
    [InlineData("2", Key.D2)]
    [InlineData("3", Key.D3)]
    [InlineData("9", Key.D9)]
    [InlineData("0", Key.D0)]
    public void DigitsMapToDKeys(string text, Key expected)
    {
        Assert.True(AvaloniaKeyNames.TryParse(text, out var key));
        Assert.Equal(expected, key);
    }

    [Theory]
    [InlineData(",", Key.OemComma)]
    [InlineData(".", Key.OemPeriod)]
    [InlineData("/", Key.OemQuestion)]
    [InlineData(";", Key.OemSemicolon)]
    [InlineData("'", Key.OemQuotes)]
    [InlineData("[", Key.OemOpenBrackets)]
    [InlineData("]", Key.OemCloseBrackets)]
    [InlineData("\\", Key.OemPipe)]
    [InlineData("-", Key.OemMinus)]
    [InlineData("=", Key.OemPlus)]
    public void PunctuationMapsToOemKeys(string text, Key expected)
    {
        Assert.True(AvaloniaKeyNames.TryParse(text, out var key));
        Assert.Equal(expected, key);
    }

    [Theory]
    [InlineData("D")]
    [InlineData("F1")]
    [InlineData("Escape")]
    [InlineData("Space")]
    [InlineData("PageUp")]
    public void NamedKeysStillParse(string text)
    {
        Assert.True(AvaloniaKeyNames.TryParse(text, out _));
    }

    [Fact]
    public void NumericTextNeverFallsThroughToEnumNumericParsing()
    {
        // 「3」在 Key 枚举里按数值是 Key.Tab —— 这就是原来的 bug。
        // 白名单必须先把它截住。
        Assert.True(AvaloniaKeyNames.TryParse("3", out var key));
        Assert.Equal(Key.D3, key);
        Assert.NotEqual(Key.Tab, key);
    }

    [Theory]
    [InlineData("13")]
    [InlineData("42")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("不存在的键")]
    public void GarbageIsRejected(string text)
    {
        Assert.False(AvaloniaKeyNames.TryParse(text, out _));
    }

    [Fact]
    public void ParseGestureResolvesDigitsToTheRightKey()
    {
        var gesture = AppPreferences.ParseGesture("Ctrl+3");
        Assert.NotNull(gesture);
        Assert.Equal(Key.D3, gesture!.Key);
        Assert.Equal(KeyModifiers.Control, gesture.KeyModifiers);
    }

    [Fact]
    public void ParseGestureResolvesCommaToOemComma()
    {
        var gesture = AppPreferences.ParseGesture("Ctrl+,");
        Assert.NotNull(gesture);
        Assert.Equal(Key.OemComma, gesture!.Key);
        Assert.Equal(KeyModifiers.Control, gesture.KeyModifiers);
    }

    [Fact]
    public void ParseGestureSupportsMultipleModifiers()
    {
        var gesture = AppPreferences.ParseGesture("Ctrl+Shift+D");
        Assert.NotNull(gesture);
        Assert.Equal(Key.D, gesture!.Key);
        Assert.Equal(KeyModifiers.Control | KeyModifiers.Shift, gesture.KeyModifiers);
    }

    [Fact]
    public void ParseGestureReturnsNullForGarbage()
    {
        Assert.Null(AppPreferences.ParseGesture("Ctrl+不存在的键"));
        Assert.Null(AppPreferences.ParseGesture(""));
        Assert.Null(AppPreferences.ParseGesture(null));
    }
}
