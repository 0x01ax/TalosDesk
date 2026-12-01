using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using TalosDesk.Quic;

namespace TalosDesk.Tunnel;

/// <summary>
/// Hysteria2 的 salamander 混淆:给每个 UDP 包前面加 8 字节随机盐,
/// 载荷与 BLAKE2b-256(口令 ‖ 盐) 的密钥流逐字节异或。
///
/// 【为什么不按「对称加密」的直觉做】它不是加密,是一条固定的混淆约定 ——
/// 双方都知道口令,谁都能算出同一段密钥流。也正因为没有 AEAD 标签,
/// 做错任何一位都不会报错:服务端只是静默丢包,看起来像「握手超时」。
/// 所以这里的每一步都以参考实现(hysteria 的 extras/obfs/salamander.go)为准:
///   keyInput = PSK ‖ salt(8 字节,放在报文最前面)
///   key      = BLAKE2b-256(keyInput),32 字节
///   cipher   = plain[i] ^ key[i % 32]
///
/// 【盐为什么要随机】它只参与密钥派生,不参与语义;换了盐就换了整段密钥流,
/// 同一个包发两次线上字节不同,按内容比对的 DPI 认不出来。
///
/// 【口令至少 4 字节】参考实现硬性要求(len(psk) &lt; 4 直接报错)。少了不管,
/// 服务端会拒绝建链,而错误信息只会是「连不上」。
/// </summary>
public sealed class Salamander : IQuicDatagramCodec
{
    /// <summary>报文最前面的随机盐长度。改它就不通了。</summary>
    internal const int SaltLength = 8;

    /// <summary>BLAKE2b-256 的输出长度,也是密钥流的循环周期。</summary>
    private const int KeyLength = 32;

    /// <summary>参考实现要求的最短口令。</summary>
    internal const int MinSecretLength = 4;

    private readonly byte[] _secret;

    public Salamander(byte[] secret)
    {
        if (secret.Length < MinSecretLength)
            throw new TunnelException($"salamander 口令至少要 {MinSecretLength} 字节,当前 {secret.Length} 字节");

        _secret = secret;
    }

    public Salamander(string password) : this(Encoding.UTF8.GetBytes(password))
    {
    }

    /// <summary>发包:前缀随机盐,载荷异或。</summary>
    public byte[] Wrap(ReadOnlySpan<byte> datagram)
    {
        var wire = new byte[SaltLength + datagram.Length];
        RandomNumberGenerator.Fill(wire.AsSpan(0, SaltLength));

        var key = DeriveKey(_secret, wire.AsSpan(0, SaltLength));
        Xor(key, datagram).CopyTo(wire, SaltLength);

        return wire;
    }

    /// <summary>
    /// 收包:读盐、异或还原。太短的报文返回 null —— 那是垃圾包或别的协议的包,
    /// 在 UDP 上只能当丢包,不能当成错误把整条连接判死。
    /// </summary>
    public byte[]? Unwrap(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length <= SaltLength)
            return null;

        var key = DeriveKey(_secret, datagram[..SaltLength]);
        return Xor(key, datagram[SaltLength..]);
    }

    /// <summary>
    /// keyInput = PSK ‖ salt。每次现拼而不缓存:收包线程与发包线程会同时经过这里,
    /// 共享一块可变缓冲就得加锁,而这点分配(<c>口令 + 8</c> 字节)不值得换一把锁。
    /// </summary>
    internal static byte[] DeriveKey(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt)
    {
        if (salt.Length != SaltLength)
            throw new TunnelException($"salamander 的盐必须是 {SaltLength} 字节,收到 {salt.Length}");

        var input = new byte[secret.Length + SaltLength];
        secret.CopyTo(input);
        salt.CopyTo(input.AsSpan(secret.Length));

        var digest = new Blake2bDigest(KeyLength * 8);
        digest.BlockUpdate(input, 0, input.Length);

        var key = new byte[KeyLength];
        digest.DoFinal(key, 0);
        return key;
    }

    /// <summary>密钥流与载荷异或(加解密是同一个操作)。</summary>
    internal static byte[] Xor(ReadOnlySpan<byte> key, ReadOnlySpan<byte> payload)
    {
        var output = new byte[payload.Length];
        for (var i = 0; i < payload.Length; i++)
            output[i] = (byte)(payload[i] ^ key[i % key.Length]);

        return output;
    }
}
