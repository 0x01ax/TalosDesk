using System.Security.Cryptography;

namespace TalosDesk.Tunnel;

/// <summary>
/// AEAD 的薄封装:AES-GCM 与 ChaCha20-Poly1305 都是 16 字节 tag、12 字节 nonce,
/// 差别只在算法本身。SS / SS2022 / VLESS(将来) / VMess 共用这一份,
/// 免得每个协议各写一遍 Span 长度计算。
/// </summary>
internal sealed class AeadCipher : IDisposable
{
    public const int NonceSize = 12;
    public const int TagSize = 16;

    private readonly AesGcm? _aes;
    private readonly ChaCha20Poly1305? _chacha;

    public bool IsAes { get; }

    public AeadCipher(string method, byte[] key)
    {
        if (method.Contains("chacha20", StringComparison.OrdinalIgnoreCase))
        {
            _chacha = new ChaCha20Poly1305(key);
        }
        else
        {
            _aes = new AesGcm(key, TagSize);
            IsAes = true;
        }
    }

    public void Encrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plain, Span<byte> cipher, Span<byte> tag)
    {
        if (_chacha is not null)
            _chacha.Encrypt(nonce, plain, cipher, tag);
        else
            _aes!.Encrypt(nonce, plain, cipher, tag);
    }

    public void Decrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> tag, Span<byte> plain)
    {
        if (_chacha is not null)
            _chacha.Decrypt(nonce, cipher, tag, plain);
        else
            _aes!.Decrypt(nonce, cipher, tag, plain);
    }

    /// <summary>按方法名给出密钥长度;不认识的方法返回 0。</summary>
    public static int KeySizeOf(string method) => method.ToLowerInvariant() switch
    {
        "aes-128-gcm" or "2022-blake3-aes-128-gcm" => 16,
        "aes-256-gcm" or "2022-blake3-aes-256-gcm" => 32,
        "chacha20-ietf-poly1305" or "chacha20-poly1305" or "2022-blake3-chacha20-poly1305" => 32,
        _ => 0,
    };

    public void Dispose()
    {
        _aes?.Dispose();
        _chacha?.Dispose();
    }

    /// <summary>
    /// 计数器型 nonce:前 4 字节留 0,后 8 字节按小端累加。
    /// SS 的 AEAD 与 VMess 的 body 都是这个规矩。
    /// </summary>
    public static void WriteCounterNonce(Span<byte> nonce, ulong counter)
    {
        nonce.Clear();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], counter);
    }

    /// <summary>把 12 字节 nonce 当大整数 +1(小端)。</summary>
    public static void Increment(Span<byte> nonce)
    {
        for (var i = 0; i < nonce.Length; i++)
        {
            if (++nonce[i] != 0)
                break;
        }
    }
}
