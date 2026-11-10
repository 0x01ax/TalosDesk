using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// RDP 8.0 bulk 解压的口径钉子。这套位流编码没有参考实现可抄,全靠位宽和前缀表一个个对,
/// 所以每种 token 都拿手工拼出来的最小样本钉住 —— 改动码表或位宽必然红。
///
/// 口径(MS-RDPEGFX 3.1.9.1):
///   末字节 = 末尾没用上的位数,真正要解的位数 = (字节数-1)*8 - 末字节;
///   字面量 = 0 + 8 位;短字面量 = 11 开头;匹配 = 距离前缀 + 值 + 长度前缀。
/// </summary>
public class Rdp8BulkDecompressorTests
{
    [Fact]
    public void PlainLiteralsComeBackAsThemselves()
    {
        var data = new BitStream().Literal(0x41).Literal(0x42).Build();

        Assert.True(new Rdp8BulkDecompressor().TryDecompress(data, out var output));
        Assert.Equal([0x41, 0x42], output);
    }

    [Fact]
    public void ShortLiteralUsesTheFiveBitCode()
    {
        // 0x00 走「11000」短码:5 位,比 0 + 8 位省 4 位。
        var data = new BitStream().Value(0b11000, 5).Build();

        Assert.True(new Rdp8BulkDecompressor().TryDecompress(data, out var output));
        Assert.Equal([0x00], output);
    }

    [Fact]
    public void MatchCopiesFromEarlierOutput()
    {
        // 字面量 'A',再一条「距离 1、长度 3」的匹配 → 一共 4 个 A(匹配长度不含字面量自己)。
        var data = new BitStream()
            .Literal(0x41)
            .Value(0b10001, 5)   // 距离前缀:基准 0、值占 5 位
            .Value(1, 5)         // 距离 = 0 + 1
            .Value(0, 1)         // 长度前缀 0 就是长度 3
            .Build();

        Assert.True(new Rdp8BulkDecompressor().TryDecompress(data, out var output));
        Assert.Equal([0x41, 0x41, 0x41, 0x41], output);
    }

    [Fact]
    public void DistanceZeroCarriesAnUnencodedRun()
    {
        // 距离 0 = 未编码段:15 位长度 → 对齐字节 → 原样搬这么多个字节。
        var data = new BitStream()
            .Value(0b10001, 5)
            .Value(0, 5)         // 距离 0
            .Value(3, 15)        // 3 个字节
            .Build(0x10, 0x20, 0x30);

        Assert.True(new Rdp8BulkDecompressor().TryDecompress(data, out var output));
        Assert.Equal([0x10, 0x20, 0x30], output);
    }

    [Fact]
    public void HistoryCarriesAcrossMessages()
    {
        // 服务端把同一路 GFX 数据流一路压下来,后一条报文的匹配会指向前一条的输出。
        var decoder = new Rdp8BulkDecompressor();

        var first = new BitStream().Literal(0x41).Literal(0x42).Literal(0x43).Build();
        Assert.True(decoder.TryDecompress(first, out var head));
        Assert.Equal([0x41, 0x42, 0x43], head);

        // 第二条里只有一个 token:距离 3、长度 3。
        var second = new BitStream().Value(0b10001, 5).Value(3, 5).Value(0, 1).Build();
        Assert.True(decoder.TryDecompress(second, out var tail));
        Assert.Equal([0x41, 0x42, 0x43], tail);
    }

    [Fact]
    public void FreshDecoderCannotReachThePreviousMessage()
    {
        // 反证:每条报文新建一个解压器,第二条里的匹配就指不到东西了。
        // 这条同时也是「必须全通道共用一个实例」的回归钉子。
        var second = new BitStream().Value(0b10001, 5).Value(3, 5).Value(0, 1).Build();
        var fresh = new Rdp8BulkDecompressor();

        Assert.False(fresh.TryDecompress(second, out _));
        Assert.Contains("超过已输出", fresh.LastError);
    }

    [Fact]
    public void AppendedPlainBytesJoinTheHistory()
    {
        // 未压缩段不经过解压器,但它的字节同样占历史的位置。
        var decoder = new Rdp8BulkDecompressor();
        decoder.Append([0x11, 0x22, 0x33]);

        var data = new BitStream().Value(0b10001, 5).Value(3, 5).Value(0, 1).Build();
        Assert.True(decoder.TryDecompress(data, out var output));
        Assert.Equal([0x11, 0x22, 0x33], output);
    }

    [Fact]
    public void UncompressedSegmentFeedsTheNextCompressedOne()
    {
        // 真机上服务端就是这么发的:一条整段未压缩的报文,接着一条压缩报文回溯它的内容。
        // 拆信封这一层如果只把「解压结果」当历史,这里就会报「距离 3 超过已输出 0」。
        var wire = new RdpGfxWire();

        Assert.True(wire.TryUnwrap([0xE0, 0x00, 0x11, 0x22, 0x33], out var first, out var firstNote));
        Assert.Equal("[单段 未压缩]", firstNote);

        var compressed = new BitStream().Value(0b10001, 5).Value(3, 5).Value(0, 1).Build();
        Assert.True(wire.TryUnwrap([0xE0, 0x20, .. compressed], out var second, out _));
        Assert.Equal([0x11, 0x22, 0x33], first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void MultipartMessageSharesOneHistoryAcrossSegments()
    {
        // 真机上的多段报文常是「未压缩 + 压缩」混排(实测:104469 字节那条就是两段都未压缩)。
        var wire = new RdpGfxWire();
        var compressed = new BitStream().Value(0b10001, 5).Value(3, 5).Value(0, 1).Build();

        var message = new List<byte>
        {
            0xE1, 0x02, 0x00,                 // 多段、2 段
            0x06, 0x00, 0x00, 0x00,           // 解压后总长 6
            0x04, 0x00, 0x00, 0x00,           // 段 1:头 0x00(未压缩) + 3 字节
            0x00, 0x11, 0x22, 0x33,
            (byte)(compressed.Length + 1), 0x00, 0x00, 0x00,
            0x20,                             // 段 2:头 0x20(压缩)
        };
        message.AddRange(compressed);

        Assert.True(wire.TryUnwrap(message.ToArray(), out var plain, out var note));
        Assert.Equal([0x11, 0x22, 0x33, 0x11, 0x22, 0x33], plain);
        Assert.Contains("2 段", note);
    }

    [Fact]
    public void TrailingByteMustBeZeroToSeven()
    {
        var decoder = new Rdp8BulkDecompressor();

        Assert.False(decoder.TryDecompress([0xC0, 0x08], out _));
        Assert.Contains("不是 0..7", decoder.LastError);
    }

    [Fact]
    public void TooShortIsRejected()
    {
        var decoder = new Rdp8BulkDecompressor();

        Assert.False(decoder.TryDecompress([0x00], out _));
        Assert.Contains("太短", decoder.LastError);
    }

    /// <summary>
    /// 手工拼一段 RDP8 位流:MSB 优先塞进字节,末尾追加「没用几位」那个字节。
    /// <see cref="Build"/> 追加的原样字节从下一个字节边界开始。
    /// </summary>
    private sealed class BitStream
    {
        private readonly List<bool> _bits = [];

        public BitStream Literal(byte value) => Value(0, 1).Value(value, 8);

        public BitStream Value(int value, int bitCount)
        {
            for (var i = bitCount - 1; i >= 0; i--)
                _bits.Add(((value >> i) & 1) != 0);

            return this;
        }

        public byte[] Build(params byte[] raw)
        {
            var bitBytes = (_bits.Count + 7) / 8;
            var body = new byte[bitBytes + raw.Length];

            for (var i = 0; i < _bits.Count; i++)
            {
                if (_bits[i])
                    body[i >> 3] |= (byte)(0x80 >> (i & 7));
            }

            raw.CopyTo(body, bitBytes);

            var result = new byte[body.Length + 1];
            body.CopyTo(result, 0);

            // 尾部原样字节接在字节边界上且整字节都有用,所以有原样字节时「没用几位」就只能是 0;
            // 否则算出来的总位数盖不住它们。
            result[^1] = raw.Length > 0 ? (byte)0 : (byte)(bitBytes * 8 - _bits.Count);
            return result;
        }
    }
}
