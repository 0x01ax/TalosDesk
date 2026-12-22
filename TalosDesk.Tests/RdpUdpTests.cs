using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// RDP-UDP 传输(MS-RDPEUDP / MS-RDPEMT)的线格式与协商报文:
/// FEC 头、SYN/SYN+ACK、ACK 向量 RLE、数据报拼装、隧道 PDU、Multitransport/Soft-Sync,
/// 以及 CS_MULTITRANSPORT / SC_MULTITRANSPORT 在 MCS 握手里的字节布局。
/// </summary>
public class RdpUdpTests
{
    // ---- 32 位序号回绕 ----

    [Fact]
    public void Seq32WrapsAcrossZero()
    {
        Assert.True(RdpUdpWire.Seq32After(0, 0xFFFFFFFF));
        Assert.False(RdpUdpWire.Seq32After(0xFFFFFFFF, 0));
        Assert.Equal(1, RdpUdpWire.Seq32Diff(0, 0xFFFFFFFF));
        Assert.Equal(0u, RdpUdpWire.Seq32Add(0xFFFFFFFF, 1));
        Assert.Equal(0xFFFFFFFFu, RdpUdpWire.Seq32Sub(0, 1));
    }

    // ---- FEC 头 / SYN / SYN+ACK ----

    [Fact]
    public void BuildSynMatchesTheWireLayout()
    {
        var syn = RdpUdpWire.BuildSyn(0x11223344);

        Assert.Equal(RdpUdpWire.MtuDefault, syn.Length);
        Assert.Equal(RdpUdpWire.SynSourceAck, BinaryPrimitives.ReadUInt32BigEndian(syn));
        Assert.Equal((ushort)64, BinaryPrimitives.ReadUInt16BigEndian(syn.AsSpan(4, 2)));
        Assert.Equal((ushort)(RdpUdpWire.FlagSyn | RdpUdpWire.FlagSynEx),
            BinaryPrimitives.ReadUInt16BigEndian(syn.AsSpan(6, 2)));
        Assert.Equal(0x11223344u, BinaryPrimitives.ReadUInt32BigEndian(syn.AsSpan(8, 4)));
        Assert.Equal((ushort)1232, BinaryPrimitives.ReadUInt16BigEndian(syn.AsSpan(12, 2)));
        Assert.Equal((ushort)1232, BinaryPrimitives.ReadUInt16BigEndian(syn.AsSpan(14, 2)));
        Assert.Equal(RdpUdpWire.SynExVersionInfoValid, BinaryPrimitives.ReadUInt16BigEndian(syn.AsSpan(16, 2)));
        Assert.Equal(RdpUdpWire.Version2, BinaryPrimitives.ReadUInt16BigEndian(syn.AsSpan(18, 2)));
        Assert.All(syn.AsSpan(20).ToArray(), b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public void BuildSynClampsTooSmallMtu()
    {
        var syn = RdpUdpWire.BuildSyn(1, mtu: 576);
        Assert.Equal(RdpUdpWire.MtuDefault, syn.Length);
    }

    [Fact]
    public void TryParseSynAckReadsPeerParameters()
    {
        var packet = BuildSynAck(0xAABBCCDD, 0x01020304, 1232, RdpUdpWire.Version2);

        Assert.True(RdpUdpWire.TryParseSynAck(packet, 0xAABBCCDD, 1400, out var ack));
        Assert.Equal(0x01020304u, ack.PeerInitialSequence);
        Assert.Equal(1232, ack.Mtu);
        Assert.Equal(RdpUdpWire.Version2, ack.Version);
        Assert.Equal(64, ack.ReceiveWindow);
        Assert.False(ack.HasCorrelationId);
    }

    [Fact]
    public void TryParseSynAckRejectsWrongAckOrFlags()
    {
        var packet = BuildSynAck(0x01, 0x02, 1232, RdpUdpWire.Version2);

        // snSourceAck 不是我方 ISN
        Assert.False(RdpUdpWire.TryParseSynAck(packet, 0x99, 1400, out _));

        // 少了 ACK 位
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), RdpUdpWire.FlagSyn);
        Assert.False(RdpUdpWire.TryParseSynAck(packet, 0x01, 1400, out _));
    }

    [Fact]
    public void TryParseSynAckMapsVersion3ToVersion2AndClampsMtu()
    {
        var packet = BuildSynAck(0x01, 0x02, 500, RdpUdpWire.Version3);
        Assert.True(RdpUdpWire.TryParseSynAck(packet, 0x01, 1400, out var low));
        Assert.Equal(RdpUdpWire.Version2, low.Version);
        Assert.Equal(RdpUdpWire.MtuMin, low.Mtu);

        var big = BuildSynAck(0x01, 0x02, 9000, RdpUdpWire.Version1);
        Assert.True(RdpUdpWire.TryParseSynAck(big, 0x01, 1400, out var clamped));
        Assert.Equal(1400, clamped.Mtu);
        Assert.Equal(RdpUdpWire.Version1, clamped.Version);
    }

    // ---- ACK 向量 ----

    [Fact]
    public void EmptyAckVectorAndPadding()
    {
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, RdpUdpWire.EncodeEmptyAckVector());
        Assert.Equal(0, RdpUdpWire.AckVectorPadding(0));
        Assert.Equal(3, RdpUdpWire.AckVectorPadding(1));
        Assert.Equal(2, RdpUdpWire.AckVectorPadding(2));
        Assert.Equal(1, RdpUdpWire.AckVectorPadding(3));
        Assert.Equal(0, RdpUdpWire.AckVectorPadding(4));
    }

    [Fact]
    public void AckVectorRleCompressesDeliveredRange()
    {
        // recvHighest=5、recvNext=6:5、4、3 全部已按序交付 → 一个 run=3 的「收到」元素。
        var vector = RdpUdpWire.EncodeAckVector(
            recvHighest: 5, ackVectorStart: 3, recvNext: 6,
            isSlotReceived: _ => false, room: RdpUdpWire.AckRoom);

        Assert.Equal(new byte[] { 0x00, 0x01, 0x02, 0x00 }, vector);

        var acked = new List<uint>();
        var processed = RdpUdpWire.DecodeAckVector(5, vector.AsSpan(2, 1), acked.Add);
        Assert.Equal(3, processed);
        Assert.Equal(new uint[] { 5, 4, 3 }, acked);
    }

    [Fact]
    public void AckVectorMarksGapsWithState3()
    {
        // recvNext=4:4 还没按序交付且槽位里没有 → 缺口;5 已在槽里;3 已交付。
        var vector = RdpUdpWire.EncodeAckVector(
            recvHighest: 5, ackVectorStart: 3, recvNext: 4,
            isSlotReceived: seq => seq == 5, room: RdpUdpWire.AckRoom);

        // 5 = 收到(0x00);4 = 未收到(0xC0);3 = 收到(0x00);后跟 3 字节对齐补零
        Assert.Equal(new byte[] { 0x00, 0x03, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00 }, vector);

        var acked = new List<uint>();
        RdpUdpWire.DecodeAckVector(5, vector.AsSpan(2, 3), acked.Add);
        Assert.Equal(new uint[] { 5, 3 }, acked);
    }

    [Fact]
    public void AckVectorRespectsRoomByDroppingOldestTails()
    {
        // 交替收到/未收到需要 101 个元素;room=4 只放得下 2 个,保留最新的两条。
        var vector = RdpUdpWire.EncodeAckVector(
            recvHighest: 100, ackVectorStart: 0, recvNext: 0,
            isSlotReceived: seq => (seq % 2) == 0, room: 4);

        Assert.Equal(new byte[] { 0x00, 0x02, 0x00, 0xC0 }, vector);

        var acked = new List<uint>();
        RdpUdpWire.DecodeAckVector(100, vector.AsSpan(2, 2), acked.Add);
        Assert.Equal(new uint[] { 100 }, acked);
    }

    // ---- 数据报拼装 ----

    [Fact]
    public void BuildPacketLaysOutAckAndDataSections()
    {
        var ack = RdpUdpWire.EncodeEmptyAckVector();
        var payload = new byte[] { 0xAA, 0xBB, 0xCC };
        var flags = (ushort)(RdpUdpWire.FlagAck | RdpUdpWire.FlagAckOfAcks | RdpUdpWire.FlagData);
        var packet = RdpUdpWire.BuildPacket(
            snSourceAck: 0x01020304,
            flags: flags,
            ackVector: ack,
            ackOfAcks: 0x05060708,
            snCoded: 0x11121314,
            snSourceStart: 0x21222324,
            payload: payload);

        Assert.Equal(8 + 4 + 4 + 8 + payload.Length, packet.Length);
        Assert.True(RdpUdpWire.TryParseHeader(packet, out var header));
        Assert.Equal(0x01020304u, header.SnSourceAck);
        Assert.Equal(RdpUdpWire.ReceiveWindow, header.ReceiveWindowSize);
        Assert.Equal(flags, header.Flags);
        Assert.Equal(0x05060708u, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(12, 4)));
        Assert.Equal(0x11121314u, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(16, 4)));
        Assert.Equal(0x21222324u, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(20, 4)));
        Assert.Equal(payload, packet.AsSpan(24, 3).ToArray());
    }

    // ---- MS-RDPEMT 隧道 PDU ----

    [Fact]
    public void TunnelBuildPduPacksHeaderLittleEndian()
    {
        var pdu = RdpTunnelWire.BuildPdu(RdpTunnelWire.ActionData, new byte[] { 0x11, 0x22 });

        Assert.Equal(new byte[] { 0x02, 0x02, 0x00, 0x04, 0x11, 0x22 }, pdu);
        Assert.True(RdpTunnelWire.TryParsePdu(pdu, out var parsed));
        Assert.Equal(RdpTunnelWire.ActionData, parsed.Action);
        Assert.Equal(new byte[] { 0x11, 0x22 }, parsed.Payload);
    }

    [Fact]
    public void TunnelCreateRequestCarriesRequestIdAndCookie()
    {
        var cookie = new byte[16];
        for (var i = 0; i < cookie.Length; i++)
            cookie[i] = (byte)(0xA0 + i);
        var pdu = RdpTunnelWire.BuildCreateRequest(0x01020304, cookie);

        Assert.Equal(4 + 24, pdu.Length);
        Assert.Equal(RdpTunnelWire.ActionCreateRequest, (byte)(pdu[0] & 0x0F));
        Assert.Equal((ushort)24, BinaryPrimitives.ReadUInt16LittleEndian(pdu.AsSpan(1, 2)));
        Assert.Equal((byte)4, pdu[3]);
        Assert.Equal(0x01020304u, BinaryPrimitives.ReadUInt32LittleEndian(pdu.AsSpan(4, 4)));
        Assert.Equal(new byte[4], pdu.AsSpan(8, 4).ToArray());
        Assert.Equal(cookie, pdu.AsSpan(12, 16).ToArray());

        Assert.True(RdpTunnelWire.TryParsePdu(pdu, out var parsed));
        Assert.Equal(RdpTunnelWire.ActionCreateRequest, parsed.Action);
        Assert.Equal(24, parsed.Payload.Length);
    }

    [Fact]
    public void TunnelCreateRequestRejectsWrongCookieLength()
    {
        Assert.Throws<ArgumentException>(() => RdpTunnelWire.BuildCreateRequest(1, new byte[15]));
    }

    [Fact]
    public void TunnelCreateResponseEncodesSignedHResult()
    {
        var pdu = RdpTunnelWire.BuildCreateResponse(RdpMultitransport.EAbort);

        Assert.Equal(RdpTunnelWire.ActionCreateResponse, (byte)(pdu[0] & 0x0F));
        Assert.Equal((ushort)4, BinaryPrimitives.ReadUInt16LittleEndian(pdu.AsSpan(1, 2)));
        Assert.True(RdpTunnelWire.TryParsePdu(pdu, out var parsed));
        Assert.Equal(RdpMultitransport.EAbort, BinaryPrimitives.ReadInt32LittleEndian(parsed.Payload));
    }

    [Fact]
    public void TunnelParseValidatesSubHeadersAndLengths()
    {
        // 头长 6(4 字节头 + 1 项 2 字节子头):子头 [长度=2, 类型=AutoDetectRequest]
        var pdu = new byte[] { 0x02, 0x01, 0x00, 0x06, 0x02, 0x00, 0x7F };
        Assert.True(RdpTunnelWire.TryParsePdu(pdu, out var parsed));
        Assert.Equal(RdpTunnelWire.ActionData, parsed.Action);
        Assert.Equal(new byte[] { 0x7F }, parsed.Payload);

        // 子头长度 < 2
        var badSub = new byte[] { 0x02, 0x00, 0x00, 0x06, 0x01, 0x00 };
        Assert.False(RdpTunnelWire.TryParsePdu(badSub, out _));

        // 子头长度越过声明的头长
        var badSubOverrun = new byte[] { 0x02, 0x00, 0x00, 0x06, 0x05, 0x00 };
        Assert.False(RdpTunnelWire.TryParsePdu(badSubOverrun, out _));

        // 声明的载荷长度超出实际数据
        var truncated = new byte[] { 0x02, 0x05, 0x00, 0x04, 0x01 };
        Assert.False(RdpTunnelWire.TryParseHeader(truncated, out _, out _, out _));
        Assert.False(RdpTunnelWire.TryParsePdu(truncated, out _));

        // 头长小于 4
        var badHeader = new byte[] { 0x02, 0x00, 0x00, 0x03 };
        Assert.False(RdpTunnelWire.TryParseHeader(badHeader, out _, out _, out _));
    }

    // ---- Multitransport / Soft-Sync ----

    [Fact]
    public void ParseInitiateRequestReadsRequestIdProtocolAndCookie()
    {
        var pdu = new byte[4 + 24];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), RdpMultitransport.SecurityTransportRequest);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(4, 4), 0x11223344);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(8, 2), RdpMultitransport.ProtocolUdpFecR);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(10, 2), 0);
        for (var i = 0; i < 16; i++)
            pdu[12 + i] = (byte)(0x40 + i);

        Assert.True(RdpMultitransport.TryParseInitiateRequest(pdu, out var request));
        Assert.Equal(0x11223344u, request.RequestId);
        Assert.Equal(RdpMultitransport.ProtocolUdpFecR, request.RequestedProtocol);
        Assert.Equal((ushort)0, request.Reserved);
        Assert.Equal(pdu.AsSpan(12, 16).ToArray(), request.SecurityCookie);
    }

    [Fact]
    public void ParseInitiateRequestRejectsOtherSecurityTypesAndShortFrames()
    {
        var wrongType = new byte[28];
        BinaryPrimitives.WriteUInt16LittleEndian(wrongType.AsSpan(0, 2), 0x0008);
        Assert.False(RdpMultitransport.TryParseInitiateRequest(wrongType, out _));

        var shortFrame = new byte[27];
        BinaryPrimitives.WriteUInt16LittleEndian(shortFrame.AsSpan(0, 2), RdpMultitransport.SecurityTransportRequest);
        Assert.False(RdpMultitransport.TryParseInitiateRequest(shortFrame, out _));

        // 尾部带未知扩展数据(reserved!=0)时仍按固定 24 字节解析,不因多出的字节失败。
        var extended = new byte[4 + 24 + 6];
        BinaryPrimitives.WriteUInt16LittleEndian(extended.AsSpan(0, 2), RdpMultitransport.SecurityTransportRequest);
        BinaryPrimitives.WriteUInt16LittleEndian(extended.AsSpan(8, 2), RdpMultitransport.ProtocolUdpFecR);
        BinaryPrimitives.WriteUInt16LittleEndian(extended.AsSpan(10, 2), 1);
        Assert.True(RdpMultitransport.TryParseInitiateRequest(extended, out var request));
        Assert.Equal((ushort)1, request.Reserved);
    }

    [Fact]
    public void BuildInitiateResponseMatchesExactBytes()
    {
        var abort = RdpMultitransport.BuildInitiateResponse(7, RdpMultitransport.EAbort);
        Assert.Equal(new byte[] { 0x04, 0x00, 0x00, 0x00, 0x07, 0x00, 0x00, 0x00, 0x04, 0x40, 0x00, 0x80 }, abort);

        var ok = RdpMultitransport.BuildInitiateResponse(0x01020304, 0);
        Assert.Equal(new byte[] { 0x04, 0x00, 0x00, 0x00, 0x04, 0x03, 0x02, 0x01, 0x00, 0x00, 0x00, 0x00 }, ok);
    }

    [Fact]
    public void ClientCapabilitiesAdvertisesReliableUdpAndSoftSync()
    {
        Assert.Equal(new byte[] { 0x01, 0x02, 0x00, 0x00 }, RdpMultitransport.BuildClientCapabilities());
        Assert.Equal(0x201u, RdpMultitransport.ClientMultitransportFlags);
    }

    [Fact]
    public void ParseSoftSyncRequestReadsTunnelsAndChannels()
    {
        var entries = new byte[]
        {
            0x01, 0x00, 0x00, 0x00,   // TunnelType = 1(UDPFECR)
            0x01, 0x00,               // NumberOfDVCs = 1
            0x04, 0x03, 0x02, 0x01,   // ChannelId = 0x01020304
        };
        var pdu = new byte[2 + 8 + entries.Length];
        pdu[0] = RdpMultitransport.SoftSyncRequestCmd;
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(2, 4), (uint)(8 + entries.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(6, 2),
            (ushort)(RdpMultitransport.SoftSyncTcpFlushed | RdpMultitransport.SoftSyncChannelListPresent));
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(8, 2), 1);
        entries.CopyTo(pdu.AsSpan(10));

        Assert.True(RdpMultitransport.TryParseSoftSyncRequest(pdu, out var request));
        Assert.Equal((ushort)0x0003, request.Flags);
        Assert.Single(request.Tunnels);
        Assert.Equal(RdpMultitransport.TunnelTypeUdpFecR, request.Tunnels[0].TunnelType);
        Assert.Equal(new uint[] { 0x01020304 }, request.Tunnels[0].ChannelIds);

        // 空隧道清单:N=0 也是合法请求(Length=8)
        var empty = new byte[10];
        empty[0] = RdpMultitransport.SoftSyncRequestCmd;
        BinaryPrimitives.WriteUInt32LittleEndian(empty.AsSpan(2, 4), 8);
        Assert.True(RdpMultitransport.TryParseSoftSyncRequest(empty, out var emptyRequest));
        Assert.Empty(emptyRequest.Tunnels);
    }

    [Fact]
    public void ParseSoftSyncRequestRejectsMalformedFrames()
    {
        // 不是 Soft-Sync 命令
        Assert.False(RdpMultitransport.TryParseSoftSyncRequest(
            new byte[] { 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, out _));

        // 不足 10 字节
        Assert.False(RdpMultitransport.TryParseSoftSyncRequest(
            new byte[] { 0x80, 0, 0, 0, 0, 0, 0, 0, 0 }, out _));

        // Length 小于最小值 8
        var tooShort = new byte[10];
        tooShort[0] = RdpMultitransport.SoftSyncRequestCmd;
        BinaryPrimitives.WriteUInt32LittleEndian(tooShort.AsSpan(2, 4), 7);
        Assert.False(RdpMultitransport.TryParseSoftSyncRequest(tooShort, out _));

        // Length 超出实际数据
        var overrun = new byte[10];
        overrun[0] = RdpMultitransport.SoftSyncRequestCmd;
        BinaryPrimitives.WriteUInt32LittleEndian(overrun.AsSpan(2, 4), 64);
        Assert.False(RdpMultitransport.TryParseSoftSyncRequest(overrun, out _));

        // 声明 1 条隧道,但没有对应的隧道项字节
        var missing = new byte[10];
        missing[0] = RdpMultitransport.SoftSyncRequestCmd;
        BinaryPrimitives.WriteUInt32LittleEndian(missing.AsSpan(2, 4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(missing.AsSpan(8, 2), 1);
        Assert.False(RdpMultitransport.TryParseSoftSyncRequest(missing, out _));
    }

    [Fact]
    public void BuildSoftSyncResponseListsChosenTunnelTypes()
    {
        Assert.Equal(new byte[] { 0x90, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00 },
            RdpMultitransport.BuildSoftSyncResponse(new uint[] { RdpMultitransport.TunnelTypeUdpFecR }));
        Assert.Equal(new byte[] { 0x90, 0x00, 0x00, 0x00, 0x00, 0x00 },
            RdpMultitransport.BuildSoftSyncResponse(Array.Empty<uint>()));
    }

    // ---- MCS 握手里的 CS/SC_MULTITRANSPORT ----

    [Fact]
    public void ConnectInitialDeclaresMultitransportOnlyWhenAsked()
    {
        var plain = RdpMcs.BuildConnectInitial(1024, 768);
        var withMt = RdpMcs.BuildConnectInitial(1024, 768, multitransport: true);

        // CS_MCS_MSGCHANNEL:key 0xC006(LE 06 C0)+ length 8(LE 08 00)+ 4 字节 flags=0。
        // Windows 服务端要看到这个消息通道块才回 SC_MULTITRANSPORT(对照 FreeRDP/system RD)。
        var messageChannel = new byte[] { 0x06, 0xC0, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00 };
        // CS_MULTITRANSPORT:key 0xC00A(LE 0A C0)+ length 8(LE 08 00)+ 能力位 0x201(LE 01 02 00 00)
        var block = new byte[] { 0x0A, 0xC0, 0x08, 0x00, 0x01, 0x02, 0x00, 0x00 };
        Assert.False(Contains(plain, messageChannel));
        Assert.False(Contains(plain, block));
        Assert.True(Contains(withMt, messageChannel));
        Assert.True(Contains(withMt, block));
        var channelAt = IndexOf(withMt, messageChannel);
        var blockAt = IndexOf(withMt, block);
        Assert.True(channelAt >= 0 && blockAt > channelAt);
        Assert.Equal(plain.Length + messageChannel.Length + block.Length, withMt.Length);
    }

    [Fact]
    public void ConnectResponseParsesNetAndMultitransportBlocks()
    {
        var info = RdpMcs.ParseConnectResponse(BuildConnectResponseWithMultitransport(0x00000201));

        Assert.Equal(0u, info.Result);
        Assert.Equal((ushort)0x00FF, info.MaxMcspduSize);
        Assert.Equal((ushort)1003, info.IoChannelId);
        Assert.Equal(new ushort[] { 1004 }, info.VirtualChannels);
        Assert.Equal(1600u, info.ChannelChunkSize);
        Assert.Equal(0x00000201u, info.MultitransportFlags);
        Assert.Equal((ushort)0, info.MessageChannelId);
    }

    [Fact]
    public void ConnectResponseParsesMessageChannelBlock()
    {
        var info = RdpMcs.ParseConnectResponse(BuildConnectResponseWithMultitransport(0x00000201, 1008));

        Assert.Equal((ushort)1008, info.MessageChannelId);
        Assert.Equal(0x00000201u, info.MultitransportFlags);
    }

    [Fact]
    public void ConnectResponseWithoutMultitransportBlockHasZeroFlags()
    {
        var info = RdpMcs.ParseConnectResponse(BuildConnectResponseWithMultitransport(null));

        Assert.Equal((ushort)1003, info.IoChannelId);
        Assert.Equal(1600u, info.ChannelChunkSize);
        Assert.Equal(0u, info.MultitransportFlags);
    }

    // ---- 传输本身的基础契约 ----

    [Fact]
    public void UdpConnectionDefaultsMatchVersion2Mtu()
    {
        using var conn = new RdpUdpConnection(_ => { });
        Assert.Equal(RdpUdpWire.Version2, conn.Version);
        Assert.Equal(RdpUdpWire.MtuDefault, conn.Mtu);
        Assert.Equal(1152, conn.MaxPayload);
    }

    [Fact]
    public void UdpConnectHonoursPreCancelledToken()
    {
        using var conn = new RdpUdpConnection(_ => { });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => conn.Connect("127.0.0.1", 3389, cts.Token));
    }

    // ---- 测试用构造器 ----

    /// <summary>SYN+ACK:snSourceAck(4)+window(2)+flags(2)+peerISN(4)+upMtu(2)+downMtu(2)+synEx(4)。</summary>
    private static byte[] BuildSynAck(uint clientInitial, uint peerInitial, ushort upMtu, ushort version)
    {
        var packet = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(packet, clientInitial);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), 64);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2),
            (ushort)(RdpUdpWire.FlagSyn | RdpUdpWire.FlagAck | RdpUdpWire.FlagSynEx));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8, 4), peerInitial);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12, 2), upMtu);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(14, 2), upMtu);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(16, 2), RdpUdpWire.SynExVersionInfoValid);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(18, 2), version);
        return packet;
    }

    /// <summary>
    /// 最小但结构完整的 MCS Connect Response:TPKT+X.224 + Connect-Response BER +
    /// result/calledConnectId + 8 个 DomainParameters + userData(GCC:SC_NET 1 个虚拟通道,
    /// 可选 SC_MCS_MSGCHANNEL、SC_MULTITRANSPORT)。
    /// </summary>
    private static byte[] BuildConnectResponseWithMultitransport(uint? multitransportFlags, ushort? messageChannel = null)
    {
        var gcc = new List<byte>();
        // SC_NET:key 03 0C + length 16(4+数据 12)+ ioChannel + 通道数 + 通道号 + PADDING + chunkSize
        gcc.AddRange(new byte[] { 0x03, 0x0C, 0x10, 0x00 });
        gcc.AddRange(new byte[] { 0xEB, 0x03 });               // ioChannel = 1003
        gcc.AddRange(new byte[] { 0x01, 0x00 });               // 1 个虚拟通道
        gcc.AddRange(new byte[] { 0xEC, 0x03 });               // 通道 1004
        gcc.AddRange(new byte[] { 0x00, 0x00 });               // 奇数个通道后的 PADDING
        gcc.AddRange(new byte[] { 0x40, 0x06, 0x00, 0x00 });   // channelChunkSize = 1600
        if (messageChannel is { } msgChannel)
        {
            // SC_MCS_MSGCHANNEL:key 04 0C + length 6(4+2)+ 2 字节通道号
            gcc.AddRange(new byte[] { 0x04, 0x0C, 0x06, 0x00 });
            gcc.Add((byte)msgChannel);
            gcc.Add((byte)(msgChannel >> 8));
        }

        if (multitransportFlags is { } flags)
        {
            // SC_MULTITRANSPORT:key 08 0C + length 8 + 4 字节能力位
            gcc.AddRange(new byte[] { 0x08, 0x0C, 0x08, 0x00 });
            gcc.Add((byte)flags);
            gcc.Add((byte)(flags >> 8));
            gcc.Add((byte)(flags >> 16));
            gcc.Add((byte)(flags >> 24));
        }

        var body = new List<byte>();
        body.AddRange(new byte[] { 0x0A, 0x01, 0x00 });        // result = 0
        body.AddRange(new byte[] { 0x02, 0x01, 0x00 });        // calledConnectId = 0
        body.AddRange(new byte[] { 0x30, 0x18 });              // DomainParameters:8 个 3 字节 INTEGER
        for (var field = 1; field <= 8; field++)
        {
            body.Add(0x02);
            body.Add(0x01);
            body.Add(field == 7 ? (byte)0xFF : (byte)0x00);    // 第 7 项 maxMCSPDUsize
        }

        body.Add(0x04);                                        // userData(GCC)
        body.Add((byte)gcc.Count);
        body.AddRange(gcc);

        var pdu = new List<byte>();
        pdu.AddRange(new byte[] { 0x03, 0x00, 0x00, 0x00, 0x02, 0xF0, 0x80 });   // TPKT + X.224 Data
        pdu.AddRange(new byte[] { 0x7F, 0x66, (byte)body.Count });
        pdu.AddRange(body);
        return pdu.ToArray();
    }

    private static bool Contains(byte[] haystack, byte[] needle) => IndexOf(haystack, needle) >= 0;

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
                return i;
        }

        return -1;
    }
}
