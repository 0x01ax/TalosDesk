using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Yuv420ToBgra 提速(色度乘积块级共享 + 大帧按行并行)的位精确回归:
/// 优化版必须与标量参考实现逐字节一致 —— double 结合顺序变了,
/// 个别像素会差 1,那种「看着没问题」的偏色最难查,所以这里钉死。
/// </summary>
public class YuvConversionTests
{
    /// <summary>优化前的标量实现,原样保留作参照(BT.709 全范围,NV12 交错色度)。</summary>
    private static byte[] Reference(byte[] nv12, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        var uvOffset = width * height;
        var chromaWidth = width / 2;

        for (var y = 0; y < height; y++)
        {
            var row = y * width;
            var chromaRow = (y / 2) * chromaWidth * 2;
            for (var x = 0; x < width; x++)
            {
                var yy = nv12[row + x];
                var chroma = uvOffset + chromaRow + (x / 2) * 2;
                var u = nv12[chroma] - 128;
                var v = nv12[chroma + 1] - 128;

                var r = yy + 1.5748 * v;
                var g = yy - 0.1873 * u - 0.4681 * v;
                var b = yy + 1.8556 * u;

                var i = (row + x) * 4;
                bgra[i] = (byte)Math.Clamp(b, 0, 255);
                bgra[i + 1] = (byte)Math.Clamp(g, 0, 255);
                bgra[i + 2] = (byte)Math.Clamp(r, 0, 255);
                bgra[i + 3] = 0xFF;
            }
        }
        return bgra;
    }

    [Theory]
    [InlineData(16, 16)]     // 最小块
    [InlineData(64, 32)]     // 小帧,顺序路径
    [InlineData(63, 31)]     // 奇数宽高,走最后一列/最后一行尾巴
    [InlineData(320, 240)]   // 76800 像素,并行路径
    [InlineData(640, 360)]   // 并行 + 多行
    public void OptimizedMatchesScalarReferenceByteForByte(int width, int height)
    {
        // 随机 Y/U/V 覆盖全值域,钳位边界(0/255)也会被踩到。
        // 奇数尺寸时色度索引会多读一格(标量版固有行为),缓冲留足余量。
        var nv12 = new byte[width * height * 3 / 2 + 64];
        new Random(width * 31 + height).NextBytes(nv12);

        var expected = Reference(nv12, width, height);
        var actual = MediaFoundationH264.Yuv420ToBgra(nv12, width, height);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ExtremeChromaClampsIdentically()
    {
        // 全 0 / 全 255 的极端帧:每个通道都顶到钳位边界。
        foreach (var fill in new byte[] { 0, 255 })
        {
            var nv12 = new byte[64 * 64 * 3 / 2];
            Array.Fill(nv12, fill);
            Assert.Equal(Reference(nv12, 64, 64), MediaFoundationH264.Yuv420ToBgra(nv12, 64, 64));
        }
    }
}