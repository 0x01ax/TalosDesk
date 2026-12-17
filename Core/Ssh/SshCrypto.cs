using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace TalosDesk.Ssh;

/// <summary>按 SSH 的方式拼接多段数据再做一次哈希(K || H || 字母 || session_id 这种)。</summary>
public static class SshHash
{
    public static byte[] Compute(HashAlgorithmName name, params byte[][] parts)
    {
        using var hash = IncrementalHash.CreateHash(name);
        foreach (var part in parts)
            hash.AppendData(part);
        return hash.GetHashAndReset();
    }
}

/// <summary>
/// 状态化的分组密码。SSH 的 CBC 会把上一包的最后一组密文当作下一包的 IV,
/// 所以每包单独建一个密码器是错的,这里整条连接共用一个。
/// </summary>
public interface ISshCipher : IDisposable
{
    int BlockSize { get; }

    void Encrypt(byte[] buffer, int offset, int count);

    void Decrypt(byte[] buffer, int offset, int count);
}

internal sealed class CbcCipher : ISshCipher
{
    private readonly SymmetricAlgorithm _algorithm;
    private readonly ICryptoTransform _transform;
    private readonly byte[] _scratch = new byte[16 * 1024];

    public CbcCipher(SymmetricAlgorithm algorithm, byte[] key, byte[] iv, bool encrypt)
    {
        _algorithm = algorithm;
        algorithm.Key = key;
        algorithm.IV = iv;
        algorithm.Mode = CipherMode.CBC;
        algorithm.Padding = PaddingMode.None;
        _transform = encrypt ? algorithm.CreateEncryptor() : algorithm.CreateDecryptor();
        BlockSize = algorithm.BlockSize / 8;
    }

    public int BlockSize { get; }

    public void Encrypt(byte[] buffer, int offset, int count) => Run(buffer, offset, count);

    public void Decrypt(byte[] buffer, int offset, int count) => Run(buffer, offset, count);

    private void Run(byte[] buffer, int offset, int count)
    {
        // TransformBlock 不允许输入输出重叠,借一块中转区搬一次
        for (var done = 0; done < count; done += _scratch.Length)
        {
            var size = Math.Min(_scratch.Length, count - done);
            _transform.TransformBlock(buffer, offset + done, size, _scratch, 0);
            Buffer.BlockCopy(_scratch, 0, buffer, offset + done, size);
        }
    }

    public void Dispose()
    {
        _transform.Dispose();
        _algorithm.Dispose();
    }
}

/// <summary>AES-CTR:.NET 没有现成的 CTR 模式,用 ECB 出密钥流再异或,计数器是大端自增。</summary>
internal sealed class CtrCipher : ISshCipher
{
    private readonly Aes _aes;
    private readonly ICryptoTransform _ecb;
    private readonly byte[] _counter = new byte[16];
    private readonly byte[] _keystream = new byte[16];
    private int _used = 16;

    public CtrCipher(byte[] key, byte[] iv)
    {
        _aes = Aes.Create();
        _aes.Mode = CipherMode.ECB;
        _aes.Padding = PaddingMode.None;
        _aes.Key = key;
        _ecb = _aes.CreateEncryptor();
        Buffer.BlockCopy(iv, 0, _counter, 0, 16);
    }

    public int BlockSize => 16;

    public void Encrypt(byte[] buffer, int offset, int count) => Xor(buffer, offset, count);

    public void Decrypt(byte[] buffer, int offset, int count) => Xor(buffer, offset, count);

    private void Xor(byte[] buffer, int offset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (_used == 16)
            {
                _ecb.TransformBlock(_counter, 0, 16, _keystream, 0);
                _used = 0;
                Increment();
            }
            buffer[offset + i] ^= _keystream[_used++];
        }
    }

    private void Increment()
    {
        for (var i = 15; i >= 0; i--)
        {
            if (++_counter[i] != 0)
                break;
        }
    }

    public void Dispose()
    {
        _ecb.Dispose();
        _aes.Dispose();
    }
}

/// <summary>
/// 带认证的加密(AEAD):加密与校验合成一步,协商到它时不再需要单独的 MAC。
/// 分帧与普通密码不同 —— 4 字节长度字段以明文/半明文在线,密文后直接跟认证标签。
/// </summary>
public interface ISshAead : IDisposable
{
    /// <summary>填充粒度:gcm 按 AES 分组对齐为 16(RFC 5647 §7.2),chacha 为 8。</summary>
    int BlockSize { get; }

    /// <summary>认证标签长度(16)。</summary>
    int TagSize { get; }

    /// <summary>长度字段在线上的 4 字节形态(gcm 为明文,chacha 用 K₁ 加密)。</summary>
    byte[] SealLength(uint sequence, int packetLength);

    /// <summary>从线上 4 字节解出明文包长(不含标签)。</summary>
    int OpenLength(uint sequence, byte[] wireLength);

    /// <summary>加密 padding_length||payload||padding,返回密文与标签。</summary>
    (byte[] Ciphertext, byte[] Tag) SealBody(uint sequence, byte[] wireLength, ReadOnlySpan<byte> body);

    /// <summary>校验并解密;标签不符时抛 <see cref="SshException"/>。</summary>
    byte[] OpenBody(uint sequence, byte[] wireLength, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag);
}

/// <summary>
/// aesNNN-gcm@openssh.com。nonce 是 12 字节 = 4 字节固定 || 8 字节 invocation,
/// 初值直接取 KDF 'A'/'B' 派生出的 IV(与 OpenSSH / Go x-crypto/ssh 一致),每处理一包把后
/// 8 字节按大端自增一次(自增在加解密之后)。AAD = 那 4 字节明文长度;密文区是 padding_length||payload||padding;
/// 尾部 16 字节标签。sequence 形参对 gcm 无用(nonce 由内部计数器决定),保留仅为接口统一。
/// </summary>
internal sealed class GcmCipher : ISshAead
{
    private readonly AesGcm _aes;
    private readonly byte[] _nonce = new byte[12];

    public GcmCipher(byte[] key, byte[] iv)
    {
        _aes = new AesGcm(key, 16);
        Buffer.BlockCopy(iv, 0, _nonce, 0, 12);
    }

    // RFC 5647 §7.2:被加密的 PT(padding_length||payload||padding)总长必须是 AES 分组(16)的整数倍。
    public int BlockSize => 16;
    public int TagSize => 16;

    public byte[] SealLength(uint sequence, int packetLength)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)packetLength);
        return b;
    }

    public int OpenLength(uint sequence, byte[] wireLength) =>
        (int)BinaryPrimitives.ReadUInt32BigEndian(wireLength);

    // 只递增后 8 字节(invocation)为大端整数,前 4 字节固定不动。
    private void IncrementNonce()
    {
        for (var i = 11; i >= 4; i--)
            if (++_nonce[i] != 0)
                break;
    }

    public (byte[] Ciphertext, byte[] Tag) SealBody(uint sequence, byte[] wireLength, ReadOnlySpan<byte> body)
    {
        var ciphertext = new byte[body.Length];
        var tag = new byte[TagSize];
        _aes.Encrypt(_nonce, body, ciphertext, tag, wireLength);
        IncrementNonce();
        return (ciphertext, tag);
    }

    public byte[] OpenBody(uint sequence, byte[] wireLength, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag)
    {
        var plain = new byte[ciphertext.Length];
        try
        {
            _aes.Decrypt(_nonce, ciphertext, tag, plain, wireLength);
        }
        catch (CryptographicException)
        {
            throw new SshException("报文认证失败(GCM 标签不符),连接中止");
        }
        IncrementNonce();
        return plain;
    }

    public void Dispose() => _aes.Dispose();
}

/// <summary>
/// RFC 8439 的 ChaCha20 裸密钥流。OpenSSH 的 chacha20-poly1305 要对"长度字段"和"载荷"用两把不同的密钥
/// 各自跑 keystream,且 poly 一次性密钥取自首块 keystream,与 .NET 内置的标准 AEAD 构造不同,故自备。
/// state = 常数(4) || 密钥(8,小端) || 32 位计数器(1) || 96 位 nonce(3,小端)。
/// </summary>
internal static class ChaCha20
{
    public static void KeyStream(byte[] key, byte[] nonce, uint counter, byte[] output)
    {
        var state = new uint[16];
        state[0] = 0x61707865; state[1] = 0x3320646e; state[2] = 0x79622d32; state[3] = 0x6b206574;
        for (var i = 0; i < 8; i++)
            state[4 + i] = Le32(key, i * 4);
        state[12] = counter;
        for (var i = 0; i < 3; i++)
            state[13 + i] = Le32(nonce, i * 4);

        var working = new uint[16];
        var x = new uint[16];
        var block = new byte[64];
        var c = counter;
        for (var done = 0; done < output.Length; done += 64)
        {
            Array.Copy(state, working, 16);
            working[12] = c++;
            Array.Copy(working, x, 16);
            for (var round = 0; round < 10; round++)
            {
                Quarter(x, 0, 4, 8, 12); Quarter(x, 1, 5, 9, 13); Quarter(x, 2, 6, 10, 14); Quarter(x, 3, 7, 11, 15);
                Quarter(x, 0, 5, 10, 15); Quarter(x, 1, 6, 11, 12); Quarter(x, 2, 7, 8, 13); Quarter(x, 3, 4, 9, 14);
            }

            for (var i = 0; i < 16; i++)
                WriteLe32(block, i * 4, x[i] + working[i]);

            var n = Math.Min(64, output.Length - done);
            Buffer.BlockCopy(block, 0, output, done, n);
        }
    }

    private static void Quarter(uint[] x, int a, int b, int c, int d)
    {
        x[a] += x[b]; x[d] = Rotl(x[d] ^ x[a], 16);
        x[c] += x[d]; x[b] = Rotl(x[b] ^ x[c], 12);
        x[a] += x[b]; x[d] = Rotl(x[d] ^ x[a], 8);
        x[c] += x[d]; x[b] = Rotl(x[b] ^ x[c], 7);
    }

    private static uint Rotl(uint v, int n) => (v << n) | (v >> (32 - n));

    private static uint Le32(byte[] b, int o) =>
        (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));

    private static void WriteLe32(byte[] b, int o, uint v)
    {
        b[o] = (byte)v;
        b[o + 1] = (byte)(v >> 8);
        b[o + 2] = (byte)(v >> 16);
        b[o + 3] = (byte)(v >> 24);
    }
}

/// <summary>
/// RFC 8439 / poly1305-donna-32 的消息认证码:5 个 26 位 limb 表示 mod 2^130-5 的累加值,
/// 逐 16 字节块 (h+block)*r mod p,末尾常数时间选出 h 或 h-p 再加 128 位 pad 输出 16 字节标签。
/// </summary>
internal static class Poly1305
{
    public static byte[] ComputeTag(byte[] key, byte[] msg)
    {
        var r0 = Le32(key, 0) & 0x3ffffff;
        var r1 = ((Le32(key, 0) >> 26) | (Le32(key, 4) << 6)) & 0x3ffff03;
        var r2 = ((Le32(key, 4) >> 20) | (Le32(key, 8) << 12)) & 0x3ffc0ff;
        var r3 = ((Le32(key, 8) >> 14) | (Le32(key, 12) << 18)) & 0x3f03fff;
        var r4 = (Le32(key, 12) >> 8) & 0x00fffff;

        var r1s = r1 * 5; var r2s = r2 * 5; var r3s = r3 * 5; var r4s = r4 * 5;

        uint h0 = 0, h1 = 0, h2 = 0, h3 = 0, h4 = 0;
        var offset = 0;
        var left = msg.Length;
        while (left >= 16)
        {
            h0 += Le32(msg, offset) & 0x3ffffff;
            h1 += (Le32(msg, offset + 3) >> 2) & 0x3ffffff;
            h2 += (Le32(msg, offset + 6) >> 4) & 0x3ffffff;
            h3 += (Le32(msg, offset + 9) >> 6) & 0x3ffffff;
            h4 += (Le32(msg, offset + 12) >> 8) | (1u << 24);   // 满块补 2^128
            offset += 16;
            left -= 16;
            (h0, h1, h2, h3, h4) = MultiplyReduce(h0, h1, h2, h3, h4, r0, r1, r2, r3, r4, r1s, r2s, r3s, r4s);
        }

        if (left > 0)
        {
            var buf = new byte[17];
            Buffer.BlockCopy(msg, offset, buf, 0, left);
            buf[left] = 1;                                       // 尾块的 padding 位
            h0 += Le32(buf, 0) & 0x3ffffff;
            h1 += (Le32(buf, 3) >> 2) & 0x3ffffff;
            h2 += (Le32(buf, 6) >> 4) & 0x3ffffff;
            h3 += (Le32(buf, 9) >> 6) & 0x3ffffff;
            h4 += (Le32(buf, 12) >> 8);                           // 尾块不额外补 2^128(padding 位已含)
            (h0, h1, h2, h3, h4) = MultiplyReduce(h0, h1, h2, h3, h4, r0, r1, r2, r3, r4, r1s, r2s, r3s, r4s);
        }

        // 完全进位
        uint c;
        c = h1 >> 26; h1 &= 0x3ffffff; h2 += c;
        c = h2 >> 26; h2 &= 0x3ffffff; h3 += c;
        c = h3 >> 26; h3 &= 0x3ffffff; h4 += c;
        c = h4 >> 26; h4 &= 0x3ffffff; h0 += c * 5;
        c = h0 >> 26; h0 &= 0x3ffffff; h1 += c;

        // h + -p,借位判断选 h 或 h-p
        var g0 = h0 + 5u; c = g0 >> 26; g0 &= 0x3ffffff;
        var g1 = h1 + c; c = g1 >> 26; g1 &= 0x3ffffff;
        var g2 = h2 + c; c = g2 >> 26; g2 &= 0x3ffffff;
        var g3 = h3 + c; c = g3 >> 26; g3 &= 0x3ffffff;
        var g4 = h4 + c - (1u << 26);

        var mask = (g4 >> 31) - 1;                               // h<p → 0(选 h);h>=p → 全 1(选 g)
        g0 &= mask; g1 &= mask; g2 &= mask; g3 &= mask; g4 &= mask;
        mask = ~mask;
        h0 = (h0 & mask) | g0; h1 = (h1 & mask) | g1; h2 = (h2 & mask) | g2; h3 = (h3 & mask) | g3; h4 = (h4 & mask) | g4;

        // limb(26 位) → 4×32 位(截到 2^128)
        h0 = (h0 | (h1 << 26)) & 0xffffffff;
        h1 = ((h1 >> 6) | (h2 << 20)) & 0xffffffff;
        h2 = ((h2 >> 12) | (h3 << 14)) & 0xffffffff;
        h3 = ((h3 >> 18) | (h4 << 8)) & 0xffffffff;

        // + pad(128 位 = key[16:32])带进位,输出 16 字节小端
        var tag = new byte[16];
        ulong f;
        f = (ulong)h0 + Le32(key, 16); WriteLe32(tag, 0, (uint)f);
        f = (ulong)h1 + Le32(key, 20) + (f >> 32); WriteLe32(tag, 4, (uint)f);
        f = (ulong)h2 + Le32(key, 24) + (f >> 32); WriteLe32(tag, 8, (uint)f);
        f = (ulong)h3 + Le32(key, 28) + (f >> 32); WriteLe32(tag, 12, (uint)f);
        return tag;
    }

    private static (uint, uint, uint, uint, uint) MultiplyReduce(
        uint h0, uint h1, uint h2, uint h3, uint h4,
        uint r0, uint r1, uint r2, uint r3, uint r4,
        uint r1s, uint r2s, uint r3s, uint r4s)
    {
        ulong d0 = (ulong)h0 * r0 + (ulong)h1 * r4s + (ulong)h2 * r3s + (ulong)h3 * r2s + (ulong)h4 * r1s;
        ulong d1 = (ulong)h0 * r1 + (ulong)h1 * r0 + (ulong)h2 * r4s + (ulong)h3 * r3s + (ulong)h4 * r2s;
        ulong d2 = (ulong)h0 * r2 + (ulong)h1 * r1 + (ulong)h2 * r0 + (ulong)h3 * r4s + (ulong)h4 * r3s;
        ulong d3 = (ulong)h0 * r3 + (ulong)h1 * r2 + (ulong)h2 * r1 + (ulong)h3 * r0 + (ulong)h4 * r4s;
        ulong d4 = (ulong)h0 * r4 + (ulong)h1 * r3 + (ulong)h2 * r2 + (ulong)h3 * r1 + (ulong)h4 * r0;

        uint c;
        c = (uint)(d0 >> 26); h0 = (uint)d0 & 0x3ffffff; d1 += c;
        c = (uint)(d1 >> 26); h1 = (uint)d1 & 0x3ffffff; d2 += c;
        c = (uint)(d2 >> 26); h2 = (uint)d2 & 0x3ffffff; d3 += c;
        c = (uint)(d3 >> 26); h3 = (uint)d3 & 0x3ffffff; d4 += c;
        c = (uint)(d4 >> 26); h4 = (uint)d4 & 0x3ffffff; h0 += c * 5;
        c = h0 >> 26; h0 &= 0x3ffffff; h1 += c;
        return (h0, h1, h2, h3, h4);
    }

    private static uint Le32(byte[] b, int o) =>
        (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));

    private static void WriteLe32(byte[] b, int o, uint v)
    {
        b[o] = (byte)v;
        b[o + 1] = (byte)(v >> 8);
        b[o + 2] = (byte)(v >> 16);
        b[o + 3] = (byte)(v >> 24);
    }
}

/// <summary>
/// chacha20-poly1305@openssh.com。64 字节密钥(用 'C'/'D' 派生)拆两半:前 32 = content key,后 32 = length key。
/// nonce = 8×0x00 ‖ 4 字节包序号(BE)。每包:content keystream 的 block0→Poly1305 一次性密钥、block1→丢弃、
/// block2+→加密 padding_length||payload||padding;length keystream 的 block0→加密 4 字节长度。
/// 线上 = 加密长度(4) ‖ 密文 ‖ tag(16),tag 覆盖"加密长度 ‖ 密文"。
/// </summary>
internal sealed class ChaCha20Poly1305Cipher : ISshAead
{
    private readonly byte[] _contentKey = new byte[32];
    private readonly byte[] _lengthKey = new byte[32];

    public ChaCha20Poly1305Cipher(byte[] key)
    {
        Buffer.BlockCopy(key, 0, _contentKey, 0, 32);
        Buffer.BlockCopy(key, 32, _lengthKey, 0, 32);
    }

    public int BlockSize => 8;   // 无分组,按 RFC 4253 §6 的 8 字节流密码对齐
    public int TagSize => 16;

    private static byte[] Nonce(uint sequence)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8), sequence);
        return nonce;
    }

    public byte[] SealLength(uint sequence, int packetLength)
    {
        var plain = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(plain, (uint)packetLength);
        var ks = new byte[4];
        ChaCha20.KeyStream(_lengthKey, Nonce(sequence), 0, ks);
        return new[] { (byte)(plain[0] ^ ks[0]), (byte)(plain[1] ^ ks[1]), (byte)(plain[2] ^ ks[2]), (byte)(plain[3] ^ ks[3]) };
    }

    public int OpenLength(uint sequence, byte[] wireLength)
    {
        var ks = new byte[4];
        ChaCha20.KeyStream(_lengthKey, Nonce(sequence), 0, ks);
        var plain = new byte[4];
        for (var i = 0; i < 4; i++)
            plain[i] = (byte)(wireLength[i] ^ ks[i]);
        return (int)BinaryPrimitives.ReadUInt32BigEndian(plain);
    }

    // content keystream:block0=polykey(32) ‖ block1 丢弃(32) ‖ block2+=载荷流。一次生成 64+body 长。
    private (byte[] PolyKey, byte[] ContentStream) Keystream(uint sequence, int bodyLength)
    {
        var stream = new byte[64 + bodyLength];
        ChaCha20.KeyStream(_contentKey, Nonce(sequence), 0, stream);
        var polyKey = new byte[32];
        Buffer.BlockCopy(stream, 0, polyKey, 0, 32);
        var content = new byte[bodyLength];
        Buffer.BlockCopy(stream, 64, content, 0, bodyLength);
        return (polyKey, content);
    }

    public (byte[] Ciphertext, byte[] Tag) SealBody(uint sequence, byte[] wireLength, ReadOnlySpan<byte> body)
    {
        var (polyKey, contentStream) = Keystream(sequence, body.Length);
        var ciphertext = new byte[body.Length];
        for (var i = 0; i < body.Length; i++)
            ciphertext[i] = (byte)(body[i] ^ contentStream[i]);

        var polyInput = new byte[4 + ciphertext.Length];
        Buffer.BlockCopy(wireLength, 0, polyInput, 0, 4);
        Buffer.BlockCopy(ciphertext, 0, polyInput, 4, ciphertext.Length);
        var tag = Poly1305.ComputeTag(polyKey, polyInput);
        return (ciphertext, tag);
    }

    public byte[] OpenBody(uint sequence, byte[] wireLength, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag)
    {
        var (polyKey, contentStream) = Keystream(sequence, ciphertext.Length);
        var polyInput = new byte[4 + ciphertext.Length];
        Buffer.BlockCopy(wireLength, 0, polyInput, 0, 4);
        ciphertext.CopyTo(polyInput.AsSpan(4));
        var expected = Poly1305.ComputeTag(polyKey, polyInput);
        if (!CryptographicOperations.FixedTimeEquals(expected, tag.ToArray()))
            throw new SshException("报文认证失败(ChaCha20-Poly1305 标签不符),连接中止");

        var plain = new byte[ciphertext.Length];
        for (var i = 0; i < ciphertext.Length; i++)
            plain[i] = (byte)(ciphertext[i] ^ contentStream[i]);
        return plain;
    }

    public void Dispose() { }
}

public interface ISshMac
{
    int Size { get; }

    /// <summary>MAC 覆盖 序号 || 未加密的整包(含长度字段)。</summary>
    byte[] Compute(uint sequence, byte[] data, int offset, int count);
}

internal sealed class HmacMac : ISshMac
{
    private readonly string _name;
    private readonly byte[] _key;

    public HmacMac(string name, byte[] key)
    {
        // *-etm@openssh.com 与不带后缀的算法摘要、密钥、输出长度完全一致,
        // 区别只在"对明文还是密文算 MAC、长度字段是否加密" —— 那是传输层的分帧职责,这里照原名算。
        _name = name.EndsWith("-etm@openssh.com", StringComparison.Ordinal)
            ? name[..^"-etm@openssh.com".Length]
            : name;
        _key = key;
    }

    public int Size => _name switch
    {
        "hmac-md5" => 16,
        "hmac-md5-96" => 12,
        "hmac-sha1" => 20,
        "hmac-sha1-96" => 12,
        "hmac-sha2-256" => 32,
        "hmac-sha2-512" => 64,
        _ => throw new NotSupportedException($"不支持的 MAC: {_name}"),
    };

    public byte[] Compute(uint sequence, byte[] data, int offset, int count)
    {
        var buffer = new byte[count + 4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, sequence);
        Buffer.BlockCopy(data, offset, buffer, 4, count);

        using HashAlgorithm hmac = _name switch
        {
            "hmac-md5" or "hmac-md5-96" => new HMACMD5(_key),
            "hmac-sha1" or "hmac-sha1-96" => new HMACSHA1(_key),
            "hmac-sha2-512" => new HMACSHA512(_key),
            _ => new HMACSHA256(_key),
        };
        var mac = hmac.ComputeHash(buffer);

        // RFC 6668 / RFC 2403:96 位那两种是最老设备常用的截断形式,只留前 N 字节。
        if (mac.Length != Size)
            return mac.AsSpan(0, Size).ToArray();
        return mac;
    }
}

public static class SshCipher
{
    public static int KeySize(string name) => name switch
    {
        "aes128-ctr" or "aes128-cbc" or "aes128-gcm@openssh.com" => 16,
        "aes192-ctr" or "aes192-cbc" => 24,
        "aes256-ctr" or "aes256-cbc" or "aes256-gcm@openssh.com" => 32,
        "3des-cbc" => 24,
        "chacha20-poly1305@openssh.com" => 64,   // 前 32=content key,后 32=length key
        _ => throw new NotSupportedException($"不支持的加密算法: {name}"),
    };

    // AES-GCM 的 nonce 初值 = KDF 'A'/'B' 派生的 12 字节 IV(前 4 固定 + 后 8 invocation 逐包自增),
    // 所以 gcm 必须派生 IV。chacha 另有一套(用 'A' 派生 64 字节两把密钥),这里仍返回 0 交上层特殊处理。
    public static int IvSize(string name) => name switch
    {
        "3des-cbc" => 8,
        "aes128-gcm@openssh.com" or "aes256-gcm@openssh.com" => 12,
        _ when IsAead(name) => 0,
        _ => 16,
    };

    /// <summary>是否为带认证加密(AEAD)—— 协商到它就跳过单独派生/计算 MAC。</summary>
    public static bool IsAead(string name) =>
        name.EndsWith("-gcm@openssh.com", StringComparison.Ordinal) ||
        name == "chacha20-poly1305@openssh.com";

    public static ISshCipher Create(string name, byte[] key, byte[] iv, bool encrypt)
    {
        if (name.EndsWith("-ctr", StringComparison.Ordinal))
            return new CtrCipher(key, iv);

        SymmetricAlgorithm algorithm = name == "3des-cbc" ? TripleDES.Create() : Aes.Create();
        return new CbcCipher(algorithm, key, iv, encrypt);
    }

    public static ISshAead CreateAead(string name, byte[] key, byte[] iv) => name switch
    {
        "aes128-gcm@openssh.com" or "aes256-gcm@openssh.com" => new GcmCipher(key, iv),
        "chacha20-poly1305@openssh.com" => new ChaCha20Poly1305Cipher(key),
        _ => throw new NotSupportedException($"不支持的 AEAD 加密: {name}"),
    };

    public static ISshMac CreateMac(string name, byte[] key) =>
        name.StartsWith("umac-", StringComparison.Ordinal) ? new UmacMac(name, key) : new HmacMac(name, key);
}
