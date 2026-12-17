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
        // Avalonia 版 IsPrintable 收的是虚拟键码(低层键盘钩子只有 vk/scan)。
        Assert.True(VncCharBake.IsPrintable(0x41)); // A
        Assert.True(VncCharBake.IsPrintable(0x5A)); // Z
        Assert.True(VncCharBake.IsPrintable(0x30)); // 0
        Assert.True(VncCharBake.IsPrintable(0x39)); // 9
        Assert.True(VncCharBake.IsPrintable(0x20)); // Space
        Assert.True(VncCharBake.IsPrintable(0xBB)); // OemPlus
        Assert.False(VncCharBake.IsPrintable(0x25)); // Left
        Assert.False(VncCharBake.IsPrintable(0x70)); // F1
        Assert.False(VncCharBake.IsPrintable(0x0D)); // Enter
        Assert.False(VncCharBake.IsPrintable(0x65)); // NumPad5
    }
}
