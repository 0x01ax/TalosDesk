using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace TalosDesk.Vnc;

/// <summary>
/// VNC 的线格式全部是大端 —— 跟 SSH/RDP 的小端正好相反,所以单独一套读写器,
/// 免得半路混用。分配置里 16/32 位整数一律走 BinaryPrimitives,不做位运算手拼。
/// </summary>
internal sealed class VncReader
{
    private readonly Stream _stream;

    public VncReader(Stream stream) => _stream = stream;

    public void ReadExactly(Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = _stream.Read(buffer[read..]);
            if (n <= 0)
                throw new VncException("连接被对端关闭");
            read += n;
        }
    }

    public byte U8()
    {
        Span<byte> one = stackalloc byte[1];
        ReadExactly(one);
        return one[0];
    }

    public ushort U16()
    {
        Span<byte> two = stackalloc byte[2];
        ReadExactly(two);
        return BinaryPrimitives.ReadUInt16BigEndian(two);
    }

    public int S32()
    {
        Span<byte> four = stackalloc byte[4];
        ReadExactly(four);
        return BinaryPrimitives.ReadInt32BigEndian(four);
    }

    /// <summary>无符号 32 位:能力码/计数都用它,值域不会超 int。</summary>
    public int U32()
    {
        Span<byte> four = stackalloc byte[4];
        ReadExactly(four);
        return (int)BinaryPrimitives.ReadUInt32BigEndian(four);
    }

    public string Ascii(int length)
    {
        if (length <= 0)
            return string.Empty;
        var buffer = new byte[length];
        ReadExactly(buffer);
        // 服务端名字多数是 UTF-8,中文名用 ASCII 解会变问号。
        return Encoding.UTF8.GetString(buffer);
    }

    /// <summary>服务器给的失败原因:4 字节长度 + 文本(UTF-8 容错)。</summary>
    public string Reason()
    {
        var length = S32();
        if (length is <= 0 or > 8192)
            return string.Empty;
        var buffer = new byte[length];
        ReadExactly(buffer);
        return Encoding.UTF8.GetString(buffer);
    }
}

internal sealed class VncWriter
{
    private readonly Stream _stream;

    public VncWriter(Stream stream) => _stream = stream;

    public void Raw(ReadOnlySpan<byte> data) => _stream.Write(data);

    public void U8(byte value)
    {
        Span<byte> one = stackalloc byte[1] { value };
        _stream.Write(one);
    }

    public void U16(int value)
    {
        Span<byte> two = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(two, (ushort)value);
        _stream.Write(two);
    }

    public void S32(int value)
    {
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(four, value);
        _stream.Write(four);
    }

    public void Flush() => _stream.Flush();
}

/// <summary>VNC 协议错误。消息直接可以给用户看。</summary>
public sealed class VncException : Exception
{
    public VncException(string message) : base(message) { }

    public VncException(string message, Exception inner) : base(message, inner) { }
}
