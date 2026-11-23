using System.Windows.Input;
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// VNC 字符烘进:大小写/符号在本端算死,远端吞不吞 Shift/CapsLock 都不影响结果。
/// 测试线程的键盘布局跟交互会话一致(US),直接钉字符表。
/// </summary>
public class VncCharBakeTests
{
    [Fact]
    public void LetterFollowsShiftAndCaps()
    {
        Assert.Equal('a', VncCharBake.ToChar(0x41, 0x1E, shift: false, caps: false));
        Assert.Equal('A', VncCharBake.ToChar(0x41, 0x1E, shift: true, caps: false));
        Assert.Equal('A', VncCharBake.ToChar(0x41, 0x1E, shift: false, caps: true));
        // Shift + Caps = 小写(和物理键盘一致)。
        Assert.Equal('a', VncCharBake.ToChar(0x41, 0x1E, shift: true, caps: true));
    }

    [Fact]
    public void DigitAndShiftedSymbol()
    {
        Assert.Equal('1', VncCharBake.ToChar(0x31, 0x02, shift: false, caps: false));
        Assert.Equal('!', VncCharBake.ToChar(0x31, 0x02, shift: true, caps: false));
        Assert.Equal('-', VncCharBake.ToChar(0xBD, 0x0C, shift: false, caps: false));
        Assert.Equal('_', VncCharBake.ToChar(0xBD, 0x0C, shift: true, caps: false));
    }

    [Fact]
    public void CapsDoesNotAffectSymbols()
    {
        Assert.Equal('.', VncCharBake.ToChar(0xBE, 0x34, shift: false, caps: true));
        Assert.Equal(' ', VncCharBake.ToChar(0x20, 0x39, shift: false, caps: true));
    }

    [Fact]
    public void PrintableSetMatchesKeyMapLettersDigitsSpaceOem()
    {
        Assert.True(VncCharBake.IsPrintable(Key.A));
        Assert.True(VncCharBake.IsPrintable(Key.Z));
        Assert.True(VncCharBake.IsPrintable(Key.D0));
        Assert.True(VncCharBake.IsPrintable(Key.D9));
        Assert.True(VncCharBake.IsPrintable(Key.Space));
        Assert.True(VncCharBake.IsPrintable(Key.OemPlus));
        Assert.False(VncCharBake.IsPrintable(Key.Left));
        Assert.False(VncCharBake.IsPrintable(Key.F1));
        Assert.False(VncCharBake.IsPrintable(Key.Enter));
        Assert.False(VncCharBake.IsPrintable(Key.NumPad5));
    }
}
