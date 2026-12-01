using TalosDesk.Quic;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 包头保护与报文封装的自洽测试:构造 → 解析 → 字段与载荷都要原样回来。
/// 顺带钉住两个容易漏的点:篡改必须被挡、短包不许崩。
/// </summary>
public class QuicPacketTests
{
    private static QuicPacketKeys Keys()
    {
        var (client, _) = QuicHkdf.DeriveInitial(Convert.FromHexString("8394c8f03e515708"));
        return client;
    }

    /// <summary>8 字节,与实际握手时两边交换的连接 ID 同长。</summary>
    private static readonly byte[] TestDcid = Convert.FromHexString("8394C8F03E515708");

    [Fact]
    public void LongHeaderRoundTrips()
    {
        using var keys = Keys();
        var dcid = Convert.FromHexString("8394c8f03e515708");
        var scid = Convert.FromHexString("1122334455667788");
        var frames = new byte[] { 0x06, 0x00, 0x04, 0xAA, 0xBB, 0xCC, 0xDD };

        var packet = QuicPacket.BuildLong(
            QuicPacketType.Initial, QuicPacket.Version1, dcid, scid, ReadOnlySpan<byte>.Empty, 7, frames, keys);

        Assert.True(QuicPacket.TryParse(packet, keys, dcid.Length, out var header, out var plain, out var error), error?.Message);
        Assert.NotNull(header);
        Assert.True(header.LongHeader);
        Assert.Equal(QuicPacketType.Initial, header.Type);
        Assert.Equal(QuicPacket.Version1, header.Version);
        Assert.Equal(dcid, header.DestinationConnectionId);
        Assert.Equal(scid, header.SourceConnectionId);
        Assert.Equal(7UL, header.PacketNumber);
        Assert.Equal(frames, plain);
        Assert.Equal(packet.Length, header.TotalLength);
    }

    [Fact]
    public void ShortHeaderRoundTrips()
    {
        using var keys = Keys();
        var dcid = Convert.FromHexString("A1A2A3A4A5A6A7A8");
        var frames = new byte[] { 0x01, 0x01, 0x01, 0x01, 0x00 };

        var packet = QuicPacket.BuildShort(dcid, 300, frames, keys, packetNumberLength: 3);

        Assert.True(QuicPacket.TryParse(packet, keys, dcid.Length, out var header, out var plain, out var error), error?.Message);
        Assert.NotNull(header);
        Assert.False(header.LongHeader);
        Assert.Equal(QuicPacketType.Short, header.Type);
        Assert.Equal(dcid, header.DestinationConnectionId);
        Assert.Equal(300UL, header.PacketNumber);
        Assert.Equal(3, header.PacketNumberLength);
        Assert.Equal(frames, plain);
    }

    [Fact]
    public void ShortHeaderCarriesConnectionIdOnTheWire()
    {
        // 短头没有长度字段,DCID 必须原样写在首字节后面:少了 8 字节,对端按
        // 自己的连接 ID 去取掩码样本,位置全错 —— 我们这边就会看到「AEAD 校验失败」。
        using var keys = Keys();
        var dcid = Convert.FromHexString("0102030405060708");

        var packet = QuicPacket.BuildShort(dcid, 5, new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 }, keys);

        Assert.Equal(dcid, packet[1..9]);
    }

    [Fact]
    public void ShortHeaderWithWrongConnectionIdLengthFailsToOpen()
    {
        // 长度不是 8 字节的连接 ID 也得能对上:DCID 长度不写进包,只能由调用方告知。
        using var keys = Keys();
        var dcid = Convert.FromHexString("0A0B0C0D");
        var packet = QuicPacket.BuildShort(dcid, 9, new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 }, keys);

        Assert.True(QuicPacket.TryParse(packet, keys, dcid.Length, out var header, out _, out var error), error?.Message);
        Assert.Equal(dcid, header!.DestinationConnectionId);

        // 告诉它 8 字节(实际是 4)时,掩码样本位置错位,必须打不开而不是错着解出来。
        Assert.False(QuicPacket.TryParse(packet, keys, 8, out _, out _, out _));
    }

    [Fact]
    public void TamperedPacketIsRejected()
    {
        using var keys = Keys();
        var packet = QuicPacket.BuildShort(TestDcid, 1, new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 }, keys);

        // 改密文区任意一个字节(跳过首字节与包号,直接动载荷)。
        packet[^5] ^= 0xFF;
        Assert.False(QuicPacket.TryParse(packet, keys, TestDcid.Length, out _, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void TooShortPacketFailsWithoutThrowing()
    {
        using var keys = Keys();
        Assert.False(QuicPacket.TryParse(new byte[] { 0xC0, 0x00, 0x00 }, keys, TestDcid.Length, out _, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void PacketNumberSurvivesThreeByteEncoding()
    {
        using var keys = Keys();
        var packet = QuicPacket.BuildShort(TestDcid, 0x010203, new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00 }, keys, packetNumberLength: 3);
        Assert.True(QuicPacket.TryParse(packet, keys, TestDcid.Length, out var header, out _, out var error), error?.Message);
        Assert.Equal(0x010203UL, header!.PacketNumber);
    }

    [Fact]
    public void StreamFrameKeepsOffsetAndFin()
    {
        var writer = new QuicWriter();
        QuicFrames.WriteStream(writer, 4, 128, new byte[] { 0xAB, 0xCD }, fin: true);

        var reader = new QuicReader(writer.Span);
        var type = reader.ReadVarint();
        Assert.Equal(0x0FUL, type);            // 0x08 | 0x02 | 0x04 | 0x01
        Assert.Equal(4UL, reader.ReadVarint());
        Assert.Equal(128UL, reader.ReadVarint());
        Assert.Equal(new byte[] { 0xAB, 0xCD }, reader.ReadVarintBytes().ToArray());
        Assert.True(reader.IsEmpty);
    }
}
