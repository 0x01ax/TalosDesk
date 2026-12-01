using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using TalosDesk.Quic;

namespace TalosDesk.Tunnel;

/// <summary>
/// 一套 ClientHello 的「长相」。REALITY 的客户端必须伪装成一个真实浏览器:
/// 服务端本身不校验长相,但中间的 DPI 会 —— 长得像 rustls/openssl 的 ClientHello
/// 在审查网络里是第一个被挑出来的。
///
/// 【这里做到哪一步】扩展集合、顺序、曲线/套件/签名算法顺序都按对应浏览器来;
/// uTLS 那种「连每个字节的随机分布都对齐」不追求 —— 那需要把每个版本的模板
/// 硬编进来,收益只在极端的指纹比对场景。
///
/// 【套件只报 1301/1302】我们只实现了这两个 AES-GCM 套件。报了 1303(ChaCha20)
/// 却不会算,服务端一旦选中就是「握手成功一半、什么都解不开」。
///
/// 【不报 compress_certificate】浏览器都会报,但真报了就等于同意服务端压缩证书 ——
/// 压缩后的 Certificate 消息我们解不开。少一个扩展只轻微影响长相,换来的是不会
/// 因为对方「很配合」而握手失败。
/// </summary>
internal sealed class Tls13Fingerprint
{
    public required string Name { get; init; }

    /// <summary>GREASE:在套件/曲线/扩展里插入一个随机保留值,是 Chrome 系的特征。</summary>
    public bool Grease { get; init; }

    public bool SessionTicket { get; init; } = true;

    public bool StatusRequest { get; init; } = true;

    public bool SignedCertificateTimestamp { get; init; }

    /// <summary>ALPS(application_settings):Chromium 独有。</summary>
    public bool ApplicationSettings { get; init; }

    public ushort[] Curves { get; init; } = Array.Empty<ushort>();

    public ushort[] SignatureAlgorithms { get; init; } = Array.Empty<ushort>();

    private static readonly ushort[] ChromeCurves = { RealityClientHello.GroupX25519MlKem768, 0x001D, 0x0017, 0x0018 };

    private static readonly ushort[] FirefoxCurves = { RealityClientHello.GroupX25519MlKem768, 0x001D, 0x0017, 0x0018, 0x0019 };

    /// <summary>
    /// Chrome 的签名算法列表。必须包含 ed25519(0x0807):REALITY 服务端用的是
    /// 临时 ed25519 证书,客户端不报这个算法,服务端就签不出 CertificateVerify。
    /// </summary>
    private static readonly ushort[] BrowserSignatures =
    {
        0x0403, 0x0804, 0x0401, 0x0503, 0x0805, 0x0501, 0x0806, 0x0601, 0x0807, 0x0808, 0x0809, 0x080a, 0x080b,
    };

    public static Tls13Fingerprint For(string name)
    {
        var value = (name ?? "").Trim().ToLowerInvariant();

        if (value.Contains("firefox", StringComparison.Ordinal))
        {
            return new Tls13Fingerprint
            {
                Name = "firefox",
                Grease = false,
                SignedCertificateTimestamp = true,
                Curves = FirefoxCurves,
                SignatureAlgorithms = BrowserSignatures,
            };
        }

        if (value.Contains("safari", StringComparison.Ordinal) || value.Contains("ios", StringComparison.Ordinal))
        {
            return new Tls13Fingerprint
            {
                Name = value.Contains("ios", StringComparison.Ordinal) ? "ios" : "safari",
                Grease = true,
                SignedCertificateTimestamp = true,
                Curves = ChromeCurves,
                SignatureAlgorithms = BrowserSignatures,
            };
        }

        // chrome / edge / 360 / qq / random / 空:都是 Chromium 的形状。
        return new Tls13Fingerprint
        {
            Name = value.Length == 0 ? "chrome" : value,
            Grease = true,
            SignedCertificateTimestamp = true,
            ApplicationSettings = true,
            Curves = ChromeCurves,
            SignatureAlgorithms = BrowserSignatures,
        };
    }
}

/// <summary>
/// 客户端为这一次 REALITY 握手准备的全部密钥材料 + 已经封好认证信息的 ClientHello。
///
/// 【认证信息藏在哪】不在任何扩展里,而在 legacy_session_id 这 32 字节 ——
/// 这是 REALITY 最巧的一步:session id 在真实浏览器里是随机的 32 字节,
/// 服务端却把它当成「版本 + 时间戳 + shortId」的密文读:
///   [0..3]  客户端版本号(服务端拿它跟 MinClientVer/MaxClientVer 比)
///   [3]     保留 0
///   [4..8]  大端 unix 时间(服务端查 MaxTimeDiff)
///   [8..16] shortId(服务端比对允许列表)
///   [16..32] 零填充
/// 明文 32 字节只封前 16 字节,得到 16 字节密文 + 16 字节 GCM 标签,正好填满 32 字节。
///
/// 【密钥从哪来】X25519(客户端临时私钥, 服务端公钥) → HKDF-SHA256(盐=ClientHello
/// random 的前 20 字节,info="REALITY") → 32 字节 AES 密钥。GCM 的 nonce 是 random
/// 的后 12 字节,附加数据(AAD)是**整条 ClientHello 握手消息**。
/// 于是任何一位被改(比如有人改 SNI 想劫持),解密就失败 —— 认证与防篡改一步到位。
/// </summary>
internal sealed class RealityHello : IDisposable
{
    private readonly X25519PrivateKeyParameters _standalone;
    private readonly X25519PrivateKeyParameters _hybrid;
    private readonly MLKemPrivateKeyParameters _mlkem;

    internal RealityHello(
        byte[] raw,
        byte[] random,
        byte[] authKey,
        byte[] standalonePublic,
        X25519PrivateKeyParameters standalone,
        X25519PrivateKeyParameters hybrid,
        MLKemPrivateKeyParameters mlkem)
    {
        Raw = raw;
        Random = random;
        AuthKey = authKey;
        StandalonePublicKey = standalonePublic;
        _standalone = standalone;
        _hybrid = hybrid;
        _mlkem = mlkem;
    }

    /// <summary>完整的 ClientHello 握手消息(含 4 字节头),线上要装的记录载荷就是它。</summary>
    public byte[] Raw { get; }

    /// <summary>32 字节 client random。REALITY 密钥派生要用它的前后两段。</summary>
    public byte[] Random { get; }

    /// <summary>REALITY 的认证密钥,服务端会用同一个值给它的临时证书算 HMAC。</summary>
    public byte[] AuthKey { get; }

    /// <summary>
    /// 独立 X25519 密钥份额的公钥(AuthKey 就是用它算的)。服务端会从 ClientHello 里
    /// 取同一段,所以这里留出来既能被测试交叉验算,也能在排障时打日志。
    /// </summary>
    public byte[] StandalonePublicKey { get; }

    /// <summary>
    /// 与 ServerHello 里服务端密钥份额算出 TLS 共享密钥。
    /// 混合组(X25519MLKEM768)的共享密钥是「ML-KEM 32 字节 ‖ X25519 32 字节」,
    /// 顺序不能反过来 —— 服务端代码就是这样拼的。
    /// </summary>
    public byte[] Agreement(ushort group, ReadOnlySpan<byte> serverShare)
    {
        if (group == RealityClientHello.GroupX25519)
            return Agreement(_standalone, serverShare);

        if (group == RealityClientHello.GroupX25519MlKem768)
        {
            if (serverShare.Length != RealityClientHello.MlKemCiphertextSize + 32)
                throw new TunnelException($"REALITY:混合组密钥份额长度异常({serverShare.Length})");

            var mlKemSecret = new byte[RealityClientHello.MlKemSecretSize];
            var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
            decapsulator.Init(_mlkem);
            decapsulator.Decapsulate(serverShare[..RealityClientHello.MlKemCiphertextSize], mlKemSecret);

            var x25519Secret = Agreement(_hybrid, serverShare[RealityClientHello.MlKemCiphertextSize..]);

            var shared = new byte[mlKemSecret.Length + x25519Secret.Length];
            mlKemSecret.CopyTo(shared, 0);
            x25519Secret.CopyTo(shared, mlKemSecret.Length);
            return shared;
        }

        throw new TunnelException($"REALITY:服务端选了没提供过的密钥组 0x{group:X4}");
    }

    private static byte[] Agreement(X25519PrivateKeyParameters key, ReadOnlySpan<byte> peer)
    {
        if (peer.Length != 32)
            throw new TunnelException($"REALITY:服务端 x25519 公钥长度异常({peer.Length})");

        var shared = new byte[32];
        var agreement = new X25519Agreement();
        agreement.Init(key);
        agreement.CalculateAgreement(new X25519PublicKeyParameters(peer.ToArray(), 0), shared, 0);
        return shared;
    }

    /// <summary>BC 的密钥对象不持有非托管资源,这里只为让 using 写法成立。</summary>
    public void Dispose()
    {
    }
}

/// <summary>
/// 按指纹拼 ClientHello,并把 REALITY 的认证信息封进 session id。
/// </summary>
internal static class RealityClientHello
{
    public const ushort GroupX25519 = 0x001D;

    /// <summary>X25519MLKEM768(RFC 中间稿的混合组,Chrome 现在排第一)。</summary>
    public const ushort GroupX25519MlKem768 = 0x11EC;

    public const int MlKemEncapsulationKeySize = 1184;

    public const int MlKemCiphertextSize = 1088;

    public const int MlKemSecretSize = 32;

    /// <summary>
    /// 伪装成哪个版本的 Xray 客户端。REALITY 服务端只在配置了 MinClientVer /
    /// MaxClientVer 时才比较它,机场一般不开;但写 0.0.0 在某些服务端上会被直接拒。
    /// </summary>
    private static readonly byte[] ClientVersion = { 26, 1, 13 };

    private static readonly ushort[] GreaseValues =
    {
        0x0a0a, 0x1a1a, 0x2a2a, 0x3a3a, 0x4a4a, 0x5a5a, 0x6a6a, 0x7a7a,
        0x8a8a, 0x9a9a, 0xaaaa, 0xbaba, 0xcaca, 0xdada, 0xeaea, 0xfafa,
    };

    private const ushort ExtServerName = 0x0000;
    private const ushort ExtStatusRequest = 0x0005;
    private const ushort ExtSupportedGroups = 0x000A;
    private const ushort ExtEcPointFormats = 0x000B;
    private const ushort ExtSignatureAlgorithms = 0x000D;
    private const ushort ExtAlpn = 0x0010;
    private const ushort ExtSignedCertificateTimestamp = 0x0012;
    private const ushort ExtExtendedMasterSecret = 0x0017;
    private const ushort ExtSessionTicket = 0x0023;
    private const ushort ExtSupportedVersions = 0x002B;
    private const ushort ExtPskKeyExchangeModes = 0x002D;
    private const ushort ExtKeyShare = 0x0033;
    private const ushort ExtApplicationSettings = 0x4469;
    private const ushort ExtRenegotiationInfo = 0xFF01;

    /// <summary>session id 在握手消息里的偏移:4(头)+2(legacy_version)+32(random)+1(长度)。</summary>
    private const int SessionIdOffset = 39;

    public static RealityHello Build(TunnelNode node, ReadOnlySpan<byte> serverPublicKey, ReadOnlySpan<byte> shortId)
    {
        if (serverPublicKey.Length != 32)
            throw new TunnelException($"REALITY 的服务端公钥必须是 32 字节,收到 {serverPublicKey.Length}");
        if (shortId.Length > 8)
            throw new TunnelException($"REALITY 的 shortId 最多 8 字节,收到 {shortId.Length}");

        var fingerprint = Tls13Fingerprint.For(node.ClientFingerprint);
        var random = RandomNumberGenerator.GetBytes(32);
        var grease = fingerprint.Grease ? GreaseValues[RandomNumberGenerator.GetInt32(GreaseValues.Length)] : (ushort)0;

        var standalonePair = NewX25519();
        var hybridPair = NewX25519();
        var (mlKemKey, mlKem) = NewMlKem();

        var sessionId = BuildSessionId(shortId);

        var body = new QuicWriter(2048);
        body.WriteUInt16(0x0303);           // legacy_version:1.3 历史遗留,永远是 1.2
        body.WriteBytes(random);

        body.WriteByte(32);                 // legacy_session_id:REALITY 把它当认证载荷
        body.WriteBytes(sessionId);

        // ---- 套件 ----
        var suites = new List<ushort>(4);
        if (fingerprint.Grease)
            suites.Add(grease);
        suites.Add(0x1301);                 // TLS_AES_128_GCM_SHA256
        suites.Add(0x1302);                 // TLS_AES_256_GCM_SHA384
        body.WriteUInt16((ushort)(suites.Count * 2));
        foreach (var suite in suites)
            body.WriteUInt16(suite);

        body.WriteByte(1);                  // 压缩方法:只有 null
        body.WriteByte(0);

        // ---- 扩展 ----
        var extensions = new QuicWriter(1024);

        void Add(ushort type, ReadOnlySpan<byte> data)
        {
            extensions.WriteUInt16(type);
            extensions.WriteUInt16((ushort)data.Length);
            extensions.WriteBytes(data);
        }

        if (fingerprint.Grease)
            extensions.WriteUInt16(grease); // GREASE 扩展:先写空扩展(后面补齐)

        // GREASE 空扩展要写「类型 + 长度 0」。上面只写了类型,这里补长度。
        if (fingerprint.Grease)
            extensions.WriteUInt16(0);

        if (node.Sni.Length > 0)
            Add(ExtServerName, ServerNameExtension(node.Sni));

        Add(ExtExtendedMasterSecret, ReadOnlySpan<byte>.Empty);

        Span<byte> renegotiation = stackalloc byte[1];
        renegotiation[0] = 0;
        Add(ExtRenegotiationInfo, renegotiation);

        Add(ExtSupportedGroups, SupportedGroups(fingerprint.Curves, grease));

        Span<byte> pointFormats = stackalloc byte[2];
        pointFormats[0] = 1;                // 列表长度
        pointFormats[1] = 0;                // uncompressed
        Add(ExtEcPointFormats, pointFormats);

        if (fingerprint.SessionTicket)
            Add(ExtSessionTicket, ReadOnlySpan<byte>.Empty);

        var alpn = AlpnOf(node);
        Add(ExtAlpn, AlpnExtension(alpn));

        if (fingerprint.StatusRequest)
            Add(ExtStatusRequest, StatusRequestExtension());

        Add(ExtSignatureAlgorithms, SignatureAlgorithms(fingerprint.SignatureAlgorithms));

        if (fingerprint.SignedCertificateTimestamp)
            Add(ExtSignedCertificateTimestamp, ReadOnlySpan<byte>.Empty);

        Add(ExtKeyShare, KeyShare(mlKemKey, EllipticPublic(hybridPair), EllipticPublic(standalonePair)));

        Span<byte> pskModes = stackalloc byte[2];
        pskModes[0] = 1;                    // 列表长度
        pskModes[1] = 1;                    // psk_dhe_ke
        Add(ExtPskKeyExchangeModes, pskModes);

        Span<byte> versions = stackalloc byte[3];
        versions[0] = 2;                    // 列表字节长度
        versions[1] = 0x03;
        versions[2] = 0x04;                 // TLS 1.3
        Add(ExtSupportedVersions, versions);

        if (fingerprint.ApplicationSettings)
            Add(ExtApplicationSettings, ApplicationSettingsExtension(alpn));

        // GREASE 只写一次,而且放在最前面(见上)。这里再写一个同类型的空扩展会变成
        // 「同一个扩展出现两次」—— TLS 1.3 明令禁止,真站点会直接回 illegal_parameter
        // 或 decode_error,而 REALITY 服务端连认证那一步都走不到。

        body.WriteUInt16((ushort)extensions.Length);
        body.WriteBytes(extensions.Span);

        var message = WrapHandshake(body.Span);

        // ---- REALITY 认证:用服务端公钥算 AuthKey,再把它自己封进 session id ----
        var standalonePublic = EllipticPublic(standalonePair);
        var shared = SharedSecret(standalonePair, serverPublicKey);
        var authKey = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            shared,
            32,
            random.AsSpan(0, 20).ToArray(),
            Encoding.ASCII.GetBytes("REALITY"));

        SealSessionId(message, sessionId, random, authKey);

        return new RealityHello(message, random, authKey, standalonePublic, standalonePair.Private, hybridPair.Private, mlKem);
    }

    /// <summary>shortId 是十六进制串;不足 8 字节右补零(服务端也是这样对齐的)。</summary>
    public static byte[] ParseShortId(string text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0)
            return new byte[8];

        if (value.Length % 2 != 0 || value.Length > 16)
            throw new TunnelException($"REALITY 的 shortId 必须是偶数位十六进制(最多 16 位),收到 \"{value}\"");

        try
        {
            var bytes = Convert.FromHexString(value);
            var padded = new byte[8];
            bytes.CopyTo(padded, 0);
            return padded;
        }
        catch (FormatException)
        {
            throw new TunnelException($"REALITY 的 shortId 不是十六进制:\"{value}\"");
        }
    }

    /// <summary>pbk 在订阅里是 base64(标准或 url-safe 都有)。</summary>
    public static byte[] ParsePublicKey(string text)
    {
        var value = (text ?? "").Trim().Replace('-', '+').Replace('_', '/');
        if (value.Length == 0)
            throw new TunnelException("REALITY 缺少公钥(pbk)");

        var padding = value.Length % 4;
        if (padding != 0)
            value += new string('=', 4 - padding);

        try
        {
            var key = Convert.FromBase64String(value);
            if (key.Length != 32)
                throw new TunnelException($"REALITY 的公钥解开是 {key.Length} 字节,应该是 32");
            return key;
        }
        catch (FormatException)
        {
            throw new TunnelException("REALITY 的公钥(pbk)不是合法的 base64");
        }
    }

    private static byte[] BuildSessionId(ReadOnlySpan<byte> shortId)
    {
        var sessionId = new byte[32];
        ClientVersion.CopyTo(sessionId, 0);
        sessionId[3] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(sessionId.AsSpan(4), (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        shortId.CopyTo(sessionId.AsSpan(8));
        return sessionId;
    }

    /// <summary>
    /// 把 session id 的明文前 16 字节封成「密文 + 标签」,填满这 32 字节。
    ///
    /// 【AAD 是「session id 全零」的那条 ClientHello】不是明文版,也不是线上的密文版:
    /// xray 客户端在封之前把 Raw 的 session id 位置清成 0,服务端在用 original 解密之前
    /// 也先把原缓冲区同一段清成 0。两边对齐的正是「零版」。写成明文版会直接 Open 失败,
    /// 表现为「握手正常、证书是真实站点」—— 极难看出是这一位的问题。
    /// </summary>
    private static void SealSessionId(byte[] message, byte[] sessionId, byte[] random, byte[] authKey)
    {
        message.AsSpan(SessionIdOffset, 32).Clear();

        var sealedBytes = new byte[32];
        using (var gcm = new AesGcm(authKey, 16))
        {
            gcm.Encrypt(
                random.AsSpan(20, 12),
                sessionId.AsSpan(0, 16),
                sealedBytes.AsSpan(0, 16),
                sealedBytes.AsSpan(16),
                message);
        }

        Buffer.BlockCopy(sealedBytes, 0, message, SessionIdOffset, sealedBytes.Length);
    }

    private static X25519KeyPairParameters NewX25519()
    {
        var generator = new X25519KeyPairGenerator();
        generator.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        return new X25519KeyPairParameters(
            (X25519PrivateKeyParameters)pair.Private,
            (X25519PublicKeyParameters)pair.Public);
    }

    private static byte[] EllipticPublic(X25519KeyPairParameters pair) => pair.Public.GetEncoded();

    private static byte[] SharedSecret(X25519KeyPairParameters pair, ReadOnlySpan<byte> peer)
    {
        var shared = new byte[32];
        var agreement = new X25519Agreement();
        agreement.Init(pair.Private);
        agreement.CalculateAgreement(new X25519PublicKeyParameters(peer.ToArray(), 0), shared, 0);
        return shared;
    }

    /// <summary>
    /// ML-KEM-768 只是为了「让新版 REALITY 服务端认得出这是现代客户端」:
    /// 它要求 key_share 里必须有 X25519MLKEM768,即使实际认证密钥用的是后面的 X25519。
    /// 伪装站点若真选了混合组,我们也得能解——所以密钥是真的,不是占位。
    ///
    /// 【为什么用 BouncyCastle 的 ML-KEM,不用 .NET 自带的】.NET 10 的 MLKem 绑定系统 CNG,
    /// Windows 10 / Server 2022 上直接 PlatformNotSupportedException。早先这里退化成
    /// 「塞一段随机字节当公钥」:长度对得上,服务端却在 FIPS 203 的模数检查上判它不合法,
    /// 于是 Go 写的 REALITY 服务端回 illegal_parameter;而 BoringSSL 的伪装站点根本不支持
    /// 这个混合组、直接忽略它、照样回 ServerHello —— 两端表现相反,极易把方向带偏。
    /// BC 是纯托管实现,哪台机器都跑得一样。
    /// </summary>
    private static (byte[] EncapsulationKey, MLKemPrivateKeyParameters Key) NewMlKem()
    {
        var generator = new MLKemKeyPairGenerator();
        generator.Init(new MLKemKeyGenerationParameters(new SecureRandom(), MLKemParameters.ml_kem_768));

        var pair = generator.GenerateKeyPair();
        var publicKey = (MLKemPublicKeyParameters)pair.Public;
        return (publicKey.GetEncoded(), (MLKemPrivateKeyParameters)pair.Private);
    }

    private sealed record X25519KeyPairParameters(X25519PrivateKeyParameters Private, X25519PublicKeyParameters Public);

    private static byte[] ServerNameExtension(string sni)
    {
        var name = Encoding.ASCII.GetBytes(sni);
        var writer = new QuicWriter(64);
        writer.WriteUInt16((ushort)(1 + 2 + name.Length));
        writer.WriteByte(0);                // host_name
        writer.WriteUInt16((ushort)name.Length);
        writer.WriteBytes(name);
        return writer.ToArray();
    }

    private static byte[] SupportedGroups(ushort[] curves, ushort grease)
    {
        var groups = new List<ushort>(curves.Length + 1);
        if (grease != 0)
            groups.Add(grease);
        groups.AddRange(curves);

        var writer = new QuicWriter(32);
        writer.WriteUInt16((ushort)(groups.Count * 2));
        foreach (var group in groups)
            writer.WriteUInt16(group);
        return writer.ToArray();
    }

    private static byte[] SignatureAlgorithms(ushort[] schemes)
    {
        var writer = new QuicWriter(32);
        writer.WriteUInt16((ushort)(schemes.Length * 2));
        foreach (var scheme in schemes)
            writer.WriteUInt16(scheme);
        return writer.ToArray();
    }

    private static byte[] KeyShare(byte[] mlKemEncapsulationKey, byte[] hybridPublic, byte[] standalonePublic)
    {
        var hybrid = new byte[mlKemEncapsulationKey.Length + hybridPublic.Length];
        mlKemEncapsulationKey.CopyTo(hybrid, 0);
        hybridPublic.CopyTo(hybrid, mlKemEncapsulationKey.Length);

        var shares = new QuicWriter(64 + hybrid.Length + standalonePublic.Length);
        shares.WriteUInt16(GroupX25519MlKem768);
        shares.WriteUInt16((ushort)hybrid.Length);
        shares.WriteBytes(hybrid);
        shares.WriteUInt16(GroupX25519);
        shares.WriteUInt16((ushort)standalonePublic.Length);
        shares.WriteBytes(standalonePublic);

        var writer = new QuicWriter(shares.Length + 2);
        writer.WriteUInt16((ushort)shares.Length);
        writer.WriteBytes(shares.Span);
        return writer.ToArray();
    }

    private static byte[] AlpnExtension(string[] protocols)
    {
        var list = new QuicWriter(64);
        foreach (var protocol in protocols)
        {
            var bytes = Encoding.ASCII.GetBytes(protocol);
            list.WriteByte((byte)bytes.Length);
            list.WriteBytes(bytes);
        }

        var writer = new QuicWriter(list.Length + 2);
        writer.WriteUInt16((ushort)list.Length);
        writer.WriteBytes(list.Span);
        return writer.ToArray();
    }

    /// <summary>status_request:我们要 OCSP 装订,但别指望真去验 —— 只为了让长相正确。</summary>
    private static byte[] StatusRequestExtension()
    {
        var writer = new QuicWriter(8);
        writer.WriteByte(1);                // ocsp
        writer.WriteUInt16(0);              // responder_id_list 长度
        writer.WriteUInt16(0);              // request_extensions 长度
        return writer.ToArray();
    }

    /// <summary>ALPS:每个 ALPN 带一段空的设置载荷(Chromium 就是这么发的)。</summary>
    private static byte[] ApplicationSettingsExtension(string[] protocols)
    {
        var list = new QuicWriter(64);
        foreach (var protocol in protocols)
        {
            var bytes = Encoding.ASCII.GetBytes(protocol);
            list.WriteByte((byte)bytes.Length);
            list.WriteBytes(bytes);
            list.WriteUInt16(0);
        }

        var writer = new QuicWriter(list.Length + 2);
        writer.WriteUInt16((ushort)list.Length);
        writer.WriteBytes(list.Span);
        return writer.ToArray();
    }

    internal static string[] AlpnOf(TunnelNode node)
    {
        if (string.IsNullOrWhiteSpace(node.Alpn))
            return new[] { "h2", "http/1.1" };

        return node.Alpn
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static byte[] WrapHandshake(ReadOnlySpan<byte> body)
    {
        var message = new byte[4 + body.Length];
        message[0] = 1;                     // ClientHello
        message[1] = (byte)(body.Length >> 16);
        message[2] = (byte)(body.Length >> 8);
        message[3] = (byte)body.Length;
        body.CopyTo(message.AsSpan(4));
        return message;
    }
}
