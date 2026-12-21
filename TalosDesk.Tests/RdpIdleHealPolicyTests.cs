using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>画面静止后的自愈刷新判定:什么时候该补全屏重绘、什么时候不该。</summary>
public class RdpIdleHealPolicyTests
{
    private static void FeedBurst(RdpIdleHealPolicy p, long startMs, int frames, int gapMs = 33)
    {
        for (var i = 0; i < frames; i++)
            p.OnFrame(startMs + i * gapMs);
    }

    [Fact]
    public void DenseBurstThenIdleTriggersOnce()
    {
        var p = new RdpIdleHealPolicy();
        FeedBurst(p, 10_000, 12);
        var last = 10_000 + 11 * 33;

        Assert.False(p.TryTakeIdleRefresh(last + 100, out _));     // 还没静够
        Assert.True(p.TryTakeIdleRefresh(last + 500, out var frames));
        Assert.Equal(12, frames);
        Assert.False(p.TryTakeIdleRefresh(last + 1000, out _));    // 同一轮不重复
        Assert.False(p.TryTakeIdleRefresh(last + 5000, out _));
    }

    [Fact]
    public void SparseFramesNeverTrigger()
    {
        var p = new RdpIdleHealPolicy();
        // 每分钟一个时钟帧这种:间隔远超 120ms,永远成不了一波。
        for (var i = 0; i < 30; i++)
            p.OnFrame(10_000 + i * 60_000);
        Assert.False(p.TryTakeIdleRefresh(10_000 + 29 * 60_000 + 500, out var frames));
        Assert.Equal(1, frames);
    }

    [Fact]
    public void FewFramesDoNotTrigger()
    {
        var p = new RdpIdleHealPolicy();
        FeedBurst(p, 10_000, 5);
        p.OnFrame(10_000 + 5 * 33);                                // 一共 6 帧,不够最小一波
        Assert.False(p.TryTakeIdleRefresh(10_000 + 6 * 33 + 500, out _));
    }

    [Fact]
    public void RefreshFrameDoesNotRetrigger()
    {
        var p = new RdpIdleHealPolicy();
        FeedBurst(p, 10_000, 15);
        var last = 10_000 + 14 * 33;
        Assert.True(p.TryTakeIdleRefresh(last + 500, out _));

        // 刷新回来的那一帧是孤帧(burst=1),静下来也不该再发。
        var refreshFrame = last + 700;
        p.OnFrame(refreshFrame);
        Assert.False(p.TryTakeIdleRefresh(refreshFrame + 800, out var frames));
        Assert.Equal(1, frames);
    }

    [Fact]
    public void NewBurstAfterCooldownTriggersAgain()
    {
        var p = new RdpIdleHealPolicy();
        FeedBurst(p, 10_000, 15);
        var last = 10_000 + 14 * 33;
        Assert.True(p.TryTakeIdleRefresh(last + 500, out _));

        // 冷却过后再来一波动画:允许再补一次。
        var second = last + 500 + RdpIdleHealPolicy.MinIntervalMs + 100;
        FeedBurst(p, second, 15);
        Assert.True(p.TryTakeIdleRefresh(second + 15 * 33 + 500, out _));
    }

    [Fact]
    public void SecondBurstInsideCooldownIsSkipped()
    {
        var p = new RdpIdleHealPolicy();
        FeedBurst(p, 10_000, 15);
        var last = 10_000 + 14 * 33;
        Assert.True(p.TryTakeIdleRefresh(last + 500, out _));

        // 冷却窗口内又来一波:不该再刷(但这一轮算已处理,不会补发)。
        var second = last + 600;
        FeedBurst(p, second, 15);
        Assert.False(p.TryTakeIdleRefresh(second + 15 * 33 + 500, out _));
    }

    [Fact]
    public void LongGapSplitsBurst()
    {
        var p = new RdpIdleHealPolicy();
        FeedBurst(p, 10_000, 8);
        FeedBurst(p, 10_000 + 8 * 33 + 500, 8);                   // 间隔 500ms,另起一波
        Assert.False(p.TryTakeIdleRefresh(10_000 + 16 * 33 + 500 + 500, out var frames));
        Assert.Equal(8, frames);
    }
}
