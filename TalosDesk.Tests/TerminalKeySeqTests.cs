using System.Windows.Input;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 按键 → 终端序列编码器。vim 对序列的要求比 shell 严得多:
/// Ctrl+字母、F 键、Alt 组合、修饰光标键少任何一类都是「vim 不好用」。
/// 序列口径以 xterm 为准。
/// </summary>
public class TerminalKeySeqTests
{
    private static string? Enc(Key key, bool ctrl = false, bool shift = false,
        bool alt = false, bool appCursor = false) =>
        TerminalKeySeq.Encode(key, ctrl, shift, alt, appCursor);

    // ---- 基本编辑键 ----

    [Theory]
    [InlineData(Key.Enter, "\r")]
    [InlineData(Key.Back, "\x7f")]
    [InlineData(Key.Tab, "\t")]
    [InlineData(Key.Escape, "\x1b")]
    [InlineData(Key.Insert, "\x1b[2~")]
    [InlineData(Key.Delete, "\x1b[3~")]
    [InlineData(Key.PageUp, "\x1b[5~")]
    [InlineData(Key.PageDown, "\x1b[6~")]
    [InlineData(Key.Home, "\x1b[H")]
    [InlineData(Key.End, "\x1b[F")]
    public void PlainEditingKeys(Key key, string expected) => Assert.Equal(expected, Enc(key));

    [Fact]
    public void ShiftTabIsReverseTab() => Assert.Equal("\x1b[Z", Enc(Key.Tab, shift: true));

    // ---- 光标键与 DECCKM ----

    [Theory]
    [InlineData(Key.Up, "\x1b[A")]
    [InlineData(Key.Down, "\x1b[B")]
    [InlineData(Key.Right, "\x1b[C")]
    [InlineData(Key.Left, "\x1b[D")]
    public void CursorKeysNormalMode(Key key, string expected) => Assert.Equal(expected, Enc(key));

    [Theory]
    [InlineData(Key.Up, "\x1bOA")]
    [InlineData(Key.Down, "\x1bOB")]
    [InlineData(Key.Right, "\x1bOC")]
    [InlineData(Key.Left, "\x1bOD")]
    public void CursorKeysApplicationMode(Key key, string expected) =>
        Assert.Equal(expected, Enc(key, appCursor: true));

    [Fact]
    public void ModifiedCursorKeysUseCsiFormEvenInApplicationMode()
    {
        // xterm 口径:带修饰就回 CSI 1;mod X,DECCKM 不再影响
        Assert.Equal("\x1b[1;5D", Enc(Key.Left, ctrl: true));
        Assert.Equal("\x1b[1;5D", Enc(Key.Left, ctrl: true, appCursor: true));
        Assert.Equal("\x1b[1;2F", Enc(Key.End, shift: true));
        Assert.Equal("\x1b[1;3A", Enc(Key.Up, alt: true));
    }

    // ---- 功能键 ----

    [Theory]
    [InlineData(Key.F1, "\x1bOP")]
    [InlineData(Key.F2, "\x1bOQ")]
    [InlineData(Key.F3, "\x1bOR")]
    [InlineData(Key.F4, "\x1bOS")]
    [InlineData(Key.F5, "\x1b[15~")]
    [InlineData(Key.F6, "\x1b[17~")]
    [InlineData(Key.F7, "\x1b[18~")]
    [InlineData(Key.F8, "\x1b[19~")]
    [InlineData(Key.F9, "\x1b[20~")]
    [InlineData(Key.F10, "\x1b[21~")]
    [InlineData(Key.F11, "\x1b[23~")]
    [InlineData(Key.F12, "\x1b[24~")]
    public void FunctionKeys(Key key, string expected) => Assert.Equal(expected, Enc(key));

    [Fact]
    public void ModifiedFunctionKeys()
    {
        Assert.Equal("\x1b[1;2P", Enc(Key.F1, shift: true));
        Assert.Equal("\x1b[15;5~", Enc(Key.F5, ctrl: true));
        Assert.Equal("\x1b[24;3~", Enc(Key.F12, alt: true));
    }

    // ---- Ctrl+字母 ----

    [Theory]
    [InlineData(Key.A, "\x01")]
    [InlineData(Key.D, "\x04")]
    [InlineData(Key.I, "\x09")]
    [InlineData(Key.L, "\x0c")]
    [InlineData(Key.R, "\x12")]
    [InlineData(Key.W, "\x17")]
    [InlineData(Key.Z, "\x1a")]
    public void CtrlLetterBecomesControlCharacter(Key key, string expected) =>
        Assert.Equal(expected, Enc(key, ctrl: true));

    // ---- Alt(meta)组合 ----

    [Fact]
    public void AltLetterIsEscPrefix()
    {
        // 用 \u001b 不用 \x1b:C# 的 \x 转义是变长的,"\x1bf" 会被吃成 U+001BF 一个字符
        Assert.Equal("\u001bf", Enc(Key.F, alt: true));
    }

    [Fact]
    public void AltShiftLetterIsEscPrefixUpper()
    {
        Assert.Equal("\u001bB", Enc(Key.B, alt: true, shift: true));
    }

    [Fact]
    public void AltDigitIsEscPrefix()
    {
        Assert.Equal("\u001b5", Enc(Key.D5, alt: true));
    }

    [Fact]
    public void AltGrIsNotMeta()
    {
        // AltGr = Ctrl+Alt:得留给 TextInput 出字符,编码器不吞
        Assert.Null(Enc(Key.Q, ctrl: true, alt: true));
    }

    // ---- 不该管的键 ----

    [Fact]
    public void PlainLettersAndModifiersAreNotEncoded()
    {
        // 可打印字符走 TextInput;单独的修饰键什么都不发
        Assert.Null(Enc(Key.A));
        Assert.Null(Enc(Key.LeftShift));
        Assert.Null(Enc(Key.LeftCtrl));
        Assert.Null(Enc(Key.LeftAlt));
        Assert.Null(Enc(Key.LWin));
    }
}
