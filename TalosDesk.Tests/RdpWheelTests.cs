using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 滚轮的 pointerFlags 编码。旋转量字段的单位是 120(WHEEL_DELTA),负数走 9 位两补码。
///
/// 把它填成「格数」时编译、握手、服务端收包全都不报错,但服务端做符号扩展后
/// 向上 1 格只有 +1 单位(1/120 格,几乎不动)、向下 1 格却是 -255 单位(约 2 格),
/// 两个方向差 255 倍 —— 现象就是「往下滑正常、往上滑很慢」。只能把字节钉死。
/// </summary>
public class RdpWheelTests
{
    [Fact]
    public void UpOneNotchIs120Units()
    {
        var pdu = RdpInput.BuildFastPathWheel(1, 10, 20);

        Assert.Equal(0x0278, Flags(pdu, 0));
        Assert.Equal(120, Rotation(pdu, 0));
    }

    [Fact]
    public void DownOneNotchIsNineBitTwosComplement()
    {
        var pdu = RdpInput.BuildFastPathWheel(-1, 10, 20);

        // 0x200 | 0x100 | 0x88:9 位补码里 0x188 就是 -120,负号位天然带上。
        Assert.Equal(0x0388, Flags(pdu, 0));
        Assert.Equal(-120, Rotation(pdu, 0));
    }

    [Fact]
    public void TwoNotchesStillFitInOneEvent()
    {
        var pdu = RdpInput.BuildFastPathWheel(-2, 10, 20);

        // 240 单位还在 9 位补码范围(-256~255)内,不必拆。
        Assert.Equal(1, EventCount(pdu));
        Assert.Equal(-240, Rotation(pdu, 0));
    }

    [Fact]
    public void ThreeNotchesSplitIntoTwoEvents()
    {
        var pdu = RdpInput.BuildFastPathWheel(-3, 10, 20);

        Assert.Equal(2, EventCount(pdu));
        Assert.Equal(-240, Rotation(pdu, 0));
        Assert.Equal(-120, Rotation(pdu, 1));
    }

    [Fact]
    public void ManyNotchesRideInOnePdu()
    {
        var pdu = RdpInput.BuildFastPathWheel(5, 10, 20);

        // 5 格拆成 2+2+1,三条事件挤在同一条 PDU 里,省往返。
        Assert.Equal(3, EventCount(pdu));
        Assert.Equal(240, Rotation(pdu, 0));
        Assert.Equal(240, Rotation(pdu, 1));
        Assert.Equal(120, Rotation(pdu, 2));
        // 长度字节 = 2 字节头 + 3 × 7 字节事件。
        Assert.Equal(2 + 7 * 3, pdu[1]);
    }

    [Fact]
    public void OversizedBurstIsClampedToOnePdu()
    {
        // 一条 PDU 只有 15 个事件位,30 格是上限。
        var pdu = RdpInput.BuildFastPathWheel(99, 10, 20);

        Assert.Equal(15, EventCount(pdu));
    }

    [Fact]
    public void ZeroNotchesIsRejected()
    {
        Assert.Throws<RdpException>(() => RdpInput.BuildFastPathWheel(0, 10, 20));
        Assert.Throws<RdpException>(() => RdpInput.BuildFastPathHWheel(0, 10, 20));
    }

    [Fact]
    public void HorizontalWheelRightOneNotchIsHwheelPlus120()
    {
        var pdu = RdpInput.BuildFastPathHWheel(1, 10, 20);

        // 横向滚轮只把 WHEEL(0x0200) 换成 HWHEEL(0x0400),旋转量口径不变。
        Assert.Equal(0x0478, Flags(pdu, 0));
        Assert.Equal(120, Rotation(pdu, 0));
    }

    [Fact]
    public void HorizontalWheelLeftOneNotchIsNineBitTwosComplement()
    {
        var pdu = RdpInput.BuildFastPathHWheel(-1, 10, 20);

        Assert.Equal(0x0588, Flags(pdu, 0));
        Assert.Equal(-120, Rotation(pdu, 0));
    }

    [Fact]
    public void HorizontalWheelBurstSplitsAndClampsLikeVertical()
    {
        var pdu = RdpInput.BuildFastPathHWheel(-5, 10, 20);

        Assert.Equal(3, EventCount(pdu));
        Assert.Equal(-240, Rotation(pdu, 0));
        Assert.Equal(-240, Rotation(pdu, 1));
        Assert.Equal(-120, Rotation(pdu, 2));
        Assert.Equal(15, EventCount(RdpInput.BuildFastPathHWheel(99, 10, 20)));
    }

    private static int EventCount(byte[] pdu) => pdu[0] >> 2;

    private static ushort Flags(byte[] pdu, int index) =>
        (ushort)(pdu[3 + index * 7] | pdu[4 + index * 7] << 8);

    /// <summary>按服务端的读法取旋转量:9 位两补码,负号位是 0x100。</summary>
    private static int Rotation(byte[] pdu, int index)
    {
        var units = Flags(pdu, index) & RdpPointer.WheelRotationMask;
        return (units & RdpPointer.WheelNegative) != 0 ? units - 0x200 : units;
    }
}
