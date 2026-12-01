namespace TalosDesk.Quic;

/// <summary>
/// 帧类型编号(RFC 9000 §19)。只列本实现会发或会认的那些 ——
/// 收到不认识的帧要报错断开(BAD_FRAME),不能默默跳过,否则流控与重传都会漂。
/// </summary>
public static class QuicFrameType
{
    public const ulong Padding = 0x00;
    public const ulong Ping = 0x01;
    public const ulong Ack = 0x02;
    public const ulong AckEcn = 0x03;
    public const ulong ResetStream = 0x04;
    public const ulong StopSending = 0x05;
    public const ulong Crypto = 0x06;
    public const ulong NewToken = 0x07;
    public const ulong MaxData = 0x10;
    public const ulong MaxStreamData = 0x11;
    public const ulong MaxStreamsBidi = 0x12;
    public const ulong MaxStreamsUni = 0x13;
    public const ulong DataBlocked = 0x14;
    public const ulong StreamDataBlocked = 0x15;
    public const ulong NewConnectionId = 0x18;
    public const ulong RetireConnectionId = 0x19;
    public const ulong PathChallenge = 0x1A;
    public const ulong PathResponse = 0x1B;
    public const ulong ConnectionClose = 0x1C;
    public const ulong ConnectionCloseApp = 0x1D;
    public const ulong HandshakeDone = 0x1E;
}

/// <summary>
/// 帧的写。读那侧放在会话的收包循环里 —— 帧的语义(要改哪个流的哪个偏移)
/// 只有会话知道,拆出来只是把状态传来传去。
/// </summary>
public static class QuicFrames
{
    public static void WritePadding(QuicWriter writer, int count)
    {
        for (var i = 0; i < count; i++)
            writer.WriteByte(0x00);
    }

    public static void WritePing(QuicWriter writer) => writer.WriteByte(0x01);

    /// <summary>
    /// ACK:一个或连续几段已收到的包号。参数是「降序」的段列表,
    /// 每项 (lowest, highest) 都含端点。
    /// </summary>
    public static void WriteAck(QuicWriter writer, IReadOnlyList<(ulong Lowest, ulong Highest)> ranges, ulong delayMicroseconds = 0)
    {
        if (ranges.Count == 0)
            throw new QuicException("ACK 至少要有一段");

        writer.WriteVarint(QuicFrameType.Ack);
        writer.WriteVarint(ranges[0].Highest);
        writer.WriteVarint(delayMicroseconds);
        writer.WriteVarint((ulong)(ranges.Count - 1));
        writer.WriteVarint(ranges[0].Highest - ranges[0].Lowest);

        for (var i = 1; i < ranges.Count; i++)
        {
            // gap = 上一段最低包号 - 这一段最高包号 - 2
            writer.WriteVarint(ranges[i - 1].Lowest - ranges[i].Highest - 2);
            writer.WriteVarint(ranges[i].Highest - ranges[i].Lowest);
        }
    }

    public static void WriteCrypto(QuicWriter writer, ulong offset, ReadOnlySpan<byte> data)
    {
        writer.WriteVarint(QuicFrameType.Crypto);
        writer.WriteVarint(offset);
        writer.WriteVarint((ulong)data.Length);
        writer.WriteBytes(data);
    }

    /// <summary>STREAM 帧总是带长度字段(0x0E/0x0F):不带长度时它必须占满整个包,不值得为省一个字节冒险。</summary>
    public static void WriteStream(QuicWriter writer, ulong streamId, ulong offset, ReadOnlySpan<byte> data, bool fin)
    {
        writer.WriteVarint(0x08 | 0x02 | 0x04 | (fin ? 0x01UL : 0));
        writer.WriteVarint(streamId);
        writer.WriteVarint(offset);
        writer.WriteVarint((ulong)data.Length);
        writer.WriteBytes(data);
    }

    public static void WriteMaxData(QuicWriter writer, ulong maximum)
    {
        writer.WriteVarint(QuicFrameType.MaxData);
        writer.WriteVarint(maximum);
    }

    public static void WriteMaxStreamData(QuicWriter writer, ulong streamId, ulong maximum)
    {
        writer.WriteVarint(QuicFrameType.MaxStreamData);
        writer.WriteVarint(streamId);
        writer.WriteVarint(maximum);
    }

    public static void WriteMaxStreams(QuicWriter writer, bool bidi, ulong maximum)
    {
        writer.WriteVarint(bidi ? QuicFrameType.MaxStreamsBidi : QuicFrameType.MaxStreamsUni);
        writer.WriteVarint(maximum);
    }

    public static void WriteHandshakeDone(QuicWriter writer) => writer.WriteVarint(QuicFrameType.HandshakeDone);

    public static void WriteConnectionClose(QuicWriter writer, ulong errorCode, ulong frameType, string reason, bool application)
    {
        writer.WriteVarint(application ? QuicFrameType.ConnectionCloseApp : QuicFrameType.ConnectionClose);
        writer.WriteVarint(errorCode);
        if (!application)
            writer.WriteVarint(frameType);

        var bytes = System.Text.Encoding.UTF8.GetBytes(reason);
        writer.WriteVarint((ulong)bytes.Length);
        writer.WriteBytes(bytes);
    }

    public static void WritePathResponse(QuicWriter writer, ReadOnlySpan<byte> data)
    {
        if (data.Length != 8)
            throw new QuicException("PATH_RESPONSE 必须带 8 字节");

        writer.WriteVarint(QuicFrameType.PathResponse);
        writer.WriteBytes(data);
    }
}

/// <summary>传输错误码(RFC 9000 §20.1)。日志里给得出人名的原因比裸数字有用。</summary>
public static class QuicErrorCode
{
    public const ulong NoError = 0x00;
    public const ulong InternalError = 0x01;
    public const ulong ConnectionRefused = 0x02;
    public const ulong FlowControlError = 0x03;
    public const ulong StreamLimitError = 0x04;
    public const ulong StreamStateError = 0x05;
    public const ulong FinalSizeError = 0x06;
    public const ulong FrameEncodingError = 0x07;
    public const ulong TransportParameterError = 0x08;
    public const ulong ConnectionIdLimitError = 0x09;
    public const ulong ProtocolViolation = 0x0A;
    public const ulong InvalidToken = 0x0B;
    public const ulong ApplicationError = 0x0C;
    public const ulong CryptoBufferExceeded = 0x0D;
    public const ulong KeyUpdateError = 0x0E;
    public const ulong AeadLimitReached = 0x0F;
    public const ulong NoViablePath = 0x10;
}
