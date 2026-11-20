using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 终端滚动滑块的几何计算。
///
/// 【★ 这组测试钉的是一个真实崩溃】
/// 窗格被压得很矮(分屏/拖窗口)时轨道不足 24px,旧算法硬给 24px 的最小滑块,
/// 滑块比轨道还长 → 可滑动距离是负数 → Math.Clamp(值, 0, 负数) 直接抛
/// ArgumentException,渲染定时器里一抛就是全局崩溃(线上日志抓到过)。
/// 现在滑块先收进轨道内、距离保底 0,这里把边界钉住。
/// </summary>
public class TerminalScrollGeometryTests
{
    [Theory]
    [InlineData(10)]   // 比最小滑块矮得多
    [InlineData(23.9)] // 刚好差一点到 24
    [InlineData(1)]    // 几乎被压没
    public void ShortTrackNeverThrowsAndThumbFits(double trackHeight)
    {
        var (thumb, y) = TerminalControl.ScrollThumbGeometry(trackHeight, rows: 24, total: 200, top: 100);

        Assert.InRange(thumb, 0, trackHeight);
        Assert.InRange(y, 0, Math.Max(0, trackHeight - thumb));
    }

    [Fact]
    public void NormalTrackMapsTopToThumbPosition()
    {
        // 轨道 600、24 行视口、240 行总量:滑块 60,可滑 540。
        var (thumb, atTop) = TerminalControl.ScrollThumbGeometry(600, 24, 240, top: 0);
        Assert.Equal(60, thumb);
        Assert.Equal(0, atTop);

        var (_, atBottom) = TerminalControl.ScrollThumbGeometry(600, 24, 240, top: 216);
        Assert.Equal(540, atBottom);

        var (_, middle) = TerminalControl.ScrollThumbGeometry(600, 24, 240, top: 108);
        Assert.Equal(270, middle);
    }

    [Fact]
    public void NoHistoryKeepsThumbAtTop()
    {
        var (_, y) = TerminalControl.ScrollThumbGeometry(600, rows: 24, total: 24, top: 0);
        Assert.Equal(0, y);
    }
}