using System.Security.Cryptography;

namespace TalosDesk.Quic;

/// <summary>
/// 证书钉扎(Hysteria2 的 pinSHA256)。
///
/// 【钉的是什么】叶子证书 **DER 字节** 的 SHA-256,不是公钥、不是 Subject、不是
/// 整个证书链。参考实现直接取 TLS 记录里的 rawCerts[0] 做 sha256.Sum256 ——
/// 这里同样吃原始字节,而不是 X509Certificate2.RawData:少经过一次重编码,
/// 就少一个「看起来该相等却不相等」的来源。
///
/// 【为什么要归一化】用户从浏览器或 openssl 复制来的指纹常写成 "AA:BB:…" 或大写。
/// 参考实现同样先转小写、去掉 ":" 与 "-" 再比较,否则永远不等。
/// </summary>
internal static class CertificatePin
{
    /// <summary>去掉 ":"、"-"、空白并转小写。节点里存的永远是这种形态。</summary>
    public static string Normalize(string raw) =>
        raw.Trim().Replace(":", "").Replace("-", "").Replace(" ", "").ToLowerInvariant();

    /// <summary>64 位十六进制(SHA-256 的书写长度)。大小写都算合法。</summary>
    public static bool IsSha256Hex(string pin)
    {
        if (pin.Length != 64)
            return false;

        foreach (var c in pin)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }

        return true;
    }

    /// <summary>小写十六进制指纹 —— 与 pinSHA256 的书写形式一致,可直接粘进订阅或配置。</summary>
    public static string Fingerprint(ReadOnlySpan<byte> certificateDer) =>
        Convert.ToHexString(SHA256.HashData(certificateDer)).ToLowerInvariant();

    /// <summary>把配置里的字符串解成 32 字节。格式不对就当场报错,不留到握手时才炸。</summary>
    public static byte[] Parse(string pin)
    {
        var normalized = Normalize(pin);
        if (!IsSha256Hex(normalized))
            throw new QuicException($"pinSHA256 不是 64 位十六进制:{pin}");

        return Convert.FromHexString(normalized);
    }

    public static bool Matches(ReadOnlySpan<byte> certificateDer, ReadOnlySpan<byte> expected)
    {
        Span<byte> actual = stackalloc byte[32];
        SHA256.HashData(certificateDer, actual);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
