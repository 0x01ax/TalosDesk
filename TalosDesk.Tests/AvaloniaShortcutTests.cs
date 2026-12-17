extern alias avalonia;

using Xunit;
using Avalonia.Input;
using AvaloniaKeyNames = avalonia::TalosDesk.AvaloniaKeyNames;
using AppPreferencesAvalonia = avalonia::TalosDesk.AppPreferencesAvalonia;

namespace TalosDesk.Tests;

/// <summary>
/// Avalonia 壳的键位文本解析(<c>AppPreferences.Avalonia.cs</c> / <c>AvaloniaKeyNames</c>)。
///
/// 【为什么钉这些】两个壳读同一份 preferences.json、同一份快捷键目录;
/// Avalonia 侧解析不了默认键位,用户没改过的动作就会静默失灵。
/// 数字键尤其要钉死:Enum.TryParse 会把 "3" 按数值解析成别的键。
/// </summary>
public class AvaloniaShortcutTests
{
    [Fact]
    public void EveryDefaultGestureParsesOnAvalonia()
    {
        Assert.All(ShortcutCatalog.All, d =>
            Assert.NotNull(AppPreferencesAvalonia.Parse(d.DefaultGesture)));
    }

    [Fact]
    public void DigitKeysMapToDKeysNotEnumNumbers()
    {
        var gesture = AppPreferencesAvalonia.Parse("Ctrl+3");

        Assert.NotNull(gesture);
        Assert.Equal(Key.D3, gesture!.Key);
        Assert.Equal(KeyModifiers.Control, gesture.KeyModifiers);
    }

    [Fact]
    public void PunctuationKeysUseOemNames()
    {
        Assert.Equal(Key.OemComma, AppPreferencesAvalonia.Parse("Ctrl+,")!.Key);
        Assert.Equal(Key.OemPeriod, AppPreferencesAvalonia.Parse("Ctrl+.")!.Key);
        Assert.Equal(Key.OemQuestion, AppPreferencesAvalonia.Parse("Ctrl+/")!.Key);
        Assert.Equal(Key.OemSemicolon, AppPreferencesAvalonia.Parse("Ctrl+;")!.Key);
        Assert.Equal(Key.OemOpenBrackets, AppPreferencesAvalonia.Parse("Ctrl+[")!.Key);
        Assert.Equal(Key.OemMinus, AppPreferencesAvalonia.Parse("Ctrl+-")!.Key);
        Assert.Equal(Key.OemPlus, AppPreferencesAvalonia.Parse("Ctrl+=")!.Key);
    }

    [Fact]
    public void ModifiersCombine()
    {
        var gesture = AppPreferencesAvalonia.Parse("Alt+Shift+D");

        Assert.NotNull(gesture);
        Assert.Equal(Key.D, gesture!.Key);
        Assert.Equal(KeyModifiers.Alt | KeyModifiers.Shift, gesture.KeyModifiers);
        Assert.Equal(KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Meta,
            AppPreferencesAvalonia.Parse("Ctrl+Shift+Alt+Win+F5")!.KeyModifiers);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Ctrl+13")]
    [InlineData("Ctrl+NoSuchKey")]
    [InlineData("+")]
    public void UnparseableTextReturnsNull(string? text)
    {
        Assert.Null(AppPreferencesAvalonia.Parse(text));
    }

    [Fact]
    public void KeyNamesRejectBareNumbersOutsideWhitelist()
    {
        Assert.True(AvaloniaKeyNames.TryParse("3", out var digit));
        Assert.Equal(Key.D3, digit);

        Assert.False(AvaloniaKeyNames.TryParse("13", out _));
        Assert.False(AvaloniaKeyNames.TryParse("", out _));
        Assert.False(AvaloniaKeyNames.TryParse(null, out _));
    }

    [Fact]
    public void NamedKeysResolve()
    {
        Assert.True(AvaloniaKeyNames.TryParse("tab", out var tab));
        Assert.Equal(Key.Tab, tab);
        Assert.True(AvaloniaKeyNames.TryParse("escape", out var esc));
        Assert.Equal(Key.Escape, esc);
        Assert.True(AvaloniaKeyNames.TryParse("PageDown", out var pageDown));
        Assert.Equal(Key.PageDown, pageDown);
    }
}
