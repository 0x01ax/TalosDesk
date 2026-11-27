using System.Numerics;
using System.Security.Cryptography;
using TalosDesk.Ssh;

namespace TalosDesk.Tests;

/// <summary>
/// 所有 Paramiko 假服务端共用同一把主机密钥。客户端显式校验它的指纹,
/// 既不关闭校验,也不会把测试指纹 Pin 到用户目录。
/// </summary>
internal static class TestHostKey
{
    private static readonly Lazy<RSA> Key = new(() => RSA.Create(2048));
    private static readonly Lazy<string> Pem = new(() => Key.Value.ExportRSAPrivateKeyPem());
    private static readonly Lazy<SshHostKey> Parsed = new(() => Parse(Key.Value));

    public static string PrivateKeyPem => Pem.Value;

    public static string Fingerprint => HostKey.FingerprintSha256;

    public static SshHostKey HostKey => Parsed.Value;

    public static SshHostKey CreateDifferentHostKey()
    {
        using var rsa = RSA.Create(2048);
        return Parse(rsa);
    }

    private static SshHostKey Parse(RSA rsa)
    {
        var parameters = rsa.ExportParameters(false);
        var blob = new SshWriter()
            .String("ssh-rsa")
            .Mpint(new BigInteger(parameters.Exponent!, isUnsigned: true, isBigEndian: true))
            .Mpint(new BigInteger(parameters.Modulus!, isUnsigned: true, isBigEndian: true))
            .ToArray();
        return SshHostKey.Parse(blob);
    }
}
