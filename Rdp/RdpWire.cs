using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>RDP 报警。消息直接给用户看,所以一律写人话。</summary>
public sealed class RdpException : Exception
{
    public RdpException(string message) : base(message)
    {
    }

    public RdpException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// RDP 报文写入。和 SSH 相反,这里除了 TPKT/X.224 头之外几乎全是小端。
/// </summary>
public sealed class RdpWriter
{
    private readonly MemoryStream _buffer = new();

    public int Length => (int)_buffer.Length;

    public RdpWriter Byte(int value)
    {
        _buffer.WriteByte((byte)value);
        return this;
    }

    public RdpWriter UInt16(int value)
    {
        Span<byte> raw = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(raw, (ushort)value);
        _buffer.Write(raw);
        return this;
    }

    public RdpWriter UInt16Big(int value)
    {
        Span<byte> raw = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(raw, (ushort)value);
        _buffer.Write(raw);
        return this;
    }

    public RdpWriter UInt32(uint value)
    {
        Span<byte> raw = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(raw, value);
        _buffer.Write(raw);
        return this;
    }

    public RdpWriter UInt64(ulong value)
    {
        Span<byte> raw = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(raw, value);
        _buffer.Write(raw);
        return this;
    }

    public RdpWriter Raw(ReadOnlySpan<byte> data)
    {
        _buffer.Write(data);
        return this;
    }

    /// <summary>写一个 BER 单字节 INTEGER(02 01 vv),用于 MCS 的 DomainParameters 等。</summary>
    public RdpWriter Int(int value) => Byte(0x02).Byte(0x01).Byte(value);

    public byte[] ToArray() => _buffer.ToArray();
}

/// <summary>RDP 报文读取,越界一律抛 <see cref="RdpException"/>。</summary>
public sealed class RdpReader
{
    private readonly byte[] _data;
    private int _pos;

    public RdpReader(byte[] data, int offset = 0)
    {
        _data = data;
        _pos = offset;
    }

    public int Position => _pos;

    public int Remaining => _data.Length - _pos;

    public byte Byte()
    {
        if (_pos >= _data.Length)
            throw new RdpException("RDP 报文提前结束");
        return _data[_pos++];
    }

    public ushort UInt16()
    {
        if (Remaining < 2)
            throw new RdpException("RDP 报文提前结束(uint16)");
        var value = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_pos, 2));
        _pos += 2;
        return value;
    }

    public ushort UInt16Big()
    {
        if (Remaining < 2)
            throw new RdpException("RDP 报文提前结束(uint16be)");
        var value = BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(_pos, 2));
        _pos += 2;
        return value;
    }

    public uint UInt32()
    {
        if (Remaining < 4)
            throw new RdpException("RDP 报文提前结束(uint32)");
        var value = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(_pos, 4));
        _pos += 4;
        return value;
    }

    public byte[] Raw(int count)
    {
        if (count < 0 || Remaining < count)
            throw new RdpException("RDP 报文提前结束(原始字节)");
        var value = _data[_pos..(_pos + count)];
        _pos += count;
        return value;
    }

    public string Ascii(int count) => Encoding.ASCII.GetString(Raw(count));

    public void Skip(int count)
    {
        if (Remaining < count)
            throw new RdpException("RDP 报文提前结束(跳过)");
        _pos += count;
    }
}
