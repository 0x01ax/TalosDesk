using System.Text;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// SshDeflater/SshInflater 的成对回归:出向一条连续 deflate 流、入向一条常驻 inflate 流,
/// 多包往返必须逐字节还原。这是 RFC 4253 §6.2 的核心契约 —— 窗口跨包保留、
/// 每包 SYNC_FLUSH 后恰好解出完整 payload。
/// </summary>
public class SshCompressionTests
{
    [Fact]
    public void RoundTripsManyPacketsOfRandomSizes()
    {
        using var deflater = new SshDeflater();
        using var inflater = new SshInflater();
        var rng = new Random(20261124);

        for (var i = 0; i < 200; i++)
        {
            // 1 字节到 64KB,混合可压文本与不可压随机字节,覆盖两种极端。
            var size = rng.Next(1, 65536);
            var payload = new byte[size];
            if (i % 2 == 0)
                rng.NextBytes(payload);
            else
                payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("terminal output line\r\n", size / 22 + 1)))[..size];

            var compressed = deflater.Compress(payload);
            inflater.Feed(compressed);
            Assert.Equal(payload, inflater.Inflate());
        }
    }

    [Fact]
    public void RoundTripsOneMegaBytePacket()
    {
        using var deflater = new SshDeflater();
        using var inflater = new SshInflater();

        // 超过入向 8KB 读缓冲多个数量级,验证 Inflate 的循环读能拼出完整大包。
        var payload = new byte[1024 * 1024];
        new Random(7).NextBytes(payload);
        inflater.Feed(deflater.Compress(payload));
        Assert.Equal(payload, inflater.Inflate());
    }

    [Fact]
    public void ContinuousStreamCompressesRepeatedTrafficBetterThanFirstPacket()
    {
        using var deflater = new SshDeflater();
        using var inflater = new SshInflater();
        var payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("ls -la /var/log\r\n", 200)));

        var first = deflater.Compress(payload);
        inflater.Feed(first);
        Assert.Equal(payload, inflater.Inflate());

        // 同样内容第二包:窗口里已有历史,应比第一包小。注意 zlib-ng 的 sync flush
        // 会清部分哈希表,重用不完全(实测 65B→47B),故只断言"更小"而非数量级差距。
        var second = deflater.Compress(payload);
        Assert.True(second.Length < first.Length, $"第二包 {second.Length}B 应小于第一包 {first.Length}B");
        inflater.Feed(second);
        Assert.Equal(payload, inflater.Inflate());
    }

    [Fact]
    public void TinyPacketsRoundTrip()
    {
        using var deflater = new SshDeflater();
        using var inflater = new SshInflater();

        // 交互式 SSH 的典型形态:单字节按键包,压缩后可能比明文还大,但必须能解。
        for (var b = 0; b < 256; b++)
        {
            var payload = new[] { (byte)b };
            inflater.Feed(deflater.Compress(payload));
            Assert.Equal(payload, inflater.Inflate());
        }
    }
}