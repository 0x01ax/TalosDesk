using System.Buffers.Binary;
using System.Collections.Generic;

namespace TalosDesk.Rdp;

/// <summary>
/// MS-RDPEMT 的 Multitransport 报文与 Soft-Sync(MS-RDPEDYC)报文。
///
/// 两段都是「请求—应答」式的协商,但走不同的路:
///   - Initiate Multitransport Request/Response 走主连接的 I/O 通道(带 4 字节安全头);
///   - Soft-Sync Request/Response 走主连接的 drdynvc 静态通道(裸 drdynvc 报文,
///     没有 CHANNEL_PDU_HEADER),用来把 drdynvc 的出站流量从 TCP 切到 UDP 隧道。
/// 字节布局对照 FreeRDP multitransport.c 与 server_tunnel.c。
/// </summary>
public static class RdpMultitransport
{
    // ---- GCC 能力交换(MS-RDPBCGR 2.2.1.3.5 / 2.2.1.4.5) ----

    /// <summary>CS_MULTITRANSPORT 的 GCC 块类型。</summary>
    public const ushort CsMultitransport = 0xC00A;

    /// <summary>SC_MULTITRANSPORT 的 GCC 块类型。</summary>
    public const ushort ScMultitransport = 0x0C08;

    /// <summary>支持可靠 UDP 传输(UDPFECR)。</summary>
    public const uint TransportUdpFecR = 0x00000001;

    /// <summary>支持尽力而为的 UDP 传输(UDPFECL)。只用于识别,不发客户端能力。</summary>
    public const uint TransportUdpFecL = 0x00000004;

    /// <summary>客户端偏好 UDP(UDP_PREFERRED)。</summary>
    public const uint UdpPreferred = 0x00000100;

    /// <summary>支持 Soft-Sync(TCP→UDP 平滑切换)。</summary>
    public const uint SoftSyncTcpToUdp = 0x00000200;

    /// <summary>客户端在 CS_MULTITRANSPORT 里声明:可靠 UDP + Soft-Sync(0x201)。</summary>
    public const uint ClientMultitransportFlags = TransportUdpFecR | SoftSyncTcpToUdp;

    // ---- Initiate Multitransport 协商 ----

    /// <summary>RequestedProtocol:可靠 UDP(UDPFECR)。</summary>
    public const ushort ProtocolUdpFecR = 1;

    /// <summary>RequestedProtocol:尽力而为 UDP(UDPFECL)。只用于识别并拒绝。</summary>
    public const ushort ProtocolUdpFecL = 2;

    /// <summary>安全头里的消息类型:Server Initiate Multitransport Request。</summary>
    public const ushort SecurityTransportRequest = 0x0002;

    /// <summary>安全头里的消息类型:Client Initiate Multitransport Response。</summary>
    public const ushort SecurityTransportResponse = 0x0004;

    public const int CookieLength = 16;

    /// <summary>Request 里安全头之后的固定部分:RequestID(4)+ RequestedProtocol(2)+ Reserved(2)+ Cookie(16)。</summary>
    public const int InitiateRequestLength = 24;

    /// <summary>E_ABORT:拒绝或失败时回的 HRESULT,主连接继续走 TCP。</summary>
    public const int EAbort = unchecked((int)0x80004004);

    // ---- Soft-Sync(MS-RDPEDYC 3.1.5.3) ----

    /// <summary>隧道类型:可靠 UDP(UDPFECR)。</summary>
    public const uint TunnelTypeUdpFecR = 1;

    /// <summary>隧道类型:尽力而为 UDP(UDPFECL)。</summary>
    public const uint TunnelTypeUdpFecL = 3;

    /// <summary>Soft-Sync Request flags:TCP 已冲刷。</summary>
    public const ushort SoftSyncTcpFlushed = 0x0001;

    /// <summary>Soft-Sync Request flags:携带通道清单。</summary>
    public const ushort SoftSyncChannelListPresent = 0x0002;

    /// <summary>Soft-Sync Request 的命令字节(DYNVC_SOFT_SYNC_REQUEST)。</summary>
    public const byte SoftSyncRequestCmd = 0x80;

    /// <summary>Soft-Sync Response 的命令字节(DYNVC_SOFT_SYNC_RESPONSE)。</summary>
    public const byte SoftSyncResponseCmd = 0x90;

    /// <summary>
    /// 解析 Server Initiate Multitransport Request(已剥 MCS 信封、保留 4 字节安全头的消息通道载荷)。
    /// </summary>
    public static bool TryParseInitiateRequest(byte[] rdp, out MultitransportInitiateRequest request)
    {
        request = default;
        // 4 字节安全头 + 24 字节请求体
        if (rdp.Length < 4 + InitiateRequestLength)
            return false;

        var securityType = BinaryPrimitives.ReadUInt16LittleEndian(rdp.AsSpan(0, 2));
        if (securityType != SecurityTransportRequest)
            return false;

        var requestId = BinaryPrimitives.ReadUInt32LittleEndian(rdp.AsSpan(4, 4));
        var protocol = BinaryPrimitives.ReadUInt16LittleEndian(rdp.AsSpan(8, 2));
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(rdp.AsSpan(10, 2));
        var cookie = rdp.AsSpan(12, CookieLength).ToArray();
        request = new MultitransportInitiateRequest(requestId, protocol, reserved, cookie);
        return true;
    }

    /// <summary>
    /// 组 Client Initiate Multitransport Response:整帧 12 字节,自带 4 字节安全头
    /// (LE16 0x0004 + LE16 flagsHi=0)+ RequestID + HRESULT。
    /// </summary>
    public static byte[] BuildInitiateResponse(uint requestId, int hr)
    {
        var pdu = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), SecurityTransportResponse);
        // flagsHi(pdu[2..4])保持 0
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(4, 4), requestId);
        BinaryPrimitives.WriteInt32LittleEndian(pdu.AsSpan(8, 4), hr);
        return pdu;
    }

    /// <summary>CS_MULTITRANSPORT 的载荷:4 字节小端能力位。</summary>
    public static byte[] BuildClientCapabilities()
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload,
            RdpDiagnostics.MultitransportFlagsOverride ?? ClientMultitransportFlags);
        return payload;
    }

    /// <summary>
    /// 解析 Soft-Sync Request(主连接 drdynvc 静态通道的裸报文,已剥 CHANNEL_PDU_HEADER):
    ///   [0] 0x80  [1] Pad(0)  [2..5] Length(LE32,= 4+2+2+各隧道项)  [6..7] Flags(LE16)
    ///   [8..9] NumberOfTunnels(LE16)  随后每项:TunnelType(LE32)+ NumberOfDVCs(LE16)+ ChannelId(LE32×N)
    /// 整条报文长 2 + Length。
    /// </summary>
    public static bool TryParseSoftSyncRequest(byte[] data, out SoftSyncRequest request)
    {
        request = default;
        if (data.Length < 10 || (data[0] & 0xF0) != SoftSyncRequestCmd)
            return false;

        var length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2, 4));
        // Length = 自身 4 字节 + Flags(2) + NumberOfTunnels(2) + 隧道清单,最小 8
        if (length < 8 || 2L + length > data.Length)
            return false;

        var end = 2 + (int)length;
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6, 2));
        var tunnelCount = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8, 2));

        var tunnels = new List<SoftSyncTunnel>(tunnelCount);
        var p = 10;
        for (var i = 0; i < tunnelCount; i++)
        {
            if (p + 6 > end)
                return false;

            var type = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p, 4));
            var dvcCount = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p + 4, 2));
            p += 6;
            if ((long)p + 4L * dvcCount > end)
                return false;

            var channelIds = new uint[dvcCount];
            for (var c = 0; c < dvcCount; c++)
            {
                channelIds[c] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p, 4));
                p += 4;
            }

            tunnels.Add(new SoftSyncTunnel(type, channelIds));
        }

        request = new SoftSyncRequest(flags, tunnels.ToArray());
        return true;
    }

    /// <summary>
    /// 组 Soft-Sync Response:
    ///   [0] 0x90  [1] Pad(0)  [2..5] NumberOfTunnels(LE32)  [6..] TunnelType(LE32)×N。
    /// N=0 表示客户端继续在 TCP 上收发 drdynvc;N=1 且类型为 UDPFECR 表示出站切到可靠 UDP 隧道。
    /// </summary>
    public static byte[] BuildSoftSyncResponse(IReadOnlyList<uint> tunnelTypes)
    {
        var count = tunnelTypes?.Count ?? 0;
        var pdu = new byte[6 + count * 4];
        pdu[0] = SoftSyncResponseCmd;
        // pdu[1] 为 padding,保持 0
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(2, 4), (uint)count);
        for (var i = 0; i < count; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6 + i * 4, 4), tunnelTypes![i]);
        return pdu;
    }
}

/// <summary>解析出来的 Server Initiate Multitransport Request。</summary>
public readonly record struct MultitransportInitiateRequest(
    uint RequestId, ushort RequestedProtocol, ushort Reserved, byte[] SecurityCookie);

/// <summary>Soft-Sync Request 里的一条隧道条目:隧道类型 + 属于它的动态通道号。</summary>
public readonly record struct SoftSyncTunnel(uint TunnelType, uint[] ChannelIds);

/// <summary>解析出来的 DYNVC_SOFT_SYNC_REQUEST。</summary>
public readonly record struct SoftSyncRequest(ushort Flags, SoftSyncTunnel[] Tunnels);
