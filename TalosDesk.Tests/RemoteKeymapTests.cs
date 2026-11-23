using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>组合键拆解与字符→keysym 翻译。翻错了远端就敲错键,逐类钉住。</summary>
public class RemoteKeymapTests
{
    [Fact]
    public void CtrlAltDelParsesModifiersAndMain()
    {
        var (mods, main) = RemoteKeymap.ParseCombo("ctrl+alt+del");

        Assert.Equal(new[] { RemoteKeymap.CtrlL, RemoteKeymap.AltL }, mods);
        Assert.Equal(0xFFFF, main);   // 主键盘 Delete = XK_Delete
    }

    [Fact]
    public void ComboIsCaseInsensitiveAndTrimmed()
    {
        var (mods, main) = RemoteKeymap.ParseCombo(" CTRL + Shift + T ");

        Assert.Equal(new[] { RemoteKeymap.CtrlL, RemoteKeymap.ShiftL }, mods);
        Assert.Equal('t', main);
    }

    [Fact]
    public void WinAliasesAllMapToWinKey()
    {
        foreach (var alias in new[] { "win", "super", "meta", "cmd" })
        {
            var (mods, main) = RemoteKeymap.ParseCombo(alias + "+d");
            Assert.Equal(new[] { RemoteKeymap.WinL }, mods);
            Assert.Equal('d', main);
        }
    }

    [Fact]
    public void UppercaseLetterAddsShift()
    {
        var (mods, main) = RemoteKeymap.ParseCombo("A");

        Assert.Equal('a', main);
        Assert.Contains(RemoteKeymap.ShiftL, mods);
    }

    [Theory]
    [InlineData("enter", 0xFF0D)]
    [InlineData("return", 0xFF0D)]
    [InlineData("esc", 0xFF1B)]
    [InlineData("tab", 0xFF09)]
    [InlineData("space", 0x20)]
    [InlineData("f1", 0xFFBE)]
    [InlineData("f5", 0xFFC2)]
    [InlineData("f12", 0xFFC9)]
    [InlineData("up", 0xFF52)]
    [InlineData("delete", 0xFFFF)]
    public void NamedKeysResolve(string name, int keysym)
    {
        var (_, main) = RemoteKeymap.ParseCombo(name);
        Assert.Equal(keysym, main);
    }

    [Fact]
    public void UnknownComboGivesZeroMain()
    {
        var (_, main) = RemoteKeymap.ParseCombo("ctrl+不存在的键");
        Assert.Equal(0, main);
    }

    [Theory]
    [InlineData('a', 'a', false)]
    [InlineData('Z', 'z', true)]
    [InlineData('7', '7', false)]
    [InlineData('!', '1', true)]
    [InlineData('@', '2', true)]
    [InlineData('_', '-', true)]
    [InlineData('?', '/', true)]
    [InlineData('~', '`', true)]
    [InlineData(' ', 0x20, false)]
    [InlineData('\n', 0xFF0D, false)]
    [InlineData('\t', 0xFF09, false)]
    public void CharToKeysymCoversLettersDigitsAndSymbols(char input, int expected, bool shift)
    {
        var (keysym, needShift) = RemoteKeymap.CharToKeysym(input);
        Assert.Equal(expected, keysym);
        Assert.Equal(shift, needShift);
    }

    [Fact]
    public void NonAsciiUsesUnicodeKeysym()
    {
        // 中文走 X11 Unicode keysym,远端输入法接得住。
        var (keysym, shift) = RemoteKeymap.CharToKeysym('中');
        Assert.Equal(0x01000000 | '中', keysym);
        Assert.False(shift);
    }
}