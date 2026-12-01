using System.IO;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace TalosDesk.Tunnel;

/// <summary>
/// TLS 1.3 的哈希与密钥派生(RFC 8446 §7.1)。
///
/// 【为什么自己写 ExpandLabel】.NET 只给裸 HKDF:label 前的 "tls13 " 前缀、
/// 两字节长度字段、一字节 label 长度、一字节 context 长度 —— 少一样算出来的密钥
/// 就完全不同,而症状只有「解密失败」,根本看不出是哪一步。
///
/// 【为什么按套件传哈希名】TLS 1.3 的密钥长度与哈希绑定:0x1301 是 SHA256,
/// key/iv 取 16 字节;0x1302 是 SHA384,取 32 字节。写成常量只能对一种套件成立。
/// </summary>
internal static class Tls13Hash
{
    /// <summary>哈希输出长度,同时也是 0x1302 的 AES key 长度。</summary>
    public static int Size(HashAlgorithmName hash) => hash == HashAlgorithmName.SHA384 ? 48 : 32;

    public static byte[] Digest(HashAlgorithmName hash, ReadOnlySpan<byte> data) =>
        hash == HashAlgorithmName.SHA384 ? SHA384.HashData(data) : SHA256.HashData(data);

    public static byte[] Hmac(HashAlgorithmName hash, ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        var keyBytes = key.ToArray();
        return hash == HashAlgorithmName.SHA384
            ? HMACSHA384.HashData(keyBytes, data)
            : HMACSHA256.HashData(keyBytes, data);
    }

    /// <summary>
    /// Derive-Secret(Secret, Label, Messages):context 传的是 **Messages 的转录哈希**,
    /// 不是 Messages 本身,也不是空 context。
    ///
    /// 【空 Messages 也要先哈希一次】RFC 8446 里写成 Derive-Secret(., "derived", "")
    /// 很容易读成「context 为空」。实际上下文是 Hash("") —— SHA256 就是 e3b0c442…,
    /// 一个 32 字节常量。传零长度 context 会算出另一份密钥,而症状只有「记录解不开」。
    /// </summary>
    public static byte[] DeriveSecret(
        HashAlgorithmName hash,
        ReadOnlySpan<byte> secret,
        string label,
        ReadOnlySpan<byte> messages,
        int length) =>
        ExpandLabel(hash, secret, label, Digest(hash, messages), length);

    public static byte[] Extract(HashAlgorithmName hash, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> inputKeyMaterial) =>
        HKDF.Extract(hash, inputKeyMaterial.ToArray(), salt.ToArray());

    public static byte[] Expand(HashAlgorithmName hash, ReadOnlySpan<byte> prk, ReadOnlySpan<byte> info, int length) =>
        HKDF.Expand(hash, prk.ToArray(), length, info.ToArray());

    /// <summary>HKDF-Expand-Label(HkdfLabel = length || "tls13 "+label || context)。</summary>
    public static byte[] ExpandLabel(
        HashAlgorithmName hash,
        ReadOnlySpan<byte> secret,
        string label,
        ReadOnlySpan<byte> context,
        int length)
    {
        var full = "tls13 " + label;
        var info = new byte[2 + 1 + full.Length + 1 + context.Length];
        info[0] = (byte)(length >> 8);
        info[1] = (byte)length;
        info[2] = (byte)full.Length;
        System.Text.Encoding.ASCII.GetBytes(full, info.AsSpan(3));
        info[3 + full.Length] = (byte)context.Length;
        context.CopyTo(info.AsSpan(4 + full.Length));

        return Expand(hash, secret, info, length);
    }
}

/// <summary>
/// 握手转录哈希。所有握手消息按线上顺序喂进来,取哈希就是当前状态。
/// </summary>
internal sealed class Tls13Transcript
{
    private readonly MemoryStream _buffer = new();

    public Tls13Transcript(HashAlgorithmName hash) => Hash = hash;

    public HashAlgorithmName Hash { get; }

    public void Add(ReadOnlySpan<byte> message) => _buffer.Write(message);

    public byte[] Current()
    {
        var buffer = _buffer.GetBuffer();
        return Tls13Hash.Digest(Hash, buffer.AsSpan(0, (int)_buffer.Length));
    }
}

/// <summary>
/// 一个方向的交通密钥:AES-GCM 的 key/iv + 记录序号。
///
/// 【序号为什么在密钥对象里】TLS 1.3 的 nonce 是「静态 IV 异或记录序号」,
/// 序号必须与密钥同寿命:换密钥(KeyUpdate)时序号从 0 重新开始。分开存迟早错位。
/// </summary>
internal sealed class Tls13TrafficKeys : IDisposable
{
    private readonly HashAlgorithmName _hash;
    private readonly byte[] _secret;
    private readonly byte[] _iv;
    private readonly AesGcm _aead;
    private readonly int _keyLength;
    private ulong _sequence;

    /// <summary>
    /// 套件 → AES 密钥长度。
    ///
    /// 【为什么不能拿哈希长度当密钥长度】看着很像 0x1302(SHA384) 该用 48 字节密钥,
    /// 其实 AES-256-GCM 的密钥只有 32 字节:48 交给 AesGcm 会直接报「密钥长度非法」,
    /// 而 0x1301 拿 32 会变成 AES-256、能构造但解密永远失败 —— 两种症状都不指向根因。
    /// </summary>
    public static int KeyLengthOf(ushort suite) => suite switch
    {
        0x1301 => 16,        // TLS_AES_128_GCM_SHA256
        0x1302 => 32,        // TLS_AES_256_GCM_SHA384
        _ => throw new TunnelException($"TLS 1.3:不支持的套件 0x{suite:X4}"),
    };

    public Tls13TrafficKeys(HashAlgorithmName hash, ReadOnlySpan<byte> secret, int keyLength)
    {
        _hash = hash;
        _secret = secret.ToArray();
        _keyLength = keyLength;

        var key = Tls13Hash.ExpandLabel(hash, _secret, "key", ReadOnlySpan<byte>.Empty, keyLength);
        _iv = Tls13Hash.ExpandLabel(hash, _secret, "iv", ReadOnlySpan<byte>.Empty, 12);
        _aead = new AesGcm(key, 16);
    }

    /// <summary>加密一条记录的内层明文(含类型字节)。返回密文+标签。</summary>
    public byte[] Seal(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var ciphertext = new byte[plaintext.Length + 16];
        _aead.Encrypt(Nonce(_sequence++), plaintext, ciphertext.AsSpan(0, plaintext.Length), ciphertext.AsSpan(plaintext.Length), aad);
        return ciphertext;
    }

    /// <summary>解密。标签不对返回 null —— 由调用方报「记录无法解密」。</summary>
    public byte[]? Open(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> aad)
    {
        if (ciphertext.Length < 16)
            return null;

        var plaintext = new byte[ciphertext.Length - 16];
        try
        {
            _aead.Decrypt(
                Nonce(_sequence++),
                ciphertext[..^16],
                ciphertext[^16..],
                plaintext,
                aad);
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>KeyUpdate:用 "traffic upd" 从当前密钥推出下一套,序号归零。</summary>
    public Tls13TrafficKeys Update()
    {
        var next = Tls13Hash.ExpandLabel(_hash, _secret, "traffic upd", ReadOnlySpan<byte>.Empty, _secret.Length);
        return new Tls13TrafficKeys(_hash, next, _keyLength);
    }

    private byte[] Nonce(ulong sequence)
    {
        var nonce = new byte[12];
        _iv.CopyTo(nonce, 0);
        // 序号右对齐写进 nonce 尾部,再与 IV 异或。
        for (var i = 0; i < 8; i++)
            nonce[11 - i] ^= (byte)(sequence >> (8 * i));

        return nonce;
    }

    public void Dispose() => _aead.Dispose();
}

/// <summary>
/// TLS 1.3 的 CertificateVerify 验签。
///
/// 【为什么只做 ed25519】REALITY 服务端用的临时证书一定是 ed25519 —— xray 客户端也只认
/// 这种(它把证书签名字段当 HMAC 比)。其它算法的证书意味着对面不是 REALITY 服务端,
/// 而那种情况在前面就被拦下了,这里不必装作支持全套。
///
/// 【为什么不省掉】前面的 HMAC 只证明对端知道 AuthKey;CertificateVerify 再证明对端
/// 握有证书私钥。后者才是标准 TLS 的底线,不能因为多了一步就跳过。
/// </summary>
internal static class Tls13Signature
{
    /// <summary>REALITY 临时证书固定用 ed25519(0x0807)。</summary>
    public const ushort SchemeEd25519 = 0x0807;

    public static bool Verify(
        ReadOnlySpan<byte> ed25519PublicKey,
        ushort scheme,
        ReadOnlySpan<byte> signature,
        byte[] transcriptHash)
    {
        if (scheme != SchemeEd25519)
            throw new TunnelException($"REALITY:服务端证书不是 ed25519,签名算法 0x{scheme:X4} 不在预期里");

        if (ed25519PublicKey.Length != 32)
            throw new TunnelException($"REALITY:ed25519 公钥长度异常({ed25519PublicKey.Length})");

        // 被签的是「64 个空格 + 上下文串 + 0x00 + 转录哈希」(RFC 8446 §4.4.3)。
        var context = System.Text.Encoding.ASCII.GetBytes("TLS 1.3, server CertificateVerify");
        var data = new byte[64 + context.Length + 1 + transcriptHash.Length];
        data.AsSpan(0, 64).Fill(0x20);
        context.CopyTo(data, 64);
        data[64 + context.Length] = 0;
        transcriptHash.CopyTo(data, 64 + context.Length + 1);

        // .NET 没有 Ed25519,借 BouncyCastle 的验签器(项目本来就引了它)。
        var signer = new Ed25519Signer();
        signer.Init(false, new Ed25519PublicKeyParameters(ed25519PublicKey.ToArray(), 0));
        signer.BlockUpdate(data, 0, data.Length);
        return signer.VerifySignature(signature.ToArray());
    }
}
