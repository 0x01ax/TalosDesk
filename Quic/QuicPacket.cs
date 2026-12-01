using System.Buffers.Binary;

namespace TalosDesk.Quic;

/// <summary>
/// QUIC 包的形状(RFC 9000 §17)。握手期用长头(带版本与两级连接 ID),
/// 1-RTT 之后用短头(连接 ID 与密钥都靠上下文隐式确定)。
///
/// 【为什么包头保护要单独写】首字节里的「包号长度」本身也被掩码盖住 ——
/// 不先解开它就不知道包号占几个字节,也就取不出正确的 AAD。顺序错了
/// 就是整包 AEAD 失败,看不出是掩码算错还是密钥错。
/// </summary>
public enum QuicPacketType
{
    Initial = 0,
    ZeroRtt = 1,
    Handshake = 2,
    Retry = 3,

    /// <summary>短头的逻辑类型。它不占首字节那两位,只用于内部分类。</summary>
    Short = 4,
}

public sealed class QuicHeader
{
    public bool LongHeader { get; init; }

    public QuicPacketType Type { get; init; }

    public uint Version { get; init; }

    public byte[] DestinationConnectionId { get; init; } = Array.Empty<byte>();

    public byte[] SourceConnectionId { get; init; } = Array.Empty<byte>();

    public byte[] Token { get; init; } = Array.Empty<byte>();

    /// <summary>包号在这个包里的起始位置。</summary>
    public int PacketNumberOffset { get; init; }

    /// <summary>载荷(密文)起始位置 = AAD 的结束位置。</summary>
    public int PayloadOffset { get; init; }

    /// <summary>密文长度(不含 16 字节标签)。</summary>
    public int PayloadLength { get; init; }

    public int PacketNumberLength { get; init; }

    /// <summary>
    /// 短头的密钥相位位(RFC 9001 §6)。长头没有这个概念,固定为 0。
    /// 它翻转一次就意味着对端做了一次 key update —— 再用旧密钥解就是整包 AEAD 失败。
    /// </summary>
    public int KeyPhase { get; init; }

    public ulong PacketNumber { get; init; }

    /// <summary>长头 length 字段的原文(包号 + 密文 + 标签)。短头为 0。</summary>
    public int WireLength { get; init; }

    /// <summary>这个包在接收缓冲里占多少字节(同一次读取里可能有多个包首尾相接)。</summary>
    public int TotalLength => LongHeader ? PacketNumberOffset + WireLength : PayloadOffset + PayloadLength + QuicPacketKeys.TagSize;

    public ReadOnlySpan<byte> Ciphertext(ReadOnlySpan<byte> packet) =>
        packet.Slice(PayloadOffset, PayloadLength);

    public ReadOnlySpan<byte> Tag(ReadOnlySpan<byte> packet) =>
        packet.Slice(PayloadOffset + PayloadLength, QuicPacketKeys.TagSize);
}

public static class QuicPacket
{
    /// <summary>QUIC v1 的版本号(RFC 9000 §15)。</summary>
    public const uint Version1 = 0x00000001;

    /// <summary>客户端首个包必须至少 1200 字节,否则服务端直接丢(RFC 9000 §14.1)。</summary>
    public const int MinInitialSize = 1200;

    /// <summary>
    /// 构造长头包。会把载荷加密、加标签、再对首字节与包号做掩码 ——
    /// 返回的字节已经是可以在线上发的样子。
    /// </summary>
    public static byte[] BuildLong(
        QuicPacketType type,
        uint version,
        ReadOnlySpan<byte> destinationConnectionId,
        ReadOnlySpan<byte> sourceConnectionId,
        ReadOnlySpan<byte> token,
        ulong packetNumber,
        ReadOnlySpan<byte> frames,
        QuicPacketKeys keys,
        int packetNumberLength = 2)
    {
        if (packetNumberLength is < 1 or > 4)
            throw new QuicException($"包号长度只能是 1..4,收到 {packetNumberLength}");

        var header = new QuicWriter(128);
        header.WriteByte((byte)(0xC0 | ((int)type << 4) | (packetNumberLength - 1)));
        header.WriteUInt32(version);
        header.WriteByte((byte)destinationConnectionId.Length);
        header.WriteBytes(destinationConnectionId);
        header.WriteByte((byte)sourceConnectionId.Length);
        header.WriteBytes(sourceConnectionId);
        if (type == QuicPacketType.Initial)
            header.WriteVarintBytes(token);

        // length = 包号 + 密文 + 标签。这个值必须提前知道,所以先把整段长度算死。
        header.WriteVarint((ulong)(packetNumberLength + frames.Length + QuicPacketKeys.TagSize));

        var packetNumberOffset = header.Length;
        WritePacketNumber(header, packetNumber, packetNumberLength);

        return SealAndMask(header.ToArray(), packetNumberOffset, packetNumber, frames, keys, packetNumberLength);
    }

    /// <summary>
    /// 构造短头包(1-RTT)。短头没有版本、也没有连接 ID 长度字段,但对端的连接 ID
    /// 仍然要原样写在首字节后面 —— 服务端靠它找回连接,不写就是「包发出去没人理」。
    /// </summary>
    public static byte[] BuildShort(
        ReadOnlySpan<byte> destinationConnectionId,
        ulong packetNumber,
        ReadOnlySpan<byte> frames,
        QuicPacketKeys keys,
        int packetNumberLength = 2,
        int keyPhase = 0)
    {
        var header = new QuicWriter(64);
        // 0x40 固定位 + (kp<<2) + 包号长度。
        header.WriteByte((byte)(0x40 | ((keyPhase & 1) << 2) | (packetNumberLength - 1)));
        header.WriteBytes(destinationConnectionId);

        var packetNumberOffset = header.Length;
        WritePacketNumber(header, packetNumber, packetNumberLength);

        return SealAndMask(header.ToArray(), packetNumberOffset, packetNumber, frames, keys, packetNumberLength);
    }

    private static byte[] SealAndMask(
        byte[] header,
        int packetNumberOffset,
        ulong packetNumber,
        ReadOnlySpan<byte> frames,
        QuicPacketKeys keys,
        int packetNumberLength)
    {
        var ciphertext = new byte[frames.Length];
        var tag = new byte[QuicPacketKeys.TagSize];
        keys.Seal(packetNumber, header, frames, ciphertext, tag);

        var packet = new byte[header.Length + ciphertext.Length + tag.Length];
        header.CopyTo(packet, 0);
        ciphertext.CopyTo(packet, header.Length);
        tag.CopyTo(packet, header.Length + ciphertext.Length);

        // 取样必须从「包号起点 + 4」取 16 字节,与包号实际长度无关。
        var sampleAt = packetNumberOffset + 4;
        if (sampleAt + QuicPacketKeys.SampleSize > packet.Length)
            throw new QuicException("包太短,取不出包头保护样本(载荷需要至少 4 字节)");

        Span<byte> mask = stackalloc byte[QuicPacketKeys.SampleSize];
        keys.FillHeaderMask(packet.AsSpan(sampleAt, QuicPacketKeys.SampleSize), mask);

        var longHeader = (packet[0] & 0x80) != 0;
        packet[0] ^= (byte)(mask[0] & (longHeader ? 0x0F : 0x1F));
        for (var i = 0; i < packetNumberLength; i++)
            packet[packetNumberOffset + i] ^= mask[1 + i];

        return packet;
    }

    private static void WritePacketNumber(QuicWriter header, ulong packetNumber, int length)
    {
        // 包号在线上只放低 N 字节;高位靠接收方按最近收到的最大包号还原。
        for (var i = length - 1; i >= 0; i--)
            header.WriteByte((byte)(packetNumber >> (8 * i)));
    }

    /// <summary>
    /// 解析一个受保护的包。解不开(掩码/标签/长度任何一个不对)就返回 false,
    /// 调用方当丢包处理 —— QUIC 不区分「丢了」和「坏了」。
    /// </summary>
    public static bool TryParse(
        ReadOnlySpan<byte> packet,
        QuicPacketKeys keys,
        int shortHeaderDcidLength,
        out QuicHeader? header,
        out byte[] frames,
        out QuicException? error)
    {
        header = null;
        frames = Array.Empty<byte>();
        error = null;

        if (packet.Length < 1 + 4 + QuicPacketKeys.TagSize)
        {
            error = new QuicException($"包太短:{packet.Length} 字节");
            return false;
        }

        try
        {
            var longHeader = (packet[0] & 0x80) != 0;
            var offset = longHeader ? 7 : 1;   // 长头首字节 + 版本(4)+ dcidLen + dcid... 逐个读

            var writer = new QuicWriter(packet.Length);
            writer.WriteBytes(packet);          // 在副本上解掩码,不碰调用方的缓冲
            var work = writer.ToArray();

            var type = QuicPacketType.Initial;
            int packetNumberOffset;
            var lengthField = 0;
            byte[] token = Array.Empty<byte>();

            byte[] dcid = Array.Empty<byte>();
            byte[] scid = Array.Empty<byte>();
            uint version = 0;

            if (longHeader)
            {
                version = BinaryPrimitives.ReadUInt32BigEndian(work.AsSpan(1));
                var dcidLength = work[5];
                if (6 + dcidLength + 1 > work.Length)
                {
                    error = new QuicException("长头包连接 ID 越界");
                    return false;
                }

                dcid = work.AsSpan(6, dcidLength).ToArray();
                offset = 6 + dcidLength;

                var scidLength = work[offset];
                offset++;
                if (offset + scidLength + 1 > work.Length)
                {
                    error = new QuicException("长头包源连接 ID 越界");
                    return false;
                }

                scid = work.AsSpan(offset, scidLength).ToArray();
                offset += scidLength;

                type = (QuicPacketType)((work[0] >> 4) & 0x03);

                var reader = new QuicReader(work.AsSpan(offset));
                if (type == QuicPacketType.Retry)
                {
                    error = new QuicException("Retry 包暂不处理(地址验证用不到)");
                    return false;
                }

                if (type == QuicPacketType.Initial)
                    token = reader.ReadVarintBytes().ToArray();

                var length = reader.ReadVarint();
                packetNumberOffset = offset + reader.Offset;

                if (length > (ulong)(work.Length - packetNumberOffset))
                {
                    error = new QuicException("长头包 length 字段超出实际长度");
                    return false;
                }

                if (length < 1 + QuicPacketKeys.TagSize)
                {
                    error = new QuicException("长头包载荷短于标签长度");
                    return false;
                }

                // 一次读里可能并排好几个包,所以载荷长度只能信 length 字段,
                // 不能拿「缓冲区剩下多少」当长度。
                lengthField = (int)length;
            }
            else
            {
                // 短头没有版本,但**有连接 ID**:首字节之后紧跟对端连接 ID。
                // 少算这一段会让掩码样本位置、包号、AAD 全部错位 —— 解出来的
                // 包号是天文数字,报错却写成「密钥或包号不对」,看不出真正原因。
                if (1 + shortHeaderDcidLength > work.Length)
                {
                    error = new QuicException("短头包连接 ID 越界");
                    return false;
                }

                dcid = shortHeaderDcidLength > 0
                    ? work.AsSpan(1, shortHeaderDcidLength).ToArray()
                    : Array.Empty<byte>();
                packetNumberOffset = 1 + shortHeaderDcidLength;
                type = QuicPacketType.Short;   // 短头不带类型;它永远属于 1-RTT
            }

            if (packetNumberOffset + 4 + QuicPacketKeys.SampleSize > work.Length)
            {
                error = new QuicException("包头保护样本越界");
                return false;
            }

            Span<byte> mask = stackalloc byte[QuicPacketKeys.SampleSize];
            keys.FillHeaderMask(work.AsSpan(packetNumberOffset + 4, QuicPacketKeys.SampleSize), mask);

            work[0] ^= (byte)(mask[0] & (longHeader ? 0x0F : 0x1F));
            var packetNumberLength = (work[0] & 0x03) + 1;
            // 解掩码后才能读到密钥相位位 —— 它被掩码盖住了。
            var keyPhase = longHeader ? 0 : (work[0] >> 2) & 1;

            ulong packetNumber = 0;
            for (var i = 0; i < packetNumberLength; i++)
            {
                work[packetNumberOffset + i] ^= mask[1 + i];
                packetNumber = (packetNumber << 8) | work[packetNumberOffset + i];
            }

            var payloadOffset = packetNumberOffset + packetNumberLength;
            var remaining = longHeader
                ? lengthField - packetNumberLength - QuicPacketKeys.TagSize
                : work.Length - payloadOffset - QuicPacketKeys.TagSize;

            if (remaining < 0)
            {
                error = new QuicException("包号长度异常,载荷不足");
                return false;
            }

            header = new QuicHeader
            {
                LongHeader = longHeader,
                Type = type,
                Version = version,
                DestinationConnectionId = dcid,
                SourceConnectionId = scid,
                Token = token,
                PacketNumberOffset = packetNumberOffset,
                PacketNumberLength = packetNumberLength,
                KeyPhase = keyPhase,
                PayloadOffset = payloadOffset,
                PayloadLength = remaining,
                WireLength = lengthField,
                PacketNumber = packetNumber,
            };

            // AAD 必须是解掩码后的包头;把 work 里那一段拷回原缓冲会让调用方困惑,
            // 所以解密用 work(它已经是解除掩码的样子)。
            var plain = new byte[remaining];
            var opened = keys.TryOpen(
                packetNumber,
                work.AsSpan(0, payloadOffset),
                work.AsSpan(payloadOffset, remaining),
                work.AsSpan(payloadOffset + remaining, QuicPacketKeys.TagSize),
                plain);

            if (!opened)
            {
                // 把「解掩码后的首字节」也带出来:密钥相位翻转(对端 key update)
                // 与包号/密钥真错,唯一能区分的信号就是这一位的值。
                error = new QuicException(
                    $"包 {packetNumber} 的 AEAD 校验失败(密钥或包号不对;解掩码首字节 0x{work[0]:X2} " +
                    $"kp={keyPhase} pnl={packetNumberLength} len={packet.Length})");
                header = null;
                return false;
            }

            frames = plain;
            return true;
        }
        catch (QuicException ex)
        {
            header = null;
            error = ex;
            return false;
        }
    }
}
