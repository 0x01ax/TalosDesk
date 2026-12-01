using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TalosDesk.Quic;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 证书钉扎(Hysteria2 的 pinSHA256)。
///
/// 钉的是「叶子证书 DER 字节的 SHA-256」——不是公钥、不是 Subject、也不是整条链。
/// 参考实现直接对 rawCerts[0] 做 sha256.Sum256,这里必须一样:差一层编码,
/// 用户从浏览器复制来的指纹就会永远对不上,而症状只是「证书指纹不匹配」。
/// </summary>
public class CertificatePinTests
{
    /// <summary>自签一张 P-256 证书当夹具(不在证书库落地,只在内存里)。</summary>
    private static X509Certificate2 SelfSigned(string subject = "CN=pin.test")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        // 重载一次:CreateSelfSigned 返回的对象可能带私钥,而握手侧只认得公钥证书。
        return X509CertificateLoader.LoadCertificate(certificate.RawData);
    }

    [Fact]
    public void NormalizeStripsSeparatorsAndLowercases()
    {
        Assert.Equal("aabbccdd", CertificatePin.Normalize("AA:BB:CC:DD"));
        Assert.Equal("aabbccdd", CertificatePin.Normalize("aa-bb-cc-dd"));
        Assert.Equal("aabbccdd", CertificatePin.Normalize("  AaBbCcDd  "));
    }

    [Fact]
    public void Sha256LengthIsEnforced()
    {
        Assert.True(CertificatePin.IsSha256Hex(new string('a', 64)));
        Assert.True(CertificatePin.IsSha256Hex(new string('F', 64)));

        Assert.False(CertificatePin.IsSha256Hex("deadbeef"));
        Assert.False(CertificatePin.IsSha256Hex(new string('g', 64)));
        Assert.False(CertificatePin.IsSha256Hex(new string('a', 63)));
    }

    [Fact]
    public void FingerprintIsSha256OfTheDerBytes()
    {
        using var certificate = SelfSigned();
        var expected = Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();

        Assert.Equal(expected, CertificatePin.Fingerprint(certificate.RawData));
    }

    [Fact]
    public void MatchesOnlyTheExactCertificate()
    {
        using var certificate = SelfSigned();
        var pin = CertificatePin.Parse(CertificatePin.Fingerprint(certificate.RawData));

        Assert.True(CertificatePin.Matches(certificate.RawData, pin));

        // 任何一处不同(这里换一张证书)都必须判为不匹配 —— 钉扎的全部意义在此。
        using var other = SelfSigned("CN=other.test");
        Assert.False(CertificatePin.Matches(other.RawData, pin));

        var tampered = certificate.RawData;
        tampered[^1] ^= 0x01;
        Assert.False(CertificatePin.Matches(tampered, pin));
    }

    [Fact]
    public void ParseAcceptsColonizedUppercaseAndRejectsGarbage()
    {
        var colonized = string.Join(":", Enumerable.Repeat("AB", 32));
        Assert.Equal(Convert.FromHexString(string.Concat(Enumerable.Repeat("ab", 32))),
            CertificatePin.Parse(colonized));

        Assert.Throws<QuicException>(() => CertificatePin.Parse("deadbeef"));
        Assert.Throws<QuicException>(() => CertificatePin.Parse(""));
    }
}
