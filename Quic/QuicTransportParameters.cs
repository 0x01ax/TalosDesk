namespace TalosDesk.Quic;

/// <summary>
/// QUIC 传输参数(RFC 9000 §18)。它搭 TLS 扩展 0x39 的车过河,内容却是 QUIC 自己的:
/// 每个参数 = 参数 ID(varint) + 长度(varint) + 值。
///
/// 【为什么必须发】QUIC 规定双方都得带 initial_source_connection_id,而且必须与
/// 包头上写的源连接 ID 一致。漏了或对不上,服务端一律 PROTOCOL_VIOLATION 断开。
/// </summary>
public sealed class QuicTransportParameters
{
    // 参数 ID 与下面的同名属性只差一个 Param 前缀 —— 两者的含义确实一样,
    // 但不能同名:C# 不允许一个类型里同时有常量与属性叫同一个名字。
    public const ulong ParamOriginalDestinationConnectionId = 0x00;
    public const ulong ParamMaxIdleTimeout = 0x01;
    public const ulong ParamStatelessResetToken = 0x02;
    public const ulong ParamMaxUdpPayloadSize = 0x03;
    public const ulong ParamInitialMaxData = 0x04;
    public const ulong ParamInitialMaxStreamDataBidiLocal = 0x05;
    public const ulong ParamInitialMaxStreamDataBidiRemote = 0x06;
    public const ulong ParamInitialMaxStreamDataUni = 0x07;
    public const ulong ParamInitialMaxStreamsBidi = 0x08;
    public const ulong ParamInitialMaxStreamsUni = 0x09;
    public const ulong ParamAckDelayExponent = 0x0A;
    public const ulong ParamMaxAckDelay = 0x0B;
    public const ulong ParamDisableActiveMigration = 0x0C;
    public const ulong ParamPreferredAddress = 0x0D;
    public const ulong ParamActiveConnectionIdLimit = 0x0E;
    public const ulong ParamInitialSourceConnectionId = 0x0F;
    public const ulong ParamRetrySourceConnectionId = 0x10;

    /// <summary>已解析出来的参数(只留本实现用得到的那些,其余原样忽略)。</summary>
    public ulong IdleTimeoutMilliseconds { get; private set; } = 30_000;

    public ulong MaxUdpPayload { get; private set; } = 1200;

    public ulong InitialMaxData { get; private set; } = 1 << 20;

    public ulong InitialMaxStreamDataBidiLocal { get; private set; } = 1 << 18;

    public ulong InitialMaxStreamDataBidiRemote { get; private set; } = 1 << 18;

    public ulong InitialMaxStreamDataUni { get; private set; } = 1 << 18;

    public ulong InitialMaxStreamsBidi { get; private set; } = 100;

    public ulong InitialMaxStreamsUni { get; private set; } = 3;

    public ulong ActiveConnectionIdLimit { get; private set; } = 2;

    public byte[] InitialSourceConnectionId { get; private set; } = Array.Empty<byte>();

    /// <summary>服务端如果给 preferred_address(0x0D),把整段原文留着 —— 我们不用,但要知道它存在。</summary>
    public bool HasPreferredAddress { get; private set; }

    /// <summary>构造客户端那份。值都往保守里取:够用就行,给大了反而给服务端放宽了内存压力。</summary>
    public static byte[] BuildClient(ReadOnlySpan<byte> sourceConnectionId)
    {
        var writer = new QuicWriter(128);

        WriteVarintParameter(writer, ParamMaxIdleTimeout, 30_000);
        WriteVarintParameter(writer, ParamMaxUdpPayloadSize, 1400);
        WriteVarintParameter(writer, ParamInitialMaxData, 1 << 20);
        WriteVarintParameter(writer, ParamInitialMaxStreamDataBidiLocal, 1 << 18);
        WriteVarintParameter(writer, ParamInitialMaxStreamDataBidiRemote, 1 << 18);
        WriteVarintParameter(writer, ParamInitialMaxStreamDataUni, 1 << 18);
        WriteVarintParameter(writer, ParamInitialMaxStreamsBidi, 100);
        WriteVarintParameter(writer, ParamInitialMaxStreamsUni, 3);
        WriteVarintParameter(writer, ParamActiveConnectionIdLimit, 2);

        // 空值参数:长度 0。
        writer.WriteVarint(ParamDisableActiveMigration);
        writer.WriteVarint(0);

        writer.WriteVarint(ParamInitialSourceConnectionId);
        writer.WriteVarint((ulong)sourceConnectionId.Length);
        writer.WriteBytes(sourceConnectionId);

        return writer.ToArray();
    }

    private static void WriteVarintParameter(QuicWriter writer, ulong id, ulong value)
    {
        writer.WriteVarint(id);
        writer.WriteVarint((ulong)QuicVarint.SizeOf(value));
        writer.WriteVarint(value);
    }

    /// <summary>
    /// 解析服务端那份。未知 ID 必须跳过而不是报错 —— 参数集合以后还会加新的,
    /// 这正是它们带长度字段的原因。
    /// </summary>
    public static QuicTransportParameters Parse(ReadOnlySpan<byte> data)
    {
        var result = new QuicTransportParameters();
        var reader = new QuicReader(data);

        while (!reader.IsEmpty)
        {
            var id = reader.ReadVarint();
            var value = reader.ReadVarintBytes();

            switch (id)
            {
                case ParamMaxIdleTimeout:
                    result.IdleTimeoutMilliseconds = ReadVarint(value);
                    break;
                case ParamMaxUdpPayloadSize:
                    result.MaxUdpPayload = ReadVarint(value);
                    break;
                case ParamInitialMaxData:
                    result.InitialMaxData = ReadVarint(value);
                    break;
                case ParamInitialMaxStreamDataBidiLocal:
                    result.InitialMaxStreamDataBidiLocal = ReadVarint(value);
                    break;
                case ParamInitialMaxStreamDataBidiRemote:
                    result.InitialMaxStreamDataBidiRemote = ReadVarint(value);
                    break;
                case ParamInitialMaxStreamDataUni:
                    result.InitialMaxStreamDataUni = ReadVarint(value);
                    break;
                case ParamInitialMaxStreamsBidi:
                    result.InitialMaxStreamsBidi = ReadVarint(value);
                    break;
                case ParamInitialMaxStreamsUni:
                    result.InitialMaxStreamsUni = ReadVarint(value);
                    break;
                case ParamActiveConnectionIdLimit:
                    result.ActiveConnectionIdLimit = ReadVarint(value);
                    break;
                case ParamInitialSourceConnectionId:
                    result.InitialSourceConnectionId = value.ToArray();
                    break;
                case ParamPreferredAddress:
                    result.HasPreferredAddress = true;
                    break;
            }
        }

        return result;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> value)
    {
        if (value.Length == 0)
            throw new QuicException("传输参数声明为 varint 却是空值");

        var offset = 0;
        return QuicVarint.Read(value, ref offset);
    }
}
