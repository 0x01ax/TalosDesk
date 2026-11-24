using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Lanczos 预缩放器的用例。预缩放是 VNC 清晰度的最后一环:缩错了(亮度漂移、
/// 区域映射漏 tap)用户看到的就是花屏/暗边,所以这里钉三件事:
/// 恒等、保亮度、区域映射不漏滤波脚印。
/// </summary>
public class RemoteScalerTests
{
    private static byte[] Solid(int w, int h, byte b, byte g, byte r, byte a = 255)
    {
        var buf = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            buf[i * 4] = b;
            buf[i * 4 + 1] = g;
            buf[i * 4 + 2] = r;
            buf[i * 4 + 3] = a;
        }
        return buf;
    }

    private static byte[] Region(byte[] dst, int rw, int rh, int x, int y)
    {
        var o = ((y * rw) + x) * 4;
        return dst[o..(o + 4)];
    }

    [Fact]
    public void ScaleOneIsIdentity()
    {
        var src = Solid(16, 12, 10, 200, 30);
        var scaler = new LanczosScaler(16, 12, 1.0);
        var dst = new byte[16 * 12 * 4];

        scaler.RescaleRegion(src, 16 * 4, dst, 16 * 4, 0, 0, 15, 11);

        Assert.Equal(src, dst);
    }

    [Fact]
    public void AnisotropicScaleUsesSeparateAxisRatios()
    {
        // VNC 固定分辨率整窗适配:横向缩小、纵向放大,两个轴必须各算各的。
        var scaler = new LanczosScaler(160, 90, 0.5, 1.2);

        Assert.Equal(80, scaler.DstWidth);
        Assert.Equal(108, scaler.DstHeight);
        Assert.Equal(0.5, scaler.ScaleX);
        Assert.Equal(1.2, scaler.ScaleY);
    }

    [Fact]
    public void UniformColorStaysUniformWhenUpscaled()
    {
        // 归一化权重的意义:纯色放大不能出现亮度漂移或边缘暗边。
        var src = Solid(32, 24, 40, 50, 60);
        var scaler = new LanczosScaler(32, 24, 1.375);
        var dst = new byte[scaler.DstWidth * scaler.DstHeight * 4];

        scaler.RescaleRegion(src, 32 * 4, dst, scaler.DstWidth * 4,
            0, 0, scaler.DstWidth - 1, scaler.DstHeight - 1);

        for (var y = 0; y < scaler.DstHeight; y++)
            for (var x = 0; x < scaler.DstWidth; x++)
            {
                var p = Region(dst, scaler.DstWidth, scaler.DstHeight, x, y);
                Assert.Equal(40, p[0]);
                Assert.Equal(50, p[1]);
                Assert.Equal(60, p[2]);
                Assert.Equal(255, p[3]);
            }
    }

    [Fact]
    public void UniformColorStaysUniformWhenDownscaled()
    {
        var src = Solid(64, 48, 7, 8, 9);
        var scaler = new LanczosScaler(64, 48, 0.5);
        var dst = new byte[scaler.DstWidth * scaler.DstHeight * 4];

        scaler.RescaleRegion(src, 64 * 4, dst, scaler.DstWidth * 4,
            0, 0, scaler.DstWidth - 1, scaler.DstHeight - 1);

        for (var i = 0; i < scaler.DstWidth * scaler.DstHeight; i++)
        {
            Assert.Equal(7, dst[i * 4]);
            Assert.Equal(8, dst[i * 4 + 1]);
            Assert.Equal(9, dst[i * 4 + 2]);
        }
    }

    [Fact]
    public void DestRectCoversFilterFootprint()
    {
        // 源上单像素改动,受影响的目的是它映像外扩 tap 的一圈:
        // 区域映射必须至少盖住这一圈,否则脏区重缩会留下旧像素的边。
        var scaler = new LanczosScaler(100, 100, 2.0);
        var (dx0, dy0, dx1, dy1) = scaler.DestRectFor(50, 50, 50, 50);

        // 2 倍放大:源 50 映射到目的 100/101 附近,tap=3 → 至少外扩 3 个目的像素。
        Assert.True(dx0 <= 97, $"dx0={dx0} 没盖到滤波脚印左缘");
        Assert.True(dx1 >= 104, $"dx1={dx1} 没盖到滤波脚印右缘");
        Assert.True(dy0 <= 97 && dy1 >= 104);
    }

    [Fact]
    public void DestRectClampsToCanvas()
    {
        var scaler = new LanczosScaler(64, 64, 1.5);

        var (dx0, dy0, dx1, dy1) = scaler.DestRectFor(0, 0, 63, 63);

        Assert.Equal(0, dx0);
        Assert.Equal(0, dy0);
        Assert.Equal(scaler.DstWidth - 1, dx1);
        Assert.Equal(scaler.DstHeight - 1, dy1);
    }

    [Fact]
    public void EdgePixelDoesNotBleedBlack()
    {
        // 边界夹取的意义:最右列脏区重缩后不能因为采样出界而混进 0。
        var src = Solid(40, 40, 200, 200, 200);
        var scaler = new LanczosScaler(40, 40, 1.6);
        var (dx0, dy0, dx1, dy1) = scaler.DestRectFor(39, 0, 39, 39);
        var rw = dx1 - dx0 + 1;
        var rh = dy1 - dy0 + 1;
        var dst = new byte[rw * rh * 4];

        scaler.RescaleRegion(src, 40 * 4, dst, rw * 4, dx0, dy0, dx1, dy1);

        for (var y = 0; y < rh; y++)
        {
            var p = Region(dst, rw, rh, rw - 1, y);
            Assert.Equal(200, p[0]);
            Assert.Equal(200, p[1]);
            Assert.Equal(200, p[2]);
        }
    }

    private static byte[] Pattern(int w, int h)
    {
        var buf = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var o = (y * w + x) * 4;
                buf[o] = (byte)((x * 7 + y * 13) % 256);
                buf[o + 1] = (byte)((x * 3 + y * 29) % 256);
                buf[o + 2] = (byte)((x * 11 + y * 5) % 256);
                buf[o + 3] = 255;
            }
        return buf;
    }

    [Fact]
    public void ParallelFullRescaleMatchesSerialRegions()
    {
        // 大区域走多核并行(拖窗口时的整幅精修),小区域走串行 ——
        // 两条路径的结果必须逐字节一致,否则精修落地会闪一下。
        // 400x300 → 300x225 = 67500 目的像素,过了并行门槛。
        var src = Pattern(400, 300);
        var scaler = new LanczosScaler(400, 300, 0.75);
        var dw = scaler.DstWidth;
        var dh = scaler.DstHeight;
        Assert.True((long)dw * dh >= 65536, "用例尺寸必须落在并行路径");

        var whole = new byte[dw * dh * 4];
        scaler.RescaleRegion(src, 400 * 4, whole, dw * 4, 0, 0, dw - 1, dh - 1);

        // 拿几个小区域(串行路径)重缩同一份源,和整幅结果的对应子块比对。
        foreach (var (sx0, sy0, sx1, sy1) in new[] { (0, 0, 60, 40), (180, 120, 300, 220), (330, 240, 399, 299) })
        {
            var (dx0, dy0, dx1, dy1) = scaler.DestRectFor(sx0, sy0, sx1, sy1);
            var rw = dx1 - dx0 + 1;
            var rh = dy1 - dy0 + 1;
            var part = new byte[rw * rh * 4];
            scaler.RescaleRegion(src, 400 * 4, part, rw * 4, dx0, dy0, dx1, dy1);

            for (var y = 0; y < rh; y++)
                for (var x = 0; x < rw; x++)
                {
                    var got = Region(part, rw, rh, x, y);
                    var want = Region(whole, dw, dh, dx0 + x, dy0 + y);
                    Assert.Equal(want, got);
                }
        }
    }

    [Fact]
    public void ReusedBuffersDoNotLeakBetweenRegions()
    {
        // 串行临时缓冲/目的缓冲都是常驻复用的:先缩大块再缩小块,
        // 小块的结果不能被上一块的残留污染(行宽变了,tmp 布局也变了)。
        var src = Pattern(160, 120);
        var scaler = new LanczosScaler(160, 120, 0.5);
        var dw = scaler.DstWidth;
        var dh = scaler.DstHeight;

        var whole = new byte[dw * dh * 4];
        scaler.RescaleRegion(src, 160 * 4, whole, dw * 4, 0, 0, dw - 1, dh - 1);

        var (dx0, dy0, dx1, dy1) = scaler.DestRectFor(40, 30, 100, 80);
        var rw = dx1 - dx0 + 1;
        var rh = dy1 - dy0 + 1;
        var part = new byte[rw * rh * 4];
        scaler.RescaleRegion(src, 160 * 4, part, rw * 4, dx0, dy0, dx1, dy1);

        for (var y = 0; y < rh; y++)
            for (var x = 0; x < rw; x++)
                Assert.Equal(Region(whole, dw, dh, dx0 + x, dy0 + y), Region(part, rw, rh, x, y));
    }
}
