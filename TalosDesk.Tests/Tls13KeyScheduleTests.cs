using System.Security.Cryptography;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// TLS 1.3 的密钥派生(Derive-Secret)。
///
/// 【为什么要钉这一处】RFC 8446 把空转录写成 Derive-Secret(., "derived", ""),
/// 极易读成「上下文传空」。实际上下文是 **Hash("")** —— SHA256 下就是 e3b0c442…,
/// 一个 32 字节常量。传零长度会派生出另一把钥匙,而症状只有「服务端握手记录解不开」,
/// 和「共享密钥算错」「密钥长度取错」长得一模一样。这一处曾让 6 条 REALITY 节点
/// 全部拨不通,直到拿 Go 的 keylog 逐字节对账才定位。
/// </summary>
public class Tls13KeyScheduleTests
{
    // RFC 8448 §3 的早期密钥与由它派生的 "derived"(已用 Go 的 crypto/hkdf 独立复核)。
    private const string EarlySecret = "33ad0a1c607ec03b09e6cd9893680ce210adf300aa1f2660e1b22e10f170f92a";
    private const string DerivedFromEarly = "6f2615a108c702c5678f54fc9dbab69716c076189c48250cebeac3576c3611ba";

    [Fact]
    public void EarlySecretMatchesTheRfcVector()
    {
        // HKDF-Extract(salt=0^32, IKM=0^32)
        var early = Tls13Hash.Extract(HashAlgorithmName.SHA256, new byte[32], new byte[32]);

        Assert.Equal(EarlySecret, Convert.ToHexString(early).ToLowerInvariant());
    }

    [Fact]
    public void EmptyTranscriptIsHashedRatherThanLeftBlank()
    {
        var hash = HashAlgorithmName.SHA256;
        var early = Convert.FromHexString(EarlySecret);

        var derived = Tls13Hash.DeriveSecret(hash, early, "derived", ReadOnlySpan<byte>.Empty, 32);
        Assert.Equal(DerivedFromEarly, Convert.ToHexString(derived).ToLowerInvariant());

        // 同一份密钥、同一个标签,只是把上下文当零长度传 —— 必须算出别的东西。
        // 这一行就是曾经那个 bug 的形状,留着防止再写回去。
        var blank = Tls13Hash.ExpandLabel(hash, early, "derived", ReadOnlySpan<byte>.Empty, 32);
        Assert.NotEqual(Convert.ToHexString(blank), Convert.ToHexString(derived));
    }

    [Fact]
    public void DeriveSecretHashesRealTranscriptsToo()
    {
        var hash = HashAlgorithmName.SHA256;
        var secret = RandomNumberGenerator.GetBytes(32);
        var transcript = RandomNumberGenerator.GetBytes(64);

        Assert.Equal(
            Tls13Hash.ExpandLabel(hash, secret, "derived", SHA256.HashData(transcript), 32),
            Tls13Hash.DeriveSecret(hash, secret, "derived", transcript, 32));
    }
}
