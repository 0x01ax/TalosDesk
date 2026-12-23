using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>画面静止后的自愈刷新判定:什么时候该补重绘、补哪块、什么时候不该。</summary>
public class RdpIdleHealPolicyTests
{
    private static void Feed(
        RdpIdleHealPolicy p, long startMs, int frames, int gapMs,
        int x, int y, int width, int height)
    {
        for (var i = 0; i < frames; i++)
            p.OnFrame(startMs + i * gapMs, x, y, width, height);
    }

    [Fact]
    public void SingleLargeFrameThenIdleTriggersWithRect()
    {
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 100, 200, 400, 300);

        Assert.False(p.TryTakeIdleRefresh(10_000 + 100, out _, out _));     // 还没静够
        Assert.True(p.TryTakeIdleRefresh(10_000 + RdpIdleHealPolicy.IdleDelayMs + 100,
            out var frames, out var rect));
        Assert.Equal(1, frames);
        Assert.Equal(new GfxRect(100, 200, 400, 300), rect);

        // 同一波只补一次,之后安静多久都不再触发(回波帧本身也不开新波)。
        var healAt = 10_000 + RdpIdleHealPolicy.IdleDelayMs + 100;
        Assert.False(p.TryTakeIdleRefresh(healAt + 5000, out _, out _));
        p.OnFrame(healAt + 200, 100, 200, 400, 300);
        Assert.False(p.TryTakeIdleRefresh(healAt + 200 + RdpIdleHealPolicy.IdleDelayMs + 100, out _, out _));
    }

    [Fact]
    public void LongMinimizeAnimationBurstTriggersOnUnionRect()
    {
        // 1.1.90 的回归现场:最小化动画能连续上千帧,旧判据 MaxBurstFrames=45 直接放过。
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 0, 1280, 800);
        for (var i = 1; i < 600; i++)
        {
            p.OnFrame(10_000 + i * 16, 128, 192, 1024, 608);
            if (i % 100 == 0)
                Assert.False(p.TryTakeIdleRefresh(10_000 + i * 16 + 100, out _, out _));
        }

        var last = 10_000 + 599 * 16;
        Assert.False(p.TryTakeIdleRefresh(last + 200, out _, out _));       // 还在动
        Assert.True(p.TryTakeIdleRefresh(last + RdpIdleHealPolicy.IdleDelayMs + 100,
            out var frames, out var rect));
        Assert.Equal(600, frames);
        Assert.Equal(new GfxRect(0, 0, 1280, 800), rect);
    }

    [Fact]
    public void SlowAnimationFramesStillTrigger()
    {
        // 动画帧间隔 100ms(超过 1.1.90 的 40ms 波阈值)也属于同一波,不能漏。
        var p = new RdpIdleHealPolicy();
        Feed(p, 10_000, 20, 100, 64, 64, 320, 240);
        var last = 10_000 + 19 * 100;
        Assert.True(p.TryTakeIdleRefresh(last + RdpIdleHealPolicy.IdleDelayMs + 100,
            out var frames, out var rect));
        Assert.Equal(20, frames);
        Assert.Equal(new GfxRect(64, 64, 320, 240), rect);
    }

    [Fact]
    public void SmallUpdatesNeverTrigger()
    {
        // 打字/光标闪烁/时钟:单帧脏区远小于阈值,每个静默周期后都应被丢掉、不累积。
        var p = new RdpIdleHealPolicy();
        for (var i = 0; i < 40; i++)
        {
            var t = 10_000 + i * 700;
            p.OnFrame(t, 300, 300, 16, 16);
            Assert.False(p.TryTakeIdleRefresh(t + RdpIdleHealPolicy.IdleDelayMs + 10, out _, out _));
        }
    }

    [Fact]
    public void SmallFramesInDifferentPlacesDoNotAddUp()
    {
        // 两拨小改动并集很大,但单帧面积都不够,不应触发(否则拖滚动条每帧都刷)。
        var p = new RdpIdleHealPolicy();
        for (var i = 0; i < 10; i++)
            p.OnFrame(10_000 + i * 16, i * 100, 0, 40, 40);
        Assert.False(p.TryTakeIdleRefresh(10_000 + 9 * 16 + RdpIdleHealPolicy.IdleDelayMs + 100,
            out _, out _));
    }

    [Fact]
    public void EchoFramesInsideHealedRectDoNotRetrigger()
    {
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 0, 1280, 800);
        var healAt = 10_000 + RdpIdleHealPolicy.IdleDelayMs + 100;
        Assert.True(p.TryTakeIdleRefresh(healAt, out _, out _));

        // 刷新回来的多帧(覆盖/落在刷新区域内)都不能开新一波。
        p.OnFrame(healAt + 20, 0, 0, 1280, 800);
        p.OnFrame(healAt + 40, 100, 100, 400, 300);
        Assert.False(p.TryTakeIdleRefresh(healAt + 40 + RdpIdleHealPolicy.IdleDelayMs + 100,
            out var frames, out _));
        Assert.Equal(0, frames);
    }

    [Fact]
    public void EchoWindowExpiresThenLaterAnimationTriggers()
    {
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 0, 1280, 800);
        var healAt = 10_000 + RdpIdleHealPolicy.IdleDelayMs + 100;
        Assert.True(p.TryTakeIdleRefresh(healAt, out _, out _));

        // 回包窗口与冷却都过去之后,同区域的新动画应重新触发。
        var later = healAt + RdpIdleHealPolicy.EchoWindowMs + RdpIdleHealPolicy.MinIntervalMs;
        Feed(p, later, 5, 16, 0, 0, 640, 480);
        var last = later + 4 * 16;
        Assert.True(p.TryTakeIdleRefresh(last + RdpIdleHealPolicy.IdleDelayMs + 100,
            out var frames, out var rect));
        Assert.Equal(5, frames);
        Assert.Equal(new GfxRect(0, 0, 640, 480), rect);
    }

    [Fact]
    public void AnimationInsideCooldownIsDelayedNotDropped()
    {
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 0, 300, 300);
        var healAt = 10_000 + RdpIdleHealPolicy.IdleDelayMs + 100;
        Assert.True(p.TryTakeIdleRefresh(healAt, out _, out _));

        // 冷却期内在刷新区域之外又来一波动画。
        Feed(p, healAt + 200, 4, 16, 900, 600, 300, 300);
        var last = healAt + 200 + 3 * 16;
        Assert.False(p.TryTakeIdleRefresh(last + RdpIdleHealPolicy.IdleDelayMs + 100, out _, out _));

        // 冷却一到就补发,这一波不会被永久跳过。
        var afterCooldown = healAt + RdpIdleHealPolicy.MinIntervalMs + 100;
        Assert.True(p.TryTakeIdleRefresh(afterCooldown, out var frames, out var rect));
        Assert.Equal(4, frames);
        Assert.Equal(new GfxRect(900, 600, 300, 300), rect);
    }

    [Fact]
    public void ContinuousUpdatesOnlyTriggerAfterTheyStop()
    {
        // 视频/长拖拽:一直在动时不补;停下来之后补一次该区域。
        var p = new RdpIdleHealPolicy();
        var t = 10_000L;
        for (var i = 0; i < 600; i++)
        {
            p.OnFrame(t, 0, 0, 1280, 800);
            if (i % 60 == 0)
                Assert.False(p.TryTakeIdleRefresh(t + 100, out _, out _));
            t += 16;
        }

        var last = t - 16;
        Assert.True(p.TryTakeIdleRefresh(last + RdpIdleHealPolicy.IdleDelayMs + 100,
            out var frames, out var rect));
        Assert.Equal(600, frames);
        Assert.Equal(new GfxRect(0, 0, 1280, 800), rect);
    }

    [Fact]
    public void CaretBlinkSmallFramesDoNotPostponeIdleHeal()
    {
        // 真机现场:记事本开着时光标每 ~530ms 闪一次(小块脏区),旧判定把静止
        // 时钟一直往前顶,自愈永不到点。小块不能推迟大改动之后的静止。
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 0, 1280, 800);
        for (var i = 0; i < 20; i++)
        {
            var t = 10_000 + 200 + i * 530;
            p.OnFrame(t, 100, 100, 2, 20);
            if (i == 1)
            {
                // 大帧之后 730ms、光标又闪了两次:依然算静够了,照常补发。
                Assert.True(p.TryTakeIdleRefresh(t + 20, out var frames, out var rect));
                Assert.Equal(3, frames);    // 大帧 + 10 200、10 730 两次光标闪烁
                Assert.Equal(new GfxRect(0, 0, 1280, 800), rect);
            }
        }

        // 补发之后只剩光标闪烁,不应再反复补发。
        Assert.False(p.TryTakeIdleRefresh(10_000 + 200 + 19 * 530 + 650 + 100, out _, out _));
    }

    [Fact]
    public void RealAnimationRightAfterHealStillTriggers()
    {
        // 回包窗口只有几百毫秒:补发后不到一秒用户真的最小化/关窗,这一波动画
        // 不能当成回包吞掉。
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 0, 1280, 800);
        var healAt = 10_000 + RdpIdleHealPolicy.IdleDelayMs + 100;
        Assert.True(p.TryTakeIdleRefresh(healAt, out _, out _));

        var animAt = healAt + RdpIdleHealPolicy.EchoWindowMs + 200;
        Feed(p, animAt, 5, 16, 0, 0, 900, 700);
        var last = animAt + 4 * 16;
        var checkAt = Math.Max(last + RdpIdleHealPolicy.IdleDelayMs + 100,
            healAt + RdpIdleHealPolicy.MinIntervalMs + 100);
        Assert.True(p.TryTakeIdleRefresh(checkAt, out var frames, out var rect));
        Assert.Equal(5, frames);
        Assert.Equal(new GfxRect(0, 0, 900, 700), rect);
    }

    [Fact]
    public void UnionRectCoversAllChangedRegions()
    {
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 100, 100, 200, 200);
        p.OnFrame(10_016, 600, 400, 200, 200);
        Assert.True(p.TryTakeIdleRefresh(10_016 + RdpIdleHealPolicy.IdleDelayMs + 100,
            out var frames, out var rect));
        Assert.Equal(2, frames);
        Assert.Equal(new GfxRect(100, 100, 700, 500), rect);
    }
}
