using System.Security.Cryptography;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// TLS 1.3 的流量密钥长度。
///
/// 【为什么要专门钉这一处】它曾经按「哈希长度」取:0x1301 于是拿到 32 字节,
/// AesGcm 能构造出来,但那是 AES-256,握手阶段解任何一条记录都失败;
/// 0x1302 拿到 48 字节,AesGcm 当场抛「Specified key is not a valid size」。
/// 同一处错误在两种套件上是两个完全不像的症状,真机上很容易各查一遍。
/// 按 RFC 8446/8448:密钥长度由套件的 AEAD 决定,0x1301 是 16、0x1302 是 32,
/// 哈希长度只用于派生。
/// </summary>
public class Tls13TrafficKeyTests
{
    private static readonly byte[] Aad = { 23, 3, 3, 0, 5 };

    [Fact]
    public void KeyLengthComesFromTheCipherSuite()
    {
        Assert.Equal(16, Tls13TrafficKeys.KeyLengthOf(0x1301));    // TLS_AES_128_GCM_SHA256
        Assert.Equal(32, Tls13TrafficKeys.KeyLengthOf(0x1302));    // TLS_AES_256_GCM_SHA384

        // ChaCha20-Poly1305 没实现:必须当场拒,不能悄悄按 AES 算出一套坏密钥。
        Assert.Throws<TunnelException>(() => Tls13TrafficKeys.KeyLengthOf(0x1303));
    }

    [Fact]
    public void SameSecretWithDifferentKeyLengthDoesNotInteroperate()
    {
        var secret = RandomNumberGenerator.GetBytes(48);

        using var sender = new Tls13TrafficKeys(HashAlgorithmName.SHA256, secret, 16);
        using var receiver = new Tls13TrafficKeys(HashAlgorithmName.SHA256, secret, 16);
        using var wrong = new Tls13TrafficKeys(HashAlgorithmName.SHA256, secret, 32);

        var sealedRecord = sender.Seal("hello"u8, Aad);

        Assert.Equal("hello"u8.ToArray(), receiver.Open(sealedRecord, Aad));

        // 密钥长度不同就是另一把钥匙:解不开,但也不能炸掉连接。
        Assert.Null(wrong.Open(sealedRecord, Aad));
    }

    [Fact]
    public void Sha384SuiteSealsWithA32ByteKey()
    {
        // 这里若给 48(哈希长度),AesGcm 的构造会抛 CryptographicException。
        var secret = RandomNumberGenerator.GetBytes(48);
        using var sender = new Tls13TrafficKeys(HashAlgorithmName.SHA384, secret, 32);
        using var receiver = new Tls13TrafficKeys(HashAlgorithmName.SHA384, secret, 32);

        var sealedRecord = sender.Seal("ping"u8, Aad);
        Assert.Equal("ping"u8.ToArray(), receiver.Open(sealedRecord, Aad));
    }

    [Fact]
    public void KeyUpdateKeepsTheSuiteKeyLength()
    {
        var secret = RandomNumberGenerator.GetBytes(48);

        using var sender = new Tls13TrafficKeys(HashAlgorithmName.SHA384, secret, 32);
        using var senderNext = sender.Update();
        using var receiverNext = new Tls13TrafficKeys(HashAlgorithmName.SHA384, secret, 32).Update();

        // 两边各推进一代(用掉新密钥),序号都从 0 起,仍然对得上。
        var sealedRecord = senderNext.Seal("hello"u8, Aad);
        Assert.Equal("hello"u8.ToArray(), receiverNext.Open(sealedRecord, Aad));
    }
}
