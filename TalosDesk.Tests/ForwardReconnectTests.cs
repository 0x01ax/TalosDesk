using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 断线重连的两个纯判定:重试节奏和心跳阈值。
///
/// 这两处差一个数量级就会被骂 —— 一个是"断一下要等十分钟",一个是"明明还活着就重连了",
/// 而且在真机上很难精确复现,所以把规则抽出来钉住。
/// </summary>
public class ForwardReconnectTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(10, 30)]
    [InlineData(100, 30)]
    public void BackoffDoublesThenStopsAtCeiling(int attempt, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), ForwardBackoff.Delay(attempt));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 5)]
    [InlineData(10, 5)]
    public void BackoffHonoursConfiguredCeiling(int attempt, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), ForwardBackoff.Delay(attempt, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void RemoteBoundPortSyncsIntoRuleOnlyWhenChanged()
    {
        var rule = new ForwardRule { Direction = ForwardDirection.Remote, ListenPort = 0 };

        // 服务端重新分配了端口,规则跟着改;没变就不写盘。
        Assert.True(ForwardRunner.SyncBoundPort(rule, 22022));
        Assert.Equal(22022, rule.ListenPort);
        Assert.False(ForwardRunner.SyncBoundPort(rule, 22022));

        // 本地转发由本机系统分配,无效端口也不动规则。
        var local = new ForwardRule { Direction = ForwardDirection.Local, ListenPort = 8080 };
        Assert.False(ForwardRunner.SyncBoundPort(local, 9999));
        Assert.Equal(8080, local.ListenPort);
        Assert.False(ForwardRunner.SyncBoundPort(rule, 0));
        Assert.Equal(22022, rule.ListenPort);
    }

    [Fact]
    public void BackoffNeverGoesBackwards()
    {
        var previous = TimeSpan.Zero;
        for (var attempt = 1; attempt <= ForwardBackoff.MaxAttempts; attempt++)
        {
            var delay = ForwardBackoff.Delay(attempt);
            Assert.True(delay >= previous, $"第 {attempt} 次比上一次还短");
            previous = delay;
        }
    }

    [Fact]
    public void TotalWaitMakesSenseForSomeoneSittingThere()
    {
        // 试满十次再放弃,累计要在一两分钟量级:太短等于没重试,太长用户以为卡死了。
        var total = TimeSpan.Zero;
        for (var attempt = 1; attempt <= ForwardBackoff.MaxAttempts; attempt++)
            total += ForwardBackoff.Delay(attempt);

        Assert.InRange(total, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(240));
    }

    [Fact]
    public void HeartBeatLimitIsThreeIntervals()
    {
        // 一个周期探活,三个周期还没回音就当死了:容忍两次丢包,又不至于干等好几分钟。
        Assert.Equal(TimeSpan.FromSeconds(90), HeartbeatWatch.Limit(TimeSpan.FromSeconds(30)));
        Assert.Equal(TimeSpan.FromSeconds(3), HeartbeatWatch.Limit(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void ProbeStartsExactlyAtOneInterval()
    {
        var interval = TimeSpan.FromSeconds(30);

        // 刚好到点就发:不然空闲连接永远探不出去,超时判定也就没机会被触发。
        Assert.True(HeartbeatWatch.ShouldProbe(interval, interval));
        Assert.False(HeartbeatWatch.ShouldProbe(TimeSpan.FromSeconds(29.9), interval));
    }

    [Fact]
    public void DropNeedsStrictlyMoreThanTheLimit()
    {
        var limit = TimeSpan.FromSeconds(90);

        // 差一点点还在"可能只是慢"的范围里。这一刻就判死,会把弱网环境变成无限重连。
        Assert.False(HeartbeatWatch.ShouldDrop(limit, limit));
        Assert.False(HeartbeatWatch.ShouldDrop(TimeSpan.FromSeconds(89.9), limit));
        Assert.True(HeartbeatWatch.ShouldDrop(TimeSpan.FromSeconds(90.1), limit));
    }
}
