using System.Text;
using TalosDesk.Quic;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// QPACK 与 HTTP/3 的字段编码测试。
///
/// 【为什么先钉字节,再测往返】往返只能证明「自己和自己一致」——
/// 编码和解码一起错的时候,往返照样通过。所以第一个用例把
/// 「001 N H + 名字长度(3 位前缀)」的字节摆出来对照,剩下的才测往返。
/// </summary>
public class QuicH3Tests
{
    [Fact]
    public void LiteralNameFieldLineMatchesSpecBytes()
    {
        // 字段段前缀两个 0(Required Insert Count + Delta Base),然后名字 ":method"
        // 正好 7 字节、等于 3 位前缀的上限:首字节 0x27(001 + 全 1),再跟一个值为 0 的续字节。
        var block = Qpack.Encode(new[] { (":method", "POST") });

        var expected = new List<byte> { 0x00, 0x00, 0x27, 0x00 };
        expected.AddRange(Encoding.ASCII.GetBytes(":method"));
        expected.Add(0x04);   // 值长度 4,H=0(不做 huffman)
        expected.AddRange(Encoding.ASCII.GetBytes("POST"));

        Assert.Equal(expected.ToArray(), block);
    }

    [Fact]
    public void AuthHeadersRoundTrip()
    {
        var headers = new List<(string Name, string Value)>
        {
            (":method", "POST"),
            (":scheme", "https"),
            (":authority", "hysteria"),
            (":path", "/auth"),
            ("hysteria-auth", "user:pass"),
            ("user-agent", "TalosDesk"),
        };

        var decoded = Qpack.Decode(Qpack.Encode(headers));

        Assert.Equal(headers.Count, decoded.Count);
        for (var i = 0; i < headers.Count; i++)
            Assert.Equal(headers[i], decoded[i]);
    }

    [Fact]
    public void LongValueUsesPrefixContinuation()
    {
        // 值长度超过 127 时会跨到第二个续字节,这里要保证编解码都跟着走。
        var value = new string('a', 300);

        var decoded = Assert.Single(Qpack.Decode(Qpack.Encode(new[] { ("x-test", value) })));

        Assert.Equal("x-test", decoded.Name);
        Assert.Equal(value, decoded.Value);
    }

    [Fact]
    public void StaticIndexedStatusLineIsDecoded()
    {
        // 前缀两字节之后是 1 T Index(6+),T=1 表示静态表,index 25 是 :status 200。
        var decoded = Assert.Single(Qpack.Decode(new byte[] { 0x00, 0x00, 0xD9 }));

        Assert.Equal(":status", decoded.Name);
        Assert.Equal("200", decoded.Value);
    }

    [Fact]
    public void NameReferenceLineIsDecoded()
    {
        // 01 N T NameIndex(4+):index 15 正好是 4 位前缀的上限,所以跟一个 0 续字节。
        // 服务端回 :status 时可能这么写,名字取自静态表、值另给。
        var block = new List<byte> { 0x00, 0x00, 0x5F, 0x00, 0x03 };
        block.AddRange(Encoding.ASCII.GetBytes("GET"));

        var decoded = Assert.Single(Qpack.Decode(block.ToArray()));

        Assert.Equal(":method", decoded.Name);
        Assert.Equal("GET", decoded.Value);
    }

    [Fact]
    public void HuffmanEncodedStatusIsDecoded()
    {
        // 真实 hysteria2 服务端的响应头开头(字节级抄下来):
        //   00 00          字段段前缀:Required Insert Count = 0,Delta Base = 0
        //   5F 09          01 N T NameIndex(4+) → 15 + 9 = 24 → 静态表 ":status"
        //   83 13 2C FF    H=1、长度 3、Huffman:解出来就是 "233"
        // 认证成功码 233 不在静态表里,服务端必然这么发 —— 不会解 Huffman 就永远认证不过。
        var block = new byte[] { 0x00, 0x00, 0x5F, 0x09, 0x83, 0x13, 0x2C, 0xFF };

        var decoded = Qpack.Decode(block);

        var status = decoded.First(h => h.Name == ":status");
        Assert.Equal("233", status.Value);
    }

    [Fact]
    public void Http3FrameVarintUsesTwoBitPrefix()
    {
        // HTTP/3 帧头是 QUIC varint:0b01 前缀 + 1 字节续字节。
        // 590 这类长度会写成 0x42 0x4E,当成 7 位续字节读会得到 66。
        Assert.Equal(0, Http3Varint.ExtraBytes(0x01));   // 单字节,最大 63
        Assert.Equal(1, Http3Varint.ExtraBytes(0x42));   // 两字节
        Assert.Equal(3, Http3Varint.ExtraBytes(0x80));   // 四字节
        Assert.Equal(7, Http3Varint.ExtraBytes(0xC0));   // 八字节
    }

    [Fact]
    public void UnknownFieldLineRepresentationThrows()
    {
        // 0000/0001 是 post-base 形式,依赖动态表;我们声明了容量 0,收到就是协议错。
        Assert.Throws<QuicException>(() => Qpack.Decode(new byte[] { 0x00, 0x00, 0x00 }));
    }
}
