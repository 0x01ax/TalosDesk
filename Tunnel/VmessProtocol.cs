using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.Tunnel;

/// <summary>
/// VMess 的 AEAD 请求头(按 v2ray-core 的 SealVMessAEADHeader 逐字节对齐)。
///
/// 线格式:
///   authID(16) + 加密的长度块(2+16) + connectionNonce(8) + 加密的头负载
/// 密钥派生是对「路径字符串 + authID + nonce」做嵌套 HMAC-SHA256,
/// 路径常量必须与 v2ray 完全一致,改一个字服务端就认不出来。
/// </summary>
internal static class VmessProtocol
{
    private const string SaltAuthIdKey = "AES Auth ID Encryption";
    private const string SaltKdf = "VMess AEAD KDF";
    private const string SaltHeaderKey = "VMess Header AEAD Key";
    private const string SaltHeaderNonce = "VMess Header AEAD Nonce";
    private const string SaltHeaderLengthKey = "VMess Header AEAD Key_Length";
    private const string SaltHeaderLengthNonce = "VMess Header AEAD Nonce_Length";

    // 响应头那一层的派生盐。服务端 EncodeResponseHeader 用同一套字符串,
    // 改一个字客户端就只见「响应头解密失败」。
    public const string SaltResponseLengthKey = "AEAD Resp Header Len Key";
    public const string SaltResponseLengthNonce = "AEAD Resp Header Len IV";
    public const string SaltResponsePayloadKey = "AEAD Resp Header Key";
    public const string SaltResponsePayloadNonce = "AEAD Resp Header IV";

    /// <summary>
    /// 用户口令 key(cmdKey)不是「md5(uuid)」—— v2ray / Xray 都在 uuid 后面
    /// 接了一个固定字符串再 md5。少了这段尾巴,服务端拿它解 authID 会直接
    /// 对不上 CRC,然后在日志里报一句 user do not exist 就断电。
    /// </summary>
    public const string CmdKeySalt = "c48619fe-8f02-49e0-b9e9-edf763e17e21";

    /// <summary>从 16 字节 uuid 算出服务端认的 cmdKey。</summary>
    public static byte[] CmdKey(byte[] uuidBytes)
    {
        var buffer = new byte[uuidBytes.Length + CmdKeySalt.Length];
        uuidBytes.CopyTo(buffer, 0);
        Encoding.ASCII.GetBytes(CmdKeySalt).CopyTo(buffer, uuidBytes.Length);
        return MD5.HashData(buffer);
    }

    /// <summary>把一个明文头封成线上的 AEAD 头。返回值直接写进连接。</summary>
    public static byte[] SealHeader(byte[] cmdKey, ReadOnlySpan<byte> header)
    {
        var authId = CreateAuthId(cmdKey);
        var connectionNonce = RandomNumberGenerator.GetBytes(8);

        var lengthPlain = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(lengthPlain, (ushort)header.Length);

        var lengthEncrypted = Seal(cmdKey, SaltHeaderLengthKey, SaltHeaderLengthNonce, authId, connectionNonce, lengthPlain);
        var payloadEncrypted = Seal(cmdKey, SaltHeaderKey, SaltHeaderNonce, authId, connectionNonce, header.ToArray());

        var output = new byte[16 + lengthEncrypted.Length + 8 + payloadEncrypted.Length];
        var at = 0;
        authId.CopyTo(output, at);
        at += 16;
        lengthEncrypted.CopyTo(output, at);
        at += lengthEncrypted.Length;
        connectionNonce.CopyTo(output, at);
        at += 8;
        payloadEncrypted.CopyTo(output, at);
        return output;
    }

    private static byte[] Seal(byte[] cmdKey, string keySalt, string nonceSalt,
        byte[] authId, byte[] connectionNonce, byte[] plain)
    {
        var key = Kdf(cmdKey, Encoding.ASCII.GetBytes(keySalt), authId, connectionNonce)[..16];
        var nonce = Kdf(cmdKey, Encoding.ASCII.GetBytes(nonceSalt), authId, connectionNonce)[..12];

        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, cipher, tag, authId);

        var result = new byte[plain.Length + 16];
        cipher.CopyTo(result, 0);
        tag.CopyTo(result, plain.Length);
        return result;
    }

    /// <summary>
    /// authID: 时间(8) + 随机(4) + crc32(前 12 字节),再用 KDF 派生的密钥做 AES-ECB 单块加密。
    /// 服务端靠它找回用户并挡重放。
    /// </summary>
    public static byte[] CreateAuthId(byte[] cmdKey)
    {
        var buffer = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(buffer, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        RandomNumberGenerator.Fill(buffer.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(12), Crc32(buffer.AsSpan(0, 12)));

        var key = Kdf(cmdKey, Encoding.ASCII.GetBytes(SaltAuthIdKey))[..16];
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.EncryptEcb(buffer, buffer, PaddingMode.None);
        return buffer;
    }

    /// <summary>
    /// v2ray 的 KDF,注意它不是「普通 HMAC 链」:
    /// 每一层的「哈希函数」用的是上一层整个 HMAC(HMAC 套 HMAC),而不是 SHA256;
    /// 而待派生的 key 只作为**最外层那一次** HMAC 的消息。
    ///
    /// 对应 Go 的
    /// <code>
    /// c := &hMacCreator{value: "VMess AEAD KDF"}
    /// for _, v := range path { c = &hMacCreator{value: v, parent: c} }
    /// h := c.Create(); h.Write(key); return h.Sum(nil)
    /// </code>
    /// 写成逐层 <c>HMAC_p(HMAC_prev(key))</c> 算出来完全不同,服务端会直接判认证失败。
    /// </summary>
    public static byte[] Kdf(byte[] key, params byte[][] path)
    {
        // 最内层是固定盐 "VMess AEAD KDF" 配 SHA256,再按 path 逐层把上一层整个 HMAC 当哈希函数用。
        Func<byte[], byte[]> hash = message => HmacWith(SHA256.HashData, Encoding.ASCII.GetBytes(SaltKdf), message);

        foreach (var level in path)
        {
            var parent = hash;
            hash = message => HmacWith(parent, level, message);
        }

        return hash(key);
    }

    /// <summary>把 HMAC 写成可替哈希函数的形式,才能逐层嵌套。</summary>
    private static byte[] HmacWith(Func<byte[], byte[]> hash, byte[] key, byte[] message)
    {
        const int block = 64; // SHA256 系(HMAC 嵌套后 BlockSize 仍是 64)
        var padded = new byte[block];
        if (key.Length > block)
            hash(key).CopyTo(padded, 0);
        else
            key.CopyTo(padded, 0);

        var ipad = new byte[block + message.Length];
        var opad = new byte[block + 32];
        for (var i = 0; i < block; i++)
        {
            ipad[i] = (byte)(padded[i] ^ 0x36);
            opad[i] = (byte)(padded[i] ^ 0x5C);
        }
        message.CopyTo(ipad, block);

        var inner = hash(ipad);
        inner.CopyTo(opad, block);
        return hash(opad);
    }

    /// <summary>单段盐的写法(响应头派生用),省掉调用处的 ASCII 转换。</summary>
    public static byte[] KdfText(byte[] key, string salt) => Kdf(key, Encoding.ASCII.GetBytes(salt));

    /// <summary>CRC-32/IEEE(0xEDB88320)。框架里没有内置,十几行就够。</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    /// <summary>
    /// FNV-1a/32:VMess 请求头末尾那 4 字节校验。v2ray 服务端会重算一遍,
    /// 对不上直接当「认证失败」掉线,所以它不是可选项。
    /// </summary>
    public static uint Fnv1a32(ReadOnlySpan<byte> data)
    {
        var hash = 0x811C9DC5u;
        foreach (var b in data)
        {
            hash ^= b;
            hash *= 0x01000193u;
        }
        return hash;
    }

    /// <summary>VMess body 的 nonce:计数(2 字节大端) + IV 的尾部 10 字节。</summary>
    public static void WriteBodyNonce(Span<byte> nonce, byte[] iv, int counter)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(nonce, (ushort)counter);
        iv.AsSpan(2, 10).CopyTo(nonce[2..]);
    }
}
