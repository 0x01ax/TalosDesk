using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// REALITY 的客户端侧材料:session id 里那 32 字节的封装、key_share 的顺序、
/// 以及「证书签名字段其实是 HMAC」这条证明。
///
/// 【为什么这里要自己扮演服务端】真实的 REALITY 服务端不会为测试开一个口子,
/// 而这套认证的每一个字节都能离线交叉验算:测试里生成一对 X25519 密钥当服务端,
/// 用它算出 AuthKey,再去解客户端塞进 ClientHello 的那段密文。
/// 解开且内容对得上,就说明客户端发出去的东西服务端能认。
/// </summary>
public class RealityClientHelloTests
{
    private const string Sni = "www.example.com";

    private const string ShortIdHex = "0123456789abcdef";

    private static (X25519PrivateKeyParameters Private, byte[] Public) NewServerKey()
    {
        var generator = new X25519KeyPairGenerator();
        generator.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        return ((X25519PrivateKeyParameters)pair.Private, ((X25519PublicKeyParameters)pair.Public).GetEncoded());
    }

    private static TunnelNode Node() => new()
    {
        Name = "reality",
        Protocol = TunnelProtocol.Vless,
        Server = "v.example.com",
        Port = 443,
        Uuid = "11111111-2222-3333-4444-555555555555",
        UseTls = true,
        Sni = Sni,
        ClientFingerprint = "chrome",
    };

    [Fact]
    public void AuthKeyMatchesWhatTheServerDerives()
    {
        var (serverPrivate, serverPublic) = NewServerKey();

        using var hello = RealityClientHello.Build(Node(), serverPublic, RealityClientHello.ParseShortId(ShortIdHex));

        // 服务端那侧:自己的私钥 + ClientHello 里独立 X25519 的公钥。
        var agreement = new X25519Agreement();
        agreement.Init(serverPrivate);
        var shared = new byte[32];
        agreement.CalculateAgreement(new X25519PublicKeyParameters(hello.StandalonePublicKey, 0), shared, 0);

        var expected = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            shared,
            32,
            hello.Random[..20],
            Encoding.ASCII.GetBytes("REALITY"));

        Assert.Equal(expected, hello.AuthKey);
    }

    [Fact]
    public void SessionIdCarriesVersionTimestampAndShortIdInTheSealedBlob()
    {
        var (_, serverPublic) = NewServerKey();
        using var hello = RealityClientHello.Build(Node(), serverPublic, RealityClientHello.ParseShortId(ShortIdHex));

        // 服务端就是这么解的:先把 raw 里那 32 字节清零当附加数据,再解开头 16 字节。
        var message = (byte[])hello.Raw.Clone();
        var sealedId = message.AsSpan(39, 32).ToArray();
        message.AsSpan(39, 32).Clear();

        var plain = new byte[16];
        using (var gcm = new AesGcm(hello.AuthKey, 16))
        {
            gcm.Decrypt(
                hello.Random.AsSpan(20, 12),
                sealedId.AsSpan(0, 16),
                sealedId.AsSpan(16, 16),
                plain,
                message);
        }

        Assert.Equal(new byte[] { 26, 1, 13, 0 }, plain[..4]);
        Assert.Equal(Convert.FromHexString(ShortIdHex), plain[8..16]);

        var stamp = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(4));
        var skew = Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - stamp);
        Assert.InRange(skew, 0, 60);
    }

    [Fact]
    public void SealedSessionIdNoLongerHoldsThePlaintext()
    {
        var (_, serverPublic) = NewServerKey();
        using var hello = RealityClientHello.Build(Node(), serverPublic, RealityClientHello.ParseShortId(ShortIdHex));

        // 线上这一段必须是密文:如果还是明文,中间盒直接看到版本号与 shortId。
        Assert.NotEqual(Convert.FromHexString(ShortIdHex), hello.Raw[47..55]);
    }

    [Fact]
    public void NoExtensionTypeAppearsTwice()
    {
        // TLS 1.3 明令禁止同一种扩展出现两次。真站点遇到重复会直接回
        // illegal_parameter / decode_error,于是「ServerHello 之前就报警」——
        // 而 REALITY 那条认证路径一次都走不到,看起来像服务端不认公钥。
        // 每个浏览器模板都要查:Firefox 不发 GREASE,Chrome/Safari 发,写法不一样。
        foreach (var fingerprint in new[] { "chrome", "firefox", "safari", "ios", "edge", "" })
        {
            var node = Node();
            node.ClientFingerprint = fingerprint;
            var (_, serverPublic) = NewServerKey();

            using var hello = RealityClientHello.Build(node, serverPublic, RealityClientHello.ParseShortId(ShortIdHex));

            var types = ExtensionTypesOf(hello.Raw);
            Assert.Equal(types.Count, types.Distinct().Count());
        }
    }

    [Fact]
    public void KeySharePutsHybridBeforeStandaloneX25519()
    {
        var (_, serverPublic) = NewServerKey();
        using var hello = RealityClientHello.Build(Node(), serverPublic, RealityClientHello.ParseShortId(ShortIdHex));

        var keyShare = ExtensionsOf(hello.Raw)[0x0033];
        var reader = new Cursor(keyShare);
        reader.UInt16();                                  // 列表长度

        // 新版 REALITY 服务端要求:混合组必须在前面,否则直接判为「过时客户端」。
        Assert.Equal(0x11EC, reader.UInt16());
        Assert.Equal(1184 + 32, reader.UInt16());
        reader.Skip(1184 + 32);

        Assert.Equal(0x001D, reader.UInt16());
        Assert.Equal(32, reader.UInt16());
    }

    [Fact]
    public void HybridKeyShareCarriesAValidMlKemKey()
    {
        // 「REALITY 一直连不上」的真凶回归。平台没有 ML-KEM 时,早先的代码会塞 1184 字节
        // 随机数充当公钥:长度对得上,BoringSSL 的伪装站点干脆忽略这个组、照样回
        // ServerHello,而 Go 写的 REALITY 服务端会跑 FIPS 203 的模数检查,直接回
        // illegal_parameter —— 两端表现相反,很容易把排查方向带到认证材料上去。
        var (_, serverPublic) = NewServerKey();
        using var hello = RealityClientHello.Build(Node(), serverPublic, RealityClientHello.ParseShortId(ShortIdHex));

        var hybrid = HybridKeyShare(hello.Raw);
        Assert.Equal(1184 + 32, hybrid.Length);

        // FromEncoding 会做模数检查(每个 12 位系数必须 < 3329)。真的密钥过得去,
        // 全 0xFF 这种「看着像密钥」的垃圾过不去。
        Assert.NotNull(MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, hybrid[..1184]));

        var filler = new byte[1184];
        Array.Fill(filler, (byte)0xFF);
        Assert.Throws<ArgumentException>(() => MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, filler));
    }

    [Fact]
    public void HybridAgreementCombinesMlKemAndX25519Secrets()
    {
        var (_, serverPublic) = NewServerKey();
        using var hello = RealityClientHello.Build(Node(), serverPublic, RealityClientHello.ParseShortId(ShortIdHex));

        var hybrid = HybridKeyShare(hello.Raw);
        var clientKey = MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, hybrid[..1184]);

        // 服务端那侧:先对客户端公钥做封装,再自己出一把 X25519 公钥。
        var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
        encapsulator.Init(clientKey);

        var ciphertext = new byte[encapsulator.EncapsulationLength];
        var mlKemSecret = new byte[encapsulator.SecretLength];
        encapsulator.Encapsulate(ciphertext, mlKemSecret);

        var (serverX, serverXPublic) = NewServerKey();
        var serverShare = new byte[ciphertext.Length + 32];
        ciphertext.CopyTo(serverShare, 0);
        serverXPublic.CopyTo(serverShare, ciphertext.Length);

        var shared = hello.Agreement(0x11EC, serverShare);

        // 混合组的共享密钥 = ML-KEM 的 32 字节 ‖ X25519 的 32 字节,顺序不能反 ——
        // 反了也能算出 64 字节,但两边永远对不上。
        Assert.Equal(64, shared.Length);
        Assert.Equal(mlKemSecret, shared[..32]);

        var agreement = new X25519Agreement();
        agreement.Init(serverX);
        var x25519 = new byte[32];
        agreement.CalculateAgreement(new X25519PublicKeyParameters(hybrid[1184..], 0), x25519, 0);
        Assert.Equal(x25519, shared[32..]);
    }

    [Fact]
    public void ClientHelloLooksLikeA13Browser()
    {
        var (_, serverPublic) = NewServerKey();
        using var hello = RealityClientHello.Build(Node(), serverPublic, RealityClientHello.ParseShortId(ShortIdHex));

        Assert.Equal(32, hello.Raw[38]);                  // legacy_session_id 长度
        var extensions = ExtensionsOf(hello.Raw);

        // supported_versions 只报 1.3(单字节长度前缀);签名算法必须含 ed25519
        // (服务端要用它签 CertificateVerify,双字节长度前缀)。
        Assert.Contains((ushort)0x0304, UInt16List(extensions[0x002B], 1));
        Assert.Contains((ushort)0x0807, UInt16List(extensions[0x000D], 2));

        // SNI 必须是真的伪装域名,否则 REALITY 服务端不认。
        Assert.Contains(Sni, Encoding.ASCII.GetString(extensions[0x0000]));
    }

    [Fact]
    public void ShortIdIsPaddedToEightBytes()
    {
        Assert.Equal(new byte[8], RealityClientHello.ParseShortId(""));
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0, 0, 0, 0, 0, 0 }, RealityClientHello.ParseShortId("aabb"));
        Assert.Throws<TunnelException>(() => RealityClientHello.ParseShortId("abc"));
    }

    [Fact]
    public void PublicKeyAcceptsBase64UrlAndRejectsWrongLength()
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++)
            key[i] = (byte)(i + 1);

        var standard = Convert.ToBase64String(key);
        var urlSafe = standard.Replace('+', '-').Replace('/', '_').TrimEnd('=');

        Assert.Equal(key, RealityClientHello.ParsePublicKey(standard));
        Assert.Equal(key, RealityClientHello.ParsePublicKey(urlSafe));
        Assert.Throws<TunnelException>(() => RealityClientHello.ParsePublicKey(Convert.ToBase64String(new byte[16])));
    }

    [Fact]
    public void FingerprintNamesPickDifferentTemplates()
    {
        Assert.False(Tls13Fingerprint.For("firefox").Grease);
        Assert.True(Tls13Fingerprint.For("chrome").Grease);
        Assert.True(Tls13Fingerprint.For("random").Grease);

        // 认不出的名字回落到 chrome,不能因为订阅里写了 "edge" 就握手失败。
        Assert.Equal("chrome", Tls13Fingerprint.For("").Name);
    }

    // ---- 证书里的 HMAC 证明 ----

    [Fact]
    public void CertificateProvesKnowledgeOfAuthKey()
    {
        var authKey = RandomNumberGenerator.GetBytes(32);
        var ed25519PublicKey = RandomNumberGenerator.GetBytes(32);
        var signature = HMACSHA512.HashData(authKey, ed25519PublicKey);

        var der = BuildCertificate(ed25519PublicKey, signature);

        Assert.True(RealityProof.Matches(der, authKey, out var key));
        Assert.Equal(ed25519PublicKey, key);

        // 换一把 AuthKey 就该认不出来 —— 这正是「对面是真实站点」的判定。
        Assert.False(RealityProof.Matches(der, RandomNumberGenerator.GetBytes(32), out var none));
        Assert.Empty(none);
    }

    [Fact]
    public void GarbageCertificateIsRejected_NotThrown()
    {
        Assert.False(RealityProof.Matches(new byte[] { 1, 2, 3 }, new byte[32], out _));
        Assert.False(RealityProof.Matches(Array.Empty<byte>(), new byte[32], out _));
    }

    /// <summary>
    /// 拼一张最小可用的 ed25519 证书:结构对得上就够了,本来也验不了签名。
    /// 顺带覆盖「带不带 [0] version」两条解析路径。
    /// </summary>
    private static byte[] BuildCertificate(byte[] ed25519PublicKey, byte[] signature)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())                      // Certificate
        {
            using (writer.PushSequence())                  // TBSCertificate
            {
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0)))
                    writer.WriteInteger(2);                // version v3
                writer.WriteInteger(1);                    // serialNumber
                EmptySequence(writer);                     // signature
                EmptySequence(writer);                     // issuer
                EmptySequence(writer);                     // validity
                EmptySequence(writer);                     // subject

                using (writer.PushSequence())              // subjectPublicKeyInfo
                {
                    using (writer.PushSequence())
                        writer.WriteObjectIdentifier("1.3.101.112");
                    writer.WriteBitString(ed25519PublicKey);
                }
            }

            EmptySequence(writer);                         // signatureAlgorithm
            writer.WriteBitString(signature);              // signatureValue:被 REALITY 换成了 HMAC
        }

        return writer.Encode();
    }

    private static void EmptySequence(AsnWriter writer)
    {
        using (writer.PushSequence())
        {
        }
    }

    /// <summary>按出现顺序列出扩展类型(重复的也保留,用来查「同一扩展写了两遍」)。</summary>
    private static List<ushort> ExtensionTypesOf(byte[] clientHello)
    {
        var at = 4;                                        // 握手头
        at += 2 + 32;                                      // legacy_version + random
        at += 1 + clientHello[at];                         // legacy_session_id
        at += 2 + BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at));   // 套件
        at += 1 + clientHello[at];                         // 压缩方法
        var length = BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at));
        at += 2;

        var types = new List<ushort>();
        var end = at + length;
        while (at + 4 <= end)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at));
            var size = BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at + 2));
            types.Add(type);
            at += 4 + size;
        }

        return types;
    }

    /// <summary>取 key_share 里那段 X25519MLKEM768:ML-KEM 公钥 1184 字节 ‖ X25519 公钥 32 字节。</summary>
    private static byte[] HybridKeyShare(byte[] clientHello)
    {
        var keyShare = ExtensionsOf(clientHello)[0x0033];
        Assert.Equal(0x11EC, BinaryPrimitives.ReadUInt16BigEndian(keyShare.AsSpan(2)));
        var size = BinaryPrimitives.ReadUInt16BigEndian(keyShare.AsSpan(4));
        return keyShare[6..(6 + size)];
    }

    /// <summary>把 ClientHello 的扩展摊成 类型 → 数据。</summary>
    private static Dictionary<ushort, byte[]> ExtensionsOf(byte[] clientHello)
    {
        var at = 4;                                        // 握手头
        at += 2 + 32;                                      // legacy_version + random
        at += 1 + clientHello[at];                         // legacy_session_id
        at += 2 + BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at));   // 套件
        at += 1 + clientHello[at];                         // 压缩方法
        var length = BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at));
        at += 2;

        var map = new Dictionary<ushort, byte[]>();
        var end = at + length;
        while (at + 4 <= end)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at));
            var size = BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at + 2));
            at += 4;
            map[type] = clientHello[at..(at + size)];
            at += size;
        }

        return map;
    }

    /// <summary>16 位列表:不同扩展的列表长度前缀是一字节还是两字节不一样,由调用方说清。</summary>
    private static List<ushort> UInt16List(byte[] data, int start)
    {
        var list = new List<ushort>();
        for (var at = start; at + 2 <= data.Length; at += 2)
            list.Add(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at)));

        return list;
    }

    private sealed class Cursor
    {
        private readonly byte[] _data;
        private int _at;

        public Cursor(byte[] data) => _data = data;

        public ushort UInt16()
        {
            var value = BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(_at));
            _at += 2;
            return value;
        }

        public void Skip(int count) => _at += count;
    }
}
