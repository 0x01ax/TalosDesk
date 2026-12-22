using System.Buffers.Binary;

namespace TalosDesk.Rdp;

/// <summary>
/// MS-RDPEUDP 版本 1/2 的线格式:定长头、SYN/SYN+ACK、ACK 向量 RLE、数据报拼装。
///
/// 这套协议的字段一律**大端**(和 RDP 其余层的小端相反,照搬 FreeRDP rdpudp.c 的口径)。
/// 版本 3(MS-RDPEUDP2)没有实现:收到服务端选 3 时按 2 处理,和 FreeRDP 未 offerV3 时一致。
/// </summary>
public static class RdpUdpWire
{
    public const int MtuDefault = 1232;
    public const int MtuMin = 1132;
    public const int HeaderLength = 8;
    public const int ReceiveWindow = 64;
    public const int ReceiveSlots = 32768;
    public const int ReceiveReach = 32767;
    public const int AckRoom = 64;
    public const int MaxAckVector = 2048;

    /// <summary>
    /// 版本 1/2 完整数据报的固定开销:8 字节 FEC 头 + 64 字节 ACK 向量预留 + 8 字节源载荷头。
    /// 单条有效载荷最多 <c>mtu - 80</c>(1232 → 1152),见 FreeRDP rdpudp_get_max_payload。
    /// </summary>
    public const int MaxPayloadOverhead = HeaderLength + AckRoom + 8;

    public const ushort FlagSyn = 0x0001;
    public const ushort FlagAck = 0x0004;
    public const ushort FlagData = 0x0008;
    public const ushort FlagFec = 0x0010;
    public const ushort FlagCn = 0x0020;
    public const ushort FlagCwr = 0x0040;
    public const ushort FlagAckOfAcks = 0x0100;
    public const ushort FlagCorrelationId = 0x0800;
    public const ushort FlagSynEx = 0x1000;

    /// <summary>SYNDATAEX 的 synExFlags:后面的 udpVersion 字段有效。</summary>
    public const ushort SynExVersionInfoValid = 0x0001;

    public const ushort Version1 = 0x0001;
    public const ushort Version2 = 0x0002;
    public const ushort Version3 = 0x0101;

    public const ushort ClientVersion = Version2;

    /// <summary>ACK 向量元素里的两位状态:0 = 收到,3 = 未收到。</summary>
    public const byte AckVectorStateReceived = 0;
    public const byte AckVectorStateNotYetReceived = 3;

    /// <summary>SYN 报文里 snSourceAck 的固定占位值。</summary>
    public const uint SynSourceAck = 0xFFFFFFFF;

    // ---- 32 位序号回绕运算(有符号差值) ----

    public static bool Seq32After(uint a, uint b) => unchecked((int)(a - b)) > 0;

    public static int Seq32Diff(uint a, uint b) => unchecked((int)(a - b));

    public static uint Seq32Add(uint a, uint b) => unchecked(a + b);

    public static uint Seq32Sub(uint a, uint b) => unchecked(a - b);

    // ---- FEC 头 ----

    public readonly record struct RdpUdpHeader(uint SnSourceAck, ushort ReceiveWindowSize, ushort Flags);

    public static bool TryParseHeader(ReadOnlySpan<byte> data, out RdpUdpHeader header)
    {
        header = default;
        if (data.Length < HeaderLength)
            return false;

        header = new RdpUdpHeader(
            BinaryPrimitives.ReadUInt32BigEndian(data),
            BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2)));
        return true;
    }

    // ---- SYN / SYN+ACK ----

    /// <summary>
    /// 组 SYN:snSourceAck=0xFFFFFFFF、window=64、flags=SYN|SYNEX、ISN、上行/下行 MTU、
    /// SYNDATAEX(版本信息有效 + 协议版本),整包零填充到 MTU。
    /// </summary>
    public static byte[] BuildSyn(uint initialSequence, ushort mtu = MtuDefault, ushort version = ClientVersion)
    {
        var size = mtu < MtuMin ? MtuDefault : mtu;
        var packet = new byte[size];
        var span = packet.AsSpan();

        BinaryPrimitives.WriteUInt32BigEndian(span, SynSourceAck);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), ReceiveWindow);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(6, 2), FlagSyn | FlagSynEx);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(8, 4), initialSequence);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(12, 2), (ushort)size);   // upMtu
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(14, 2), (ushort)size);   // downMtu
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(16, 2), SynExVersionInfoValid);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(18, 2), version);
        return packet;
    }

    /// <summary>解析出来的 SYN+ACK 参数。</summary>
    public readonly record struct RdpUdpSynAck(
        uint PeerInitialSequence,
        int Mtu,
        int ReceiveWindow,
        ushort Version,
        bool HasCorrelationId);

    /// <summary>
    /// 解析服务端回的 SYN+ACK。任何校验不过(长度、flags、snSourceAck 不是我方 ISN)都返回 false,
    /// 由调用方当丢包处理等重传。
    /// </summary>
    public static bool TryParseSynAck(ReadOnlySpan<byte> data, uint expectedClientInitial, int maxMtu, out RdpUdpSynAck ack)
    {
        ack = default;
        if (data.Length < 16 || !TryParseHeader(data, out var header))
            return false;

        // 必须同时带 SYN 和 ACK(有的实现把这个例子写成 0x0005,按语义只认这两位)。
        if ((header.Flags & (FlagSyn | FlagAck)) != (FlagSyn | FlagAck))
            return false;

        if (header.SnSourceAck != expectedClientInitial)
            return false;

        var peerInitial = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
        var upMtu = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12, 2));
        // 14..16 是 downMtu:服务端告诉我们它愿意收多大,我们不按它往下压。
        var offset = 16;

        if ((header.Flags & FlagCorrelationId) != 0)
        {
            if (data.Length - offset < 32)
                return false;
            offset += 32;
        }

        var version = Version1;
        if ((header.Flags & FlagSynEx) != 0 && data.Length - offset >= 4)
        {
            var synExFlags = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            var udpVersion = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 2, 2));
            if ((synExFlags & SynExVersionInfoValid) != 0)
            {
                version = udpVersion switch
                {
                    Version1 => Version1,
                    Version2 => Version2,
                    // 我方 SYN 没有 offer 版本 3,服务端选 3 时按 2 通信。
                    Version3 => Version2,
                    _ => Version1,
                };
            }
        }

        var ceiling = Math.Max(MtuMin, maxMtu);
        var mtu = Math.Clamp((int)upMtu, MtuMin, ceiling);
        ack = new RdpUdpSynAck(peerInitial, mtu, header.ReceiveWindowSize, version, (header.Flags & FlagCorrelationId) != 0);
        return true;
    }

    // ---- ACK 向量 ----

    public static int AckVectorPadding(int count) => (4 - (count & 3)) & 3;

    /// <summary>未收到任何数据时的空 ACK 向量:uAckVectorSize=0 + 2 字节补齐(共 4 字节)。</summary>
    public static byte[] EncodeEmptyAckVector() => [0x00, 0x00, 0x00, 0x00];

    /// <summary>
    /// 编码 ACK 向量:从 recvHighest 往低位逐序号扫到 ackVectorStart(最多回看 RECEIVE_REACH-1,
    /// 窗口会截断),把 3 位状态压成 run-length 元素。
    ///
    /// 元素格式与 MS-RDPEUDP 4.2.3 的示例注释不一致:FreeRDP 与 Windows 实际都是
    /// <c>(state &lt;&lt; 6) | (run - 1)</c>,低 6 位存「条数减 1」(1..64 条)。这里照实机口径。
    /// 元素上限 <see cref="MaxAckVector"/>;放不下时从最老的尾部截断,保住从 snSourceAck 起的最新条目。
    /// </summary>
    public static byte[] EncodeAckVector(
        uint recvHighest, uint ackVectorStart, uint recvNext, Func<uint, bool> isSlotReceived, int room)
    {
        var elements = new byte[MaxAckVector];
        var count = 0;

        var highest = recvHighest;
        var low = ackVectorStart;
        if (Seq32After(low, highest))
            low = highest;
        if (Seq32Diff(highest, low) >= ReceiveReach)
            low = Seq32Sub(highest, ReceiveReach - 1);

        byte state = 0xFF;
        byte run = 0;
        var seq = highest;
        while (true)
        {
            var current = AckVectorStateReceived;
            if (!Seq32After(recvNext, seq))
            {
                // 尚未按序交付的序号:在槽里且槽的 seq 对得上才算收到。
                if (!isSlotReceived(seq))
                    current = AckVectorStateNotYetReceived;
            }

            if (current != state || run == 0x40)
            {
                if (run > 0)
                {
                    if (count >= MaxAckVector)
                        break;
                    elements[count++] = (byte)((state << 6) | (run - 1));
                }

                state = current;
                run = 0;
            }

            run++;

            if (seq == low)
                break;
            seq--;
        }

        if (run > 0 && count < MaxAckVector)
            elements[count++] = (byte)((state << 6) | (run - 1));

        // 放不下就砍最老的尾巴:2 字节长度头 + 元素 + 4 字节对齐补零要全塞进 room。
        while (count > 0 && 2 + count + AckVectorPadding(2 + count) > room)
            count--;

        var packet = new byte[2 + count + AckVectorPadding(2 + count)];
        BinaryPrimitives.WriteUInt16BigEndian(packet, (ushort)count);
        elements.AsSpan(0, count).CopyTo(packet.AsSpan(2));
        return packet;
    }

    /// <summary>
    /// 解码 ACK 向量(不含 2 字节长度头,只给元素字节)。从 snSourceAck 起逐序号递减;
    /// 只有状态 0(收到)的序号回调 acknowledge —— 3(未收到)是跳过的缺口。
    /// </summary>
    public static int DecodeAckVector(uint snSourceAck, ReadOnlySpan<byte> elements, Action<uint> acknowledge)
    {
        var seq = snSourceAck;
        var processed = 0;
        foreach (var element in elements)
        {
            var state = (byte)(element >> 6);
            var run = (element & 0x3F) + 1;
            for (var i = 0; i < run; i++)
            {
                if (state == AckVectorStateReceived)
                    acknowledge(seq);
                seq--;
                processed++;
            }
        }

        return processed;
    }

    // ---- 数据报拼装 ----

    /// <summary>
    /// 拼一条版本 1/2 报文:8 字节 FEC 头 + 已编码好的 ACK 向量(含长度头与补零)+ 可选 AckOfAcks +
    /// 可选源载荷头与数据。<paramref name="flags"/> 由调用方算好,须与后面带的段一致。
    /// </summary>
    public static byte[] BuildPacket(
        uint snSourceAck,
        ushort flags,
        ReadOnlySpan<byte> ackVector,
        uint? ackOfAcks,
        uint snCoded,
        uint snSourceStart,
        ReadOnlySpan<byte> payload)
    {
        var hasData = (flags & FlagData) != 0;
        var hasAoA = (flags & FlagAckOfAcks) != 0;
        var total = HeaderLength + ackVector.Length
            + (hasAoA ? 4 : 0)
            + (hasData ? 8 + payload.Length : 0);

        var packet = new byte[total];
        var span = packet.AsSpan();
        var offset = 0;

        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), snSourceAck);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset + 4, 2), ReceiveWindow);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset + 6, 2), flags);
        offset += HeaderLength;

        ackVector.CopyTo(span.Slice(offset));
        offset += ackVector.Length;

        if (hasAoA)
        {
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), ackOfAcks ?? 0);
            offset += 4;
        }

        if (hasData)
        {
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), snCoded);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset + 4, 4), snSourceStart);
            offset += 8;
            payload.CopyTo(span.Slice(offset));
        }

        return packet;
    }
}
