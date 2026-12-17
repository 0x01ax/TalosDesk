using System.Buffers.Binary;

namespace TalosDesk.Quic;

/// <summary>
/// QUIC 的线上编码基础:可变长整数 + 读写缓冲(RFC 9000 §16)。
///
/// 【为什么单独一个文件】varint 在 QUIC 里无处不在 —— 包头长度、流 ID、偏移、
/// 错误码、传输参数全是它。首两比特决定总长(1/2/4/8 字节),读错一个字节
/// 后面整包都解不开;这种编码必须配测试向量单独验证,不能混在会话逻辑里。
/// </summary>
public static class QuicVarint
{
    /// <summary>62 位上限。大于它的值在线上根本表达不出来。</summary>
    public const ulong MaxValue = (1UL << 62) - 1;

    /// <summary>这个值写进线上要占几个字节。</summary>
    public static int SizeOf(ulong value) => value switch
    {
        < 1UL << 6 => 1,
        < 1UL << 14 => 2,
        < 1UL << 30 => 4,
        _ => 8,
    };

    public static void Write(Span<byte> buffer, ulong value)
    {
        if (value > MaxValue)
            throw new QuicException($"varint 超出 62 位:{value}");

        switch (SizeOf(value))
        {
            case 1:
                buffer[0] = (byte)value;
                break;
            case 2:
                BinaryPrimitives.WriteUInt16BigEndian(buffer, (ushort)(value | 0x4000));
                break;
            case 4:
                BinaryPrimitives.WriteUInt32BigEndian(buffer, (uint)(value | 0x80000000));
                break;
            default:
                BinaryPrimitives.WriteUInt64BigEndian(buffer, value | 0xC000000000000000UL);
                break;
        }
    }

    /// <summary>读一个 varint,并把 offset 往前推。数据不够时抛异常而不是返回 0 —— 半包当成 0 会静默解错。</summary>
    public static ulong Read(ReadOnlySpan<byte> buffer, ref int offset)
    {
        if (offset >= buffer.Length)
            throw new QuicException("varint 越界:缓冲已空");

        var first = buffer[offset];
        var size = 1 << (first >> 6);
        if (offset + size > buffer.Length)
            throw new QuicException($"varint 越界:需要 {size} 字节,只剩 {buffer.Length - offset}");

        ulong value = (ulong)(first & 0x3F);
        for (var i = 1; i < size; i++)
            value = (value << 8) | buffer[offset + i];

        offset += size;
        return value;
    }
}

/// <summary>
/// 只增不减的写缓冲。QUIC 会把一个包的载荷拼在内存里再整体加密,
/// 中途还要回填长度字段(传输参数、HTTP/3 帧头都有),所以要能定位回改。
/// </summary>
public sealed class QuicWriter
{
    private byte[] _buffer;

    public QuicWriter(int capacity = 512) => _buffer = new byte[Math.Max(capacity, 16)];

    public int Length { get; private set; }

    public ReadOnlySpan<byte> Span => _buffer.AsSpan(0, Length);

    public void Clear() => Length = 0;

    private Span<byte> Reserve(int count)
    {
        if (Length + count > _buffer.Length)
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Length + count));

        var span = _buffer.AsSpan(Length, count);
        Length += count;
        return span;
    }

    /// <summary>先占位、写完再回填的那种长度字段(值总比占位时已知的多,所以只回填不搬家)。</summary>
    public int ReserveVarint(ulong value = 0)
    {
        var at = Length;
        WriteVarint(value);
        return at;
    }

    public void PatchVarint(int at, ulong value)
    {
        // 占位时用的是最终长度,所以原地重写不会越界。
        QuicVarint.Write(_buffer.AsSpan(at), value);
    }

    public void WriteByte(byte value) => Reserve(1)[0] = value;

    public void WriteUInt16(ushort value) => BinaryPrimitives.WriteUInt16BigEndian(Reserve(2), value);

    public void WriteUInt32(uint value) => BinaryPrimitives.WriteUInt32BigEndian(Reserve(4), value);

    public void WriteVarint(ulong value) => QuicVarint.Write(Reserve(QuicVarint.SizeOf(value)), value);

    public void WriteBytes(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Reserve(bytes.Length));

    /// <summary>带 varint 长度前缀的字节串(TLS 消息、HTTP/3 字段值都用这个形状)。</summary>
    public void WriteVarintBytes(ReadOnlySpan<byte> bytes)
    {
        WriteVarint((ulong)bytes.Length);
        WriteBytes(bytes);
    }

    public byte[] ToArray() => _buffer.AsSpan(0, Length).ToArray();
}

/// <summary>
/// 只读游标。读取越界一律抛异常:QUIC 里静默截断等于把加密边界算错,
/// 失败面会跑到几层之外(表现为 AEAD 校验不过),那时候已经查不出根因了。
/// </summary>
public ref struct QuicReader
{
    private readonly ReadOnlySpan<byte> _span;

    public QuicReader(ReadOnlySpan<byte> span)
    {
        _span = span;
        Offset = 0;
    }

    public int Offset { get; set; }

    public int Remaining => _span.Length - Offset;

    public bool IsEmpty => Offset >= _span.Length;

    public byte ReadByte()
    {
        if (Offset >= _span.Length)
            throw new QuicException("读字节越界");

        return _span[Offset++];
    }

    public ushort ReadUInt16()
    {
        var span = Take(2);
        return BinaryPrimitives.ReadUInt16BigEndian(span);
    }

    public uint ReadUInt32()
    {
        var span = Take(4);
        return BinaryPrimitives.ReadUInt32BigEndian(span);
    }

    /// <summary>TLS 握手里的 3 字节长度(消息长度、证书长度)。</summary>
    public int ReadUInt24()
    {
        var span = Take(3);
        return (span[0] << 16) | (span[1] << 8) | span[2];
    }

    public ulong ReadVarint()
    {
        // QuicVarint.Read 按引用改位置,而属性不能按引用传 —— 借局部变量过一手。
        var offset = Offset;
        var value = QuicVarint.Read(_span, ref offset);
        Offset = offset;
        return value;
    }

    public ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || Offset + count > _span.Length)
            throw new QuicException($"读 {count} 字节越界,只剩 {Remaining}");

        var span = _span.Slice(Offset, count);
        Offset += count;
        return span;
    }

    public ReadOnlySpan<byte> ReadVarintBytes()
    {
        var length = ReadVarint();
        if (length > int.MaxValue)
            throw new QuicException("长度前缀过大");

        return Take((int)length);
    }

    public ReadOnlySpan<byte> ReadRemaining() => Take(Remaining);
}

/// <summary>
/// QUIC 层的异常。与 <see cref="Tunnel.TunnelException"/> 分开:QUIC 是独立协议栈,
/// 将来可能被别的上层(WebTransport 之类)复用,不该反向依赖 Tunnel。
/// </summary>
public class QuicException : Exception
{
    public QuicException(string message) : base(message) { }

    public QuicException(string message, Exception inner) : base(message, inner) { }
}
