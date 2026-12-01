using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace TalosDesk.Quic;

/// <summary>TLS 1.3 客户端握手的输入。</summary>
public sealed class Tls13Options
{
    /// <summary>SNI。空则不发送 server_name 扩展(纯 IP 直连时就是这样)。</summary>
    public string ServerName { get; init; } = "";

    /// <summary>ALPN。Hysteria2 固定 "h3";这里留成列表是为了以后接别的 QUIC 应用。</summary>
    public string[] AlpnProtocols { get; init; } = { "h3" };

    /// <summary>不校验证书。机场节点常用自签,用户显式勾了才放行。</summary>
    public bool AllowInsecure { get; init; }

    /// <summary>
    /// 叶子证书 DER 的 SHA-256(Hysteria2 的 pinSHA256 / Clash 的 fingerprint,
    /// 两者是同一个值:openssl x509 -fingerprint -sha256)。
    /// 非空就必须命中,命中后不再查 CA 链。
    /// </summary>
    public byte[]? PinnedCertificateSha256 { get; init; }

    /// <summary>QUIC 传输参数(原样塞进 0x39 扩展)。</summary>
    public byte[] TransportParameters { get; init; } = Array.Empty<byte>();
}

/// <summary>一次喂数据之后的产出。</summary>
public sealed class Tls13FeedResult
{
    /// <summary>要发到握手级别的 CRYPTO 数据(客户端 Finished),没有就是空。</summary>
    public byte[] HandshakeOutput { get; init; } = Array.Empty<byte>();

    /// <summary>收到 ServerHello,握手级密钥已经派生出来了。</summary>
    public bool HandshakeKeysReady { get; init; }

    /// <summary>收到并验过服务端 Finished,1-RTT 密钥已经派生出来了。</summary>
    public bool ApplicationKeysReady { get; init; }
}

/// <summary>
/// 手写 TLS 1.3 客户端握手(只走 QUIC 模式)。
///
/// 【为什么要自己写】Win10 的 Schannel 没有 TLS 1.3 客户端,BouncyCastle 的 TLS
/// 又只认「字节流」传输 —— QUIC 把握手消息装在 CRYPTO 帧里按偏移重传,
/// 给它套一个假的 Stream 会在丢包重传时错位。这里按 RFC 8446 直接做:
/// CH → SH → {EE, Cert, CV, Fin} → Fin,转录哈希自己算。
///
/// 【为什么只做 AES-128-GCM】ClientHello 里只报这一个套件,hysteria 的 quic-go
/// 服务端必然接受;每多支持一个套件就多一套 key/iv 长度分支,收益为零。
/// </summary>
public sealed class Tls13Handshake
{
    private const ushort SuiteAes128GcmSha256 = 0x1301;
    private const ushort GroupX25519 = 0x001D;
    private const ushort ExtServerName = 0x0000;
    private const ushort ExtAlpn = 0x0010;
    private const ushort ExtSupportedGroups = 0x000A;
    private const ushort ExtSignatureAlgorithms = 0x000D;
    private const ushort ExtSupportedVersions = 0x002B;
    private const ushort ExtKeyShare = 0x0033;
    private const ushort ExtQuicTransportParameters = 0x0039;

    private const byte TypeServerHello = 2;
    private const byte TypeNewSessionTicket = 4;
    private const byte TypeEncryptedExtensions = 8;
    private const byte TypeCertificate = 11;
    private const byte TypeCertificateVerify = 15;
    private const byte TypeFinished = 20;

    private static readonly byte[] Zero32 = new byte[32];

    /// <summary>HelloRetryRequest 的 ServerHello.random 魔数(RFC 8446 §4.1.3)。</summary>
    private static readonly byte[] HelloRetryMagic =
    {
        0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11, 0xBE, 0x1D, 0x8C, 0x02, 0x1E, 0x65, 0xB8, 0x91,
        0xC2, 0xA2, 0x11, 0x16, 0x7A, 0xBB, 0x8C, 0x5E, 0x07, 0x9E, 0x09, 0xE2, 0xC8, 0xA8, 0x33, 0x9C,
    };

    private readonly Tls13Options _options;
    private readonly MemoryStream _transcript = new();
    private readonly MemoryStream _incoming = new();

    private readonly X25519PrivateKeyParameters _privateKey;
    private readonly byte[] _clientKeyShare;

    private byte[] _handshakeSecret = Array.Empty<byte>();
    private byte[] _clientHandshakeSecret = Array.Empty<byte>();
    private byte[] _serverHandshakeSecret = Array.Empty<byte>();
    private X509Certificate2? _serverCertificate;
    private bool _clientHelloSent;
    private bool _serverHelloSeen;

    public Tls13Handshake(Tls13Options options)
    {
        _options = options;

        var generator = new X25519KeyPairGenerator();
        generator.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        _privateKey = (X25519PrivateKeyParameters)pair.Private;
        _clientKeyShare = ((X25519PublicKeyParameters)pair.Public).GetEncoded();
    }

    /// <summary>客户端握手级密钥(发 Finished 用)。收到 ServerHello 后才有。</summary>
    public QuicPacketKeys? ClientHandshakeKeys { get; private set; }

    /// <summary>服务端握手级密钥(解 EE/Cert/CV/Fin 用)。</summary>
    public QuicPacketKeys? ServerHandshakeKeys { get; private set; }

    public QuicPacketKeys? ClientApplicationKeys { get; private set; }

    public QuicPacketKeys? ServerApplicationKeys { get; private set; }

    /// <summary>
    /// 1-RTT 流量密钥的原文。密钥更新(RFC 9001 §6)只能从 secret 再派生,
    /// 而 secret 只在握手中算得出来 —— 不留着它,对端一旦 key update
    /// 我们就只能眼看后续所有包 AEAD 失败。
    /// </summary>
    public byte[]? ClientApplicationSecret { get; private set; }

    public byte[]? ServerApplicationSecret { get; private set; }

    /// <summary>协商出来的 ALPN。</summary>
    public string NegotiatedAlpn { get; private set; } = "";

    /// <summary>服务端回的传输参数。序列化前要先在这层拦住流控上限。</summary>
    public QuicTransportParameters? ServerTransportParameters { get; private set; }

    public X509Certificate2? ServerCertificate => _serverCertificate;

    public bool Complete { get; private set; }

    /// <summary>构造 ClientHello 消息(含 4 字节握手头)。同时把它写进转录哈希。</summary>
    public byte[] CreateClientHello()
    {
        if (_clientHelloSent)
            throw new QuicException("ClientHello 已经生成过了");

        var body = new QuicWriter(512);
        body.WriteUInt16(0x0303);          // legacy_version:永远是 1.2,1.3 靠扩展协商
        body.WriteBytes(RandomBytes(32));
        // legacy_session_id:QUIC 里没有兼容性中间盒,但给了也不碍事,保持常见形态。
        var sessionId = RandomBytes(32);
        body.WriteByte((byte)sessionId.Length);
        body.WriteBytes(sessionId);

        body.WriteUInt16(2);               // 套件列表长度
        body.WriteUInt16(SuiteAes128GcmSha256);
        body.WriteByte(1);                 // 压缩方法
        body.WriteByte(0x00);

        var extensions = new QuicWriter(256);

        if (_options.ServerName.Length > 0)
        {
            var name = System.Text.Encoding.ASCII.GetBytes(_options.ServerName);
            var sni = new QuicWriter(64);
            sni.WriteUInt16((ushort)(3 + name.Length));
            sni.WriteByte(0);              // host_name
            sni.WriteUInt16((ushort)name.Length);
            sni.WriteBytes(name);
            AddExtension(extensions, ExtServerName, sni.Span);
        }

        var groups = new QuicWriter(8);
        groups.WriteUInt16(2);
        groups.WriteUInt16(GroupX25519);
        AddExtension(extensions, ExtSupportedGroups, groups.Span);

        var sigAlgs = new QuicWriter(16);
        // ed25519 / RSA-PSS / ECDSA 三族都要给:机场证书可能是其中任何一种。
        ushort[] schemes = { 0x0807, 0x0804, 0x0805, 0x0403, 0x0503 };
        sigAlgs.WriteUInt16((ushort)(schemes.Length * 2));
        foreach (var scheme in schemes)
            sigAlgs.WriteUInt16(scheme);
        AddExtension(extensions, ExtSignatureAlgorithms, sigAlgs.Span);

        var versions = new QuicWriter(8);
        versions.WriteByte(2);
        versions.WriteUInt16(0x0304);
        AddExtension(extensions, ExtSupportedVersions, versions.Span);

        var keyShare = new QuicWriter(40);
        keyShare.WriteUInt16((ushort)(2 + 2 + _clientKeyShare.Length));
        keyShare.WriteUInt16(GroupX25519);
        keyShare.WriteUInt16((ushort)_clientKeyShare.Length);
        keyShare.WriteBytes(_clientKeyShare);
        AddExtension(extensions, ExtKeyShare, keyShare.Span);

        var alpn = new QuicWriter(64);
        var alpnList = new QuicWriter(64);
        foreach (var protocol in _options.AlpnProtocols)
        {
            var bytes = System.Text.Encoding.ASCII.GetBytes(protocol);
            alpnList.WriteByte((byte)bytes.Length);
            alpnList.WriteBytes(bytes);
        }

        alpn.WriteUInt16((ushort)alpnList.Length);
        alpn.WriteBytes(alpnList.Span);
        AddExtension(extensions, ExtAlpn, alpn.Span);

        AddExtension(extensions, ExtQuicTransportParameters, _options.TransportParameters);

        body.WriteUInt16((ushort)extensions.Length);
        body.WriteBytes(extensions.Span);

        var message = WrapHandshake(1, body.Span);
        _transcript.Write(message);
        _clientHelloSent = true;
        return message;
    }

    /// <summary>
    /// 把收到的 CRYPTO 数据按序喂进来。返回要回发的握手消息(目前只有 Finished)。
    /// 数据可以跨多个 CRYPTO 帧、也可以一次给一大段,这里自己拼。
    /// </summary>
    public Tls13FeedResult Feed(ReadOnlySpan<byte> cryptoData)
    {
        if (cryptoData.Length > 0)
        {
            var position = _incoming.Position;
            _incoming.Position = _incoming.Length;
            _incoming.Write(cryptoData);
            _incoming.Position = position;
        }

        var handshakeOutput = Array.Empty<byte>();
        var handshakeKeysReady = false;
        var applicationKeysReady = false;

        while (true)
        {
            var available = (int)(_incoming.Length - _incoming.Position);
            if (available < 4)
                break;

            var buffer = _incoming.GetBuffer();
            var start = (int)_incoming.Position;
            var length = (buffer[start + 1] << 16) | (buffer[start + 2] << 8) | buffer[start + 3];
            if (available < 4 + length)
                break;

            var message = new byte[4 + length];
            Buffer.BlockCopy(buffer, start, message, 0, message.Length);
            _incoming.Position += message.Length;

            var type = message[0];
            var body = message.AsSpan(4);

            switch (type)
            {
                case TypeServerHello:
                    HandleServerHello(body);
                    handshakeKeysReady = true;
                    break;

                case TypeNewSessionTicket:
                    // 1-RTT 之后才来,不进转录哈希,也不需要回。
                    break;

                case TypeEncryptedExtensions:
                    HandleEncryptedExtensions(body);
                    break;

                case TypeCertificate:
                    HandleCertificate(body);
                    break;

                case TypeCertificateVerify:
                    HandleCertificateVerify(body);
                    break;

                case TypeFinished:
                    handshakeOutput = HandleServerFinished(body);
                    applicationKeysReady = true;
                    Complete = true;
                    break;

                default:
                    throw new QuicException($"TLS 1.3:收到不认识的握手消息类型 {type}");
            }
        }

        return new Tls13FeedResult
        {
            HandshakeOutput = handshakeOutput,
            HandshakeKeysReady = handshakeKeysReady,
            ApplicationKeysReady = applicationKeysReady,
        };
    }

    // ---- 各消息的处理 ----

    private void HandleServerHello(ReadOnlySpan<byte> body)
    {
        var reader = new QuicReader(body);
        var legacyVersion = reader.ReadUInt16();
        if (legacyVersion != 0x0303)
            throw new QuicException($"TLS 1.3:ServerHello 的 legacy_version 异常 {legacyVersion:X4}");

        var random = reader.Take(32).ToArray();
        if (random.AsSpan().SequenceEqual(HelloRetryMagic))
            throw new QuicException("TLS 1.3:服务端要求 HelloRetryRequest,本实现不支持(未报 x25519 才会走到这里)");

        var sessionIdLength = reader.ReadByte();
        reader.Take(sessionIdLength);

        var suite = reader.ReadUInt16();
        if (suite != SuiteAes128GcmSha256)
            throw new QuicException($"TLS 1.3:服务端选了不支持的套件 0x{suite:X4}");

        reader.ReadByte();   // compression

        var keyShare = Array.Empty<byte>();
        var selectedVersion = 0;
        var extensionLength = reader.ReadUInt16();
        var extensionEnd = reader.Offset + extensionLength;

        while (reader.Offset < extensionEnd)
        {
            var type = reader.ReadUInt16();
            var length = reader.ReadUInt16();
            var data = reader.Take(length);

            if (type == ExtSupportedVersions)
            {
                selectedVersion = data.Length >= 2 ? (data[0] << 8) | data[1] : 0;
            }
            else if (type == ExtKeyShare)
            {
                var ks = new QuicReader(data);
                var group = ks.ReadUInt16();
                var keyLength = ks.ReadUInt16();
                if (group != GroupX25519)
                    throw new QuicException($"TLS 1.3:服务端给的密钥组 {group:X4} 不是 x25519");

                keyShare = ks.Take(keyLength).ToArray();
            }
        }

        if (selectedVersion != 0x0304)
            throw new QuicException("TLS 1.3:服务端没有确认 TLS 1.3");
        if (keyShare.Length != 32)
            throw new QuicException($"TLS 1.3:x25519 公钥长度异常({keyShare.Length})");

        _transcript.Write(WrapHandshake(TypeServerHello, body));

        var shared = new byte[32];
        var agreement = new X25519Agreement();
        agreement.Init(_privateKey);
        agreement.CalculateAgreement(new X25519PublicKeyParameters(keyShare, 0), shared, 0);

        var emptyHash = SHA256.HashData(ReadOnlySpan<byte>.Empty);
        var earlySecret = HKDF.Extract(HashAlgorithmName.SHA256, Zero32, Zero32);
        var derivedEarly = QuicHkdf.ExpandLabel(earlySecret, "derived", emptyHash, 32);
        _handshakeSecret = HKDF.Extract(HashAlgorithmName.SHA256, shared, derivedEarly);

        var hash = TranscriptHash();
        var clientSecret = QuicHkdf.ExpandLabel(_handshakeSecret, "c hs traffic", hash, 32);
        var serverSecret = QuicHkdf.ExpandLabel(_handshakeSecret, "s hs traffic", hash, 32);

        _clientHandshakeSecret = clientSecret;
        _serverHandshakeSecret = serverSecret;
        ClientHandshakeKeys = QuicHkdf.DerivePacketKeys(clientSecret);
        ServerHandshakeKeys = QuicHkdf.DerivePacketKeys(serverSecret);
        _serverHelloSeen = true;
    }

    private void HandleEncryptedExtensions(ReadOnlySpan<byte> body)
    {
        RequireServerHello();

        var reader = new QuicReader(body);
        var extensionLength = reader.ReadUInt16();
        var end = reader.Offset + extensionLength;

        while (reader.Offset < end)
        {
            var type = reader.ReadUInt16();
            var length = reader.ReadUInt16();
            var data = reader.Take(length);

            if (type == ExtAlpn)
            {
                var alpnReader = new QuicReader(data);
                var listLength = alpnReader.ReadUInt16();
                _ = listLength;
                var nameLength = alpnReader.ReadByte();
                NegotiatedAlpn = System.Text.Encoding.ASCII.GetString(alpnReader.Take(nameLength));
            }
            else if (type == ExtQuicTransportParameters)
            {
                ServerTransportParameters = QuicTransportParameters.Parse(data);
            }
        }

        _transcript.Write(WrapHandshake(TypeEncryptedExtensions, body));
    }

    private void HandleCertificate(ReadOnlySpan<byte> body)
    {
        RequireServerHello();

        var reader = new QuicReader(body);
        var contextLength = reader.ReadByte();
        reader.Take(contextLength);

        var listLength = reader.ReadUInt24();
        var listEnd = reader.Offset + listLength;
        var chain = new List<byte[]>();

        while (reader.Offset < listEnd)
        {
            var certLength = reader.ReadUInt24();
            chain.Add(reader.Take(certLength).ToArray());

            // 每张证书后面还跟着一段 CertificateEntry 扩展(通常为空,但字段必须在)。
            // 不跳过它,下一轮就会把这 2 字节当成证书长度的首字节 —— 最后一张证书之后
            // 恰好只剩 2 字节,报错会伪装成「读 3 字节越界」,而真正错的地方在这里。
            var entryExtensions = reader.ReadUInt16();
            reader.Take(entryExtensions);
        }

        if (chain.Count == 0)
            throw new QuicException("TLS 1.3:服务端没有提供证书");

        _serverCertificate = X509CertificateLoader.LoadCertificate(chain[0]);

        // 钉扎与链校验的关系(这里与 hysteria 的写法有一处有意的差别):
        // hysteria 把 pin 装在 VerifyPeerCertificate 里、InsecureSkipVerify 另算,
        // 所以自签服务器必须 insecure=1 + pinSHA256 一起写。而 Clash/mihomo 的
        // fingerprint 是「叶子证书指纹命中即放行,不做额外校验」——同一个哈希值,
        // 两套叠加方式。订阅主要是 Clash 格式,这里取后者:pin 命中就不查链。
        // 安全性不降:钉扎本身就比 CA 链更强,链只是「不知道信哪张时的退而求其次」。
        if (_options.PinnedCertificateSha256 is { Length: > 0 } pin)
        {
            if (!CertificatePin.Matches(chain[0], pin))
            {
                throw new QuicException(
                    $"证书指纹不匹配(pinSHA256):服务端证书的 SHA-256 是 {CertificatePin.Fingerprint(chain[0])}");
            }
        }
        else if (!_options.AllowInsecure)
        {
            VerifyChain(_serverCertificate, chain.Skip(1).Select(X509CertificateLoader.LoadCertificate).ToArray());
        }

        _transcript.Write(WrapHandshake(TypeCertificate, body));
    }

    private void HandleCertificateVerify(ReadOnlySpan<byte> body)
    {
        RequireServerHello();

        var reader = new QuicReader(body);
        var scheme = reader.ReadUInt16();
        var signatureLength = reader.ReadUInt16();
        var signature = reader.Take(signatureLength).ToArray();

        if (!_options.AllowInsecure)
            VerifySignature(scheme, signature, TranscriptHash());

        _transcript.Write(WrapHandshake(TypeCertificateVerify, body));
    }

    private byte[] HandleServerFinished(ReadOnlySpan<byte> body)
    {
        RequireServerHello();

        if (body.Length != 32)
            throw new QuicException($"TLS 1.3:Finished 的校验值长度异常({body.Length})");

        // 服务端握手密钥的转录**只覆盖到 ServerHello**(RFC 8446 §7.1 的 Derive-Secret),
        // 所以这里必须用 ServerHello 那一步算出来的 secret。若拿当前转录(已经含
        // EE/Cert/CV)重算一遍,密钥会完全不同 —— 解密那一步用的还是旧密钥所以能过,
        // 只有验 Finished 才会炸,报错还会伪装成「握手被篡改」。
        if (_serverHandshakeSecret.Length == 0)
            throw new QuicException("TLS 1.3:Finished 之前没有派生服务端握手密钥");

        var finishedKey = QuicHkdf.ExpandLabel(_serverHandshakeSecret, "finished", ReadOnlySpan<byte>.Empty, 32);
        var expected = HMACSHA256.HashData(finishedKey, TranscriptHash());

        if (!expected.AsSpan().SequenceEqual(body))
            throw new QuicException("TLS 1.3:服务端 Finished 校验失败(握手被篡改或密钥派生不对)");

        _transcript.Write(WrapHandshake(TypeFinished, body));

        // 主密钥与 1-RTT 交通密钥:转录哈希此时包含到服务端 Finished 为止。
        var emptyHash = SHA256.HashData(ReadOnlySpan<byte>.Empty);
        var derivedHandshake = QuicHkdf.ExpandLabel(_handshakeSecret, "derived", emptyHash, 32);
        var masterSecret = HKDF.Extract(HashAlgorithmName.SHA256, Zero32, derivedHandshake);
        var hash = TranscriptHash();

        var clientSecret = QuicHkdf.ExpandLabel(masterSecret, "c ap traffic", hash, 32);
        var serverAppSecret = QuicHkdf.ExpandLabel(masterSecret, "s ap traffic", hash, 32);

        ClientApplicationKeys = QuicHkdf.DerivePacketKeys(clientSecret);
        ServerApplicationKeys = QuicHkdf.DerivePacketKeys(serverAppSecret);
        ClientApplicationSecret = clientSecret;
        ServerApplicationSecret = serverAppSecret;

        // 客户端 Finished:握手级交通密钥在 ServerHello 那一步就定了,直接用它;
        // 校验值覆盖的则是「含服务端 Finished」的完整转录。
        var clientFinishedKey = QuicHkdf.ExpandLabel(_clientHandshakeSecret, "finished", ReadOnlySpan<byte>.Empty, 32);
        var verifyData = HMACSHA256.HashData(clientFinishedKey, TranscriptHash());

        var finished = WrapHandshake(TypeFinished, verifyData);
        _transcript.Write(finished);
        return finished;
    }

    // ---- 证书与签名校验 ----

    private void VerifyChain(X509Certificate2 leaf, X509Certificate2[] intermediates)
    {
        if (_options.ServerName.Length > 0 && !NameMatches(leaf, _options.ServerName))
        {
            throw new QuicException(
                $"证书与 {_options.ServerName} 不匹配(证书签给 {leaf.GetNameInfo(X509NameType.DnsName, false)})");
        }

        using var chain = new X509Chain();
        // 机场多在内网中转,吊销列表查不到,查了只会误杀(与 BouncyCastle 那条路径保持一致)。
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        foreach (var intermediate in intermediates)
            chain.ChainPolicy.ExtraStore.Add(intermediate);

        if (!chain.Build(leaf))
        {
            var reason = chain.ChainStatus
                .Select(s => s.StatusInformation.Trim())
                .FirstOrDefault(s => s.Length > 0) ?? "证书链不完整";
            throw new QuicException($"{( _options.ServerName.Length > 0 ? _options.ServerName : "服务端")} 的证书校验失败:{reason}");
        }
    }

    private void VerifySignature(ushort scheme, byte[] signature, byte[] transcriptHash)
    {
        var certificate = _serverCertificate
            ?? throw new QuicException("TLS 1.3:CertificateVerify 之前没有收到证书");

        // 签名覆盖的是「64 个空格 + 上下文串 + 0x00 + 转录哈希」,少一段都验不过。
        var context = System.Text.Encoding.ASCII.GetBytes("TLS 1.3, server CertificateVerify");
        var data = new byte[64 + context.Length + 1 + transcriptHash.Length];
        data.AsSpan(0, 64).Fill(0x20);
        Buffer.BlockCopy(context, 0, data, 64, context.Length);
        Buffer.BlockCopy(transcriptHash, 0, data, 64 + context.Length + 1, transcriptHash.Length);

        var verified = scheme switch
        {
            0x0804 => VerifyRsa(certificate, data, signature, HashAlgorithmName.SHA256),
            0x0805 => VerifyRsa(certificate, data, signature, HashAlgorithmName.SHA384),
            0x0403 => VerifyEcdsa(certificate, data, signature, HashAlgorithmName.SHA256),
            0x0503 => VerifyEcdsa(certificate, data, signature, HashAlgorithmName.SHA384),
            0x0807 => VerifyEd25519(certificate, data, signature),
            _ => throw new QuicException($"TLS 1.3:不支持的签名算法 0x{scheme:X4}"),
        };

        if (!verified)
            throw new QuicException($"TLS 1.3:CertificateVerify 签名校验失败(算法 0x{scheme:X4})");
    }

    private static bool VerifyRsa(X509Certificate2 certificate, byte[] data, byte[] signature, HashAlgorithmName hash)
    {
        using var rsa = certificate.GetRSAPublicKey();
        return rsa is not null && rsa.VerifyData(data, signature, hash, RSASignaturePadding.Pss);
    }

    private static bool VerifyEcdsa(X509Certificate2 certificate, byte[] data, byte[] signature, HashAlgorithmName hash)
    {
        using var ecdsa = certificate.GetECDsaPublicKey();
        // TLS 1.3 的 ECDSA 签名是 ASN.1 DER(RFC 8446 §4.4.3 的 Ecdsa-Sig-Value),
        // 而 .NET 的 VerifyData 默认按 IEEE P1363(r‖s 定长拼接)解 —— 不显式指定格式
        // 就永远验不过,而错误只有一句「签名校验失败」。SSH 那边恰好相反(签名就是 r‖s),
        // 两处不能照抄。
        return ecdsa is not null
            && ecdsa.VerifyData(data, signature, hash, DSASignatureFormat.Rfc3279DerSequence);
    }

    /// <summary>.NET 没有 Ed25519,借 BouncyCastle 的验签器(项目本来就引了它)。</summary>
    private static bool VerifyEd25519(X509Certificate2 certificate, byte[] data, byte[] signature)
    {
        var spki = certificate.PublicKey.ExportSubjectPublicKeyInfo();
        if (PublicKeyFactory.CreateKey(spki) is not Ed25519PublicKeyParameters key)
            return false;

        var signer = new Ed25519Signer();
        signer.Init(false, key);
        signer.BlockUpdate(data, 0, data.Length);
        return signer.VerifySignature(signature);
    }

    /// <summary>按 SAN(退回到 CN)比对主机名,支持一级通配。与 TLS 流那条路径同义。</summary>
    private static bool NameMatches(X509Certificate2 certificate, string host)
    {
        foreach (var extension in certificate.Extensions)
        {
            if (extension is not X509SubjectAlternativeNameExtension san)
                continue;

            foreach (var name in san.EnumerateDnsNames())
            {
                if (Matches(name, host))
                    return true;
            }
        }

        var common = certificate.GetNameInfo(X509NameType.DnsName, false);
        return common.Length > 0 && Matches(common, host);
    }

    private static bool Matches(string pattern, string host)
    {
        if (pattern.Equals(host, StringComparison.OrdinalIgnoreCase))
            return true;

        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = pattern[1..];
            return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && host.IndexOf('.') == host.Length - suffix.Length;
        }

        return false;
    }

    // ---- 小工具 ----

    private void RequireServerHello()
    {
        if (!_serverHelloSeen)
            throw new QuicException("TLS 1.3:在 ServerHello 之前收到了加密握手消息");
    }

    private byte[] TranscriptHash() => Sha256Of(_transcript);

    private static byte[] Sha256Of(MemoryStream stream)
    {
        var buffer = stream.GetBuffer();
        return SHA256.HashData(buffer.AsSpan(0, (int)stream.Length));
    }

    private static byte[] WrapHandshake(byte type, ReadOnlySpan<byte> body)
    {
        var message = new byte[4 + body.Length];
        message[0] = type;
        message[1] = (byte)(body.Length >> 16);
        message[2] = (byte)(body.Length >> 8);
        message[3] = (byte)body.Length;
        body.CopyTo(message.AsSpan(4));
        return message;
    }

    private static void AddExtension(QuicWriter writer, ushort type, ReadOnlySpan<byte> data)
    {
        writer.WriteUInt16(type);
        writer.WriteUInt16((ushort)data.Length);
        writer.WriteBytes(data);
    }

    private static byte[] RandomBytes(int count) => RandomNumberGenerator.GetBytes(count);
}
