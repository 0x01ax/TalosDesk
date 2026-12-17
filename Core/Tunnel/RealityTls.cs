using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using TalosDesk.Quic;

namespace TalosDesk.Tunnel;

/// <summary>
/// REALITY 的客户端:在一条已连通的 TCP 流上做一次 TLS 1.3 握手,并顺带证明
/// 「对面到底是 REALITY 服务端,还是那个被拿来当伪装的真站点」。
///
/// 【为什么不走 BouncyCastle】REALITY 的认证信息藏在 ClientHello 的
/// legacy_session_id 里,而这段字节由密钥派生决定 —— 必须由我们自己生成 ClientHello,
/// 也必须知道 key_share 的私钥(用来算 AuthKey)。BC 把这两件事都封在内部,
/// 拿不到私钥就算不出认证,**它也提供不了自定义 TLS 指纹**。
///
/// 【为什么不复用 QUIC 那套握手】QUIC 模式没有记录层:握手消息装在 CRYPTO 帧里,
/// 没有 5 字节记录头,也没有「内层类型 + 零填充」这套 TLSInnerPlaintext 结构。
/// 密钥派生与转录哈希的规则是一样的,但收发的组织方式完全不同,硬套只会两边都变形。
///
/// 【认证到底证明了什么】
///   1. AuthKey = HKDF(X25519(客户端临时私钥, 服务端公钥), ClientHello.random[0..20])
///      —— 只有知道服务端私钥的那台机器能算出同一个值。
///   2. 服务端把它临时的 ed25519 证书的**签名字段**换成了
///      HMAC-SHA512(AuthKey, ed25519 公钥),不是真的签名。
///   3. 我们算出同一个 HMAC 并比对:对上 = 对面握有服务端私钥;
///      对不上 = 对面是真实站点(被中转、被探测,或者 shortId 打错了)。
/// 之后仍照常校验 CertificateVerify 与 Finished —— 认证不能替代握手完整性。
/// </summary>
public static class RealityTls
{
    private const byte ContentTypeChangeCipherSpec = 20;
    private const byte ContentTypeAlert = 21;
    private const byte ContentTypeHandshake = 22;
    private const byte ContentTypeApplicationData = 23;

    private const ushort SuiteAes128GcmSha256 = 0x1301;
    private const ushort SuiteAes256GcmSha384 = 0x1302;

    private const int MaxPlaintext = 16384;

    /// <summary>HelloRetryRequest 的 ServerHello.random 魔数(RFC 8446 §4.1.3)。</summary>
    private static readonly byte[] HelloRetryMagic =
    {
        0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11, 0xBE, 0x1D, 0x8C, 0x02, 0x1E, 0x65, 0xB8, 0x91,
        0xC2, 0xA2, 0x11, 0x16, 0x7A, 0xBB, 0x8C, 0x5E, 0x07, 0x9E, 0x09, 0xE2, 0xC8, 0xA8, 0x33, 0x9C,
    };

    /// <summary>
    /// 握手完成后返回的应用数据流。调用方只看到一组字节,关它就把 TCP 一起关掉。
    /// </summary>
    public static Stream Connect(Stream transport, TunnelNode node)
    {
        if (node.RealityPublicKey is not { Length: 32 } serverKey)
            throw new TunnelException($"{node.Name}: REALITY 缺少合法的服务端公钥(pbk)");

        if (string.IsNullOrWhiteSpace(node.Sni))
            throw new TunnelException($"{node.Name}: REALITY 缺少伪装域名(sni),没有它就无法与伪装站点握手");

        var shortId = RealityClientHello.ParseShortId(node.RealityShortId);

        try
        {
            using var hello = RealityClientHello.Build(node, serverKey, shortId);
            return Handshake(transport, node, hello);
        }
        catch (TunnelException)
        {
            transport.Dispose();
            throw;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidOperationException or QuicException)
        {
            transport.Dispose();
            throw new TunnelException($"{node.Name}: REALITY 握手失败({ex.Message})", ex);
        }
    }

    private static Stream Handshake(Stream transport, TunnelNode node, RealityHello hello)
    {
        WriteRecord(transport, ContentTypeHandshake, hello.Raw);

        var serverHello = ReadServerHello(transport, out var suite, out var group, out var serverShare);
        var hash = suite == SuiteAes256GcmSha384 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        var hashLength = Tls13Hash.Size(hash);
        var keyLength = Tls13TrafficKeys.KeyLengthOf(suite);    // AES 密钥长度看套件,不看哈希

        // ---- 握手级密钥:CH + SH 的转录 + ECDHE 共享密钥 ----
        var transcript = new Tls13Transcript(hash);
        transcript.Add(hello.Raw);
        transcript.Add(serverHello);

        var shared = hello.Agreement(group, serverShare);
        var earlySecret = Tls13Hash.Extract(hash, new byte[hashLength], new byte[hashLength]);
        var derivedEarly = Tls13Hash.DeriveSecret(hash, earlySecret, "derived", ReadOnlySpan<byte>.Empty, hashLength);
        var handshakeSecret = Tls13Hash.Extract(hash, derivedEarly, shared);

        var handshakeHash = transcript.Current();
        var clientHandshakeSecret = Tls13Hash.ExpandLabel(hash, handshakeSecret, "c hs traffic", handshakeHash, hashLength);
        var serverHandshakeSecret = Tls13Hash.ExpandLabel(hash, handshakeSecret, "s hs traffic", handshakeHash, hashLength);

        using var clientHandshakeKeys = new Tls13TrafficKeys(hash, clientHandshakeSecret, keyLength);
        using var serverHandshakeKeys = new Tls13TrafficKeys(hash, serverHandshakeSecret, keyLength);

        // ---- 服务端的加密握手飞行 ----
        var flight = new FlightReader(transport, serverHandshakeKeys);

        // 证书里的 ed25519 公钥:CertificateVerify 要用它验签,所以留到下一轮循环。
        byte[]? certificateKey = null;

        while (true)
        {
            var message = flight.NextMessage() ?? throw new TunnelException($"{node.Name}: REALITY 握手在 Finished 之前就结束了");
            var type = message[0];
            var body = message.AsSpan(4);

            switch (type)
            {
                case 8:   // EncryptedExtensions
                    transcript.Add(message);
                    break;

                case 11:  // Certificate
                    certificateKey = ReadRealityCertificate(node, body, hello.AuthKey);
                    transcript.Add(message);
                    break;

                case 15:  // CertificateVerify
                    VerifyCertificateVerify(node, body, certificateKey, transcript.Current());
                    transcript.Add(message);
                    break;

                case 20:  // Finished
                    VerifyServerFinished(node, body, serverHandshakeSecret, transcript.Current(), hash);
                    transcript.Add(message);
                    goto handshakeDone;

                case 4:   // NewSessionTicket(握手期不应该出现,出现了也无害)
                    break;

                default:
                    throw new TunnelException($"{node.Name}: REALITY 握手收到不认识的握手消息 {type}");
            }
        }

    handshakeDone:

        // ---- 主密钥与 1-RTT 密钥 ----
        var derivedHandshake = Tls13Hash.DeriveSecret(hash, handshakeSecret, "derived", ReadOnlySpan<byte>.Empty, hashLength);
        var masterSecret = Tls13Hash.Extract(hash, derivedHandshake, new byte[hashLength]);
        var applicationHash = transcript.Current();

        var clientSecret = Tls13Hash.ExpandLabel(hash, masterSecret, "c ap traffic", applicationHash, hashLength);
        var serverSecret = Tls13Hash.ExpandLabel(hash, masterSecret, "s ap traffic", applicationHash, hashLength);

        // 客户端 Finished:用握手密钥发,校验值覆盖「含服务端 Finished」的转录。
        var finishedKey = Tls13Hash.ExpandLabel(hash, clientHandshakeSecret, "finished", ReadOnlySpan<byte>.Empty, hashLength);
        var verifyData = Tls13Hash.Hmac(hash, finishedKey, transcript.Current());
        var finished = WrapHandshake(20, verifyData);

        WriteEncrypted(transport, clientHandshakeKeys, ContentTypeHandshake, finished);

        // 握手密钥用完就丢,记录层从此只用 1-RTT 密钥。
        var readKeys = new Tls13TrafficKeys(hash, serverSecret, keyLength);
        var writeKeys = new Tls13TrafficKeys(hash, clientSecret, keyLength);

        return new Tls13RecordStream(transport, readKeys, writeKeys);
    }

    // ---- 记录层 ----

    private static byte[] ReadServerHello(Stream transport, out ushort suite, out ushort group, out byte[] share)
    {
        while (true)
        {
            var (contentType, _, payload) = ReadRecord(transport);

            if (contentType == ContentTypeChangeCipherSpec)
                continue;   // 兼容中间盒的空 CCS

            if (contentType == ContentTypeAlert)
                throw new TunnelException($"REALITY 服务端在 ServerHello 之前就报警:{AlertName(payload)}");

            if (contentType != ContentTypeHandshake)
                throw new TunnelException($"REALITY:期待 ServerHello,收到记录类型 {contentType}");

            if (payload.Length < 4 || payload[0] != 2)
                throw new TunnelException("REALITY:服务端的第一条握手消息不是 ServerHello");

            var length = (payload[1] << 16) | (payload[2] << 8) | payload[3];
            if (payload.Length < 4 + length)
                throw new TunnelException("REALITY:ServerHello 被截断(MITM 或实现不完整)");

            var message = payload.AsSpan(0, 4 + length).ToArray();

            var body = message.AsSpan(4);
            var reader = new QuicReader(body);

            var legacyVersion = reader.ReadUInt16();
            if (legacyVersion != 0x0303)
                throw new TunnelException($"REALITY:ServerHello 的 legacy_version 异常 {legacyVersion:X4}");

            var random = reader.Take(32).ToArray();
            if (random.AsSpan().SequenceEqual(HelloRetryMagic))
                throw new TunnelException("REALITY:服务端要求 HelloRetryRequest(它不接受我们给的密钥组)");

            var sessionIdLength = reader.ReadByte();
            reader.Take(sessionIdLength);

            var suiteId = reader.ReadUInt16();
            if (suiteId is not (SuiteAes128GcmSha256 or SuiteAes256GcmSha384))
                throw new TunnelException($"REALITY:服务端选了不支持的套件 0x{suiteId:X4}");
            suite = suiteId;

            reader.ReadByte();   // 压缩方法

            var selectedVersion = 0;
            group = 0;
            share = Array.Empty<byte>();

            var extensionsLength = reader.ReadUInt16();
            var end = reader.Offset + extensionsLength;
            while (reader.Offset < end)
            {
                var type = reader.ReadUInt16();
                var data = reader.Take(reader.ReadUInt16());

                switch (type)
                {
                    case 0x002B:
                        selectedVersion = data.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(data) : 0;
                        break;

                    case 0x0033:
                    {
                        var ks = new QuicReader(data);
                        group = ks.ReadUInt16();
                        share = ks.Take(ks.ReadUInt16()).ToArray();
                        break;
                    }
                }
            }

            if (selectedVersion != 0x0304)
                throw new TunnelException("REALITY:服务端没有确认 TLS 1.3(伪装站点可能只支持 1.2)");

            if (group == 0)
                throw new TunnelException("REALITY:ServerHello 里没有 key_share");

            return message;
        }
    }

    /// <summary>
    /// 认证书里的 REALITY 证明:临时 ed25519 证书的签名字段被换成了
    /// HMAC-SHA512(AuthKey, ed25519 公钥)。认对 = 对面握有服务端私钥;
    /// 认不对 = 对面是真实站点(被中转、被探测,或者 shortId 打错)。
    /// 返回证书里的 ed25519 公钥,CertificateVerify 要用它验签。
    /// </summary>
    private static byte[] ReadRealityCertificate(TunnelNode node, ReadOnlySpan<byte> body, byte[] authKey)
    {
        var reader = new QuicReader(body);
        reader.Take(reader.ReadByte());                  // certificate_request_context

        var listLength = reader.ReadUInt24();
        if (listLength == 0)
            throw new TunnelException($"{node.Name}: REALITY 服务端没有提供证书");

        // 一条证书条目 = 3 字节长度 + DER [+ 2 字节扩展长度 + 扩展];只看第一张。
        var certificateLength = reader.ReadUInt24();
        var der = reader.Take(certificateLength).ToArray();

        if (!RealityProof.Matches(der, authKey, out var publicKey))
        {
            throw new TunnelException(
                $"{node.Name}: REALITY 认证失败 —— 对端给的是真实站点证书。" +
                "多半是 shortId / 公钥不对,或者这条连接被中转到了伪装站点");
        }

        return publicKey;
    }

    private static void VerifyCertificateVerify(TunnelNode node, ReadOnlySpan<byte> body, byte[]? certificateKey, byte[] transcriptHash)
    {
        var reader = new QuicReader(body);
        var scheme = reader.ReadUInt16();
        var signature = reader.Take(reader.ReadUInt16()).ToArray();

        if (certificateKey is null)
            throw new TunnelException($"{node.Name}: REALITY 在证书之前收到了 CertificateVerify");

        if (!Tls13Signature.Verify(certificateKey, scheme, signature, transcriptHash))
            throw new TunnelException($"{node.Name}: REALITY 的 CertificateVerify 验签失败(算法 0x{scheme:X4})");
    }

    private static void VerifyServerFinished(
        TunnelNode node,
        ReadOnlySpan<byte> body,
        byte[] serverHandshakeSecret,
        byte[] transcriptHash,
        HashAlgorithmName hash)
    {
        var hashLength = Tls13Hash.Size(hash);
        var finishedKey = Tls13Hash.ExpandLabel(hash, serverHandshakeSecret, "finished", ReadOnlySpan<byte>.Empty, hashLength);
        var expected = Tls13Hash.Hmac(hash, finishedKey, transcriptHash);

        if (!CryptographicOperations.FixedTimeEquals(expected, body))
            throw new TunnelException($"{node.Name}: REALITY 的 Finished 校验失败(握手被篡改)");
    }

    internal static (byte ContentType, byte[] Header, byte[] Payload) ReadRecord(Stream stream)
    {
        var header = new byte[5];
        stream.ReadExactly(header, 0, header.Length);

        var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(3));
        if (length is 0 or > MaxPlaintext + 2048)
            throw new TunnelException($"TLS 记录长度非法({length})");

        var payload = new byte[length];
        stream.ReadExactly(payload, 0, length);
        return (header[0], header, payload);
    }

    internal static void WriteRecord(Stream stream, byte contentType, ReadOnlySpan<byte> payload)
    {
        var header = new byte[5];
        header[0] = contentType;
        header[1] = 0x03;
        header[2] = 0x03;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(3), (ushort)payload.Length);

        stream.Write(header, 0, header.Length);
        stream.Write(payload);
        stream.Flush();
    }

    internal static void WriteEncrypted(Stream stream, Tls13TrafficKeys keys, byte innerType, ReadOnlySpan<byte> data)
    {
        var inner = new byte[data.Length + 1];
        data.CopyTo(inner);
        inner[^1] = innerType;

        var header = new byte[5];
        header[0] = ContentTypeApplicationData;
        header[1] = 0x03;
        header[2] = 0x03;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(3), (ushort)(inner.Length + 16));

        var ciphertext = keys.Seal(inner, header);
        stream.Write(header, 0, header.Length);
        stream.Write(ciphertext, 0, ciphertext.Length);
        stream.Flush();
    }

    /// <summary>解出「内层类型 + 内容」。TLSInnerPlaintext 尾部全是零填充,最后一个非零字节才是类型。</summary>
    internal static (byte InnerType, byte[] Content) SplitInner(byte[] plaintext)
    {
        for (var i = plaintext.Length - 1; i >= 0; i--)
        {
            if (plaintext[i] == 0)
                continue;

            return (plaintext[i], plaintext.AsSpan(0, i).ToArray());
        }

        throw new TunnelException("TLS 记录里没有内层类型(整条都是填充)");
    }

    internal static string AlertName(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2)
            return "内容不完整的 alert";

        var description = payload[1];
        var text = description switch
        {
            0 => "close_notify",
            10 => "unexpected_message",
            20 => "bad_record_mac",
            22 => "record_overflow",
            40 => "handshake_failure",
            42 => "bad_certificate",
            43 => "unsupported_certificate",
            44 => "certificate_revoked",
            45 => "certificate_expired",
            46 => "certificate_unknown",
            47 => "illegal_parameter",
            48 => "unknown_ca",
            49 => "access_denied",
            50 => "decode_error",
            51 => "decrypt_error",
            70 => "protocol_version",
            71 => "insufficient_security",
            80 => "internal_error",
            86 => "inappropriate_fallback",
            90 => "user_canceled",
            109 => "missing_extension",
            110 => "unsupported_extension",
            112 => "unrecognized_name",
            116 => "certificate_required",
            120 => "no_application_protocol",
            _ => "未知",
        };

        return $"{text}({description})";
    }

    internal static byte[] WrapHandshake(byte type, ReadOnlySpan<byte> body)
    {
        var message = new byte[4 + body.Length];
        message[0] = type;
        message[1] = (byte)(body.Length >> 16);
        message[2] = (byte)(body.Length >> 8);
        message[3] = (byte)body.Length;
        body.CopyTo(message.AsSpan(4));
        return message;
    }

    /// <summary>
    /// 读服务端的加密握手飞行。消息可能被拆进多条记录、一条记录也可能装多条消息,
    /// 所以先按记录解密、去填充,再按 4 字节长度头切消息。
    /// </summary>
    private sealed class FlightReader
    {
        private readonly Stream _transport;
        private readonly Tls13TrafficKeys _keys;
        private readonly MemoryStream _buffer = new();

        public FlightReader(Stream transport, Tls13TrafficKeys keys)
        {
            _transport = transport;
            _keys = keys;
        }

        public byte[]? NextMessage()
        {
            while (true)
            {
                var message = TryTakeMessage();
                if (message is not null)
                    return message;

                var (contentType, header, payload) = ReadRecord(_transport);

                if (contentType == ContentTypeChangeCipherSpec)
                    continue;

                if (contentType == ContentTypeAlert)
                    throw new TunnelException($"REALITY 服务端报警:{AlertName(payload)}");

                if (contentType != ContentTypeApplicationData)
                    throw new TunnelException($"REALITY:加密飞行里出现记录类型 {contentType}");

                var plaintext = _keys.Open(payload, header)
                    ?? throw new TunnelException("REALITY:握手记录解密失败(密钥或记录序号不对)");

                var (innerType, content) = SplitInner(plaintext);
                if (innerType == ContentTypeAlert)
                    throw new TunnelException($"REALITY 服务端报警:{AlertName(content)}");

                if (innerType != ContentTypeHandshake)
                    continue;   // 兼容模式下的 CCS 等,丢掉

                var position = _buffer.Position;
                _buffer.Position = _buffer.Length;
                _buffer.Write(content);
                _buffer.Position = position;
            }
        }

        private byte[]? TryTakeMessage()
        {
            var available = (int)(_buffer.Length - _buffer.Position);
            if (available < 4)
                return null;

            var buffer = _buffer.GetBuffer();
            var start = (int)_buffer.Position;
            var length = (buffer[start + 1] << 16) | (buffer[start + 2] << 8) | buffer[start + 3];
            if (available < 4 + length)
                return null;

            var message = new byte[4 + length];
            Buffer.BlockCopy(buffer, start, message, 0, message.Length);
            _buffer.Position += message.Length;
            return message;
        }
    }
}
