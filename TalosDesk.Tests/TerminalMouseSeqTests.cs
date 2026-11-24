using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// xterm 鼠标协议编码的用例。按钮位/运动位/滚轮位/坐标偏移/老式编码上限
/// 全是容易写错一位的细节,钉死在这里。
/// </summary>
public class TerminalMouseSeqTests
{
    [Fact]
    public void SgrPressAndRelease()
    {
        Assert.Equal("\u001b[<0;10;5M", TerminalMouseSeq.Encode(TerminalMouseSeq.Left, true, false, 10, 5, sgr: true));
        Assert.Equal("\u001b[<0;10;5m", TerminalMouseSeq.Encode(TerminalMouseSeq.Left, false, false, 10, 5, sgr: true));
        Assert.Equal("\u001b[<2;3;4M", TerminalMouseSeq.Encode(TerminalMouseSeq.Right, true, false, 3, 4, sgr: true));
    }

    [Fact]
    public void SgrMotionAdds32()
    {
        // 拖拽移动:按钮位 +32;空手移动按钮号 3 +32 = 35。
        Assert.Equal("\u001b[<32;10;5M", TerminalMouseSeq.Encode(TerminalMouseSeq.Left, true, true, 10, 5, sgr: true));
        Assert.Equal("\u001b[<35;10;5M", TerminalMouseSeq.Encode(3, true, true, 10, 5, sgr: true));
    }

    [Fact]
    public void LegacyEncodesThreeBytesAfterMarker()
    {
        // 老式:cb/col/row 各 +32;抬起统一报 3。
        Assert.Equal("\u001b[M" + (char)(32 + 0) + (char)(32 + 10) + (char)(32 + 5),
            TerminalMouseSeq.Encode(TerminalMouseSeq.Left, true, false, 10, 5, sgr: false));
        Assert.Equal("\u001b[M" + (char)(32 + 3) + (char)(32 + 10) + (char)(32 + 5),
            TerminalMouseSeq.Encode(TerminalMouseSeq.Left, false, false, 10, 5, sgr: false));
    }

    [Fact]
    public void LegacyClampsCoordinatesTo223()
    {
        // 单字节封顶 255:坐标上限 223,超了只能夹住,不能溢出成控制字符。
        var seq = TerminalMouseSeq.Encode(TerminalMouseSeq.Left, true, false, 500, 500, sgr: false);
        Assert.Equal("\u001b[M" + (char)32 + (char)(32 + 223) + (char)(32 + 223), seq);
    }

    [Fact]
    public void WheelUses64And65()
    {
        Assert.Equal("\u001b[<64;7;8M", TerminalMouseSeq.Wheel(true, 7, 8, sgr: true));
        Assert.Equal("\u001b[<65;7;8M", TerminalMouseSeq.Wheel(false, 7, 8, sgr: true));
        Assert.Equal("\u001b[M" + (char)(32 + 64) + (char)(32 + 7) + (char)(32 + 8),
            TerminalMouseSeq.Wheel(true, 7, 8, sgr: false));
    }
}
