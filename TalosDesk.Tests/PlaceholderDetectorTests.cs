using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 占位屏判别。
///
/// 这是「画面一块一块往上爬」的最后一道防线:
/// 服务端会先把整屏铺成纯色块,再把真实内容盖回来。
/// 纯色块用几何覆盖的办法区分不出来(它把整屏盖得严严实实),
/// 颜色检测只是启发式，真实纯色桌面由 RDP 的主动重绘复核测试另行覆盖。
/// </summary>
public class PlaceholderDetectorTests
{
    /// <summary>造一块纯色画面。</summary>
    private static byte[] Solid(int width, int height, byte r, byte g, byte b)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = 255;
        }

        return pixels;
    }

    [Fact]
    public void SolidBlackScreenIsPlaceholder()
    {
        var pixels = Solid(1444, 810, 0, 0, 0);

        Assert.Equal(1.0, PlaceholderDetector.DominantColorRatio(pixels, 1444, 810), 6);
        Assert.True(PlaceholderDetector.IsPlaceholder(pixels, 1444, 810));
    }

    [Fact]
    public void SolidAccentBlueScreenIsPlaceholder()
    {
        // 实测 .59 的服务端用的第二种占位色。
        var pixels = Solid(1444, 810, 0x1C, 0x5A, 0x9E);

        Assert.True(PlaceholderDetector.IsPlaceholder(pixels, 1444, 810));
    }

    [Fact]
    public void RealDesktopIsNotPlaceholder()
    {
        // 造一块「有壁纸渐变 + 一个窗口」的画面,模拟真实桌面。
        const int w = 1444, h = 810;
        var pixels = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var o = (y * w + x) * 4;
                // 渐变底色。
                var v = (byte)(30 + (y * 120 / h));
                pixels[o] = v;
                pixels[o + 1] = v;
                pixels[o + 2] = v;
                pixels[o + 3] = 255;
            }
        }

        // 中间开一块白窗口。
        for (var y = 200; y < 600; y++)
        {
            for (var x = 400; x < 1000; x++)
            {
                var o = (y * w + x) * 4;
                pixels[o] = 242;
                pixels[o + 1] = 242;
                pixels[o + 2] = 242;
            }
        }

        var ratio = PlaceholderDetector.DominantColorRatio(pixels, w, h);

        Assert.False(PlaceholderDetector.IsPlaceholder(pixels, w, h));
        Assert.True(ratio < 0.98, $"真实画面的主色占比 {ratio:P1} 不该被判成占位屏");
    }

    [Fact]
    public void MostlySolidScreenStillCountsAsPlaceholder()
    {
        // 占位屏 100% 纯色;哪怕掺进一点点别的颜色,也还是占位屏。
        const int w = 100, h = 100;
        var pixels = Solid(w, h, 0, 0, 0);
        pixels[0] = 255;   // 一个白点

        Assert.True(PlaceholderDetector.IsPlaceholder(pixels, w, h));
    }

    [Fact]
    public void EmptyBufferIsTreatedAsPlaceholder()
    {
        // 没有画面时保守一点:宁可当成占位屏(不放行),也别放一张空白。
        Assert.True(PlaceholderDetector.IsPlaceholder(Array.Empty<byte>(), 0, 0));
        Assert.True(PlaceholderDetector.IsPlaceholder(null!, 100, 100));
    }
}
