using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 上屏节流的等待判断。
///
/// Avalonia 的 DispatcherTimer 用 (long)interval.TotalMilliseconds 截断算到期时刻:
/// 间隔落在 (0,1)ms 会截成 0,DueTime = Now 永远到期,FireTick 后 Restart 又立刻
/// AddTimer —— 在 ExecuteJobsCore→PromoteTimers→Present 里原地自激,把 UI 线程
/// 打满卡死。所以不足 1ms 的等待必须直接上屏,不能交给计时器。
/// </summary>
public class RemotePresentPacingTests
{
    // Windows 上 Stopwatch.Frequency = 10MHz;用别的值也按比例算。
    private const long Freq10M = 10_000_000;

    [Fact]
    public void Elapsed_delay_presents_immediately()
    {
        Assert.True(RemotePane.PresentImmediately(0, Freq10M));
        Assert.True(RemotePane.PresentImmediately(-500, Freq10M));
    }

    [Fact]
    public void Sub_millisecond_delay_presents_immediately()
    {
        // 0.7704ms:1.1.69 卡死现场 _presentTimer.Interval 的实测值。
        Assert.True(RemotePane.PresentImmediately(7704, Freq10M));
        Assert.True(RemotePane.PresentImmediately(1, Freq10M));
        Assert.True(RemotePane.PresentImmediately(9999, Freq10M));
    }

    [Fact]
    public void One_millisecond_or_more_uses_timer()
    {
        Assert.False(RemotePane.PresentImmediately(10_000, Freq10M));
        Assert.False(RemotePane.PresentImmediately(160_000, Freq10M));
    }
}
