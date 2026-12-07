using TalosDesk.Rdp;
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 注入通道的文本:远控软件/屏幕键盘用 KEYEVENTF_UNICODE 注进来的字符没有键位,
/// 只能按字符送。VNC 走 X11 Unicode keysym,RDP 走 FastPath Unicode 事件。
///
/// 两边都必须把字节摆法钉死:eventCode 摆错位(写成 flags &lt;&lt; 3)或码元写成大端时,
/// 握手、收包、发送全都不报错,只是远端一个字符都出不来。
/// </summary>
public class RemoteUnicodeInputTests
{
    [Fact]
    public void RdpUnicodeEventCarriesUtf16CodeUnitLittleEndian()
    {
        var pdu = RdpInput.UnicodeEvent('中', down: true);      // U+4E2D

        // eventHeader = eventCode(0x4) << 5 | flags(0),码元小端。
        Assert.Equal(new byte[] { 0x80, 0x2D, 0x4E }, pdu);
    }

    [Fact]
    public void RdpUnicodeKeyUpSetsReleaseBit()
    {
        var pdu = RdpInput.UnicodeEvent('A', down: false);

        Assert.Equal(0x81, pdu[0]);
        Assert.Equal(new byte[] { 0x41, 0x00 }, pdu[1..]);
    }

    [Fact]
    public void RdpUnicodeEventRidesInFastPathInputPdu()
    {
        var pdu = RdpInput.BuildFastPathInput(
            RdpInput.UnicodeEvent('a', down: true),
            RdpInput.UnicodeEvent('a', down: false));

        // fpInputHeader = 事件数 << 2;length 含头:2 + 3 + 3。
        Assert.Equal(2 << 2, pdu[0]);
        Assert.Equal(8, pdu[1]);
        Assert.Equal(8, pdu.Length);
    }

    [Theory]
    [InlineData('A', 0x41)]
    [InlineData(' ', 0x20)]
    [InlineData('é', 0xE9)]
    [InlineData('中', 0x01000000 | 0x4E2D)]
    public void CharKeysymUsesUnicodeKeysymBeyondLatin1(char c, int expected) =>
        Assert.Equal(expected, KeyMap.FromChar(c));

    [Fact]
    public void ControlCharsAreNotText()
    {
        Assert.Equal(0, KeyMap.FromChar('\r'));
        Assert.Equal(0, KeyMap.FromChar('\n'));
        Assert.Equal(0, KeyMap.FromChar('\t'));
        Assert.Equal(0, KeyMap.FromChar(0x7F));
    }
}
