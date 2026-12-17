using System.Numerics;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace TalosDesk.Ssh;

/// <summary>
/// 服务端主机密钥。它负责两件事:把 K_S 拆成公钥参数、验证 KEXDH/KEX_ECDH_REPLY 里的签名。
///
/// 覆盖 ssh-rsa(含 rsa-sha2-256/512)、ssh-dss、ecdsa-sha2-nistp256/384/521、ssh-ed25519。
/// ed25519 需要一条独立曲线,.NET 没给裸 Ed25519,交给已引入的 BouncyCastle 验签。
/// </summary>
public sealed class SshHostKey
{
    private readonly byte[] _blob;
    private readonly BigInteger _rsaExponent;
    private readonly BigInteger _rsaModulus;
    private readonly BigInteger _dsaP;
    private readonly BigInteger _dsaQ;
    private readonly BigInteger _dsaG;
    private readonly BigInteger _dsaY;
    private readonly ECDsa? _ecdsa;
    private readonly int _ecdsaFieldSize;
    private readonly HashAlgorithmName _ecdsaHash;
    private readonly byte[]? _ed25519Pub;

    /// <summary>密钥类型,取自 blob 里的第一个字符串(ssh-rsa / ssh-dss / ecdsa-sha2-nistp256)。</summary>
    public string Type { get; }

    public string FingerprintSha256 => "SHA256:" + Convert.ToBase64String(SHA256.HashData(_blob)).TrimEnd('=');

    /// <summary>给人看的一行摘要,比如 "RSA 2048 位"。</summary>
    public string Summary { get; }

    private SshHostKey(byte[] blob)
    {
        _blob = blob;
        var reader = new SshReader(blob);
        Type = reader.Text();

        switch (Type)
        {
            case "ssh-rsa":
            {
                _rsaExponent = reader.Mpint();
                _rsaModulus = reader.Mpint();
                Summary = $"RSA {(int)_rsaModulus.GetBitLength()} 位";
                break;
            }
            case "ssh-dss":
            {
                _dsaP = reader.Mpint();
                _dsaQ = reader.Mpint();
                _dsaG = reader.Mpint();
                _dsaY = reader.Mpint();
                Summary = $"DSA {(int)_dsaP.GetBitLength()} 位";
                break;
            }
            case "ecdsa-sha2-nistp256":
            case "ecdsa-sha2-nistp384":
            case "ecdsa-sha2-nistp521":
            {
                var curveName = reader.Text();
                var point = reader.String();
                (_ecdsa, _ecdsaFieldSize, _ecdsaHash) = ImportEc(curveName, point);
                Summary = $"ECDSA {curveName}";
                break;
            }
            case "ssh-ed25519":
            {
                _ed25519Pub = reader.String();
                if (_ed25519Pub.Length != 32)
                    throw new SshException($"ed25519 公钥长度异常: {_ed25519Pub.Length}");
                Summary = "Ed25519";
                break;
            }
            default:
                throw new SshException($"不支持的主机密钥类型: {Type}");
        }
    }

    public static SshHostKey Parse(byte[] blob) => new(blob);

    /// <summary>
    /// 用协商出来的算法名验签。<paramref name="algorithm"/> 可能是 rsa-sha2-256 而 blob 里是
    /// ssh-rsa —— 这是 RFC 8332 的正常情况,算法名才决定摘要。
    /// </summary>
    public bool Verify(string algorithm, byte[] signature, byte[] data) => algorithm switch
    {
        "ssh-rsa" => VerifyRsa(signature, data, HashAlgorithmName.SHA1),
        "rsa-sha2-256" => VerifyRsa(signature, data, HashAlgorithmName.SHA256),
        "rsa-sha2-512" => VerifyRsa(signature, data, HashAlgorithmName.SHA512),
        "ssh-dss" => VerifyDsa(signature, data),
        "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521" => VerifyEcdsa(signature, data),
        "ssh-ed25519" => VerifyEd25519(signature, data),
        _ => throw new SshException($"不支持的签名算法: {algorithm}"),
    };

    private bool VerifyRsa(byte[] signature, byte[] data, HashAlgorithmName hash)
    {
        if (signature.Length == 0)
            return false;

        try
        {
            // RFC 4253:ssh-rsa 的签名本身就是一个 mpint,外层的 string 已经把它括好了。
            // 签名值总是小于模数,按无符号读,不受首字节符号位影响。
            var s = new BigInteger(signature, isUnsigned: true, isBigEndian: true);
            var keySize = (int)(_rsaModulus.GetBitLength() + 7) / 8;
            var padded = LeftPad(SshWriter.UnsignedBytes(s), keySize);
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters
            {
                Modulus = SshWriter.UnsignedBytes(_rsaModulus),
                Exponent = SshWriter.UnsignedBytes(_rsaExponent),
            });
            return rsa.VerifyData(data, padded, hash, RSASignaturePadding.Pkcs1);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// DSA 自己算一遍。Windows 的 DSACng 对显式参数(尤其 1024 位 q=160)支持并不稳,
    /// 这条公式也就十几行,比跟平台实现较劲可靠。
    /// </summary>
    private bool VerifyDsa(byte[] signature, byte[] data)
    {
        if (signature.Length == 0)
            return false;

        // 传进来的是剥掉算法名后的后半段:两个 20 字节的 string(r、s),不是裸的 40 字节。
        var reader = new SshReader(signature);
        var r = reader.Mpint();
        var s = reader.Mpint();
        if (r.IsZero || s.IsZero || r >= _dsaQ || s >= _dsaQ)
            return false;

        var digest = SshHash.Compute(HashAlgorithmName.SHA1, data);
        var z = new BigInteger(digest, isUnsigned: true, isBigEndian: true) % _dsaQ;
        var w = BigInteger.ModPow(s, _dsaQ - 2, _dsaQ);
        var u1 = z * w % _dsaQ;
        var u2 = r * w % _dsaQ;
        var v = BigInteger.ModPow(_dsaG, u1, _dsaP) * BigInteger.ModPow(_dsaY, u2, _dsaP) % _dsaP % _dsaQ;
        return v == r;
    }

    private bool VerifyEcdsa(byte[] signature, byte[] data)
    {
        if (_ecdsa is null)
            return false;

        try
        {
            var reader = new SshReader(signature);
            var r = SshWriter.UnsignedBytes(reader.Mpint());
            var s = SshWriter.UnsignedBytes(reader.Mpint());
            var p1363 = new byte[_ecdsaFieldSize * 2];
            Buffer.BlockCopy(LeftPad(r, _ecdsaFieldSize), 0, p1363, 0, _ecdsaFieldSize);
            Buffer.BlockCopy(LeftPad(s, _ecdsaFieldSize), 0, p1363, _ecdsaFieldSize, _ecdsaFieldSize);
            return _ecdsa.VerifyData(data, p1363, _ecdsaHash);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private bool VerifyEd25519(byte[] signature, byte[] data)
    {
        if (_ed25519Pub is null || signature.Length != 64)
            return false;

        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(_ed25519Pub, 0));
            verifier.BlockUpdate(data, 0, data.Length);
            return verifier.VerifySignature(signature);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static (ECDsa Key, int FieldSize, HashAlgorithmName Hash) ImportEc(string curveName, byte[] point)
    {
        var (curve, fieldSize, hash) = curveName switch
        {
            "nistp256" => (ECCurve.NamedCurves.nistP256, 32, HashAlgorithmName.SHA256),
            "nistp384" => (ECCurve.NamedCurves.nistP384, 48, HashAlgorithmName.SHA384),
            "nistp521" => (ECCurve.NamedCurves.nistP521, 66, HashAlgorithmName.SHA512),
            _ => throw new SshException($"不支持的椭圆曲线: {curveName}"),
        };

        // 未压缩点:0x04 || X || Y,X/Y 定长补到曲线字节数。
        if (point.Length != 1 + fieldSize * 2 || point[0] != 0x04)
            throw new SshException("ECDSA 公钥点格式不对");

        var parameters = new ECParameters
        {
            Curve = curve,
            Q = new ECPoint
            {
                X = point[1..(1 + fieldSize)],
                Y = point[(1 + fieldSize)..],
            },
        };

        var key = ECDsa.Create(parameters);
        return (key, fieldSize, hash);
    }

    private static byte[] LeftPad(byte[] value, int size)
    {
        if (value.Length == size)
            return value;
        if (value.Length > size)
            return value[^size..];

        var padded = new byte[size];
        Buffer.BlockCopy(value, 0, padded, size - value.Length, value.Length);
        return padded;
    }
}
