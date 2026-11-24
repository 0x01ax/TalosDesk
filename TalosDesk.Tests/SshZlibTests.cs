using System.IO;
using System.IO.Compression;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// SSH zlib 压缩(RFC 4253 6.2)的平台前提钉子。
///
/// 【为什么先钉这个】SSH 的 zlib 是「一条连续流、每个包后 SYNC_FLUSH」:
/// 压缩方每包必须把 deflate 内部状态吐干净(发 00 00 FF FF 空块),
/// 接收方才能不等后续字节就解出整包。如果 ZLibStream.Flush 只是空操作
/// (.NET Framework 时代的老行为),包尾会压在压缩器肚子里 → 对端永远等不到
/// 完整包 → 协议死锁。这个测试证明当前运行时的 Flush 是真 SYNC_FLUSH,
/// 运行时升级若改了语义,这里先红而不是线上死锁。
/// </summary>
public class SshZlibTests
{
    [Fact]
    public void ZlibFlushEmitsDecodableBytesWithoutClosingStream()
    {
        var data = new byte[5000];
        // 可压缩但又不全是零:模拟真实终端流量(重复文本+随机段)。
        for (var i = 0; i < data.Length; i++)
            data[i] = (byte)(i % 97);

        var sink = new MemoryStream();
        var deflater = new ZLibStream(sink, CompressionMode.Compress, leaveOpen: true);
        deflater.Write(data, 0, data.Length);
        deflater.Flush();

        // 不 Close、不 Dispose:模拟「连接还开着,下一包还没来」。
        var wire = sink.ToArray();
        Assert.True(wire.Length > 0);

        var inflater = new ZLibStream(new MemoryStream(wire), CompressionMode.Decompress);
        var round = new byte[data.Length];
        var got = 0;
        while (got < round.Length)
        {
            var n = inflater.Read(round, got, round.Length - got);
            Assert.True(n > 0, "Flush 后仍有字节解不出来 —— 不是 SYNC_FLUSH,SSH 压缩不能用它");
            got += n;
        }

        Assert.Equal(data, round);
    }

    [Fact]
    public void ZlibStreamKeepsContextAcrossFlushes()
    {
        // 连续流语义:第二包能引用第一包的窗口(跨包重复文本应压得更小)。
        var sink = new MemoryStream();
        var deflater = new ZLibStream(sink, CompressionMode.Compress, leaveOpen: true);

        var packet1 = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("the quick brown fox ", 200)));
        deflater.Write(packet1, 0, packet1.Length);
        deflater.Flush();
        var len1 = sink.Length;

        deflater.Write(packet1, 0, packet1.Length);
        deflater.Flush();
        var len2 = sink.Length - len1;

        // 第二包与第一包完全相同:跨包窗口保留多少是实现细节(zlib-ng 的
        // sync flush 会清一部分哈希),但必须仍有上下文收益,且压缩本身要生效。
        Assert.True(len1 < packet1.Length / 10, "压缩没生效");
        Assert.True(len2 < len1, $"跨包窗口完全没生效:第一包 {len1}B,第二包 {len2}B");

        // 接收方一条 inflate 流连续解两包 —— 这才是协议正确性的判据。
        var inflater = new ZLibStream(new MemoryStream(sink.ToArray()), CompressionMode.Decompress);
        var round = new byte[packet1.Length * 2];
        var got = 0;
        while (got < round.Length)
        {
            var n = inflater.Read(round, got, round.Length - got);
            Assert.True(n > 0);
            got += n;
        }

        Assert.Equal(packet1, round[..packet1.Length]);
        Assert.Equal(packet1, round[packet1.Length..]);
    }
}