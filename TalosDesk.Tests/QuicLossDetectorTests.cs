using TalosDesk.Quic;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 发送侧的超时估计与在途窗口。这里的每个数字都能从 RFC 9002 §5.3 的公式
/// 手算出来 —— 钉住它们,是为了避免某天「顺手调一下系数」把退避调没了。
/// </summary>
public class QuicLossDetectorTests
{
    private static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);

    [Fact]
    public void BeforeAnySampleItKeepsTheOldFixedTimeout()
    {
        var loss = new QuicLossDetector();

        Assert.Equal(Ms(400), loss.BaseRto);
        Assert.Equal(QuicLossDetector.InitialWindow, loss.Window);
    }

    [Fact]
    public void FirstSampleUsesSrttPlusFourTimesHalfTheRtt()
    {
        var loss = new QuicLossDetector();

        // 首个采样:srtt = 100,rttvar = 100 / 2 = 50 → 100 + 4 × 50 = 300ms。
        loss.OnAckSample(Ms(100));

        Assert.Equal(300, loss.BaseRto.TotalMilliseconds, 3);
    }

    [Fact]
    public void LaterSamplesAreSmoothedInsteadOfReplacingTheEstimate()
    {
        var loss = new QuicLossDetector();
        loss.OnAckSample(Ms(100));

        // rttvar = 0.75 × 50 + 0.25 × |100 - 300| = 87.5
        // srtt   = 0.875 × 100 + 0.125 × 300       = 125
        // PTO    = 125 + 4 × 87.5                  = 475
        loss.OnAckSample(Ms(300));

        Assert.Equal(475, loss.BaseRto.TotalMilliseconds, 3);
    }

    [Fact]
    public void AbsurdSamplesAreClampedToTheLegalRange()
    {
        var loss = new QuicLossDetector();

        // 一条 5 秒的采样不能把 PTO 推到几十秒 —— 那等于把重传关掉了。
        loss.OnAckSample(TimeSpan.FromSeconds(5));
        Assert.Equal(2000, loss.BaseRto.TotalMilliseconds, 3);

        var fast = new QuicLossDetector();
        fast.OnAckSample(TimeSpan.FromMilliseconds(1));
        Assert.Equal(200, fast.BaseRto.TotalMilliseconds, 3);
    }

    [Fact]
    public void EachRetransmissionDoublesTheWaitAndCapsAtFourSeconds()
    {
        var loss = new QuicLossDetector();
        loss.OnAckSample(Ms(100));   // PTO = 300ms

        Assert.Equal(300, loss.RtoFor(0).TotalMilliseconds, 3);
        Assert.Equal(600, loss.RtoFor(1).TotalMilliseconds, 3);
        Assert.Equal(1200, loss.RtoFor(2).TotalMilliseconds, 3);
        Assert.Equal(2400, loss.RtoFor(3).TotalMilliseconds, 3);
        Assert.Equal(4000, loss.RtoFor(5).TotalMilliseconds, 3);
    }

    [Fact]
    public void TimeoutsHalveTheWindowDownToItsFloorAndAcksClimbBack()
    {
        var loss = new QuicLossDetector();

        loss.OnTimeout();
        Assert.Equal(5, loss.Window);
        loss.OnTimeout();
        Assert.Equal(2, loss.Window);
        loss.OnTimeout();
        Assert.Equal(QuicLossDetector.MinWindow, loss.Window);

        loss.OnAckSample(Ms(50));
        Assert.Equal(3, loss.Window);
    }

    [Fact]
    public void WindowNeverGrowsPastTheCap()
    {
        var loss = new QuicLossDetector();

        for (var i = 0; i < 500; i++)
            loss.OnAckSample(Ms(20));

        Assert.Equal(QuicLossDetector.MaxWindow, loss.Window);
    }

    [Fact]
    public void FastRetransmitOnlyShrinksTheWindow()
    {
        var loss = new QuicLossDetector();
        loss.OnAckSample(Ms(100));   // 10 → 11
        var before = loss.BaseRto;

        loss.OnPacketLoss();

        Assert.Equal(5, loss.Window);
        // 快速重传不是超时,不该把退避与 PTO 估计一起改掉。
        Assert.Equal(before, loss.BaseRto);
    }
}
