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

        // 回包窗口与同区域退避都过去之后,同区域的新动画应重新触发。
        var later = healAt + RdpIdleHealPolicy.SameRegionBackoffMs + 100;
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
        // 不能当成回包吞掉。它与上次补刷新同区域,所以要等同区域退避过去再补发 ——
        // 只延后、不丢波。
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 0, 1280, 800);
        var healAt = 10_000 + RdpIdleHealPolicy.IdleDelayMs + 100;
        Assert.True(p.TryTakeIdleRefresh(healAt, out _, out _));

        var animAt = healAt + RdpIdleHealPolicy.EchoWindowMs + 200;
        Feed(p, animAt, 5, 16, 0, 0, 900, 700);
        var last = animAt + 4 * 16;
        var checkAt = Math.Max(last + RdpIdleHealPolicy.IdleDelayMs + 100,
            healAt + RdpIdleHealPolicy.SameRegionBackoffMs + 100);
        Assert.True(p.TryTakeIdleRefresh(checkAt, out var frames, out var rect));
        Assert.Equal(5, frames);
        Assert.Equal(new GfxRect(0, 0, 900, 700), rect);
    }

    [Fact]
    public void UnionRectCoversAllChangedRegions()
    {
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 100, 100, 300, 300);
        p.OnFrame(10_016, 600, 400, 300, 300);
        Assert.True(p.TryTakeIdleRefresh(10_016 + RdpIdleHealPolicy.IdleDelayMs + 100,
            out var frames, out var rect));
        Assert.Equal(2, frames);
        Assert.Equal(new GfxRect(100, 100, 800, 600), rect);
    }

    /// <summary>
    /// 1.1.91 真机空闲日志:系统托盘区 240×96 的小更新反复触发补刷新(23040 ≥ 16384)。
    /// 新阈值是 256×256,这类小块不得触发。
    /// </summary>
    [Fact]
    public void TraySizedRepaintDoesNotTrigger()
    {
        var p = new RdpIdleHealPolicy();
        for (var round = 0; round < 5; round++)
        {
            var t = 10_000 + round * 8_000;
            Feed(p, t, 9, 16, 32, 672, 240, 96);
            Assert.False(p.TryTakeIdleRefresh(t + 8 * 16 + RdpIdleHealPolicy.IdleDelayMs + 100,
                out _, out _));
        }
    }

    /// <summary>
    /// 像素与画布完全一致的重绘(刷新回包重发同一张桌面)不能开新波,
    /// 否则慢 H.264 下回包跨秒到齐 → 冷却一到又补刷新 → 自激循环。
    /// </summary>
    [Fact]
    public void UnchangedFramesDoNotStartWave()
    {
        var p = new RdpIdleHealPolicy();
        for (var i = 0; i < 30; i++)
            p.OnFrame(10_000 + i * 16, 0, 0, 1710, 930, changed: false);

        Assert.False(p.TryTakeIdleRefresh(10_000 + 30 * 16 + RdpIdleHealPolicy.IdleDelayMs + 100,
            out _, out _));
    }

    /// <summary>unchanged 帧也不能推迟已在等待静止的大改动。</summary>
    [Fact]
    public void UnchangedFramesDoNotPostponePendingWave()
    {
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 0, 1280, 800);
        p.OnFrame(10_500, 0, 0, 1280, 800, changed: false);

        // 10 750 距大帧只有 750ms,但距 unchanged 帧只有 250ms —— 照样算静够了。
        Assert.True(p.TryTakeIdleRefresh(10_000 + RdpIdleHealPolicy.IdleDelayMs + 100,
            out var frames, out var rect));
        Assert.Equal(1, frames);
        Assert.Equal(new GfxRect(0, 0, 1280, 800), rect);
    }

    /// <summary>
    /// 刷新回包晚到(超过 300ms 回包窗口)且与刚补刷新的区域重合:冷却从
    /// MinIntervalMs 拉长到 SameRegionBackoffMs —— 普通冷却到点不补发,
    /// 退避过去后只延后不丢,仍照常补发一次。
    /// </summary>
    [Fact]
    public void SameRegionWaveAfterHealWaitsForBackoff()
    {
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 0, 1710, 930);
        var healAt = 10_000 + RdpIdleHealPolicy.IdleDelayMs + 100;
        Assert.True(p.TryTakeIdleRefresh(healAt, out _, out _));

        var echoAt = healAt + RdpIdleHealPolicy.EchoWindowMs + 500;
        Feed(p, echoAt, 6, 200, 0, 144, 1710, 752);
        var last = echoAt + 5 * 200;

        var early = healAt + RdpIdleHealPolicy.MinIntervalMs + 100;
        Assert.True(early > last + RdpIdleHealPolicy.IdleDelayMs + 100);
        Assert.False(p.TryTakeIdleRefresh(early, out _, out _));

        var afterBackoff = healAt + RdpIdleHealPolicy.SameRegionBackoffMs + 100;
        Assert.True(p.TryTakeIdleRefresh(afterBackoff, out var frames, out var rect));
        Assert.Equal(6, frames);
        Assert.Equal(new GfxRect(0, 144, 1710, 752), rect);
    }

    /// <summary>
    /// 1.1.92 Linux 真机自激循环的回归:progressive 的重绘回包是低清首遍+精化
    /// 多遍跨秒密集到达,首遍像素必与画布不同(changed=true,unchanged 抑制无效)。
    /// 滑动回包窗口必须把它们全程吞掉,静止后不得再补发。
    /// </summary>
    [Fact]
    public void ProgressiveEchoBurstDoesNotRetrigger()
    {
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 448, 832, 256);
        var healAt = 10_000 + RdpIdleHealPolicy.IdleDelayMs + 100;
        Assert.True(p.TryTakeIdleRefresh(healAt, out _, out _));

        // 回包帧每 100ms 一个、持续 2 秒,像素都在变(changed=true)、都与刷新区域相交。
        for (var i = 1; i <= 20; i++)
            p.OnFrame(healAt + i * 100, 0, 448, 832, 256);

        // 静止后不开新波:旧实现在这里会在同区域退避(8s)一到就再补发,永不收敛。
        var quiet = healAt + 20 * 100 + RdpIdleHealPolicy.IdleDelayMs + 100;
        Assert.False(p.TryTakeIdleRefresh(quiet, out var frames, out _));
        Assert.Equal(0, frames);
        Assert.False(p.TryTakeIdleRefresh(
            healAt + RdpIdleHealPolicy.SameRegionBackoffMs + 2_100, out _, out _));
    }

    /// <summary>
    /// 滑动窗口不是无限续命:超过硬上限后到达的相交帧按新活动算,
    /// 同区域退避过去后照常补发(只延后不丢波)。
    /// </summary>
    [Fact]
    public void EchoSwallowStopsAtHardCap()
    {
        var p = new RdpIdleHealPolicy();
        p.OnFrame(10_000, 0, 0, 1280, 800);
        var healAt = 10_000 + RdpIdleHealPolicy.IdleDelayMs + 100;
        Assert.True(p.TryTakeIdleRefresh(healAt, out _, out _));

        // 密集相交帧持续 6 秒,超过 5 秒硬上限:上限前的 50 帧被吞,
        // 上限后的 10 帧(+5100..+6000)开新波。
        for (var i = 1; i <= 60; i++)
            p.OnFrame(healAt + i * 100, 0, 0, 1280, 800);

        // 同区域退避(8s)过去后应补发这一波。
        Assert.True(p.TryTakeIdleRefresh(healAt + 8_200, out var frames, out _));
        Assert.Equal(10, frames);
    }
}
