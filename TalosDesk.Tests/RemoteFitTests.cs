using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 画面摆放和鼠标坐标换算的口径测试。
///
/// 这两件事必须严格互逆 —— 画面按哪个比例摆上去,鼠标就得按同一个比例换算回去,
/// 否则「点哪儿偏哪儿」。所以这里重点测互逆性和边界。
/// </summary>
public class RemoteFitTests
{
    [Fact]
    public void ExactFitHasNoLetterbox()
    {
        Assert.True(RemoteFit.TryCompute(1024, 768, 1024, 768, out var s, out var ox, out var oy));

        Assert.Equal(1.0, s, 6);
        Assert.Equal(0.0, ox, 6);
        Assert.Equal(0.0, oy, 6);
    }

    [Fact]
    public void WiderHostGetsSideLetterbox()
    {
        // 2000x768 的窗格放 1024x768 的画面:上下刚好,左右留白。
        Assert.True(RemoteFit.TryCompute(2000, 768, 1024, 768, out var s, out var ox, out var oy));

        Assert.Equal(1.0, s, 6);
        Assert.Equal((2000 - 1024) / 2.0, ox, 6);
        Assert.Equal(0.0, oy, 6);
    }

    [Fact]
    public void TallerHostGetsTopBottomLetterbox()
    {
        Assert.True(RemoteFit.TryCompute(1024, 1000, 1024, 768, out var s, out var ox, out var oy));

        Assert.Equal(1.0, s, 6);
        Assert.Equal(0.0, ox, 6);
        Assert.Equal((1000 - 768) / 2.0, oy, 6);
    }

    [Fact]
    public void ScaleIsLimitedByTheTighterAxis()
    {
        // 窗格是画面的两倍宽、但只有一半高 —— 高是瓶颈,不能按宽放大。
        Assert.True(RemoteFit.TryCompute(2048, 384, 1024, 768, out var s, out _, out _));

        Assert.Equal(0.5, s, 6);
    }

    [Fact]
    public void ZeroSizedHostIsRejected()
    {
        Assert.False(RemoteFit.TryCompute(0, 768, 1024, 768, out _, out _, out _));
        Assert.False(RemoteFit.TryCompute(1024, 0, 1024, 768, out _, out _, out _));
    }

    [Fact]
    public void ZeroSizedContentIsRejected()
    {
        // 画面还没来(远端尺寸是 0)的时候不该算出缩放比。
        Assert.False(RemoteFit.TryCompute(1024, 768, 0, 768, out _, out _, out _));
        Assert.False(RemoteFit.TryCompute(1024, 768, 1024, 0, out _, out _, out _));
    }

    [Fact]
    public void TopLeftCornerMapsToOrigin()
    {
        Assert.True(RemoteFit.TryToRemote(1024, 768, 1024, 768, 0, 0, out var x, out var y));

        Assert.Equal(0, x);
        Assert.Equal(0, y);
    }

    [Fact]
    public void PointInLetterboxIsNotForwarded()
    {
        // 2000 宽的窗格里,画面只占中间 1024 —— 留白区点的位置不该发给远端。
        Assert.False(RemoteFit.TryToRemote(2000, 768, 1024, 768, 10, 100, out _, out _));
        Assert.False(RemoteFit.TryToRemote(2000, 768, 1024, 768, 1990, 100, out _, out _));
    }

    [Fact]
    public void PointJustPastEdgeIsOutside()
    {
        // 正好在右边界外一个像素。
        Assert.False(RemoteFit.TryToRemote(1024, 768, 1024, 768, 1024, 100, out _, out _));
        Assert.True(RemoteFit.TryToRemote(1024, 768, 1024, 768, 1023.5, 100, out var x, out _));
        Assert.Equal(1023, x);
    }

    [Fact]
    public void LocalAndRemoteAreInverses()
    {
        const double hostW = 1600, hostH = 900;
        const int cw = 1024, ch = 768;

        foreach (var (rx, ry) in new[] { (0, 0), (1, 1), (512, 384), (1023, 767) })
        {
            Assert.True(RemoteFit.TryToLocal(hostW, hostH, cw, ch, rx, ry, out var lx, out var ly));
            Assert.True(RemoteFit.TryToRemote(hostW, hostH, cw, ch, lx, ly, out var bx, out var by));

            Assert.Equal(rx, bx);
            Assert.Equal(ry, by);
        }
    }

    [Fact]
    public void RemoteAndLocalAreInverses()
    {
        const double hostW = 1600, hostH = 900;
        const int cw = 1024, ch = 768;

        Assert.True(RemoteFit.TryCompute(hostW, hostH, cw, ch, out var scale, out _, out _));

        // 只取画面范围内的点 —— 留白区本来就不该有远端坐标。
        foreach (var (px, py) in new[] { (200.5d, 0d), (300.5, 200.25), (799.5, 449.5), (1399d, 674d) })
        {
            Assert.True(RemoteFit.TryToRemote(hostW, hostH, cw, ch, px, py, out var rx, out var ry));
            Assert.True(RemoteFit.TryToLocal(hostW, hostH, cw, ch, rx, ry, out var bx, out var by));

            // 反算回去允许差一个远端像素 —— 取整本来就丢掉了不足一像素的那部分,
            // 而一个远端像素在窗格里是 scale 个 DIP。
            var tol = scale + 0.001;
            Assert.InRange(bx, px - tol, px + tol);
            Assert.InRange(by, py - tol, py + tol);
        }
    }

    [Fact]
    public void ScaledScreenMapsPointToCorrectRemotePixel()
    {
        // 窗格 800x600,画面 1600x1200 —— 缩放 0.5。
        // 窗格上的 (400,300) 对应远端 (800,600)。
        Assert.True(RemoteFit.TryToRemote(800, 600, 1600, 1200, 400, 300, out var x, out var y));

        Assert.Equal(800, x);
        Assert.Equal(600, y);
    }

    // ---- 像素对齐:差一两个像素时不缩放 ----

    [Fact]
    public void NearExactFitSnapsToOneToOne()
    {
        // 实测场景:宿主 1195x763,远端分辨率对齐偶数后是 1194x762。
        // 不能为这 1px 算出 1.0008 的缩放比 —— GPU 重采样会把整屏文字拉糊。
        Assert.True(RemoteFit.TryCompute(1195, 763, 1194, 762, out var s, out var ox, out var oy));

        Assert.Equal(1.0, s, 6);
        // 留白必须是整像素(0.5 这种半像素会让画面落在像素缝上)。
        Assert.Equal(Math.Round(ox), ox, 6);
        Assert.Equal(Math.Round(oy), oy, 6);
    }

    [Fact]
    public void HostSlightlySmallerAlsoSnaps()
    {
        // 宿主比画面小 1~2px 也一样按 1:1 摆 —— 最多裁掉 2px,清晰比完整值钱。
        Assert.True(RemoteFit.TryCompute(1194, 762, 1196, 764, out var s, out _, out _));

        Assert.Equal(1.0, s, 6);
    }

    [Fact]
    public void BigDifferenceStillScales()
    {
        // 差得远就不能硬摆 1:1 —— 该缩还是缩。
        Assert.True(RemoteFit.TryCompute(1195, 763, 1024, 768, out var s, out _, out _));

        Assert.Equal(763.0 / 768, s, 6);
    }

    [Fact]
    public void LetterboxSnapsToPhysicalPixelGrid()
    {
        // 125% DPI 下留白换算成物理像素必须是整数,
        // 不然画面整体落在半像素上,合成器重采样又是一层糊。
        const double dpi = 1.25;
        Assert.True(RemoteFit.TryCompute(1000.4, 700.4, 800, 600,
            out _, out var ox, out var oy, dpi));

        Assert.Equal(Math.Round(ox * dpi), ox * dpi, 6);
        Assert.Equal(Math.Round(oy * dpi), oy * dpi, 6);
    }

    [Fact]
    public void SnappedFitKeepsMouseMappingConsistent()
    {
        // 1:1 摆上去之后,鼠标换算必须和画面位置同一套口径。
        const double hostW = 1195, hostH = 763;
        const int cw = 1194, ch = 762;

        Assert.True(RemoteFit.TryCompute(hostW, hostH, cw, ch, out _, out var ox, out var oy));
        Assert.True(RemoteFit.TryToRemote(hostW, hostH, cw, ch, ox + 100.5, oy + 200.5, out var x, out var y));

        Assert.Equal(100, x);
        Assert.Equal(200, y);
    }

    // ---- VNC 整窗适配:横纵轴分别缩放 ----

    [Fact]
    public void StretchFillsHostWithoutLetterboxOrCropping()
    {
        // 真机固定分辨率:1630x922 远端桌面放进 1227x778 主窗格。
        Assert.True(RemoteFit.TryComputeStretch(1227, 778, 1630, 922,
            out var sx, out var sy, out var ox, out var oy));

        Assert.Equal(1227.0 / 1630, sx, 6);
        Assert.Equal(778.0 / 922, sy, 6);
        Assert.NotEqual(sx, sy);
        Assert.Equal(0.0, ox, 6);
        Assert.Equal(0.0, oy, 6);
        Assert.Equal(1227.0, 1630 * sx, 6);
        Assert.Equal(778.0, 922 * sy, 6);
    }

    [Fact]
    public void StretchMouseMappingUsesBothAxes()
    {
        Assert.True(RemoteFit.TryComputeStretch(1227, 778, 1630, 922,
            out var sx, out var sy, out var ox, out var oy));

        // 宿主中心必须映射到远端中心,不能仍按单一等比比例换算。
        Assert.True(RemoteFit.TryToRemoteScaled(sx, sy, ox, oy, 1630, 922,
            613.5, 389, out var x, out var y));
        Assert.Equal(815, x);
        Assert.Equal(461, y);

        Assert.True(RemoteFit.TryToLocalScaled(sx, sy, ox, oy, 815, 461,
            out var lx, out var ly));
        Assert.Equal(613.5, lx, 6);
        Assert.Equal(389.0, ly, 6);
    }

    [Fact]
    public void StretchRejectsInvalidInput()
    {
        Assert.False(RemoteFit.TryComputeStretch(0, 778, 1630, 922,
            out _, out _, out _, out _));
        Assert.False(RemoteFit.TryComputeStretch(1227, 778, 0, 922,
            out _, out _, out _, out _));
        Assert.False(RemoteFit.TryToRemoteScaled(1, 0, 0, 0, 100, 100,
            10, 10, out _, out _));
    }

    // ---- 实际像素(1:1)模式 ----

    [Fact]
    public void ActualPixelsScaleIsOneOverDpi()
    {
        // 位图是 96dpi 建的:1 远端像素 = 1 设备像素 ⇒ WPF 缩放比 = 1/DPI
        Assert.True(RemoteFit.TryComputeActualPixels(1000, 800, 1600, 900, 0, 0,
            out var s, out _, out _, out _, dpi: 1.0));
        Assert.Equal(1.0, s, 6);

        Assert.True(RemoteFit.TryComputeActualPixels(1000, 800, 1600, 900, 0, 0,
            out s, out _, out _, out _, dpi: 1.5));
        Assert.Equal(1.0 / 1.5, s, 6);
    }

    [Fact]
    public void ActualPixelsCentersWhenSmallerThanHost()
    {
        Assert.True(RemoteFit.TryComputeActualPixels(1000, 800, 400, 200, 0, 0,
            out var s, out var ox, out var oy, out var overflow));

        Assert.False(overflow);
        Assert.Equal(300, ox, 6);
        Assert.Equal(300, oy, 6);
        Assert.Equal(1.0, s, 6);
    }

    [Fact]
    public void ActualPixelsClampsPanSoNoEdgeIsExposed()
    {
        // 宿主 1000、画面 1600:平移只能在 [-600, 0] 里
        Assert.True(RemoteFit.TryComputeActualPixels(1000, 800, 1600, 900, 500, -5000,
            out _, out var ox, out var oy, out var overflow));

        Assert.True(overflow);
        Assert.Equal(0, ox, 6);    // 往右拖过头 → 钉在 0
        Assert.Equal(-100, oy, 6); // 往下拖过头 → 钉在 hostH - contentH
    }

    [Fact]
    public void ActualPixelsKeepsMouseMappingConsistent()
    {
        // 摆放和鼠标换算同一套口径:用 TryToRemoteScaled 验互逆
        const double hostW = 1000, hostH = 800;
        const int cw = 1600, ch = 900;
        Assert.True(RemoteFit.TryComputeActualPixels(hostW, hostH, cw, ch, -200, -50,
            out var s, out var ox, out var oy, out _));

        Assert.True(RemoteFit.TryToRemoteScaled(s, ox, oy, cw, ch, ox + 100.5, oy + 200.5,
            out var x, out var y));
        Assert.Equal(100, x);
        Assert.Equal(200, y);
    }

    [Fact]
    public void ActualPixelsRejectsInvalidInput()
    {
        Assert.False(RemoteFit.TryComputeActualPixels(1000, 800, 0, 900, 0, 0,
            out _, out _, out _, out _));
        Assert.False(RemoteFit.TryComputeActualPixels(0, 800, 1600, 900, 0, 0,
            out _, out _, out _, out _));
        Assert.False(RemoteFit.TryComputeActualPixels(1000, 800, 1600, 900, 0, 0,
            out _, out _, out _, out _, dpi: 0));
    }
}
