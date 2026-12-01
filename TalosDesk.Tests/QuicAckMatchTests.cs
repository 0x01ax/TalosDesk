using TalosDesk.Quic;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 「等确认」的记录与 ACK 区间的匹配。钉的是真机上抓到的失败形态:
/// 请求包(包号 6)发出后 ACK 丢在半路,PTO 重传换了新包号 7,
/// 服务端之后再回的 ACK 仍指向 6 —— 只认最新包号的实现会让这条记录
/// 永远出不了队,直到「重传 5 次仍未确认」把整条连接掐死。
/// 对外表现为:状态行拿到了,正文读到一半卡住二十秒。
/// </summary>
public class QuicAckMatchTests
{
    private static readonly ulong[] Resent = { 6, 7 };

    [Fact]
    public void TheAckPointingAtTheOriginalPacketStillClearsTheRecord()
    {
        // 原包到了、它的 ACK 也最终到了(只是中间隔了一次重传)。
        Assert.True(QuicConnection.IsAcknowledged(Resent, new[] { (6UL, 6UL) }));
    }

    [Fact]
    public void TheAckPointingAtTheRetransmitAlsoClearsIt()
    {
        Assert.True(QuicConnection.IsAcknowledged(Resent, new[] { (7UL, 7UL) }));
    }

    [Fact]
    public void AContiguousRangeCoveringBothCopiesClearsIt()
    {
        // 最常见的形态:ACK 用一个区间盖住 5..9。
        Assert.True(QuicConnection.IsAcknowledged(Resent, new[] { (5UL, 9UL) }));
    }

    [Fact]
    public void AnAckThatSkipsEveryCopyLeavesTheRecordWaiting()
    {
        // 只确认了后面的包:6 和 7 都还没到,记录要继续等。
        Assert.False(QuicConnection.IsAcknowledged(Resent, new[] { (8UL, 10UL), (12UL, 12UL) }));
    }

    [Fact]
    public void AMatchInAnyOfSeveralRangesCounts()
    {
        // ACK 帧带空洞时不只一个区间,命中其中任何一个都算到了。
        Assert.True(QuicConnection.IsAcknowledged(Resent, new[] { (20UL, 22UL), (6UL, 6UL) }));
    }

    [Fact]
    public void NoRangesMeansNothingIsAcknowledged()
    {
        Assert.False(QuicConnection.IsAcknowledged(Resent, Array.Empty<(ulong, ulong)>()));
    }
}
