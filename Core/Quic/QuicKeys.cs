using System.Security.Cryptography;

namespace TalosDesk.Quic;

/// <summary>
/// QUIC 的加密级别。密钥按级别各一套,切换有严格时间点(见 RFC 9001 §4.1.1)。
/// </summary>
public enum QuicLevel
{
    Initial = 0,
    Handshake = 1,
    ZeroRtt = 2,
    OneRtt = 3,
}

/// <summary>
/// 一个级别、一个方向的密钥组:载荷 AEAD 用的 key/iv,加包头保护用的 hp。
///
/// 【为什么密钥是「一个方向一套」】双向对称加密在 QUIC 里没有意义 —— 两边的
/// 包序号各自独立自增,IV 又是从序号推出来的,同一套密钥一定会撞 nonce。
/// </summary>
public sealed class QuicPacketKeys : IDisposable
{
    private readonly AesGcm _aead;
    private readonly Aes _hp;
    private readonly byte[] _iv;

    /// <summary>
    /// 加解密与掩码计算必须互斥:AesGcm 与 Aes 的实例方法都要复用内部缓冲,
    /// .NET 明确说它们不是线程安全的。而在发送侧,接收线程(回 ACK)、定时器
    /// (重传)和用户线程(写数据)会同时进来 —— 不加锁时加密输出会被踩坏,
    /// 对端解不开就丢包,包头保护算错还会把「密钥相位」位抹成随机值,
    /// 让对端误以为我们做了 key update。
    /// </summary>
    private readonly object _gate = new();

    public QuicPacketKeys(byte[] key, byte[] iv, byte[] hp)
    {
        if (iv.Length != 12)
            throw new QuicException($"QUIC 的 IV 必须是 12 字节,收到 {iv.Length}");
        if (hp.Length is not (16 or 32))
            throw new QuicException($"包头保护密钥必须是 16 或 32 字节,收到 {hp.Length}");

        Key = key;
        Iv = iv;
        Hp = hp;
        _iv = iv;
        _aead = new AesGcm(key, 16);
        _hp = Aes.Create();
        _hp.Mode = CipherMode.ECB;
        _hp.Padding = PaddingMode.None;
        _hp.Key = hp;
    }

    public byte[] Key { get; }

    public byte[] Iv { get; }

    public byte[] Hp { get; }

    /// <summary>AEAD 标签长度,固定 16。</summary>
    public const int TagSize = 16;

    /// <summary>包头保护取样的长度(RFC 9001 §5.4.2)。</summary>
    public const int SampleSize = 16;

    /// <summary>nonce = IV 与包序号按大端异或(右对齐到 12 字节尾部)。</summary>
    private byte[] Nonce(ulong packetNumber)
    {
        var nonce = new byte[12];
        _iv.CopyTo(nonce, 0);
        for (var i = 0; i < 8; i++)
            nonce[11 - i] ^= (byte)(packetNumber >> (8 * i));
        return nonce;
    }

    /// <summary>加密载荷。header 是受保护的包头(AAD),载荷密文与原文等长。</summary>
    public void Seal(ulong packetNumber, ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload, Span<byte> ciphertext, Span<byte> tag)
    {
        var nonce = Nonce(packetNumber);
        lock (_gate)
            _aead.Encrypt(nonce, payload, ciphertext, tag, header);
    }

    /// <summary>解密载荷。标签不符返回 false —— 别抛异常,丢包与篡改在 QUIC 里都得当丢包处理。</summary>
    public bool TryOpen(ulong packetNumber, ReadOnlySpan<byte> header, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext)
    {
        var nonce = Nonce(packetNumber);
        lock (_gate)
        {
            try
            {
                _aead.Decrypt(nonce, ciphertext, tag, plaintext, header);
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 包头保护的掩码 = AES-ECB(hp_key, sample)。之所以用 ECB 只加密一个分组,
    /// 是因为它足够便宜且不需要任何状态 —— 每次收包都要算一遍。
    /// </summary>
    public void FillHeaderMask(ReadOnlySpan<byte> sample, Span<byte> mask)
    {
        if (sample.Length < SampleSize)
            throw new QuicException("包头保护取样不足 16 字节");

        // EncryptEcb 是一次性调用,不经过可变的内部缓冲;外面那把锁是为了
        // 把 Aes 实例的并发访问也挡在门外(与 Seal/TryOpen 共用同一把)。
        lock (_gate)
            _hp.EncryptEcb(sample[..SampleSize], mask[..SampleSize], PaddingMode.None);
    }

    public void Dispose()
    {
        _aead.Dispose();
        _hp.Dispose();
    }
}

/// <summary>
/// TLS 1.3 的密钥派生 + QUIC 的 Initial 密钥计算(RFC 8446 §7.1 / RFC 9001 §5.2)。
///
/// 【为什么自己写 HKDF-Expand-Label】.NET 只给了裸 HKDF。而 TLS 1.3 的标签
/// 结构带 "tls13 " 前缀和长度字段,直接调 HKDF.Expand 会算错 —— 而算错的
/// 表现是「解密失败」,看不出是哪一步错的。
/// </summary>
public static class QuicHkdf
{
    /// <summary>RFC 9001 §5.2 规定的 Initial salt(QUIC v1)。</summary>
    private static readonly byte[] InitialSalt =
    {
        0x38, 0x76, 0x2c, 0xf7, 0xf5, 0x59, 0x34, 0xb3, 0x4d, 0x17,
        0x9a, 0xe6, 0xa4, 0xc8, 0x0c, 0xad, 0xcc, 0xbb, 0x7f, 0x0a,
    };

    // .NET 的 HKDF 只收 byte[]（没有 span 重载），所以参数进来先实物化 ——
    // 这几处只在握手期间各调一次，拷贝代价可以忽略。
    public static byte[] Extract(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> inputKeyMaterial) =>
        HKDF.Extract(HashAlgorithmName.SHA256, inputKeyMaterial.ToArray(), salt.ToArray());

    public static byte[] Expand(ReadOnlySpan<byte> prk, ReadOnlySpan<byte> info, int length) =>
        HKDF.Expand(HashAlgorithmName.SHA256, prk.ToArray(), length, info.ToArray());

    /// <summary>HKDF-Expand-Label(HkdfLabel = length || "tls13 "+label || context)。</summary>
    public static byte[] ExpandLabel(ReadOnlySpan<byte> secret, string label, ReadOnlySpan<byte> context, int length)
    {
        var full = "tls13 " + label;
        var info = new byte[2 + 1 + full.Length + 1 + context.Length];
        info[0] = (byte)(length >> 8);
        info[1] = (byte)length;
        info[2] = (byte)full.Length;
        System.Text.Encoding.ASCII.GetBytes(full, info.AsSpan(3));
        info[3 + full.Length] = (byte)context.Length;
        context.CopyTo(info.AsSpan(4 + full.Length));

        return Expand(secret, info, length);
    }

    /// <summary>traffic secret → key/iv/hp 三件套。</summary>
    public static QuicPacketKeys DerivePacketKeys(ReadOnlySpan<byte> trafficSecret, int keyLength = 16)
    {
        var key = ExpandLabel(trafficSecret, "quic key", ReadOnlySpan<byte>.Empty, keyLength);
        var iv = ExpandLabel(trafficSecret, "quic iv", ReadOnlySpan<byte>.Empty, 12);
        var hp = ExpandLabel(trafficSecret, "quic hp", ReadOnlySpan<byte>.Empty, keyLength);
        return new QuicPacketKeys(key, iv, hp);
    }

    /// <summary>
    /// 密钥更新后的下一把 traffic secret(RFC 9001 §6.1):
    /// secret_next = HKDF-Expand-Label(secret, "quic ku", "", 32)。
    ///
    /// 注意它更新的是 secret 本身,不是已经派生的 key/iv/hp —— 直接拿旧的
    /// key 再做 ExpandLabel 会得到对端完全对不上的一把密钥。
    /// </summary>
    public static byte[] NextTrafficSecret(ReadOnlySpan<byte> trafficSecret, int length = 32) =>
        ExpandLabel(trafficSecret, "quic ku", ReadOnlySpan<byte>.Empty, length);

    /// <summary>
    /// Initial 的客户端/服务端密钥。只看客户端首个包的 DCID —— 这是 RFC 里
    /// 唯一允许用公开信息派生密钥的地方(握手前的包本来就没有秘密可谈)。
    /// </summary>
    public static (QuicPacketKeys Client, QuicPacketKeys Server) DeriveInitial(ReadOnlySpan<byte> clientDestinationConnectionId, int keyLength = 16)
    {
        var initialSecret = Extract(InitialSalt, clientDestinationConnectionId);
        var clientSecret = ExpandLabel(initialSecret, "client in", ReadOnlySpan<byte>.Empty, 32);
        var serverSecret = ExpandLabel(initialSecret, "server in", ReadOnlySpan<byte>.Empty, 32);

        return (DerivePacketKeys(clientSecret, keyLength), DerivePacketKeys(serverSecret, keyLength));
    }

    /// <summary>只算 Initial secret 本身(测试向量要对这一层,不是对派生出来的 key)。</summary>
    public static (byte[] InitialSecret, byte[] ClientSecret, byte[] ServerSecret) DeriveInitialSecrets(ReadOnlySpan<byte> dcid)
    {
        var initialSecret = Extract(InitialSalt, dcid);
        return (
            initialSecret,
            ExpandLabel(initialSecret, "client in", ReadOnlySpan<byte>.Empty, 32),
            ExpandLabel(initialSecret, "server in", ReadOnlySpan<byte>.Empty, 32));
    }
}
