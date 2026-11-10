using System.Diagnostics;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 首屏覆盖图(RemotePane 用来判断「画面还差多少没画到」「画面静止了没」)。
///
/// 这套逻辑是为了解决「画面一块一块往上爬」:服务端把整屏拆成 64x64 的小块
/// 一块块发过来,客户端要等画面真正画完再整屏呈现,才和 mstsc 的观感一致。
///
/// 【关键:几何覆盖会骗人】
///
/// 实测 198.51.100.59 的服务端会先把整屏铺成纯色块(黑、Windows accent 蓝),
/// 再把真实内容一块块盖回来。纯色块几何上把整屏盖得严严实实,
/// 所以「覆盖到 100%」在纯色块到齐时就成立 —— 首屏被误判成完成,
/// 用户看到的是一整片纯色底 + 内容往上爬。
///
/// 纯色块用几何办法区分不出来,但时间能区分:真内容后到,盖完画面就静止了。
/// 所以判据必须是「所有格子都 N 毫秒没被碰过」。
/// </summary>
public class RdpScreenCoverageTests
{
    [Fact]
    public void FreshScreenIsEmpty()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        Assert.Equal(16 * 12, coverage.TotalBlocks);   // 1024/64 x 768/64
        Assert.Equal(0, coverage.CoveredBlocks);
        Assert.False(coverage.Complete);
        Assert.Equal(0, coverage.Ratio);
    }

    [Fact]
    public void MarkOneTileCoversOneBlock()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        coverage.Mark(0, 0, 63, 63, 1000);

        Assert.Equal(1, coverage.CoveredBlocks);
        Assert.False(coverage.Complete);
    }

    [Fact]
    public void MarkingSameBlockTwiceDoesNotDoubleCount()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        coverage.Mark(0, 0, 63, 63, 1000);
        coverage.Mark(10, 10, 40, 40, 2000);   // 同一块里的一小块

        Assert.Equal(1, coverage.CoveredBlocks);
    }

    [Fact]
    public void FullScreenTileByTileCompletesExactlyOnce()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        // 按服务端的实际分块粒度(64x64)一块块铺满。
        var blocks = 16 * 12;
        var done = 0;
        for (var y = 0; y < 768; y += 64)
        {
            for (var x = 0; x < 1024; x += 64)
            {
                coverage.Mark(x, y, x + 63, y + 63, 1000 + done);
                done++;
                // 最后一块之前都不该算齐。
                Assert.Equal(done == blocks, coverage.Complete);
            }
        }

        Assert.True(coverage.Complete);
        Assert.Equal(blocks, coverage.CoveredBlocks);
        Assert.Equal(1.0, coverage.Ratio);
    }

    [Fact]
    public void TileSpanningTwoBlocksCoversBoth()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        // 横跨两块边界的一整行(实际服务端就会发这种)。
        coverage.Mark(0, 0, 127, 63, 1000);

        Assert.Equal(2, coverage.CoveredBlocks);
    }

    [Fact]
    public void OutOfRangeRectIsClampedNotCrashing()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        // 越过屏幕右边和下边的矩形不能越界。
        coverage.Mark(1000, 700, 2000, 2000, 1000);

        Assert.True(coverage.CoveredBlocks > 0);
        Assert.True(coverage.CoveredBlocks <= coverage.TotalBlocks);
    }

    [Fact]
    public void ResetClearsProgress()
    {
        var coverage = new RdpScreenCoverage(1024, 768);
        coverage.Mark(0, 0, 1023, 767, 1000);
        Assert.True(coverage.Complete);

        coverage.Reset(1024, 768);

        Assert.False(coverage.Complete);
        Assert.Equal(0, coverage.CoveredBlocks);
    }

    [Fact]
    public void ResetToDifferentSizeRecomputesGrid()
    {
        var coverage = new RdpScreenCoverage(1024, 768);
        coverage.Mark(0, 0, 1023, 767, 1000);
        Assert.True(coverage.Complete);

        // 改成小一号的屏幕:格子数要跟着变,不能沿用旧的。
        coverage.Reset(640, 480);

        Assert.Equal(10 * 8, coverage.TotalBlocks);
        Assert.False(coverage.Complete);
        Assert.Equal(0, coverage.CoveredBlocks);
    }

    [Fact]
    public void NonMultipleOfBlockSizeStillCoversEdge()
    {
        // 1000x700:最后一块是残块,也得能标上,不然首屏永远等不齐。
        var coverage = new RdpScreenCoverage(1000, 700);

        Assert.Equal(16 * 11, coverage.TotalBlocks);

        for (var y = 0; y < 700; y += 64)
            for (var x = 0; x < 1000; x += 64)
                coverage.Mark(x, y, Math.Min(x + 63, 999), Math.Min(y + 63, 699), 1000);

        Assert.True(coverage.Complete);
    }

    // ---- 静默检测:本次修复的核心 ----

    [Fact]
    public void EmptyScreenIsNeverQuiet()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        // 一格都没画过,不能算「静止」—— 那会把空画面放出去。
        Assert.False(coverage.IsQuiet(10_000, 150));
    }

    [Fact]
    public void ScreenIsNotQuietWhileTilesKeepArriving()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        // 铺满全屏,但「刚刚」还在更新 —— 画面正在动,不能上屏。
        for (var y = 0; y < 768; y += 64)
            for (var x = 0; x < 1024; x += 64)
                coverage.Mark(x, y, x + 63, y + 63, 10_000);

        Assert.True(coverage.Complete);
        Assert.False(coverage.IsQuiet(10_050, 150));
    }

    [Fact]
    public void ScreenBecomesQuietAfterQuietWindow()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        for (var y = 0; y < 768; y += 64)
            for (var x = 0; x < 1024; x += 64)
                coverage.Mark(x, y, x + 63, y + 63, 10_000);

        // 过了静默期:画面没再变,算静止。
        Assert.True(coverage.IsQuiet(10_151, 150));
        Assert.False(coverage.IsQuiet(10_100, 150));
    }

    [Fact]
    public void SolidPlaceholderDoesNotBlockQuietDetection()
    {
        // 这是本次修复的核心场景:
        // 服务端先铺满整屏纯色块(t=1000),再把真内容盖回来(t=5000)。
        // 真内容盖完后画面静止,应该判定为「可以呈现」。
        var coverage = new RdpScreenCoverage(1024, 768);

        // 第一批:纯色占位,几何上把整屏铺满。
        for (var y = 0; y < 768; y += 64)
            for (var x = 0; x < 1024; x += 64)
                coverage.Mark(x, y, x + 63, y + 63, 1_000);

        // 纯色块到齐 → 几何覆盖已经 100%。
        Assert.True(coverage.Complete);

        // 但画面还在变(真内容正在盖回来),所以不静止。
        Assert.False(coverage.IsQuiet(1_100, 150));

        // 真内容盖回来。
        for (var y = 0; y < 768; y += 64)
            for (var x = 0; x < 1024; x += 64)
                coverage.Mark(x, y, x + 63, y + 63, 5_000);

        // 盖完之后静止了 → 可以呈现完整画面。
        Assert.True(coverage.IsQuiet(5_151, 150));
    }

    [Fact]
    public void PartialContentUpdateKeepsScreenUnquiet()
    {
        // 已经在正常会话里(首屏早就过了),此时用户动了一下鼠标:
        // 画面有变化,但屏幕整体仍然是「静止」的。
        // 静默检测只看「有没有格子被碰过」,不要求所有格子都被碰过。
        var coverage = new RdpScreenCoverage(1024, 768);

        for (var y = 0; y < 768; y += 64)
            for (var x = 0; x < 1024; x += 64)
                coverage.Mark(x, y, x + 63, y + 63, 1_000);

        // 只有一格后来被更新了 —— 画面在动,不静止。
        coverage.Mark(0, 0, 63, 63, 5_000);
        Assert.False(coverage.IsQuiet(5_100, 150));

        // 静默期过了又变静。
        Assert.True(coverage.IsQuiet(5_151, 150));
    }

    [Fact]
    public void CountTouchedSinceCountsOnlyRecentlyTouchedBlocks()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        for (var y = 0; y < 768; y += 64)
            for (var x = 0; x < 1024; x += 64)
                coverage.Mark(x, y, x + 63, y + 63, 1_000);

        Assert.Equal(0, coverage.CountTouchedSince(2_000));

        coverage.Mark(0, 0, 63, 63, 5_000);
        Assert.Equal(1, coverage.CountTouchedSince(2_000));
    }

    [Fact]
    public void ResetClearsTouchTimestamps()
    {
        var coverage = new RdpScreenCoverage(1024, 768);
        for (var y = 0; y < 768; y += 64)
            for (var x = 0; x < 1024; x += 64)
                coverage.Mark(x, y, x + 63, y + 63, 1_000);

        coverage.Reset(1024, 768);

        // 重置之后不该还记得刚才那些更新时刻,否则新会话一上来就被判成「早就不动了」。
        Assert.False(coverage.IsQuiet(2_000, 150));
    }

    // ---- 自适应静默期 ----

    [Fact]
    public void AdaptiveQuietStartsAtBaseValue()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        // 还没学到任何节奏,静默期就是基础值。
        Assert.Equal(1000, coverage.AdaptiveQuietTicks(1000));
    }

    [Fact]
    public void AdaptiveQuietGrowsWithObservedBatchGap()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        // 第一批铺满全屏。
        for (var y = 0; y < 768; y += 64)
            for (var x = 0; x < 1024; x += 64)
                coverage.Mark(x, y, x + 63, y + 63, 1_000);

        // 第二批隔了很久才到 —— 记下了这个批次空档。
        for (var y = 0; y < 768; y += 64)
            for (var x = 0; x < 1024; x += 64)
                coverage.Mark(x, y, x + 63, y + 63, 1_800);

        // 静默期要盖得住这个空档(乘 1.5 留余量),而且不低于基础值。
        var adaptive = coverage.AdaptiveQuietTicks(100);
        Assert.True(adaptive >= 800 * 1.5, $"静默期 {adaptive} 应盖得住 800ms 的批次空档");
        Assert.True(adaptive > 1_000, "学到的节奏应该把静默期抬过基础值");
    }

    [Fact]
    public void AdaptiveQuietGrowsWithObservedCellGap()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        // 只有一格被反复画,间隔很长。
        coverage.Mark(0, 0, 63, 63, 1_000);
        coverage.Mark(0, 0, 63, 63, 2_000);

        var adaptive = coverage.AdaptiveQuietTicks(100);
        Assert.True(adaptive >= 1_000 * 1.5, $"静默期 {adaptive} 应盖得住 1000ms 的单格间隔");
    }

    [Fact]
    public void AdaptiveQuietIsCapped()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        // 荒谬的间隔(比如网络卡了一分钟)也不能让静默期无限涨。
        coverage.Mark(0, 0, 63, 63, 1_000);
        coverage.Mark(0, 0, 63, 63, 1_000 + (long)(60 * Stopwatch.Frequency));

        var adaptive = coverage.AdaptiveQuietTicks(100);
        var cap = (long)(1.2 * Stopwatch.Frequency);
        Assert.True(adaptive <= cap, $"静默期 {adaptive} 不该超过上限 {cap}");
    }

    [Fact]
    public void AdaptiveQuietNeverDropsBelowBase()
    {
        var coverage = new RdpScreenCoverage(1024, 768);

        // 贴片来得再密,静默期也不该低于基础值。
        for (var i = 0; i < 50; i++)
            coverage.Mark(0, 0, 63, 63, 1_000 + i);

        Assert.Equal(2000, coverage.AdaptiveQuietTicks(2000));
    }
}
