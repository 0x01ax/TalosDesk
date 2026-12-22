using System.Buffers.Binary;
using System.IO;

namespace TalosDesk.Rdp;

/// <summary>
/// CredSSP 用的最小 DER 编解码。
///
/// 整条链路上只有 SEQUENCE / INTEGER / OCTET STRING / ENUMERATED 和几个 context 标记,
/// 引一整套 ASN.1 库不值当。所有 context 标记都按规范的显式标签写(0xA0 + n 套一层真正的 TLV),
/// 这是 Windows 侧解析时认的形态。
/// </summary>
public static class Der
{
    /// <summary>DER 长度域:127 以内一字节,再多按 0x81 / 0x82 前缀。</summary>
    public static byte[] Length(int length)
    {
        if (length < 0)
            throw new RdpException($"DER 长度不能是负数({length})");

        return length switch
        {
            < 0x80 => [(byte)length],
            <= 0xFF => [0x81, (byte)length],
            <= 0xFFFF => [0x82, (byte)(length >> 8), (byte)length],
            _ => throw new RdpException($"DER 长度太大({length})"),
        };
    }

    /// <summary>把内容包成 tag + 长度 + 内容。</summary>
    public static byte[] Tagged(byte tag, ReadOnlySpan<byte> body)
    {
        var length = Length(body.Length);
        var result = new byte[1 + length.Length + body.Length];
        result[0] = tag;
        length.CopyTo(result, 1);
        body.CopyTo(result.AsSpan(1 + length.Length));
        return result;
    }

    public static byte[] Concat(params byte[][] items)
    {
        var total = 0;
        foreach (var item in items)
            total += item.Length;

        var result = new byte[total];
        var offset = 0;
        foreach (var item in items)
        {
            item.CopyTo(result, offset);
            offset += item.Length;
        }

        return result;
    }

    public static byte[] Sequence(params byte[][] items) => Tagged(0x30, Concat(items));

    public static byte[] OctetString(ReadOnlySpan<byte> data) => Tagged(0x04, data);

    /// <summary>
    /// INTEGER 的有符号最小二补码编码。状态码(0xC000006D)最高位是 1,
    /// 前面必须补一个 0x00 才不会被解析成负数。
    /// </summary>
    public static byte[] Integer(int value)
    {
        Span<byte> raw = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(raw, value);

        var start = 0;
        while (start < 3)
        {
            if (raw[start] == 0x00 && (raw[start + 1] & 0x80) == 0)
                start++;
            else if (raw[start] == 0xFF && (raw[start + 1] & 0x80) != 0)
                start++;
            else
                break;
        }

        return Tagged(0x02, raw[start..]);
    }

    public static byte[] IntegerRaw(byte number, int value) => Context(number, Integer(value));

    public static byte[] Enumerated(int value)
    {
        var body = Integer(value);
        body[0] = 0x0A;
        return body;
    }

    /// <summary>显式 context 标记 [number]:0xA0 + number 套住内部 TLV。</summary>
    public static byte[] Context(byte number, ReadOnlySpan<byte> body) => Tagged((byte)(0xA0 + number), body);

    public static byte[] ContextOctetString(byte number, ReadOnlySpan<byte> data) => Context(number, OctetString(data));

    public static byte[] ContextSequence(byte number, params byte[][] items) => Context(number, Sequence(items));
}

/// <summary>
/// DER 读取。只处理本协议会遇到的定长编码,遇到不定长(0x80)直接报错 ——
/// CredSSP 里不可能出现,出现了就是对面在乱发。
/// </summary>
public sealed class DerReader
{
    private readonly byte[] _data;
    private int _position;

    public DerReader(byte[] data, int offset = 0)
    {
        _data = data;
        _position = offset;
    }

    public bool HasMore => _position < _data.Length;

    public int Position => _position;

    /// <summary>读一个 TLV 头,返回 tag 和内容长度(不移动内容指针)。</summary>
    public (byte Tag, int Length) ReadHeader()
    {
        if (_position >= _data.Length)
            throw new RdpException("DER 报文提前结束(缺 tag)");

        var tag = _data[_position++];

        if (_position >= _data.Length)
            throw new RdpException("DER 报文提前结束(缺长度)");

        var first = _data[_position++];
        if (first < 0x80)
            return (tag, first);

        var count = first & 0x7F;
        if (count is 0 or > 3)
            throw new RdpException($"不支持的 DER 长度写法 0x{first:X2}");

        var length = 0;
        for (var i = 0; i < count; i++)
        {
            if (_position >= _data.Length)
                throw new RdpException("DER 长度域提前结束");
            length = (length << 8) | _data[_position++];
        }

        return (tag, length);
    }

    public void Skip(int count)
    {
        if (_position + count > _data.Length)
            throw new RdpException("DER 报文提前结束(跳过越界)");
        _position += count;
    }

    public ReadOnlySpan<byte> Peek(int count)
    {
        if (_position + count > _data.Length)
            throw new RdpException("DER 报文提前结束(读取越界)");
        return _data.AsSpan(_position, count);
    }

    public byte[] Take(int count)
    {
        var span = Peek(count);
        _position += count;
        return span.ToArray();
    }

    /// <summary>读下一个 TLV 的完整内容(跳过 tag 与长度域)。</summary>
    public (byte Tag, byte[] Body) ReadElement()
    {
        var (tag, length) = ReadHeader();
        return (tag, Take(length));
    }

    /// <summary>把一个 OCTET STRING 元素的内容读出来(要求 tag 是 0x04)。</summary>
    public byte[] ReadOctetString()
    {
        var (tag, body) = ReadElement();
        if (tag != 0x04)
            throw new RdpException($"这里应该是 OCTET STRING,收到 tag 0x{tag:X2}");
        return body;
    }

    public int ReadInteger()
    {
        var (tag, body) = ReadElement();
        if (tag != 0x02 && tag != 0x0A)
            throw new RdpException($"这里应该是 INTEGER,收到 tag 0x{tag:X2}");

        // 服务端把 NTSTATUS 当无符号数编码时会多补一个 0x00 前导字节(00 C0 00 00 6D),
        // 去掉它再按 32 位读,结果与四字节编码一致。
        if (body.Length > 4 && body[0] == 0x00)
            body = body[1..];

        if (body.Length is 0 or > 4)
            throw new RdpException($"INTEGER 长度不对({body.Length})");

        var value = (body[0] & 0x80) != 0 ? -1 : 0;
        foreach (var b in body)
            value = (value << 8) | b;
        return value;
    }
}
