using System.IO;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.OpenSsl;

namespace TalosDesk.Ssh;

/// <summary>
/// 用户私钥。支持两种文件形态:
///
/// 1. OpenSSH 新格式(ssh-keygen 默认的 -----BEGIN OPENSSH PRIVATE KEY-----),
///    内嵌公钥,所以不用从私钥反推;无密码和带密码的都认 ——
///    带密码的走 bcrypt_pbkdf + aes256-ctr/cbc(见 BCryptPbkdf)。
/// 2. PEM:PKCS#1 RSA、SEC1 EC、PKCS#8(含带密码的 ENCRYPTED PRIVATE KEY,
///    这两种 .NET 自己就能解)。
/// </summary>
public sealed class SshPrivateKey : ISshSigningKey
{
    private RSA? _rsa;
    private ECDsa? _ecdsa;
    private byte[]? _ed25519Seed;
    private int _ecFieldSize;
    private HashAlgorithmName _ecHash;

    /// <summary>认证请求里要报的算法名:ssh-ed25519 / rsa-sha2-256 / ecdsa-sha2-nistp256。</summary>
    public string Algorithm { get; private set; } = "";

    /// <summary>给人看的一句话,写日志用。</summary>
    public string Summary { get; private set; } = "";

    public string Comment { get; private set; } = "";

    /// <summary>SSH 线格式的公钥 blob,认证请求里要原样带上。</summary>
    public byte[] PublicBlob { get; private set; } = Array.Empty<byte>();

    public static SshPrivateKey Load(string path, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new SshException("没有指定私钥文件");

        if (!File.Exists(path))
            throw new SshException($"找不到私钥文件: {path}");

        var text = File.ReadAllText(path);
        return text.Contains("BEGIN OPENSSH PRIVATE KEY", StringComparison.Ordinal)
            ? FromOpenSsh(text, passphrase)
            : FromPem(text, passphrase);
    }

    // ---- OpenSSH 容器 ----

    private static SshPrivateKey FromOpenSsh(string text, string passphrase)
    {
        var blob = Convert.FromBase64String(ExtractBody(text, "OPENSSH PRIVATE KEY"));

        // 开头这个魔数是裸的 15 字节,不带 uint32 长度前缀,所以不能当 SSH 字符串读。
        ReadOnlySpan<byte> magic = "openssh-key-v1\0"u8;
        if (blob.Length < magic.Length || !blob.AsSpan(0, magic.Length).SequenceEqual(magic))
            throw new SshException("不是 openssh-key-v1 格式的私钥");

        var reader = new SshReader(blob, magic.Length);

        var cipher = reader.Text();
        var kdf = reader.Text();
        var kdfOptions = reader.String();
        var count = reader.UInt32();
        if (count != 1)
            throw new SshException($"这个文件里装了 {count} 个密钥,只支持单密钥文件");

        var publicBlob = reader.String();
        var privatePart = reader.String();

        if (cipher != "none")
        {
            if (string.IsNullOrEmpty(passphrase))
                throw new SshException("这个私钥带密码保护,请填私钥密码");
            privatePart = DecryptOpenSsh(privatePart, cipher, kdf, kdfOptions, passphrase);
        }

        var priv = new SshReader(privatePart);
        var check1 = priv.UInt32();
        var check2 = priv.UInt32();
        if (check1 != check2)
            throw new SshException(cipher == "none"
                ? "私钥校验值不一致,文件可能被改坏了"
                : "私钥密码不对(校验值不一致)");

        var type = priv.Text();
        var key = new SshPrivateKey { PublicBlob = publicBlob };

        switch (type)
        {
            case "ssh-ed25519":
            {
                priv.String();                   // 公钥(32 字节)
                var seed = priv.String();        // 私钥 64 字节 = seed || 公钥
                key._ed25519Seed = seed[..32];
                key.Algorithm = "ssh-ed25519";
                key.Summary = "ED25519";
                break;
            }

            case "ssh-rsa":
            {
                var n = priv.Mpint();
                var e = priv.Mpint();
                var d = priv.Mpint();
                priv.Mpint();                    // iqmp
                var p = priv.Mpint();
                var q = priv.Mpint();

                var rsa = RSA.Create();
                var modulus = SshWriter.UnsignedBytes(n);

                // CNG 对 RSAParameters 的长度是死要求:D 必须正好等于模长,
                // P/Q/DP/DQ/InverseQ 必须正好是模长的一半(向上取整)。
                // 这些都是随机大数,最高字节恰好是 0 的概率约 1/256 ——
                // 不补零,上百把 RSA 私钥里就有几把随机加载失败(报
                // "The specified RSA parameters are not valid")。
                var halfLength = (modulus.Length + 1) / 2;
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = modulus,
                    Exponent = SshWriter.UnsignedBytes(e),
                    D = PadRsa(d, modulus.Length),
                    P = PadRsa(p, halfLength),
                    Q = PadRsa(q, halfLength),
                    DP = PadRsa(d % (p - 1), halfLength),
                    DQ = PadRsa(d % (q - 1), halfLength),
                    InverseQ = PadRsa(ModInverse(q, p), halfLength),
                });

                key._rsa = rsa;
                key.Algorithm = "rsa-sha2-256";
                key.Summary = $"RSA {rsa.KeySize}";
                break;
            }

            case "ecdsa-sha2-nistp256":
            case "ecdsa-sha2-nistp384":
            case "ecdsa-sha2-nistp521":
            {
                var curve = priv.Text();
                var point = priv.String();
                var d = priv.Mpint();

                var (ec, fieldSize, hash) = ImportEc(curve, point);
                var parameters = ec.ExportParameters(false);

                // 同一个坑:CNG 要求私钥标量正好是域长,少一个字节就当参数非法。
                parameters.D = LeftPad(SshWriter.UnsignedBytes(d), fieldSize);

                var withKey = ECDsa.Create();
                withKey.ImportParameters(parameters);

                key._ecdsa = withKey;
                key._ecFieldSize = fieldSize;
                key._ecHash = hash;
                key.Algorithm = type;
                key.Summary = $"ECDSA {curve}";
                break;
            }

            default:
                throw new SshException($"不支持的私钥类型: {type}(支持 ed25519 / rsa / ecdsa)");
        }

        key.Comment = priv.Remaining > 0 ? priv.Text() : "";
        return key;
    }

    /// <summary>
    /// 解 OpenSSH 新格式的加密私钥段:bcrypt_pbkdf 从口令+盐推出 48 字节
    /// (前 32 是 aes256 密钥,后 16 是 IV),再按容器里写的 cipher 解密。
    /// ssh-keygen 默认 aes256-ctr;老一点的密钥可能是 aes256-cbc。
    /// </summary>
    private static byte[] DecryptOpenSsh(byte[] encrypted, string cipher, string kdf, byte[] kdfOptions, string passphrase)
    {
        if (kdf != "bcrypt")
            throw new SshException($"不支持的私钥 KDF: {kdf}(只支持 bcrypt)");

        var options = new SshReader(kdfOptions);
        var salt = options.String();
        var rounds = (int)options.UInt32();
        if (rounds < 1)
            throw new SshException("私钥的 bcrypt 轮数不合法");

        var material = BCryptPbkdf.Derive(Encoding.UTF8.GetBytes(passphrase), salt, 48, rounds);
        var keyBytes = material[..32];
        var iv = material[32..48];

        using var aes = Aes.Create();
        aes.Key = keyBytes;
        aes.IV = iv;
        aes.Padding = PaddingMode.None;   // 私钥段自带 1..8 的序号填充,不用密码层补位

        switch (cipher)
        {
            case "aes256-ctr":
                aes.Mode = CipherMode.ECB;
                return CtrCrypt(aes, encrypted);
            case "aes256-cbc":
                if (encrypted.Length % 16 != 0)
                    throw new SshException("aes256-cbc 私钥段长度不是 16 的倍数");
                aes.Mode = CipherMode.CBC;
                return aes.CreateDecryptor().TransformFinalBlock(encrypted, 0, encrypted.Length);
            default:
                throw new SshException($"不支持的私钥加密算法: {cipher}(支持 aes256-ctr / aes256-cbc)");
        }

        // CTR 是流模式:拿 ECB 加密「IV 计数器」当密钥流,逐块异或。
        static byte[] CtrCrypt(Aes aes, byte[] data)
        {
            var counter = (byte[])aes.IV.Clone();
            var stream = new byte[data.Length];
            var block = new byte[16];
            using var encryptor = aes.CreateEncryptor();
            for (var offset = 0; offset < data.Length; offset += 16)
            {
                encryptor.TransformBlock(counter, 0, 16, block, 0);
                var take = Math.Min(16, data.Length - offset);
                for (var i = 0; i < take; i++)
                    stream[offset + i] = (byte)(data[offset + i] ^ block[i]);
                for (var i = 15; i >= 0 && ++counter[i] == 0; i--)
                {
                }
            }
            return stream;
        }
    }

    // ---- PEM ----

    private static SshPrivateKey FromPem(string text, string passphrase)
    {
        var key = new SshPrivateKey();
        var secret = string.IsNullOrEmpty(passphrase) ? null : passphrase;

        if (text.Contains("BEGIN ENCRYPTED PRIVATE KEY", StringComparison.Ordinal))
        {
            if (secret is null)
                throw new SshException("这个私钥带密码,请填私钥密码");

            key._rsa = TryImport(() => { var rsa = RSA.Create(); rsa.ImportFromEncryptedPem(text, secret); return rsa; });
            if (key._rsa is not null)
            {
                key.Algorithm = "rsa-sha2-256";
                key.Summary = $"RSA {key._rsa.KeySize}";
                key.PublicBlob = BuildRsaBlob(key._rsa);
                return key;
            }

            key._ecdsa = TryImport(() => { var ec = ECDsa.Create(); ec.ImportFromEncryptedPem(text, secret); return ec; });
            if (key._ecdsa is not null)
                return key.FromEc(ecIsPrimary: true);
        }

        // 老的加密 PEM(-----BEGIN RSA PRIVATE KEY----- 带 Proc-Type: 4,ENCRYPTED),
        // .NET 的 ImportFromEncryptedPem 只认 PKCS#8 的 ENCRYPTED PRIVATE KEY,
        // 这种得靠 BouncyCastle 按 DEK-Info 头自己解。
        var legacy = TryLegacyPem(text, secret);
        if (legacy is not null)
            return legacy;

        // 明文 PEM:PKCS#1 RSA / SEC1 EC / PKCS#8(两种都试)
        key._rsa = TryImport(() => { var rsa = RSA.Create(); rsa.ImportFromPem(text); return rsa; });
        if (key._rsa is not null)
        {
            key.Algorithm = "rsa-sha2-256";
            key.Summary = $"RSA {key._rsa.KeySize}";
            key.PublicBlob = BuildRsaBlob(key._rsa);
            return key;
        }

        key._ecdsa = TryImport(() => { var ec = ECDsa.Create(); ec.ImportFromPem(text); return ec; });
        if (key._ecdsa is not null)
            return key.FromEc(ecIsPrimary: true);

        // Ed25519 的 PKCS#8:.NET 不认,交给 BouncyCastle。
        var der = TryDecodeBody(text, "PRIVATE KEY");
        if (der is not null)
        {
            try
            {
                var parameters = Org.BouncyCastle.Security.PrivateKeyFactory.CreateKey(der);
                if (parameters is Ed25519PrivateKeyParameters ed)
                {
                    key._ed25519Seed = ed.GetEncoded();
                    var pub = ed.GeneratePublicKey().GetEncoded();
                    key.PublicBlob = new SshWriter().String("ssh-ed25519").String(pub).ToArray();
                    key.Algorithm = "ssh-ed25519";
                    key.Summary = "ED25519";
                    return key;
                }
            }
            catch (Exception ex)
            {
                throw new SshException($"读不出这个私钥: {ex.Message}");
            }
        }

        throw new SshException("认不出这个私钥格式(支持 OpenSSH 新格式、PEM 的 RSA/EC/PKCS#8)");
    }

    /// <summary>老的加密 PEM:头里有 Proc-Type / DEK-Info,交给 BouncyCastle 解。</summary>
    private static SshPrivateKey? TryLegacyPem(string text, string? passphrase)
    {
        if (!text.Contains("Proc-Type:", StringComparison.Ordinal))
            return null;

        if (string.IsNullOrEmpty(passphrase))
            throw new SshException("这个私钥带密码,请填私钥密码");

        AsymmetricKeyParameter? parameters;
        try
        {
            using var reader = new PemReader(new StringReader(text), new FixedPassword(passphrase));
            parameters = reader.ReadObject() switch
            {
                AsymmetricCipherKeyPair pair => pair.Private,
                AsymmetricKeyParameter single => single,
                _ => null,
            };
        }
        catch (Exception ex)
        {
            throw new SshException($"这个私钥解不开(密码不对?): {ex.Message}", ex);
        }

        var key = new SshPrivateKey();
        switch (parameters)
        {
            case RsaPrivateCrtKeyParameters rsa:
            {
                var rsaKey = RSA.Create();
                rsaKey.ImportParameters(new RSAParameters
                {
                    Modulus = rsa.Modulus.ToByteArrayUnsigned(),
                    Exponent = rsa.PublicExponent.ToByteArrayUnsigned(),
                    D = rsa.Exponent.ToByteArrayUnsigned(),
                    P = rsa.P.ToByteArrayUnsigned(),
                    Q = rsa.Q.ToByteArrayUnsigned(),
                    DP = rsa.DP.ToByteArrayUnsigned(),
                    DQ = rsa.DQ.ToByteArrayUnsigned(),
                    InverseQ = rsa.QInv.ToByteArrayUnsigned(),
                });

                key._rsa = rsaKey;
                key.Algorithm = "rsa-sha2-256";
                key.Summary = $"RSA {rsaKey.KeySize}";
                key.PublicBlob = BuildRsaBlob(rsaKey);
                return key;
            }

            case ECPrivateKeyParameters ec:
            {
                // BC 只给私钥,公钥点自己按 G*d 算。
                var fieldSize = (ec.Parameters.Curve.FieldSize + 7) / 8;
                var q = ec.Parameters.G.Multiply(ec.D).Normalize();
                var point = new byte[1 + fieldSize * 2];
                point[0] = 0x04;
                LeftPad(q.AffineXCoord.GetEncoded(), fieldSize).CopyTo(point, 1);
                LeftPad(q.AffineYCoord.GetEncoded(), fieldSize).CopyTo(point, 1 + fieldSize);

                var curveName = fieldSize switch
                {
                    32 => "nistp256",
                    48 => "nistp384",
                    _ => "nistp521",
                };

                var (ecdsa, size, hash) = ImportEc(curveName, point);
                var explicitParams = ecdsa.ExportParameters(false);
                explicitParams.D = LeftPad(ec.D.ToByteArrayUnsigned(), fieldSize);

                key._ecdsa = ECDsa.Create(explicitParams);
                key._ecFieldSize = size;
                key._ecHash = hash;
                return key.FromEc(ecIsPrimary: true);
            }

            case Ed25519PrivateKeyParameters ed:
            {
                key._ed25519Seed = ed.GetEncoded();
                key.PublicBlob = new SshWriter()
                    .String("ssh-ed25519")
                    .String(ed.GeneratePublicKey().GetEncoded())
                    .ToArray();
                key.Algorithm = "ssh-ed25519";
                key.Summary = "ED25519";
                return key;
            }

            default:
                throw new SshException("这个加密 PEM 里的密钥类型不支持(只支持 RSA / ECDSA / ED25519)");
        }
    }

    private sealed class FixedPassword(string value) : IPasswordFinder
    {
        public char[] GetPassword() => value.ToCharArray();
    }

    private SshPrivateKey FromEc(bool ecIsPrimary)
    {
        _ = ecIsPrimary;
        if (_ecdsa is null)
            throw new SshException("EC 私钥导入后为空");

        var curve = _ecdsa.KeySize switch
        {
            256 => "nistp256",
            384 => "nistp384",
            521 => "nistp521",
            _ => throw new SshException($"不支持的 EC 曲线 {_ecdsa.KeySize} 位"),
        };

        (_ecFieldSize, _ecHash) = curve switch
        {
            "nistp256" => (32, HashAlgorithmName.SHA256),
            "nistp384" => (48, HashAlgorithmName.SHA384),
            _ => (66, HashAlgorithmName.SHA512),
        };

        var p = _ecdsa.ExportParameters(false);
        var point = new byte[1 + _ecFieldSize * 2];
        point[0] = 0x04;
        LeftPad(p.Q.X!, _ecFieldSize).CopyTo(point, 1);
        LeftPad(p.Q.Y!, _ecFieldSize).CopyTo(point, 1 + _ecFieldSize);

        PublicBlob = new SshWriter()
            .String($"ecdsa-sha2-{curve}")
            .String(curve)
            .String(point)
            .ToArray();

        Algorithm = $"ecdsa-sha2-{curve}";
        Summary = $"ECDSA {curve}";
        return this;
    }

    private static T? TryImport<T>(Func<T> factory) where T : class
    {
        try
        {
            return factory();
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // ---- 签名 ----

    public bool IsRsa => _rsa is not null;

    /// <summary>签 authentication 请求要签的那段字节,返回 SSH 线格式的 signature blob。</summary>
    public byte[] Sign(byte[] data) => SignWithAlgorithm(data, Algorithm);

    public byte[] SignWithAlgorithm(byte[] data, string algorithm)
    {
        if (_ed25519Seed is not null)
        {
            var signer = new Ed25519Signer();
            signer.Init(true, new Ed25519PrivateKeyParameters(_ed25519Seed, 0));
            signer.BlockUpdate(data, 0, data.Length);
            return new SshWriter().String("ssh-ed25519").String(signer.GenerateSignature()).ToArray();
        }

        if (_rsa is not null)
        {
            var (hash, wireName) = algorithm switch
            {
                "rsa-sha2-512" => (HashAlgorithmName.SHA512, "rsa-sha2-512"),
                "ssh-rsa" => (HashAlgorithmName.SHA1, "ssh-rsa"),
                _ => (HashAlgorithmName.SHA256, "rsa-sha2-256"),
            };
            var signature = _rsa.SignData(data, hash, RSASignaturePadding.Pkcs1);
            return new SshWriter().String(wireName).String(signature).ToArray();
        }

        if (_ecdsa is not null)
        {
            var raw = _ecdsa.SignData(data, _ecHash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var r = raw[.._ecFieldSize];
            var s = raw[_ecFieldSize..];

            var inner = new SshWriter()
                .Mpint(new System.Numerics.BigInteger(r, isUnsigned: true, isBigEndian: true))
                .Mpint(new System.Numerics.BigInteger(s, isUnsigned: true, isBigEndian: true))
                .ToArray();

            return new SshWriter().String(Algorithm).String(inner).ToArray();
        }

        throw new SshException("私钥没有可用的签名实现");
    }

    // ---- 工具 ----

    private static byte[] BuildRsaBlob(RSA rsa)
    {
        var p = rsa.ExportParameters(false);

        // 这两个是线格式的 mpint,不是裸字节:最高位为 1 时要补 0x00,
        // 否则服务端按有符号读成负数,公钥对不上 authorized_keys。
        return new SshWriter()
            .String("ssh-rsa")
            .Mpint(new System.Numerics.BigInteger(p.Exponent!, isUnsigned: true, isBigEndian: true))
            .Mpint(new System.Numerics.BigInteger(p.Modulus!, isUnsigned: true, isBigEndian: true))
            .ToArray();
    }

    private static (ECDsa Key, int FieldSize, HashAlgorithmName Hash) ImportEc(string curve, byte[] point)
    {
        var fieldSize = curve switch
        {
            "nistp256" => 32,
            "nistp384" => 48,
            "nistp521" => 66,
            _ => throw new SshException($"不支持的曲线: {curve}"),
        };

        if (point.Length != 1 + fieldSize * 2 || point[0] != 0x04)
            throw new SshException("EC 公钥点格式不对");

        var parameters = new ECParameters
        {
            Curve = curve switch
            {
                "nistp256" => ECCurve.NamedCurves.nistP256,
                "nistp384" => ECCurve.NamedCurves.nistP384,
                _ => ECCurve.NamedCurves.nistP521,
            },
            Q = new ECPoint
            {
                X = point[1..(1 + fieldSize)],
                Y = point[(1 + fieldSize)..],
            },
        };

        var hash = curve switch
        {
            "nistp256" => HashAlgorithmName.SHA256,
            "nistp384" => HashAlgorithmName.SHA384,
            _ => HashAlgorithmName.SHA512,
        };

        return (ECDsa.Create(parameters), fieldSize, hash);
    }

    private static byte[] LeftPad(byte[] value, int size)
    {
        if (value.Length == size)
            return value;

        var padded = new byte[size];
        Buffer.BlockCopy(value, 0, padded, size - value.Length, value.Length);
        return padded;
    }

    /// <summary>
    /// 大数转成 CNG 要的固定长度字节串:一个前导零都要补齐。
    /// CNG 只认「D 等于模长、其余 CRT 参数等于半数模长」，
    /// 少一个字节就整把钥匙被拒，而以最小长度输出时随机大数偶有短一字节的情况。
    /// </summary>
    internal static byte[] PadRsa(System.Numerics.BigInteger value, int size)
    {
        var raw = SshWriter.UnsignedBytes(value);
        return raw.Length >= size ? raw : LeftPad(raw, size);
    }

    /// <summary>RSA 的 CRT 参数缺 iqmp,这里按 q^-1 mod p 自己算。</summary>
    private static System.Numerics.BigInteger ModInverse(System.Numerics.BigInteger value, System.Numerics.BigInteger modulus)
    {
        var m0 = modulus;
        var (x0, x1) = (System.Numerics.BigInteger.Zero, System.Numerics.BigInteger.One);
        var a = value % modulus;
        if (modulus == 1)
            return 0;

        while (a > 1)
        {
            var q = a / modulus;
            (a, modulus) = (modulus, a % modulus);
            (x0, x1) = (x1 - q * x0, x0);
        }

        return x1 < 0 ? x1 + m0 : x1;
    }

    private static string ExtractBody(string pem, string label)
    {
        var begin = pem.IndexOf("-----BEGIN " + label + "-----", StringComparison.Ordinal);
        var end = pem.IndexOf("-----END " + label + "-----", StringComparison.Ordinal);
        if (begin < 0 || end < 0 || end <= begin)
            throw new SshException($"PEM 里找不到 {label} 段");

        begin += ("-----BEGIN " + label + "-----").Length;
        var base64 = pem[begin..end];
        return new string(base64.Where(c => !char.IsWhiteSpace(c)).ToArray());
    }

    private static byte[]? TryDecodeBody(string pem, string label)
    {
        try
        {
            return Convert.FromBase64String(ExtractBody(pem, label));
        }
        catch (Exception ex) when (ex is SshException or FormatException)
        {
            return null;
        }
    }
}
