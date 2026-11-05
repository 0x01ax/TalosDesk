using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;

namespace TalosDesk.Ssh;

/// <summary>
/// SSH 报文写入。整数一律大端,string 带 uint32 长度前缀,mpint 是补码大端。
/// </summary>
public sealed class SshWriter
{
    private readonly MemoryStream _buffer = new();

    public int Length => (int)_buffer.Length;

    public SshWriter Byte(int value)
    {
        _buffer.WriteByte((byte)value);
        return this;
    }

    public SshWriter Bool(bool value) => Byte(value ? 1 : 0);

    public SshWriter UInt32(uint value)
    {
        var raw = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(raw, value);
        _buffer.Write(raw, 0, 4);
        return this;
    }

    /// <summary>不加长度前缀的原始字节。</summary>
    public SshWriter Raw(ReadOnlySpan<byte> data)
    {
        _buffer.Write(data);
        return this;
    }

    public SshWriter String(ReadOnlySpan<byte> data)
    {
        UInt32((uint)data.Length);
        _buffer.Write(data);
        return this;
    }

    public SshWriter String(string text) => String(Encoding.UTF8.GetBytes(text));

    public SshWriter NameList(IEnumerable<string> names) => String(string.Join(',', names));

    public SshWriter Mpint(BigInteger value) => String(MpintBytes(value));

    public byte[] ToArray() => _buffer.ToArray();

    /// <summary>正整数按 mpint 编码:去掉多余前导零,最高位为 1 时补一个 0x00。</summary>
    public static byte[] MpintBytes(BigInteger value)
    {
        if (value.IsZero)
            return Array.Empty<byte>();

        var raw = value.ToByteArray(isUnsigned: false, isBigEndian: true);
        var start = 0;
        while (start < raw.Length - 1 && raw[start] == 0 && (raw[start + 1] & 0x80) == 0)
            start++;
        return raw[start..];
    }

    /// <summary>正整数转大端无符号字节,给 RSA/DSA 的参数用。</summary>
    public static byte[] UnsignedBytes(BigInteger value)
    {
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var start = 0;
        while (start < raw.Length - 1 && raw[start] == 0)
            start++;
        return raw[start..];
    }
}

/// <summary>SSH 报文读取。越界一律抛 <see cref="InvalidDataException"/>,不返回半截数据。</summary>
public sealed class SshReader
{
    private readonly byte[] _data;
    private int _pos;

    public SshReader(byte[] data, int offset = 0)
    {
        _data = data;
        _pos = offset;
    }

    public int Remaining => _data.Length - _pos;

    public byte Byte()
    {
        if (_pos >= _data.Length)
            throw new InvalidDataException("SSH 报文提前结束");
        return _data[_pos++];
    }

    public bool Bool() => Byte() != 0;

    public uint UInt32()
    {
        if (Remaining < 4)
            throw new InvalidDataException("SSH 报文提前结束(uint32)");
        var value = BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(_pos, 4));
        _pos += 4;
        return value;
    }

    public ulong UInt64()
    {
        if (Remaining < 8)
            throw new InvalidDataException("SSH 报文提前结束(uint64)");
        var value = BinaryPrimitives.ReadUInt64BigEndian(_data.AsSpan(_pos, 8));
        _pos += 8;
        return value;
    }

    public byte[] String()
    {
        var length = UInt32();
        if (length > Remaining)
            throw new InvalidDataException("SSH 字符串长度越界");
        var value = new byte[length];
        Buffer.BlockCopy(_data, _pos, value, 0, (int)length);
        _pos += (int)length;
        return value;
    }

    public string Text() => Encoding.UTF8.GetString(String());

    public string[] NameList()
    {
        var text = Text();
        return text.Length == 0 ? Array.Empty<string>() : text.Split(',');
    }

    public BigInteger Mpint()
    {
        var raw = String();
        if (raw.Length == 0)
            return BigInteger.Zero;

        // SSH 里我们读到的 mpint 都是非负数(DH 参数、签名分量、RSA 模数),按无符号读。
        // 个别服务端的 mpint 开头忘了补 0x00,按有符号读会变成负数。
        return new BigInteger(raw, isUnsigned: true, isBigEndian: true);
    }
}
