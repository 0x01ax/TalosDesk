using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.Ssh;

/// <summary>
/// SSH 传输层:版本交换、算法协商、包层加解密、密钥重协商。
///
/// 算法列表是按"客户端偏好在前、老算法垫底"排的 —— SSH 的协商规则是取客户端列表里
/// 第一个服务端也支持的,所以一份列表就能同时伺候新服务器和只认 ssh-rsa / group1-sha1
/// 的老交换机。
/// </summary>
public sealed class SshTransport : IDisposable
{
    /// <summary>
    /// 客户端版本行。个别网关/审计设备按 banner 决定是否中继或放行,出问题时可用
    /// TALOS_SSH_CLIENT_BANNER 覆盖(例如 "SSH-2.0-OpenSSH_9.9")做对照。
    /// </summary>
    public static readonly string ClientVersion =
        Environment.GetEnvironmentVariable("TALOS_SSH_CLIENT_BANNER") ?? "SSH-2.0-TalosDesk_1.0";

    private const int MaxPacket = 4 * 1024 * 1024;

    // 现代在前、旧算法在后。这三张表就是"兼容老设备"的本体。
    // curve25519 / ecdh-nistp 是现代 OpenSSH 的默认首选,只留 DH 会连不上加固机或
    // 只开这些算法的新发行版;老交换机靠垫底的 group14/group1 兜住。
    private static readonly string[] KexAlgorithms =
    {
        "curve25519-sha256",
        "curve25519-sha256@libssh.org",
        "ecdh-sha2-nistp256",
        "ecdh-sha2-nistp384",
        "ecdh-sha2-nistp521",
        "diffie-hellman-group14-sha256",
        "diffie-hellman-group14-sha1",
        "diffie-hellman-group-exchange-sha256",
        "diffie-hellman-group-exchange-sha1",
        "diffie-hellman-group1-sha1",
    };

    // ed25519 放最后:OpenSSH 默认它排最前,但换首选会改变已存主机指纹的算法(有 rsa 时)。
    // 放末尾既能让只有 ed25519 主机密钥的机器连上,又不动老主机的指纹。
    private static readonly string[] HostKeyAlgorithms =
    {
        "rsa-sha2-512",
        "rsa-sha2-256",
        "ecdsa-sha2-nistp256",
        "ecdsa-sha2-nistp384",
        "ecdsa-sha2-nistp521",
        "ssh-rsa",
        "ssh-dss",
        "ssh-ed25519",
    };

    private static readonly string[] CipherAlgorithms =
    {
        "aes128-ctr",
        "aes192-ctr",
        "aes256-ctr",
        // AEAD 排在 ctr 之后:默认仍走久经考验的 CTR+HMAC,只有对端只支持 gcm 时才落到它。
        "aes128-gcm@openssh.com",
        "aes256-gcm@openssh.com",
        "chacha20-poly1305@openssh.com",
        "aes128-cbc",
        "aes192-cbc",
        "aes256-cbc",
        "3des-cbc",
    };

    private static readonly string[] MacAlgorithms =
    {
        "hmac-sha2-256",
        "hmac-sha2-512",
        // ETM 排在同名非-etm 之后:摘要/密钥/长度一致,只是分帧更安全(长度明文、MAC 覆盖密文)。
        "hmac-sha2-256-etm@openssh.com",
        "hmac-sha2-512-etm@openssh.com",
        "hmac-sha1",
        "hmac-md5",
        "hmac-sha1-96",
        "hmac-md5-96",
        // UMAC 排在末尾:默认仍走已验证的 hmac-sha2,只是让它可被协商/强制测试(性能向选项)。
        "umac-128-etm@openssh.com",
        "umac-128@openssh.com",
        "umac-64-etm@openssh.com",
        "umac-64@openssh.com",
    };

    // zlib@openssh.com(延迟启用)排最前:OpenSSH 的默认首选,认证成功后才开压缩,
    // 认证前的口令/密钥交换不会被压进同一条流。"none" 永远垫底,任何服务器都能回退。
    // TALOS_SSH_NO_COMPRESSION=1 只 offer none,用于对照排查压缩相关的互通问题。
    private static readonly string[] CompressionAlgorithms =
        Environment.GetEnvironmentVariable("TALOS_SSH_NO_COMPRESSION") == "1"
            ? new[] { "none" }
            : new[] { "zlib@openssh.com", "zlib", "none" };

    /// <summary>
    /// 老算法清单。默认仍 offer(老交换机要靠它们),但 TALOS_SSH_MODERN=1 时整体不 offer ——
    /// 用来验证"链路中间设备改写 I_C 导致主机密钥签名校验失败"这类问题:中间设备只会剥老算法,
    /// 只 offer 现代算法时它无从下手。
    /// </summary>
    private static readonly string[] LegacyNames =
    {
        "diffie-hellman-group1-sha1",
        "diffie-hellman-group14-sha1",
        "diffie-hellman-group-exchange-sha1",
        "ssh-rsa",
        "ssh-dss",
        "aes128-cbc",
        "aes192-cbc",
        "aes256-cbc",
        "3des-cbc",
        "hmac-sha1",
        "hmac-md5",
        "hmac-sha1-96",
        "hmac-md5-96",
    };

    private static string[] FilterIfModern(string[] list) =>
        Environment.GetEnvironmentVariable("TALOS_SSH_MODERN") == "1"
            ? list.Where(x => Array.IndexOf(LegacyNames, x) < 0).ToArray()
            : list;

    private readonly Stream _stream;
    private readonly object _gate = new();
    // 读线程与 Dispose 的互斥:读包期间持读锁,Dispose 先关流再拿写锁才释放密码器。
    // 没有它,关停瞬间读线程正在解密时会撞上已释放的 BCrypt 密钥句柄(NRE 穿透读循环)。
    private readonly ReaderWriterLockSlim _ioLock = new();

    private uint _inSequence;
    private uint _outSequence;
    private ISshCipher? _inCipher;
    private ISshCipher? _outCipher;
    private ISshMac? _inMac;
    private ISshMac? _outMac;
    // AEAD(gcm/chacha)方向:非 null 时不走 _inCipher/_inMac 的经典路径。
    private ISshAead? _inAead;
    private ISshAead? _outAead;
    // ETM(*-etm@openssh.com):密码/MAC 仍是经典对象,只是分帧改成"长度明文、MAC 覆盖密文"。
    private bool _inEtm;
    private bool _outEtm;
    private byte[] _sessionId = Array.Empty<byte>();
    private volatile bool _disposed;
    private int _resourcesReleased;
    // zlib 压缩:一条连续流跨包保留窗口(RFC 4253 §6.2),重协商不重置。
    private SshDeflater? _outDeflater;
    private SshInflater? _inInflater;
    // zlib@openssh.com 延迟启用:NEWKEYS 后只记意向,收到 USERAUTH_SUCCESS(52) 才真正开。
    private bool _outCompDelayed;
    private bool _inCompDelayed;
    private bool _userAuthSucceeded;
    // 非严格 KEX 的重协商期间,对端在发 KEXINIT 前已在途的连接/认证报文先暂存在这里,
    // 等 NEWKEYS 完成后由 ReadMessage 按原顺序回放,既不断链也不丢业务数据。
    // 只在单读线程上访问(ReadMessage / KeyExchange 都由同一个读循环驱动)。
    private const int MaxDeferredMessages = 256;
    private const int MaxDeferredBytes = 4 * 1024 * 1024;
    private readonly Queue<byte[]> _deferredMessages = new();
    private int _deferredBytes;
    private bool _strictKex;

    /// <summary>协商结果、错误细节都往这里写,由上层决定落到日志还是终端。</summary>
    public Action<string>? Log { get; set; }

    public string ServerVersion { get; private set; } = string.Empty;

    public byte[] SessionId => _sessionId;

    /// <summary>服务端 EXT_INFO 通告的 server-sig-algs;未通告时为 null。</summary>
    public string[]? ServerSigAlgs { get; private set; }

    public string KexAlgorithm { get; private set; } = string.Empty;

    public string HostKeyAlgorithm { get; private set; } = string.Empty;

    public string CipherClientToServer { get; private set; } = string.Empty;

    public string CipherServerToClient { get; private set; } = string.Empty;

    public string MacClientToServer { get; private set; } = string.Empty;

    public string MacServerToClient { get; private set; } = string.Empty;

    public string CompressionClientToServer { get; private set; } = "none";

    public string CompressionServerToClient { get; private set; } = "none";

    public SshHostKey? HostKey { get; private set; }

    /// <summary>KEX 签名验证后由统一验证器写入,认证成功前必须非空。</summary>
    internal EndpointIdentity? Endpoint { get; set; }

    public SshTransport(Stream stream) => _stream = stream;

    /// <summary>版本交换 + 第一次密钥交换。</summary>
    public void Handshake() => Handshake(CancellationToken.None);

    public void Handshake(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var registration = token.Register(() => Abort(TimeSpan.Zero));
        var sw = Stopwatch.StartNew();
        SendVersion(token);
        // RFC 4253 §4.2 允许版本行后立刻发 KEXINIT(OpenSSH 的做法),理论上省一个 RTT。
        // 但真机 A/B(artifacts/ssh-ab.log,交替各 3 次)显示目标服务端反而慢约 40ms:
        // 它要等收齐客户端版本行才发自己的 KEXINIT,提前发只多占一次服务端处理。
        // 所以默认走"先读服务端版本行再发 KEXINIT"的稳妥序;TALOS_SSH_EARLY_KEXINIT=1 可显式开启对照。
        byte[]? earlyInit = null;
        if (Environment.GetEnvironmentVariable("TALOS_SSH_EARLY_KEXINIT") == "1")
        {
            earlyInit = BuildClientInit();
            WritePacket(earlyInit, token);
        }
        ReadServerVersion(token);
        var bannerMs = sw.ElapsedMilliseconds;
        lock (_gate)
        {
            KeyExchange(null, earlyInit, token);
        }
        // 阶段计时常设:登录慢的时候不用猜,日志里直接看是版本行、KEX 还是后面的认证。
        Log?.Invoke($"[ssh-timing] banner={bannerMs}ms kex={sw.ElapsedMilliseconds - bannerMs}ms");
    }

    /// <summary>读一条消息。遇到服务端发起的重协商会在内部处理掉,不会漏给上层。</summary>
    public byte[] ReadMessage() => ReadMessage(CancellationToken.None);

    public byte[] ReadMessage(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var registration = token.Register(() => Abort(TimeSpan.Zero));
        while (true)
        {
            var packet = TakeDeferredOrRead(token);
            if (packet.Length == 0)
                continue;

            switch (packet[0])
            {
                case 1: // DISCONNECT:把服务端给的原因带出来,而不是笼统报 EOF
                    ThrowDisconnect(packet);
                    continue;
                case 20: // KEXINIT:服务端要求重协商
                    lock (_gate)
                    {
                        KeyExchange(packet, null, token);
                    }
                    continue;
                case 2: // IGNORE
                case 4: // DEBUG
                    continue;
                case 7: // EXT_INFO:解析 server-sig-algs 等扩展,不透给上层认证/通道逻辑
                    HandleExtInfo(packet);
                    continue;
                default:
                    if (packet[0] == 52) // USERAUTH_SUCCESS:延迟压缩从这里开始双向生效
                    {
                        _userAuthSucceeded = true;
                        var activated = _outCompDelayed || _inCompDelayed;
                        if (_outCompDelayed)
                        {
                            _outCompDelayed = false;
                            _outDeflater ??= new SshDeflater();
                        }
                        if (_inCompDelayed)
                        {
                            _inCompDelayed = false;
                            _inInflater ??= new SshInflater();
                        }
                        if (activated)
                            Log?.Invoke($"zlib 压缩已启用(认证成功) c2s={CompressionClientToServer} s2c={CompressionServerToClient}");
                    }
                    return packet;
            }
        }
    }

    public void WriteMessage(byte[] payload) => WriteMessage(payload, CancellationToken.None);

    public void WriteMessage(byte[] payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var registration = token.Register(() => Abort(TimeSpan.Zero));
        lock (_gate)
        {
            ThrowIfDisposed();
            WritePacket(payload, token);
        }
    }

    // ---- 版本交换 ----

    private void SendVersion(CancellationToken token)
    {
        var banner = Encoding.ASCII.GetBytes(ClientVersion + "\r\n");
        WriteStream(banner, 0, banner.Length, token);
        FlushStream(token);
    }

    private void ReadServerVersion(CancellationToken token)
    {
        // 服务端可能在版本行之前先发几行说明文字,最多容忍 30 行。
        for (var i = 0; i < 30; i++)
        {
            var line = ReadLine(token);
            if (!line.StartsWith("SSH-", StringComparison.Ordinal))
            {
                Log?.Invoke($"服务端提示: {line}");
                continue;
            }

            ServerVersion = line;
            if (!line.StartsWith("SSH-2.0-", StringComparison.Ordinal))
                throw new SshException($"服务端协议版本不支持: {line}");
            return;
        }

        throw new SshException("服务端没有发来 SSH 版本号");
    }

    private string ReadLine(CancellationToken token)
    {
        var buffer = new List<byte>(128);
        var one = new byte[1];
        while (true)
        {
            var value = ReadStream(one, 0, 1, token) <= 0 ? -1 : one[0];
            if (value < 0)
                throw new SshException("连接在版本交换阶段被关闭");
            if (value == '\n')
                break;
            if (value != '\r')
                buffer.Add((byte)value);
            if (buffer.Count > 8192)
                throw new SshException("服务端版本行过长");
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // ---- 密钥交换 ----

    /// <param name="serverInit">服务端已发来的 KEXINIT;首次握手传 null。</param>
    /// <param name="clientInitSent">首次握手若已提前发过 KEXINIT(对照开关开启时),传进来复用;否则传 null 当场发。</param>
    private void KeyExchange(byte[]? serverInit, byte[]? clientInitSent = null,
        CancellationToken token = default)
    {
        ThrowIfDisposed();
        var isRekey = _sessionId.Length > 0;

        // 强制首选只改"我方选择"是不够的 —— 协商按"取客户端 offer 列表里第一个双方都支持的",
        // 服务端独立从我们 offer 的列表里挑。所以强制时必须把它挪到 offer 列表最前,两边才会选到同一个,
        // 否则会出现客户端按 GCM/ETM 分帧、服务端按 CTR+HMAC 经典分帧的"各说各话"。
        var kexPrefs = FilterIfModern(KexAlgorithms);
        var hostKeyPrefs = FilterIfModern(HostKeyAlgorithms);
        var cipherPrefs = FilterIfModern(PreferFirst(CipherAlgorithms, Environment.GetEnvironmentVariable("TALOS_SSH_FORCE_CIPHER")));
        var macPrefs = FilterIfModern(PreferFirst(MacAlgorithms, Environment.GetEnvironmentVariable("TALOS_SSH_FORCE_MAC")));
        var compPrefs = PreferFirst(CompressionAlgorithms, Environment.GetEnvironmentVariable("TALOS_SSH_FORCE_COMPRESSION"));
        var clientInit = clientInitSent ?? BuildClientInit();
        if (clientInitSent is null)
            WritePacket(clientInit, token);

        serverInit ??= ReadKexPacket(20, "KEXINIT", isRekey, token);
        if (serverInit.Length < 17 || serverInit[0] != 20)
            throw new SshException($"密钥交换阶段期望 KEXINIT,收到消息类型 {serverInit[0]}");

        var offer = ParseKexInit(serverInit);
        // 严格 KEX 一旦协商上,整条连接后续所有 KEX 都保持严格模式(序列号清零、禁夹带业务报文)。
        if (Array.IndexOf(offer.Kex, "kex-strict-s-v00@openssh.com") >= 0)
            _strictKex = true;
        var kexName = Pick(kexPrefs, offer.Kex, "密钥交换算法");
        var hostKeyName = Pick(hostKeyPrefs, offer.HostKey, "主机密钥算法");
        var cipherC2S = Pick(cipherPrefs, offer.EncC2S, "加密算法");
        var cipherS2C = Pick(cipherPrefs, offer.EncS2C, "加密算法");
        var macC2S = Pick(macPrefs, offer.MacC2S, "校验算法");
        var macS2C = Pick(macPrefs, offer.MacS2C, "校验算法");

        var compC2S = Pick(compPrefs, offer.CompC2S, "压缩算法");
        var compS2C = Pick(compPrefs, offer.CompS2C, "压缩算法");
        CompressionClientToServer = compC2S;
        CompressionServerToClient = compS2C;

        // 服务端预判了下一条包用的算法且判错了 —— 它多发的那一条要丢掉。
        if (offer.FirstKexPacketFollows &&
            (offer.Kex.Length == 0 || !string.Equals(offer.Kex[0], kexName, StringComparison.Ordinal) ||
             offer.HostKey.Length == 0 || !string.Equals(offer.HostKey[0], hostKeyName, StringComparison.Ordinal)))
        {
            ReadPacket(token);
        }

        var kex = SshKex.Create(kexName);

        // group-exchange 先向服务端要一组 p/g;其余算法直接发交换初消息。
        if (kex.NeedsGroupRequest)
        {
            WritePacket(kex.BuildGroupRequest(), token);
            kex.ProvideGroup(ReadKexPacket(31, "GEX_GROUP", isRekey, token));
        }

        WritePacket(kex.BuildClientInit(), token);
        var replyType = kex.NeedsGroupRequest ? 33 : 31;
        kex.ParseReply(ReadKexPacket(replyType, kex.NeedsGroupRequest ? "GEX_REPLY" : "KEX_REPLY", isRekey, token));

        var hostKeyBlob = kex.HostKeyBlob;
        var signature = kex.Signature;

        // H = HASH(V_C || V_S || I_C || I_S || K_S || <各家字段>)。
        // DH/gex 是 e||f||K(全 mpint,gex 前面还有 min/n/max/p/g),
        // curve25519 是 Q_C||Q_S||K(全定长 string),ecdh-nistp 是 Q_C||Q_S||K(x 为 mpint)。
        var hashInput = new SshWriter();
        hashInput.String(ClientVersion);
        hashInput.String(ServerVersion);
        // I_C / I_S 是整包,但同样是 string 类型 —— 带长度前缀。
        hashInput.String(clientInit);
        hashInput.String(serverInit);
        hashInput.String(hostKeyBlob);
        kex.AppendExchangeHashTail(hashInput);

        var exchangeHash = SshHash.Compute(kex.Hash, hashInput.ToArray());

        var hostKey = SshHostKey.Parse(hostKeyBlob);
        var signatureReader = new SshReader(signature);
        var signatureAlgorithm = signatureReader.Text();
        var signatureBlob = signatureReader.String();
        if (!string.Equals(signatureAlgorithm, hostKeyName, StringComparison.Ordinal))
            throw new SshException($"签名算法与协商结果不符: {signatureAlgorithm} != {hostKeyName}");
        if (!hostKey.Verify(hostKeyName, signatureBlob, exchangeHash))
        {
            // KEX 阶段没有完整性保护,链路上的任何改写都会落在这里。把"服务端版本 + 主机密钥 blob +
            // 我方算出的 H + 签名算法/长度"一起留证:签名失败但 blob 每次都一样,说明是交换字段被篡改;
            // blob/指纹变了,说明主机密钥被替换。没有这行证据,只能靠反复重试碰运气。
            Log?.Invoke(
                $"[kex-diag] 签名校验失败 kex={kexName} alg={hostKeyName} server={ServerVersion} " +
                $"blobLen={hostKeyBlob.Length} blobSha256={Convert.ToHexString(SHA256.HashData(hostKeyBlob))[..32]} " +
                $"fp={hostKey.FingerprintSha256} icLen={clientInit.Length} isLen={serverInit.Length} " +
                $"sigLen={signatureBlob.Length} sig0={(signatureBlob.Length > 0 ? signatureBlob[0].ToString("X2") : "??")} " +
                $"sigAlg={signatureAlgorithm} H={Convert.ToHexString(exchangeHash)}");
            throw new SshKexIntegrityException(
                $"主机密钥签名校验失败(kex={kexName} alg={hostKeyName}),连接可能被中间人篡改",
                hostKey.FingerprintSha256);
        }

        if (Environment.GetEnvironmentVariable("TALOS_SSH_KEX_DIAG") == "1")
        {
            // 成功时也留一份契约摘要:和失败样本的长度/哈希并列比较,才能判断是"报文结构不同"
            // 还是"同一结构下内容被改写"。TALOS_SSH_TRACE 太吵,单独一个开关。
            Log?.Invoke(
                $"[kex-ok] kex={kexName} alg={hostKeyName} server={ServerVersion} " +
                $"blobLen={hostKeyBlob.Length} blobSha256={Convert.ToHexString(SHA256.HashData(hostKeyBlob))[..32]} " +
                $"icLen={clientInit.Length} isLen={serverInit.Length} " +
                $"sigLen={signatureBlob.Length} sig0={(signatureBlob.Length > 0 ? signatureBlob[0].ToString("X2") : "??")} " +
                $"H={Convert.ToHexString(exchangeHash)}");
        }

        if (_sessionId.Length == 0)
            _sessionId = exchangeHash;

        // 派生用的 K 与写进 H 的那份编码一致,直接复用策略给出的字节。
        var kEncoded = kex.SharedSecretEncoded;

        // A/B 是 IV 方向,C/D 是加密密钥方向,E/F 是 MAC 密钥方向(c→s / s→c)。
        // 每个方向按协商结果三选一:AEAD(无独立 MAC)/ ETM(长度明文)/ 经典(整包加密+独立 MAC)。
        var inbound = BuildDirection(kex.Hash, kEncoded, exchangeHash, cipherS2C, macS2C, encrypt: false);
        var outbound = BuildDirection(kex.Hash, kEncoded, exchangeHash, cipherC2S, macC2S, encrypt: true);

        // 我方 NEWKEYS 用旧密钥发,发完立刻切出向密钥;收到对端 NEWKEYS 之后切入向密钥。
        WritePacket(new[] { (byte)21 }, token);
        _outCipher?.Dispose();
        _outAead?.Dispose();
        _outCipher = outbound.Cipher;
        _outMac = outbound.Mac;
        _outAead = outbound.Aead;
        _outEtm = outbound.Etm;
        ActivateCompressionOut(compC2S);
        if (_strictKex)
            _outSequence = 0;

        ReadKexPacket(21, "NEWKEYS", isRekey, token);
        _inCipher?.Dispose();
        _inAead?.Dispose();
        _inCipher = inbound.Cipher;
        _inMac = inbound.Mac;
        _inAead = inbound.Aead;
        _inEtm = inbound.Etm;
        ActivateCompressionIn(compS2C);
        if (_strictKex)
            _inSequence = 0;

        KexAlgorithm = kexName;
        HostKeyAlgorithm = hostKeyName;
        HostKey = hostKey;
        CipherClientToServer = cipherC2S;
        CipherServerToClient = cipherS2C;
        MacClientToServer = macC2S;
        MacServerToClient = macS2C;

        Log?.Invoke($"密钥交换完成 kex={kexName} hostkey={hostKeyName} c2s={cipherC2S}/{macC2S} s2c={cipherS2C}/{macS2C} comp={compC2S}/{compS2C} {hostKey.Summary} {hostKey.FingerprintSha256}");
    }

    /// <summary>
    /// NEWKEYS 后的出向压缩激活。压缩流跨重协商保留(RFC 4253 §6.2:重协商不清窗口),
    /// 所以只有"从无到有"才新建;协商回 none 则释放降级。
    /// </summary>
    private void ActivateCompressionOut(string name)
    {
        if (name == "none")
        {
            _outDeflater?.Dispose();
            _outDeflater = null;
            _outCompDelayed = false;
            return;
        }
        if (name == "zlib@openssh.com" && !_userAuthSucceeded)
        {
            _outCompDelayed = true;
            return;
        }
        // 认证后重协商选到 delayed:OpenSSH 在已认证连接上收到 NEWKEYS 即启用,不等下一个 52。
        _outCompDelayed = false;
        _outDeflater ??= new SshDeflater();
    }

    private void ActivateCompressionIn(string name)
    {
        if (name == "none")
        {
            _inInflater?.Dispose();
            _inInflater = null;
            _inCompDelayed = false;
            return;
        }
        if (name == "zlib@openssh.com" && !_userAuthSucceeded)
        {
            _inCompDelayed = true;
            return;
        }
        _inCompDelayed = false;
        _inInflater ??= new SshInflater();
    }

    /// <summary>入向解压:一包压缩 payload 恰好解出完整明文(SYNC_FLUSH 段边界)。</summary>
    private byte[] InflatePayload(byte[] payload)
    {
        _inInflater!.Feed(payload);
        var plain = _inInflater.Inflate();
        if (plain.Length == 0 || plain.Length > MaxPacket)
            throw new SshException($"解压后 payload 长度非法: {plain.Length}");
        return plain;
    }

    /// <summary>按当前偏好表构造我方 KEXINIT。首次握手提前发、重协商当场发,共用这一份。</summary>
    private static byte[] BuildClientInit()
    {
        var kexPrefs = FilterIfModern(KexAlgorithms);
        var hostKeyPrefs = FilterIfModern(HostKeyAlgorithms);
        var cipherPrefs = FilterIfModern(PreferFirst(CipherAlgorithms, Environment.GetEnvironmentVariable("TALOS_SSH_FORCE_CIPHER")));
        var macPrefs = FilterIfModern(PreferFirst(MacAlgorithms, Environment.GetEnvironmentVariable("TALOS_SSH_FORCE_MAC")));
        var compPrefs = PreferFirst(CompressionAlgorithms, Environment.GetEnvironmentVariable("TALOS_SSH_FORCE_COMPRESSION"));
        return BuildKexInit(kexPrefs, hostKeyPrefs, cipherPrefs, macPrefs, compPrefs);
    }

    private static byte[] BuildKexInit(string[] kex, string[] hostKey, string[] cipherPrefs, string[] macPrefs, string[] compPrefs)
    {
        var writer = new SshWriter().Byte(20);
        writer.Raw(RandomNumberGenerator.GetBytes(16)); // cookie

        // ext-info-c / kex-strict-c 是 KEX 名字列表里的标记项而非真实交换算法:
        // 只出现在 clientInit 线上字节(因而自动计入交换哈希 H),不参与 Pick(kexPrefs, ...) 的真实算法挑选。
        var kexNames = kex.ToList();
        if (!kexNames.Contains("ext-info-c", StringComparer.Ordinal))
            kexNames.Add("ext-info-c");
        if (!kexNames.Contains("kex-strict-c-v00@openssh.com", StringComparer.Ordinal))
            kexNames.Add("kex-strict-c-v00@openssh.com");

        writer.NameList(kexNames);
        writer.NameList(hostKey);
        writer.NameList(cipherPrefs);
        writer.NameList(cipherPrefs);
        writer.NameList(macPrefs);
        writer.NameList(macPrefs);
        writer.NameList(compPrefs);
        writer.NameList(compPrefs);
        writer.NameList(Array.Empty<string>());
        writer.NameList(Array.Empty<string>());
        writer.Bool(false);
        writer.UInt32(0);
        return writer.ToArray();
    }

    private sealed class KexOffer
    {
        public string[] Kex = Array.Empty<string>();
        public string[] HostKey = Array.Empty<string>();
        public string[] EncC2S = Array.Empty<string>();
        public string[] EncS2C = Array.Empty<string>();
        public string[] MacC2S = Array.Empty<string>();
        public string[] MacS2C = Array.Empty<string>();
        public string[] CompC2S = Array.Empty<string>();
        public string[] CompS2C = Array.Empty<string>();
        public bool FirstKexPacketFollows;
    }

    private static KexOffer ParseKexInit(byte[] payload)
    {
        var reader = new SshReader(payload, 17); // 类型 + cookie
        var offer = new KexOffer
        {
            Kex = reader.NameList(),
            HostKey = reader.NameList(),
            EncC2S = reader.NameList(),
            EncS2C = reader.NameList(),
            MacC2S = reader.NameList(),
            MacS2C = reader.NameList(),
            CompC2S = reader.NameList(),
            CompS2C = reader.NameList(),
            FirstKexPacketFollows = false,
        };

        reader.NameList();
        reader.NameList();
        offer.FirstKexPacketFollows = reader.Bool();
        return offer;
    }

    private static string Pick(string[] mine, string[] theirs, string what)
    {
        foreach (var candidate in mine)
        {
            foreach (var supported in theirs)
            {
                if (string.Equals(candidate, supported, StringComparison.Ordinal))
                    return candidate;
            }
        }

        throw new SshException($"没有可用的{what} —— 服务端只提供: {string.Join(", ", theirs)}");
    }

    /// <summary>
    /// 把 force 挪到列表最前(仅当它本就在列表里)。用于 TALOS_SSH_FORCE_* 强制验证新算法:
    /// 必须同时改"offer 出去的顺序",否则服务端会独立从我们原列表里挑到经典算法,和客户端各说各话。
    /// </summary>
    private static string[] PreferFirst(string[] list, string? force)
    {
        if (string.IsNullOrEmpty(force) || Array.IndexOf(list, force) < 0)
            return list;
        var ordered = new List<string> { force };
        ordered.AddRange(list.Where(x => !string.Equals(x, force, StringComparison.Ordinal)));
        return ordered.ToArray();
    }

    private static bool IsEtm(string mac) => mac.EndsWith("-etm@openssh.com", StringComparison.Ordinal);

    /// <summary>一个方向(收或发)协商出来的密码/MAC/AEAD 组合。</summary>
    private readonly record struct Direction(ISshCipher? Cipher, ISshMac? Mac, ISshAead? Aead, bool Etm);

    /// <summary>
    /// 按方向派生密钥并建好对应的密码器。c→s 用字母 C(密钥)/A(IV)/E(MAC),
    /// s→c 用 D/B/F。AEAD 只派生密钥、不派生 IV/MAC;ETM 与普通密码建同样的对象,差别在分帧。
    /// </summary>
    private Direction BuildDirection(HashAlgorithmName hash, byte[] kEncoded, byte[] exchangeHash,
        string cipherName, string macName, bool encrypt)
    {
        var keyLetter = encrypt ? (byte)'C' : (byte)'D';
        var ivLetter = encrypt ? (byte)'A' : (byte)'B';
        var macLetter = encrypt ? (byte)'E' : (byte)'F';

        if (SshCipher.IsAead(cipherName))
        {
            // gcm 的 nonce 初值取自 KDF 'A'/'B' 派生的 IV,故 AEAD 也要派生 IV(不派生 MAC)。
            var aead = SshCipher.CreateAead(cipherName,
                DeriveKey(hash, kEncoded, exchangeHash, keyLetter, SshCipher.KeySize(cipherName)),
                DeriveKey(hash, kEncoded, exchangeHash, ivLetter, SshCipher.IvSize(cipherName)));
            return new Direction(null, null, aead, false);
        }

        var cipher = SshCipher.Create(cipherName,
            DeriveKey(hash, kEncoded, exchangeHash, keyLetter, SshCipher.KeySize(cipherName)),
            DeriveKey(hash, kEncoded, exchangeHash, ivLetter, SshCipher.IvSize(cipherName)),
            encrypt);
        var mac = SshCipher.CreateMac(macName,
            DeriveKey(hash, kEncoded, exchangeHash, macLetter, MacKeySize(macName)));
        return new Direction(cipher, mac, null, IsEtm(macName));
    }

    /// <summary>
    /// MAC 密钥长度。注意 96 位变体截断的只是输出,密钥仍按完整哈希长度派生
    /// (RFC 6668 明确要求与 hmac-sha1 一致),混用会直接被对端判成 Mismatched MAC。
    /// </summary>
    private static int MacKeySize(string name)
    {
        // *-etm@openssh.com 的密钥长度与同名基础算法完全一致,先剥后缀再算。
        var baseName = name.EndsWith("-etm@openssh.com", StringComparison.Ordinal)
            ? name[..^"-etm@openssh.com".Length]
            : name;
        return baseName switch
        {
            "hmac-md5" or "hmac-md5-96" => 16,
            "hmac-sha1" or "hmac-sha1-96" => 20,
            "hmac-sha2-256" => 32,
            "hmac-sha2-512" => 64,
            // OpenSSH mac.c:umac-64/128 的外部密钥都是 128 位(16 字节),只是标签长度不同。
            // umac 的基础名自带 @openssh.com,剥 "-etm@openssh.com" 后只剩 "umac-128",两种形态都要认。
            "umac-64@openssh.com" or "umac-128@openssh.com"
                or "umac-64" or "umac-128" => 16,
            _ => throw new NotSupportedException($"不支持的 MAC: {name}"),
        };
    }

    /// <summary>
    /// RFC 4253 §7.2 的密钥派生:K1 = HASH(K || H || X || session_id),
    /// 材料不够长就接着 HASH(K || H || K1 || K2 ...) 往后续。
    /// <paramref name="kEncoded"/> 已是各家算法给 K 定好的线编码(mpint 或定长 string,含长度前缀),
    /// 和交换哈希里用的是同一份字节。
    /// </summary>
    private byte[] DeriveKey(HashAlgorithmName hash, byte[] kEncoded, byte[] exchangeHash, byte letter, int size)
    {
        var material = new List<byte>(SshHash.Compute(hash, kEncoded, exchangeHash, new[] { letter }, _sessionId));
        while (material.Count < size)
            material.AddRange(SshHash.Compute(hash, kEncoded, exchangeHash, material.ToArray()));

        return material.GetRange(0, size).ToArray();
    }

    /// <summary>
    /// KEX 内读取指定类型的报文。重协商时服务端在发 KEXINIT 之前已在途的连接/认证报文(类型 >= 50)
    /// 在非严格模式下暂存回放;IGNORE/DEBUG/EXT_INFO 随时跳过;DISCONNECT 直接带上原因抛错。
    /// </summary>
    private byte[] ReadKexPacket(int expectedType, string name, bool isRekey, CancellationToken token)
    {
        while (true)
        {
            var packet = ReadPacket(token);
            if (packet.Length == 0)
                continue;

            var type = packet[0];
            if (type == expectedType)
                return packet;
            if (type == 1)
                ThrowDisconnect(packet);
            if (type == 2 || type == 4)
                continue;
            if (type == 7)
            {
                HandleExtInfo(packet);
                continue;
            }
            if (isRekey && !_strictKex && type >= 50)
            {
                DeferMessage(packet);
                continue;
            }

            throw new SshException($"期望 {name}({expectedType}),收到消息类型 {type}");
        }
    }

    private byte[] TakeDeferredOrRead(CancellationToken token)
    {
        if (_deferredMessages.Count == 0)
            return ReadPacket(token);

        var packet = _deferredMessages.Dequeue();
        _deferredBytes -= packet.Length;
        return packet;
    }

    private void DeferMessage(byte[] packet)
    {
        if (_deferredMessages.Count >= MaxDeferredMessages || _deferredBytes + packet.Length > MaxDeferredBytes)
            throw new SshException("重协商期间服务端积压的未确认报文过多,中止连接");

        _deferredMessages.Enqueue(packet);
        _deferredBytes += packet.Length;
    }

    private static void ThrowDisconnect(byte[] packet)
    {
        try
        {
            var reader = new SshReader(packet, 1);
            var reason = reader.UInt32();
            var description = reader.Text();
            reader.Text(); // language tag
            throw new SshException($"服务端主动断开连接(原因码 {reason}): {description}");
        }
        catch (InvalidDataException)
        {
            throw new SshException("服务端发来无法解析的 SSH_DISCONNECT 并断开了连接");
        }
    }

    private void HandleExtInfo(byte[] packet)
    {
        try
        {
            var reader = new SshReader(packet, 1);
            var count = reader.UInt32();
            if (count > 256)
                return;
            for (var i = 0; i < count; i++)
            {
                var name = reader.Text();
                var value = reader.String();
                if (name == "server-sig-algs")
                {
                    var list = Encoding.UTF8.GetString(value)
                        .Split(',', StringSplitOptions.RemoveEmptyEntries);
                    ServerSigAlgs = list;
                }
            }
        }
        catch (InvalidDataException ex)
        {
            Log?.Invoke($"EXT_INFO 解析忽略: {ex.Message}");
        }
    }

    // ---- 包层 ----

    private byte[] ReadPacket() => ReadPacket(CancellationToken.None);

    private byte[] ReadPacket(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        _ioLock.EnterReadLock();
        try
        {
            return ReadPacketCore(token);
        }
        finally
        {
            _ioLock.ExitReadLock();
        }
    }

    private byte[] ReadPacketCore(CancellationToken token)
    {
        if (_inAead is not null)
            return ReadPacketAead(token);
        if (_inEtm)
            return ReadPacketEtm(token);

        // --- 经典:整包(含长度字段)加密,MAC 覆盖明文 ---
        var blockSize = _inCipher?.BlockSize ?? 8;
        var headSize = _inCipher is null ? 4 : blockSize;
        var head = ReadBytes(headSize, token);
        _inCipher?.Decrypt(head, 0, head.Length);

        var packetLength = BinaryPrimitives.ReadUInt32BigEndian(head);
        if (packetLength < 5 || packetLength > MaxPacket)
            throw new SshException($"非法包长度 {packetLength},连接可能已损坏");

        var total = (int)packetLength + 4;
        if (total < head.Length)
            throw new SshException("包长度小于首个分组,连接可能已损坏");

        var plain = new byte[total];
        Buffer.BlockCopy(head, 0, plain, 0, head.Length);

        var rest = total - head.Length;
        if (rest > 0)
        {
            var body = ReadBytes(rest, token);
            _inCipher?.Decrypt(body, 0, body.Length);
            Buffer.BlockCopy(body, 0, plain, head.Length, body.Length);
        }

        var padding = plain[4];
        if (padding < 4 || padding + 5 > total)
            throw new SshException("包填充长度不合法");

        if (_inMac is not null)
        {
            var mac = ReadBytes(_inMac.Size, token);
            var expected = _inMac.Compute(_inSequence, plain, 0, plain.Length);
            if (!CryptographicOperations.FixedTimeEquals(mac, expected))
                throw new SshException("报文校验码不匹配(MAC 错误)");
        }

        _inSequence++;

        var payload = new byte[total - 5 - padding];
        Buffer.BlockCopy(plain, 5, payload, 0, payload.Length);
        if (Environment.GetEnvironmentVariable("TALOS_SSH_TRACE") == "1")
            Log?.Invoke($"[trace] seq={_inSequence} total={total} pad={padding} type={payload[0]} len={payload.Length} plain={Convert.ToHexString(plain.AsSpan(0, Math.Min(20, plain.Length)))}");
        return _inInflater is null ? payload : InflatePayload(payload);
    }

    /// <summary>AEAD(gcm/chacha):4 字节长度(gcm 明文)+ 密文 + 16 字节标签,无独立 MAC。</summary>
    private byte[] ReadPacketAead(CancellationToken token)
    {
        var aead = _inAead!;
        var seq = _inSequence;   // gcm 的 nonce 由密码器内部计数器决定,此值仅为 trace/接口保留

        var wireLength = ReadBytes(4, token);
        var packetLength = aead.OpenLength(seq, wireLength);
        if (packetLength < 1 || packetLength > MaxPacket)
            throw new SshException($"非法 AEAD 包长度 {packetLength},连接可能已损坏");

        var ciphertext = ReadBytes(packetLength, token);
        var tag = ReadBytes(aead.TagSize, token);
        var body = aead.OpenBody(seq, wireLength, ciphertext, tag);

        var padding = body[0];
        var payloadLength = packetLength - 1 - padding;
        if (padding < 4 || payloadLength < 1)
            throw new SshException("AEAD 包填充长度不合法");

        var payload = new byte[payloadLength];
        Buffer.BlockCopy(body, 1, payload, 0, payloadLength);

        _inSequence++;
        if (Environment.GetEnvironmentVariable("TALOS_SSH_TRACE") == "1")
            Log?.Invoke($"[trace] aead seq={seq} plen={packetLength} pad={padding} type={payload[0]} len={payload.Length}");
        return _inInflater is null ? payload : InflatePayload(payload);
    }

    /// <summary>ETM:长度字段明文,密文区为分组整数倍,MAC 覆盖 序号||明文长度||密文。</summary>
    private byte[] ReadPacketEtm(CancellationToken token)
    {
        var cipher = _inCipher!;
        var mac = _inMac!;

        var wireLength = ReadBytes(4, token);            // 明文长度,不加密
        var packetLength = (int)BinaryPrimitives.ReadUInt32BigEndian(wireLength);
        if (packetLength < 16 || packetLength % cipher.BlockSize != 0)
            throw new SshException($"非法 ETM 包长度 {packetLength},连接可能已损坏");

        var ciphertext = ReadBytes(packetLength, token); // 加密区:padding_length||payload||padding
        var macValue = ReadBytes(mac.Size, token);

        // MAC 覆盖的是密文(线上原样),要在解密之前算。
        var macInput = new byte[4 + ciphertext.Length];
        Buffer.BlockCopy(wireLength, 0, macInput, 0, 4);
        Buffer.BlockCopy(ciphertext, 0, macInput, 4, ciphertext.Length);
        var expected = mac.Compute(_inSequence, macInput, 0, macInput.Length);
        if (!CryptographicOperations.FixedTimeEquals(macValue, expected))
            throw new SshException("报文校验码不匹配(ETM MAC 错误)");

        cipher.Decrypt(ciphertext, 0, ciphertext.Length);

        var padding = ciphertext[0];
        var payloadLength = packetLength - 1 - padding;
        if (padding < 4 || payloadLength < 1)
            throw new SshException("ETM 包填充长度不合法");

        var payload = new byte[payloadLength];
        Buffer.BlockCopy(ciphertext, 1, payload, 0, payloadLength);

        _inSequence++;
        if (Environment.GetEnvironmentVariable("TALOS_SSH_TRACE") == "1")
            Log?.Invoke($"[trace] etm seq={_inSequence} plen={packetLength} pad={padding} type={payload[0]} len={payload.Length}");
        return _inInflater is null ? payload : InflatePayload(payload);
    }

    private void WritePacket(byte[] payload) => WritePacket(payload, CancellationToken.None);

    private void WritePacket(byte[] payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Environment.GetEnvironmentVariable("TALOS_SSH_TRACE") == "1")
            Log?.Invoke($"[trace] out seq={_outSequence} type={payload[0]} len={payload.Length} plain={Convert.ToHexString(payload.AsSpan(0, Math.Min(24, payload.Length)))}");

        // 压缩发生在加密之前、trace 之后:日志里始终能看到明文类型和长度。
        if (_outDeflater is not null)
            payload = _outDeflater.Compress(payload);

        if (_outAead is not null)
        {
            WritePacketAead(payload, token);
            return;
        }
        if (_outEtm)
        {
            WritePacketEtm(payload, token);
            return;
        }

        // --- 经典:整包(含长度字段)加密,MAC 覆盖明文 ---
        var blockSize = _outCipher?.BlockSize ?? 8;
        var padding = blockSize - (payload.Length + 5) % blockSize;
        if (padding < 4)
            padding += blockSize;

        var length = payload.Length + padding + 1;
        var packet = new byte[4 + length];
        BinaryPrimitives.WriteUInt32BigEndian(packet, (uint)length);
        packet[4] = (byte)padding;
        Buffer.BlockCopy(payload, 0, packet, 5, payload.Length);
        RandomNumberGenerator.Fill(packet.AsSpan(5 + payload.Length, padding));

        var mac = _outMac?.Compute(_outSequence, packet, 0, packet.Length);
        _outCipher?.Encrypt(packet, 0, packet.Length);

        WriteStream(packet, 0, packet.Length, token);
        if (mac is not null)
            WriteStream(mac, 0, mac.Length, token);
        FlushStream(token);
        _outSequence++;
    }

    private void WritePacketAead(byte[] payload, CancellationToken token)
    {
        var aead = _outAead!;
        // 加密区 = padding_length||payload||padding,为分组整数倍(不含 4 字节长度字段)。
        var padding = aead.BlockSize - (payload.Length + 1) % aead.BlockSize;
        if (padding < 4)
            padding += aead.BlockSize;
        var packetLength = payload.Length + padding + 1;

        var body = new byte[packetLength];
        body[0] = (byte)padding;
        Buffer.BlockCopy(payload, 0, body, 1, payload.Length);
        RandomNumberGenerator.Fill(body.AsSpan(1 + payload.Length, padding));

        var seq = _outSequence;   // gcm 的 nonce 由密码器内部计数器决定,此值仅为 trace/接口保留
        var wireLength = aead.SealLength(seq, packetLength);
        var (ciphertext, tag) = aead.SealBody(seq, wireLength, body);

        WriteStream(wireLength, 0, wireLength.Length, token);
        WriteStream(ciphertext, 0, ciphertext.Length, token);
        WriteStream(tag, 0, tag.Length, token);
        FlushStream(token);

        _outSequence++;
    }

    private void WritePacketEtm(byte[] payload, CancellationToken token)
    {
        var cipher = _outCipher!;
        var mac = _outMac!;
        var blockSize = cipher.BlockSize;
        // 加密区分组对齐(不含长度字段);长度字段明文在线并计入 MAC。
        var padding = blockSize - (payload.Length + 1) % blockSize;
        if (padding < 4)
            padding += blockSize;
        var length = payload.Length + padding + 1;

        var encrypted = new byte[length];
        encrypted[0] = (byte)padding;
        Buffer.BlockCopy(payload, 0, encrypted, 1, payload.Length);
        RandomNumberGenerator.Fill(encrypted.AsSpan(1 + payload.Length, padding));
        cipher.Encrypt(encrypted, 0, encrypted.Length);

        var wireLength = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(wireLength, (uint)length);

        var macInput = new byte[4 + encrypted.Length];
        Buffer.BlockCopy(wireLength, 0, macInput, 0, 4);
        Buffer.BlockCopy(encrypted, 0, macInput, 4, encrypted.Length);
        var macValue = mac.Compute(_outSequence, macInput, 0, macInput.Length);

        WriteStream(wireLength, 0, 4, token);
        WriteStream(encrypted, 0, encrypted.Length, token);
        WriteStream(macValue, 0, macValue.Length, token);
        FlushStream(token);
        _outSequence++;
    }

    private byte[] ReadBytes(int count, CancellationToken token)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = ReadStream(buffer, offset, count - offset, token);
            if (read <= 0)
                throw new SshException("连接已被对端关闭");
            offset += read;
        }
        return buffer;
    }

    private int ReadStream(byte[] buffer, int offset, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            // SSH 包头必须精确读入调用方缓冲区。NetworkStream 的 Memory 重载在部分运行时/链路上
            // 会同步完成却返回零写入,包层随后会把全零缓冲误判成报文;同步 Read 保留取消注册的
            // Abort 关流语义,不会把阻塞读取变成不可取消。
            var read = _stream.Read(buffer, offset, count);
            if (read <= 0)
                token.ThrowIfCancellationRequested();
            return read;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    private void WriteStream(byte[] buffer, int offset, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            _stream.WriteAsync(buffer.AsMemory(offset, count), token).GetAwaiter().GetResult();
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    private void FlushStream(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            _stream.FlushAsync(token).GetAwaiter().GetResult();
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(SshTransport));
    }

    /// <summary>立即作废传输层并关闭底层流;清理密码器最多等待给定时间。</summary>
    public void Abort(TimeSpan cleanupTimeout)
    {
        _disposed = true;

        // 先关流:卡在 ReadBytes/Write 的线程据此退出。这里绝不等待 _gate。
        try
        {
            _stream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 断开时对端往往已经走了,这里不需要上报
        }

        if (Volatile.Read(ref _resourcesReleased) != 0)
            return;

        var budget = Stopwatch.StartNew();
        if (!Monitor.TryEnter(_gate, Remaining(budget, cleanupTimeout)))
            return;
        try
        {
            if (!_ioLock.TryEnterWriteLock(Remaining(budget, cleanupTimeout)))
                return;
            try
            {
                if (Interlocked.Exchange(ref _resourcesReleased, 1) != 0)
                    return;

                // 只有所有读线程都离开包层后才释放密码器,避免边解密边拆句柄。
                _inCipher?.Dispose();
                _outCipher?.Dispose();
                _inAead?.Dispose();
                _outAead?.Dispose();
                _inInflater?.Dispose();
                _outDeflater?.Dispose();
                _inInflater = null;
                _outDeflater = null;
                _inCipher = null;
                _outCipher = null;
                _inAead = null;
                _outAead = null;
            }
            finally
            {
                _ioLock.ExitWriteLock();
            }
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    private static TimeSpan Remaining(Stopwatch budget, TimeSpan timeout)
    {
        var left = timeout - budget.Elapsed;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    public void Dispose() => Abort(TimeSpan.FromSeconds(2));
}
