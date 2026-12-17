using System.Numerics;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace TalosDesk.Ssh;

/// <summary>
/// 密钥交换算法族。
///
/// 老实现只吃 diffie-hellman 那一套:客户端发 mpint 的 e、收 mpint 的 f、共享密钥 K 也是 mpint,
/// H 里就按 e||f||K 拼。现代 Linux 的 OpenSSH 默认把 curve25519-sha256 和 ecdh-sha2-nistp* 排在最前,
/// 它们走 KEX_ECDH_INIT/REPLY,公钥是定长 string,而且两家对共享密钥 K 的编码还不一样:
///  - ecdh-nistp:K 是 x 坐标,按 mpint 编(RFC 5656);
///  - curve25519:K 是 32 字节原始值,按定长 string 编(RFC 8731)—— 前导零必须留着。
/// 所以把"交换流程 + 各家 H 字段 + K 编码"封装到基类下面,传输层只管发包收包。
/// </summary>
public abstract class SshKex
{
    /// <summary>group-exchange 请求里报的位数范围。</summary>
    public const uint GexMinBits = 1024;
    public const uint GexPreferredBits = 2048;
    public const uint GexMaxBits = 8192;

    // RFC 2409 的 Oakley 第二组(1024 位)与第十四组(2048 位)。注意两组在前 640 位之后
    // 就分叉了,不能靠截断互相推出来。
    private const string Group1Hex =
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74" +
        "020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F1437" +
        "4FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE65381FFFFFFFFFFFFFFFF";

    private const string Group14Hex =
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74" +
        "020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F1437" +
        "4FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF05" +
        "98DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB" +
        "9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
        "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718" +
        "3995497CEA956AE515D2261898FA051015728E5A8AACAA68FFFFFFFFFFFFFFFF";

    public abstract string Name { get; }

    /// <summary>算 H 和派生密钥用的哈希,也是算法名后缀那一段。</summary>
    public abstract HashAlgorithmName Hash { get; }

    /// <summary>group-exchange 要先向服务端要一组 p/g;其余算法为 false。</summary>
    public virtual bool NeedsGroupRequest => false;

    protected byte[] HostKeyBlobField = Array.Empty<byte>();
    protected byte[] SignatureField = Array.Empty<byte>();

    /// <summary>服务端回包里的 K_S(主机密钥 blob)。</summary>
    public byte[] HostKeyBlob => HostKeyBlobField;

    /// <summary>服务端回包里的签名(含算法名的完整 string 内容)。</summary>
    public byte[] Signature => SignatureField;

    /// <summary>group-exchange:发 SSH_MSG_KEXDH_GEX_REQUEST(34)。非 gex 不会被调用。</summary>
    public virtual byte[] BuildGroupRequest() =>
        new SshWriter().Byte(34)
            .UInt32(GexMinBits).UInt32(GexPreferredBits).UInt32(GexMaxBits)
            .ToArray();

    /// <summary>group-exchange:拿到 GEX_GROUP(31)的报文体,定下 p/g 并算出自己的公钥。</summary>
    public virtual void ProvideGroup(byte[] groupPayload) { }

    /// <summary>KEXINIT 之后客户端要发的第一条交换消息(含类型字节)。</summary>
    public abstract byte[] BuildClientInit();

    /// <summary>解析服务端回包(报文体以类型字节开头),顺手算出共享密钥。</summary>
    public abstract void ParseReply(byte[] reply);

    /// <summary>交换哈希里 K_S 之后要补的字段,各家按自己的线格式(带长度前缀)写入。</summary>
    public abstract void AppendExchangeHashTail(SshWriter writer);

    /// <summary>
    /// 密钥派生用的 K,编码与写进 H 的那份完全一致(mpint 或定长 string,均含长度前缀)。
    /// RFC 4253 §7.2 里派生与 H 用的是同一个 K,复用同一份字节正是为了杜绝两处编码各写一遍、悄悄跑偏。
    /// </summary>
    public abstract byte[] SharedSecretEncoded { get; }

    public static SshKex Create(string name) => name switch
    {
        "curve25519-sha256" or "curve25519-sha256@libssh.org" => new Curve25519Kex(name),
        "ecdh-sha2-nistp256" => new EcdhNistpKex(name, ECCurve.NamedCurves.nistP256, 32, HashAlgorithmName.SHA256),
        "ecdh-sha2-nistp384" => new EcdhNistpKex(name, ECCurve.NamedCurves.nistP384, 48, HashAlgorithmName.SHA384),
        "ecdh-sha2-nistp521" => new EcdhNistpKex(name, ECCurve.NamedCurves.nistP521, 66, HashAlgorithmName.SHA512),
        "diffie-hellman-group14-sha256" => new DhGroupKex(name, HashAlgorithmName.SHA256, Group14Hex),
        "diffie-hellman-group14-sha1" => new DhGroupKex(name, HashAlgorithmName.SHA1, Group14Hex),
        "diffie-hellman-group1-sha1" => new DhGroupKex(name, HashAlgorithmName.SHA1, Group1Hex),
        "diffie-hellman-group-exchange-sha256" => new DhGroupExchangeKex(name, HashAlgorithmName.SHA256),
        "diffie-hellman-group-exchange-sha1" => new DhGroupExchangeKex(name, HashAlgorithmName.SHA1),
        _ => throw new NotSupportedException($"不支持的密钥交换算法: {name}"),
    };

    /// <summary>指数取模数位长的一半,下限 256 位 —— 老设备用 group1 时也不至于算太久。</summary>
    protected static BigInteger PrivateExponent(BigInteger p)
    {
        var bits = Math.Clamp((int)p.GetBitLength() / 2, 256, 512);
        var seed = RandomNumberGenerator.GetBytes(bits / 8);
        seed[0] |= 0x80;
        return new BigInteger(seed, isUnsigned: true, isBigEndian: true) % (p - 3) + 2;
    }

    /// <summary>DH 家族共用的合法性检查(公钥/共享密钥退化检测)。</summary>
    protected static void ValidateDh(BigInteger p, BigInteger peer)
    {
        if (peer <= BigInteger.One || peer >= p - 1)
            throw new SshException("服务端下发的 DH 公钥不合法");
    }
}

/// <summary>
/// 固定组的 diffie-hellman(group1 / group14)。e/f/K 全是 mpint,H 里按 e||f||K 拼。
/// </summary>
internal sealed class DhGroupKex : SshKex
{
    private readonly BigInteger _p;
    private readonly BigInteger _g;
    private readonly BigInteger _x;
    private readonly BigInteger _e;
    private BigInteger _f;
    private BigInteger _k;

    public override string Name { get; }
    public override HashAlgorithmName Hash { get; }

    public DhGroupKex(string name, HashAlgorithmName hash, string primeHex)
    {
        Name = name;
        Hash = hash;
        _p = new BigInteger(Convert.FromHexString(primeHex), isUnsigned: true, isBigEndian: true);
        _g = 2;
        _x = PrivateExponent(_p);
        _e = BigInteger.ModPow(_g, _x, _p);
    }

    public override byte[] BuildClientInit() =>
        new SshWriter().Byte(30).Mpint(_e).ToArray();

    public override void ParseReply(byte[] reply)
    {
        var reader = new SshReader(reply, 1);
        HostKeyBlobField = reader.String();
        _f = reader.Mpint();
        SignatureField = reader.String();

        ValidateDh(_p, _f);
        _k = BigInteger.ModPow(_f, _x, _p);
        if (_k.IsOne)
            throw new SshException("DH 共享密钥退化,连接被中止");
    }

    public override void AppendExchangeHashTail(SshWriter writer)
    {
        writer.Mpint(_e);
        writer.Mpint(_f);
        writer.Mpint(_k);
    }

    public override byte[] SharedSecretEncoded => new SshWriter().Mpint(_k).ToArray();
}

/// <summary>
/// diffie-hellman group-exchange:先向服务端要 p/g,再走和固定组一样的 e/f/K(mpint)。
/// 与固定组的唯一区别:H 里 K_S 之后、e 之前还要插 min/n/max/p/g。
/// </summary>
internal sealed class DhGroupExchangeKex : SshKex
{
    private BigInteger _p;
    private BigInteger _g;
    private BigInteger _x;
    private BigInteger _e;
    private BigInteger _f;
    private BigInteger _k;

    public override string Name { get; }
    public override HashAlgorithmName Hash { get; }
    public override bool NeedsGroupRequest => true;

    public DhGroupExchangeKex(string name, HashAlgorithmName hash)
    {
        Name = name;
        Hash = hash;
    }

    public override void ProvideGroup(byte[] groupPayload)
    {
        var reader = new SshReader(groupPayload, 1);
        _p = reader.Mpint();
        _g = reader.Mpint();

        var bits = (int)_p.GetBitLength();
        if (bits < GexMinBits || bits > GexMaxBits)
            throw new SshException($"服务端下发的 DH 素数长度异常: {bits} 位");
        if (_g < 2 || _g >= _p - 1)
            throw new SshException("服务端下发的 DH 生成元不合法");

        _x = PrivateExponent(_p);
        _e = BigInteger.ModPow(_g, _x, _p);
    }

    public override byte[] BuildClientInit() =>
        new SshWriter().Byte(32).Mpint(_e).ToArray();

    public override void ParseReply(byte[] reply)
    {
        var reader = new SshReader(reply, 1);
        HostKeyBlobField = reader.String();
        _f = reader.Mpint();
        SignatureField = reader.String();

        ValidateDh(_p, _f);
        _k = BigInteger.ModPow(_f, _x, _p);
        if (_k.IsOne)
            throw new SshException("DH 共享密钥退化,连接被中止");
    }

    public override void AppendExchangeHashTail(SshWriter writer)
    {
        writer.UInt32(GexMinBits);
        writer.UInt32(GexPreferredBits);
        writer.UInt32(GexMaxBits);
        writer.Mpint(_p);
        writer.Mpint(_g);
        writer.Mpint(_e);
        writer.Mpint(_f);
        writer.Mpint(_k);
    }

    public override byte[] SharedSecretEncoded => new SshWriter().Mpint(_k).ToArray();
}

/// <summary>
/// curve25519-sha256(RFC 8731)。Q_C / Q_S 是 32 字节定长 string,但 K 必须编成 mpint:
/// X25519 的原始输出是小端字节串,而交换哈希与密钥派生里 K 是大端无符号整数,
/// 首字节 >= 0x80 时要补 0x00、为 0 时要削掉。少这一步会让约一半的握手算出不同的 H
/// (表现为"随机的主机密钥签名校验失败"),因为最低字节最高位为 1 的概率正是 50%。
/// </summary>
internal sealed class Curve25519Kex : SshKex
{
    private const int KeyLength = 32;
    private readonly X25519PrivateKeyParameters _private;
    private readonly byte[] _clientPub;
    private byte[] _serverPub = Array.Empty<byte>();
    private byte[] _shared = Array.Empty<byte>();

    public override string Name { get; }
    public override HashAlgorithmName Hash => HashAlgorithmName.SHA256;

    public Curve25519Kex(string name)
    {
        Name = name;
        var generator = new X25519KeyPairGenerator();
        generator.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        _private = (X25519PrivateKeyParameters)pair.Private;
        _clientPub = ((X25519PublicKeyParameters)pair.Public).GetEncoded();
    }

    public override byte[] BuildClientInit() =>
        new SshWriter().Byte(30).String(_clientPub).ToArray();

    public override void ParseReply(byte[] reply)
    {
        var reader = new SshReader(reply, 1);
        HostKeyBlobField = reader.String();
        _serverPub = reader.String();
        SignatureField = reader.String();

        if (_serverPub.Length != KeyLength)
            throw new SshException($"curve25519 服务端公钥长度异常: {_serverPub.Length}");

        var agreement = new X25519Agreement();
        agreement.Init(_private);
        _shared = new byte[agreement.AgreementSize];
        try
        {
            agreement.CalculateAgreement(new X25519PublicKeyParameters(_serverPub, 0), _shared, 0);
        }
        catch (InvalidOperationException)
        {
            // 对端给了低位点公钥、算出全零共享密钥 —— 典型的中间人/探测,直接中止。
            throw new SshException("curve25519 共享密钥退化(疑似低位点小公钥),连接被中止");
        }
        if (_shared.Length != KeyLength || _shared.All(b => b == 0))
            throw new SshException("curve25519 共享密钥异常");
    }

    public override void AppendExchangeHashTail(SshWriter writer)
    {
        writer.String(_clientPub);
        writer.String(_serverPub);
        writer.Mpint(SharedSecretAsInteger());
    }

    public override byte[] SharedSecretEncoded => new SshWriter().Mpint(SharedSecretAsInteger()).ToArray();

    /// <summary>
    /// 把 X25519 的 32 字节输出按"大端无符号整数"解释。注意这里**不能反转字节序**:
    /// 事实标准(OpenSSH sshbuf_put_bignum2_bytes)就是把这串字节直接当大端整数处理,
    /// 只额外做 mpint 的补零/削零。反转反而会让所有握手都失败。
    /// </summary>
    private BigInteger SharedSecretAsInteger() => new(_shared, isUnsigned: true, isBigEndian: true);
}

/// <summary>
/// ecdh-sha2-nistp256/384/521(RFC 5656)。公钥是未压缩点 string,共享密钥取 x 坐标、按 mpint 编
/// (和 curve25519 相反)。曲线运算走 .NET 的 ECDiffieHellman。
/// </summary>
internal sealed class EcdhNistpKex : SshKex
{
    private readonly ECCurve _curve;
    private readonly int _fieldSize;
    private readonly ECDiffieHellman _ec;
    private readonly byte[] _clientPub;
    private byte[] _serverPub = Array.Empty<byte>();
    private byte[] _sharedX = Array.Empty<byte>();

    public override string Name { get; }
    public override HashAlgorithmName Hash { get; }

    public EcdhNistpKex(string name, ECCurve curve, int fieldSize, HashAlgorithmName hash)
    {
        Name = name;
        _curve = curve;
        _fieldSize = fieldSize;
        Hash = hash;
        _ec = ECDiffieHellman.Create(curve);
        _clientPub = EncodePoint(_ec.ExportParameters(false).Q);
    }

    public override byte[] BuildClientInit() =>
        new SshWriter().Byte(30).String(_clientPub).ToArray();

    public override void ParseReply(byte[] reply)
    {
        var reader = new SshReader(reply, 1);
        HostKeyBlobField = reader.String();
        _serverPub = reader.String();
        SignatureField = reader.String();

        var (x, y) = DecodePoint(_serverPub);
        using var peer = ECDiffieHellman.Create(new ECParameters
        {
            Curve = _curve,
            Q = new ECPoint { X = x, Y = y },
        });
        _sharedX = _ec.DeriveRawSecretAgreement(peer.PublicKey);
        if (_sharedX.Length == 0)
            throw new SshException("ECDH 共享密钥为空,连接被中止");
    }

    public override void AppendExchangeHashTail(SshWriter writer)
    {
        writer.String(_clientPub);
        writer.String(_serverPub);
        writer.Mpint(new BigInteger(_sharedX, isUnsigned: true, isBigEndian: true));
    }

    public override byte[] SharedSecretEncoded =>
        new SshWriter().Mpint(new BigInteger(_sharedX, isUnsigned: true, isBigEndian: true)).ToArray();

    /// <summary>未压缩点:0x04 || X || Y,X/Y 定长补到曲线字节数。</summary>
    private byte[] EncodePoint(ECPoint q)
    {
        var point = new byte[1 + _fieldSize * 2];
        point[0] = 0x04;
        Buffer.BlockCopy(LeftPad(q.X!, _fieldSize), 0, point, 1, _fieldSize);
        Buffer.BlockCopy(LeftPad(q.Y!, _fieldSize), 0, point, 1 + _fieldSize, _fieldSize);
        return point;
    }

    private (byte[] x, byte[] y) DecodePoint(byte[] point)
    {
        if (point.Length != 1 + _fieldSize * 2 || point[0] != 0x04)
            throw new SshException("ECDH 公钥点格式不对");
        return (point[1..(1 + _fieldSize)], point[(1 + _fieldSize)..]);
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

    public void Dispose() => _ec.Dispose();
}

/// <summary>协议层能给出"人话"的错误,UI 直接把消息打到终端上。</summary>
public class SshException : Exception
{
    public SshException(string message) : base(message)
    {
    }

    public SshException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// KEX 阶段交换哈希与主机密钥签名对不上。
///
/// 它和"主机密钥换了"是两件事:K_S 的指纹每次一致、报文长度一致,却验不过签名,
/// 说明 V_C/V_S/I_C/I_S 这些明文字段在链路上被改写过(KEX 阶段没有 MAC 兜底,
/// 中继设备只要动一个字节就会落到这里)。这类失败在实测中是间歇的 —— 所以它
/// 值得"立刻重连一次",而不是让调用方去手工加大间隔。
///
/// 重试必须带约束:两次的主机密钥指纹必须相同,否则就是真被替换,不能再连。
/// </summary>
public sealed class SshKexIntegrityException : SshException
{
    public SshKexIntegrityException(string message, string hostKeyFingerprint)
        : base(message) => HostKeyFingerprint = hostKeyFingerprint;

    /// <summary>本次失败样本里的主机密钥指纹,供重试时比对。</summary>
    public string HostKeyFingerprint { get; }
}
