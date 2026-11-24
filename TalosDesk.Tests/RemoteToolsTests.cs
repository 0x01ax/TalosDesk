using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 视觉操作链路的坐标口径:截屏缩到 1600 后,模型给的坐标要能还原回原始分辨率。
/// 截屏/视觉调用本身碰 UI 与网络,这里只钉纯换算。
/// </summary>
public class RemoteToolsTests
{
    [Theory]
    [InlineData(100, 50, 1920, 120, 60)]   // 1920 → 1600,比例 1.2
    [InlineData(800, 450, 1600, 800, 450)] // 恰好 1600,不缩
    [InlineData(100, 50, 1280, 100, 50)]   // 小屏原样
    [InlineData(1600, 900, 3200, 3200, 1800)] // 4K 翻倍还原
    [InlineData(0, 0, 2560, 0, 0)]
    public void ClickCoordinatesScaleBackToNativePixels(int x, int y, int width, int ex, int ey)
    {
        var (rx, ry) = RemoteTools.ScaleBack(x, y, width);
        Assert.Equal(ex, rx);
        Assert.Equal(ey, ry);
    }

    [Fact]
    public void ZeroWidthIsPassedThrough()
    {
        var (x, y) = RemoteTools.ScaleBack(10, 20, 0);
        Assert.Equal((10, 20), (x, y));
    }

    [Fact]
    public void VisionToolsCoverScreenshotClickTypeKey()
    {
        Assert.Equal(
            new[] { "remote_screenshot", "remote_click", "remote_type", "remote_key", "remote_scroll", "remote_drag" },
            RemoteTools.Specs.Select(s => s.Name));
    }
}