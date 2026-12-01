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
    /// v2ray 的嵌套 HMAC-SHA256:
    /// KDF(key, p1..pn) = HMAC_pn( ... HMAC_p1( HMAC_"VMess AEAD KDF"(key) ) )
    /// </summary>
    public static byte[] Kdf(byte[] key, params byte[][] path)
    {
        var data = HMACSHA256.HashData(Encoding.ASCII.GetBytes(SaltKdf), key);
        foreach (var part in path)
            data = HMACSHA256.HashData(part, data);
        return data;
    }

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

    /// <summary>VMess body 的 nonce:计数(2 字节大端) + IV 的尾部 10 字节。</summary>
    public static void WriteBodyNonce(Span<byte> nonce, byte[] iv, int counter)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(nonce, (ushort)counter);
        iv.AsSpan(2, 10).CopyTo(nonce[2..]);
    }
}
