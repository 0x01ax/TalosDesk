using System.Formats.Asn1;
using System.Security.Cryptography;

namespace TalosDesk.Tunnel;

/// <summary>
/// 认出「对面的证书是 REALITY 服务端签出来的」。
///
/// 【证明是怎么做出来的】REALITY 服务端不给自己那张临时证书做真签名,而是把
/// `Certificate.signatureValue` 这个字段**换成了**
///     HMAC-SHA512(AuthKey, ed25519 公钥)
/// AuthKey 来自 X25519(客户端临时私钥, 服务端公钥),只有握有服务端私钥的那台机器
/// 能算出来;而整条 ClientHello 是 GCM 的附加数据,所以中途谁改过任何一个字节,
/// AuthKey 就对不上,证书也就认不过。
///
/// 【认不过意味着什么】对面的确是一个真站点 —— 我们被中转、被探测,或者 shortId /
/// 公钥填错了。这时候正确的动作是断开(把这条连接当成探测流量处理),而不是继续握手
/// 去暴露自己是一个代理客户端。
///
/// 【为什么手写 ASN.1 而不用 X509Certificate2】Windows 对 ed25519 证书的支持随
/// 平台版本变化,而这里只需要两个字段。用 AsnReader 读结构既与平台无关,也不会因为
/// 「证书不合法」在加载阶段就抛一个看不出原因的异常。
/// </summary>
internal static class RealityProof
{
    /// <summary>ed25519 的 OID(1.3.101.112);REALITY 的临时证书固定用它。</summary>
    private const string Ed25519Oid = "1.3.101.112";

    /// <summary>
    /// 校验证书里的 HMAC 证明。成功返回 true 并给出证书里的 ed25519 公钥
    /// (CertificateVerify 验签要用它);失败返回 false,公钥为空。
    /// </summary>
    public static bool Matches(ReadOnlySpan<byte> certificateDer, ReadOnlySpan<byte> authKey, out byte[] publicKey)
    {
        publicKey = Array.Empty<byte>();

        // AuthKey 是 HKDF 出来的 32 字节;长度不对说明上游哪里错了,先别急着比。
        if (authKey.Length == 0 || certificateDer.Length == 0)
            return false;

        try
        {
            var reader = new AsnReader(certificateDer.ToArray(), AsnEncodingRules.DER);

            // Certificate ::= SEQUENCE { tbsCertificate, signatureAlgorithm, signatureValue }
            var certificate = reader.ReadSequence();
            var tbs = certificate.ReadSequence();
            certificate.ReadEncodedValue();                       // signatureAlgorithm:不验,它本来就被人改过
            var signature = certificate.ReadBitString(out _);     // 这里的「签名」其实是 HMAC

            // TBSCertificate ::= SEQUENCE { [0] version, serial, signature, issuer, validity,
            //                              subject, subjectPublicKeyInfo, ... }
            if (tbs.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0)))
                tbs.ReadEncodedValue();                           // version

            tbs.ReadInteger();                                    // serialNumber
            tbs.ReadEncodedValue();                               // signature
            tbs.ReadEncodedValue();                               // issuer
            tbs.ReadEncodedValue();                               // validity
            tbs.ReadEncodedValue();                               // subject

            var subjectPublicKeyInfo = tbs.ReadSequence();
            var algorithm = subjectPublicKeyInfo.ReadSequence();
            if (algorithm.ReadObjectIdentifier() != Ed25519Oid)
                return false;                                     // 不是 ed25519:那就不是 REALITY 服务端

            var key = subjectPublicKeyInfo.ReadBitString(out _);
            if (key.Length != 32 || signature.Length != 64)
                return false;

            var expected = HMACSHA512.HashData(authKey.ToArray(), key);
            if (!CryptographicOperations.FixedTimeEquals(expected, signature))
                return false;

            publicKey = key.ToArray();
            return true;
        }
        catch (AsnContentException)
        {
            // 结构都读不出来:可能是一张正常的站点证书,也可能是中间人塞进来的东西。
            return false;
        }
    }
}
