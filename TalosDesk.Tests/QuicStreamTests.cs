using System.Text;
using TalosDesk.Quic;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 流的收半边:乱序、重复、重叠都必须按偏移摆回原位。
/// QUIC 的 STREAM 帧只保证「最终按偏移拼出正确字节」,到达顺序完全自由 ——
/// 这里钉的就是「先到的那段不能丢」,它是 UDP 上最常见的失败形态。
/// </summary>
public class QuicStreamTests
{
    private static QuicStream NewStream() =>
        new(null, 0, bidirectional: true, CancellationToken.None, null);

    private static byte[] Bytes(int count, byte start = 0)
    {
        var data = new byte[count];
        for (var i = 0; i < count; i++)
            data[i] = (byte)(start + i % 251);
        return data;
    }

    private static async Task<byte[]> ReadAsync(QuicStream stream, int count, int timeoutMs = 5000)
    {
        var buffer = new byte[count];
        var read = 0;
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            while (read < count)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read, count - read), cts.Token);
                if (n == 0)
                    break;
                read += n;
            }
        }
        catch (OperationCanceledException)
        {
            // 「不该再有数据」的用例靠超时成立,超时就是期望结果。
        }

        return buffer[..read];
    }

    [Fact]
    public async Task TailArrivingFirstIsNotDropped()
    {
        // 服务端把 1469 字节拆成 [0,1246) 与 [1246,1469) 两个包,后者先到。
        // 这是本次线上失败的原样形状:旧实现把 [1246,1469) 当成重复扔掉,
        // 读方只拿到 1246 字节,报「HTTP/3 响应流提前结束」。
        var stream = NewStream();
        var head = Bytes(1246);
        var tail = Bytes(223, 7);

        stream.Deliver(1246, tail, fin: false);
        stream.Deliver(0, head, fin: false);

        var received = await ReadAsync(stream, 1469);
        Assert.Equal(1469, received.Length);
        Assert.Equal(head.Concat(tail).ToArray(), received);
    }

    [Fact]
    public async Task DuplicateSegmentIsDeliveredOnce()
    {
        var stream = NewStream();
        var data = Encoding.ASCII.GetBytes("abcd");

        stream.Deliver(0, data, fin: false);
        Assert.Equal("abcd", Encoding.ASCII.GetString(await ReadAsync(stream, 4)));

        // 重传会原样再送一次,读方不能再看到一遍。
        stream.Deliver(0, data, fin: false);
        Assert.Empty(await ReadAsync(stream, 4, timeoutMs: 300));
    }

    [Fact]
    public async Task OverlappingSegmentIsTrimmedToTheUnreadPart()
    {
        var stream = NewStream();
        var first = Encoding.ASCII.GetBytes("abcdef");

        stream.Deliver(0, first, fin: false);
        Assert.Equal("abcdef", Encoding.ASCII.GetString(await ReadAsync(stream, 6)));

        // [2,8) 的 cdef 已经在读游标之前,只有 gh 是新的。
        stream.Deliver(2, Encoding.ASCII.GetBytes("cdefgh"), fin: false);
        Assert.Equal("gh", Encoding.ASCII.GetString(await ReadAsync(stream, 2)));
    }

    [Fact]
    public async Task FinAfterDataEndsTheStream()
    {
        var stream = NewStream();

        stream.Deliver(0, Encoding.ASCII.GetBytes("hello"), fin: false);
        stream.Deliver(5, Array.Empty<byte>(), fin: true);

        Assert.Equal("hello", Encoding.ASCII.GetString(await ReadAsync(stream, 5)));
        Assert.Equal(0, await stream.ReadAsync(new byte[4]));
        Assert.True(stream.EndOfStreamReceived);
    }

    [Fact]
    public async Task FinArrivingBeforeTheMissingPrefixStillDrainsIt()
    {
        // FIN 先到不能把「还欠一段」当成流结束:[0,3) 后到之后必须继续吐数据。
        var stream = NewStream();

        stream.Deliver(3, Encoding.ASCII.GetBytes("def"), fin: true);
        stream.Deliver(0, Encoding.ASCII.GetBytes("abc"), fin: false);

        Assert.Equal("abcdef", Encoding.ASCII.GetString(await ReadAsync(stream, 6)));
        Assert.Equal(0, await stream.ReadAsync(new byte[4]));
    }

    [Fact]
    public async Task FinBeforeTheDataDoesNotLookLikeEof()
    {
        // FIN 包比数据包先到是 UDP 乱序的常态。此时流还没读满 final size,
        // 读方必须继续等,而不是把「暂时没数据」当成 EOF ——
        // 后者会让上层拿着半截响应直接报错。
        var stream = NewStream();

        stream.Deliver(3, Encoding.ASCII.GetBytes("def"), fin: true);
        Assert.Empty(await ReadAsync(stream, 6, timeoutMs: 200));

        stream.Deliver(0, Encoding.ASCII.GetBytes("abc"), fin: false);
        Assert.Equal("abcdef", Encoding.ASCII.GetString(await ReadAsync(stream, 6)));
        Assert.Equal(0, await stream.ReadAsync(new byte[4]));
    }

    [Fact]
    public async Task ResetEndsTheStreamAndKeepsItsErrorCode()
    {
        var stream = NewStream();

        stream.Deliver(0, Encoding.ASCII.GetBytes("abc"), fin: false);
        Assert.Equal("abc", Encoding.ASCII.GetString(await ReadAsync(stream, 3)));

        stream.OnReset(0x10D);   // H3_REQUEST_INCOMPLETE

        Assert.Equal(0, await stream.ReadAsync(new byte[4]));
        Assert.Equal(0x10D, stream.ResetErrorCode);
    }

    [Fact]
    public async Task ReadingABareStreamFailsAsSoonAsTheConnectionDies()
    {
        // 真机上「正文读到一半卡二十秒」就是这么来的:连接因重传耗尽被杀,
        // 而读方只等信号量、对连接死亡毫无感知。现在必须立刻失败并带上死因。
        using var lifetime = new CancellationTokenSource();
        var stream = new QuicStream(null, 0, bidirectional: true, lifetime.Token, () => "包 6 重传 5 次仍未确认");

        var reading = stream.ReadAsync(new byte[16]).AsTask();
        lifetime.Cancel();

        var ex = await Assert.ThrowsAsync<QuicException>(() => reading.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("重传 5 次", ex.Message);
        Assert.Contains("连接已关闭", ex.Message);
    }

    [Fact]
    public async Task AlreadyReceivedBytesStillComeOutBeforeTheDeathIsReported()
    {
        // 连接死时缓冲区里剩的字节不能一并扔掉:先交出去,再次读才报错。
        using var lifetime = new CancellationTokenSource();
        var stream = new QuicStream(null, 0, bidirectional: true, lifetime.Token, () => "连接被对方关闭(错误码 0)");

        stream.Deliver(0, Encoding.ASCII.GetBytes("abc"), fin: false);
        lifetime.Cancel();

        Assert.Equal("abc", Encoding.ASCII.GetString(await ReadAsync(stream, 3)));
        await Assert.ThrowsAsync<QuicException>(() => stream.ReadAsync(new byte[4]).AsTask());
    }
}
