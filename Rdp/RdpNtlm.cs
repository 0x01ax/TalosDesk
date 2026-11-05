using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>NTLM 的协商标志(MS-NLMP 2.2.2.5)。只列我们真正用到的。</summary>
[Flags]
public enum NtlmFlags : uint
{
    Unicode = 0x00000001,
    Oem = 0x00000002,
    RequestTarget = 0x00000004,
    Sign = 0x00000010,
    Seal = 0x00000020,
    Ntlm = 0x00000200,
    AlwaysSign = 0x00008000,
    ExtendedSessionSecurity = 0x00080000,
    TargetInfo = 0x00800000,

    /// <summary>声明「我带 Version 字段,也算 MIC」。这一位直接把服务端的时序改了。</summary>
    Version = 0x02000000,

    Negotiate128 = 0x20000000,
    KeyExchange = 0x40000000,
    Negotiate56 = 0x80000000,
}

/// <summary>
/// 探针用:最终会话密钥和四把方向密钥的取法。生产路径永远是 Derived。
/// 之所以留这几个口子,是因为「服务端收了 Type3 却解不开密封」有两种完全不同的原因:
/// 密钥本身没对齐,或者密钥对了但签名/密钥流的排法不对。本地对照台要能把它们分开。
/// </summary>
public enum NtlmKeyLayout
{
    /// <summary>实测定下来的取法:方向密钥 = MD5(最终会话密钥 ‖ 固定后缀),
    /// 四条后缀按「谁发」命名。本地回环里让系统 SSPI 自己当客户端封两段字节,
    /// 只有这一种能同时把两个方向的密文解回明文、并把签名里那 8 字节摘要对上。
    /// MS-NLMP 3.1.4.1 文字写的是 HMAC_MD5(见 HmacMagics),但 Windows 实际不是这么算的。</summary>
    Derived,

    /// <summary>照文档字面读:方向密钥 = HMAC_MD5(最终会话密钥, 固定后缀)。留着对拷。</summary>
    HmacMagics,

    /// <summary>两条后缀对调:密封后缀喂 HMAC,签名后缀喂 RC4。</summary>
    SwappedMagics,

    /// <summary>不派生,最终会话密钥同时当签名钥和密封钥。</summary>
    RawKey,

    /// <summary>不参与密钥交换,直接用会话基钥当最终密钥再派生(Type3 里也不带加密随机数)。</summary>
    SessionBase,

    /// <summary>方向反过来:发送用 server-to-client 后缀。NTLM 文档里密钥是按「谁发」命名的,
    /// 但 winpr 的 ntlm_reset_cipher_state 里 Send 用的是 Recv 那把,这种矛盾只能实测定。</summary>
    Inverted,
}

/// <summary>
/// NTLMv2 客户端。
///
/// CredSSP 只用到「协商 → 挑战 → 认证 → 用会话密钥密封」这一条路;Kerberos、域控、
/// MIC 通道绑定都不涉及 —— 我们跑的是一条 TLS 隧道,身份验证之后的机密性由 TLS 保证,
/// NTLM 这一层的密封只是为了把 pubKeyAuth / 凭据塞进 TSRequest。
///
/// 密封的字节布局必须和 SSPI 的 EncryptMessage 一模一样,否则 Windows 服务端解不开:
///   签名(16) = version(4, 小端 1) + RC4(digest 前 8 字节) + seq(4)
///   正文 = RC4(明文)
/// 两个 RC4 调用共用同一条流,顺序是「先正文、后摘要」—— 这个顺序错了签名就永远对不上。
/// </summary>
public sealed class RdpNtlm
{
    /// <summary>客户端声明的能力。要密封,所以 KEY_EXCH / SIGN / SEAL 都必须带上。
    /// VERSION 也得带:Windows 自己的客户端就是带 Version + MIC 发的,
    /// 不带的话服务端连 SPNEGO 收尾都跟着换一种走法。</summary>
    private const NtlmFlags ClientFlags =
        NtlmFlags.Unicode | NtlmFlags.Oem | NtlmFlags.RequestTarget | NtlmFlags.Sign |
        NtlmFlags.Seal | NtlmFlags.Ntlm | NtlmFlags.AlwaysSign |
        NtlmFlags.ExtendedSessionSecurity | NtlmFlags.TargetInfo | NtlmFlags.Version |
        NtlmFlags.Negotiate128 | NtlmFlags.Negotiate56 | NtlmFlags.KeyExchange;

    private static readonly byte[] Signature = "NTLMSSP\0"u8.ToArray();

    private readonly string _user;
    private readonly string _domain;
    private readonly string _password;
    private readonly string _workstation;

    private Rc4? _sendSeal;
    private Rc4? _recvSeal;
    private byte[] _sessionKey = [];
    private byte[] _sessionBaseKey = [];
    private byte[] _negotiateMessage = [];
    private byte[] _sendSignKey = [];
    private byte[] _recvSignKey = [];
    private byte[] _sendSealKey = [];
    private byte[] _recvSealKey = [];
    private uint _sendSequence;
    private uint _recvSequence;

    /// <summary>
    /// 关掉 MS-NLMP 3.1.4.1 的密钥派生,直接把最终会话密钥当签名钥/密封钥用。
    /// 只给探针做对照实验,生产路径永远是 false。
    /// </summary>
    public bool RawSessionKeys { get; set; }

    /// <summary>探针开关:密钥取法。生产路径不动这个,默认 Derived。</summary>
    public NtlmKeyLayout Keys { get; set; }

    /// <summary>
    /// 探针开关:直接指定 Type 1 的协商标志。Windows 自己的客户端那份是 0xE20882B7,
    /// 和服务端后面走哪一条 SPNEGO 收尾时序直接相关,所以值得单独试。
    /// </summary>
    public uint? Type1Flags { get; set; }

    /// <summary>探针开关:建好发送 RC4 后先空转几字节,模拟密钥流已经被别的签名吃掉一段。</summary>
    public int PreAdvanceSendRc4 { get; set; }

    /// <summary>
    /// 目标服务名。CredSSP 下就是 {@code TERMSRV/主机名}。
    ///
    /// 填了就会把它以 MsvAvTargetName 追加进 NTLMv2 的目标信息,并顺带置上
    /// MsvAvFlags 的「认证包带 MIC」那一位置 2。Windows 自己的客户端两份都带,
    /// 服务端就是看 MsvAvFlags 这一位决定要不要验 MIC、要不要走 SPNEGO 的
    /// mechListMIC 收尾时序 —— 不带的话服务端直接给 accept_completed。
    /// </summary>
    public string? ServicePrincipalName { get; set; }

    /// <summary>探针开关:往目标信息里追加 MsvAvFlags(0x02 = Type3 带 MIC)。
    /// 这一位是 MIC 强制开关:置上之后服务端就会真的验 MIC,不再放过。</summary>
    public bool AppendMicFlag { get; set; } = true;

    /// <summary>探针开关:往目标信息里追加 MsvAvTargetName(服务名)。默认跟着 SPN 走。</summary>
    public bool AppendTargetName { get; set; } = true;

    /// <summary>探针开关:MIC 用最终会话密钥而不是会话基钥。生产默认 true ——
    /// 本地回环里把 Windows 自己写的 Type3 逐字节反解,只有按最终密钥算才一致。</summary>
    public bool MicWithFinalKey { get; set; } = true;

    /// <summary>
    /// 探针开关:直接指定最终会话密钥,跳过密钥交换那一步的推算。
    /// 对照台用它把「密钥对不对」和「密封排法对不对」彻底拆开:喂进去的若是
    /// 系统 SSPI 服务端上下文里查出来的权威会话密钥,那解不开就只可能是排法的锅。
    /// </summary>
    public byte[]? ProbeFinalKey { get; set; }

    /// <summary>探针开关:直接指定发送方向的两把钥匙(HMAC 用哪把、RC4 用哪把)。
    /// 密封解不开只有这两种可能:钥匙选错、或排法不对。排法已经逐行核过 winpr,
    /// 那就把「签名钥 × 密封钥」的组合全穷举一遍,让系统服务端自己说哪一对能解开。</summary>
    public void ProbeSetSendKeys(byte[] signKey, byte[] sealKey)
    {
        _sendSignKey = signKey;
        _sendSealKey = sealKey;
        _sendSeal = new Rc4(sealKey);
        _sendSequence = 0;
    }

    /// <summary>会话基钥(MS-NLMP 里的 SessionBaseKey),穷举候选密钥时要用。</summary>
    public byte[] ProbeSessionBaseKey => _sessionBaseKey;

    /// <summary>四把方向密钥,排查用(顺序:发送签名、接收签名、发送密封、接收密封)。</summary>
    public string KeyDump =>
        $"发签 {Convert.ToHexString(_sendSignKey)} / 收签 {Convert.ToHexString(_recvSignKey)} / " +
        $"发密 {Convert.ToHexString(_sendSealKey)} / 收密 {Convert.ToHexString(_recvSealKey)}";

    /// <summary>四把方向密钥的原值,本地对照台要拿它和系统服务端查出来的密钥逐字节比。</summary>
    public (byte[] SendSign, byte[] RecvSign, byte[] SendSeal, byte[] RecvSeal) DirectionalKeys
        => (_sendSignKey, _recvSignKey, _sendSealKey, _recvSealKey);

    /// <summary>服务端在 Type 2 里声明的能力,排查「到底有没有会话密钥交换」用。</summary>
    public NtlmFlags ServerFlags { get; private set; }

    /// <summary>双方与出来的最终能力,决定了最终会话密钥取哪一个。</summary>
    public NtlmFlags EffectiveFlags { get; private set; }

    /// <param name="domain">本地账户留空即可;域账户写 NetBIOS 域名。</param>
    public RdpNtlm(string user, string domain, string password, string workstation)
    {
        _user = user ?? throw new ArgumentNullException(nameof(user));
        _domain = domain ?? string.Empty;
        _password = password ?? string.Empty;
        _workstation = string.IsNullOrWhiteSpace(workstation) ? Environment.MachineName : workstation;
    }

    /// <summary>认证完成后才能密封。false 说明服务端没让协商走完。</summary>
    public bool IsAuthenticated => _sessionKey.Length > 0;

    public byte[] SessionKey => _sessionKey;

    /// <summary>NEGOTIATE_MESSAGE(Type 1)。</summary>
    public byte[] CreateNegotiate()
    {
        var domain = Encoding.Unicode.GetBytes(_domain);
        var workstation = Encoding.Unicode.GetBytes(_workstation.ToUpperInvariant());

        // 头 40 字节:签名 8 + 类型 4 + 标志 4 + 两个字段描述 16 + Version 8。
        // 注意标志在 offset 12、字段描述从 16 开始 —— 和 AUTHENTICATE 的顺序不一样,
        // 照 AUTHENTICATE 的排法写,服务端会把标志当成 DomainNameFields,直接回 INVALID_TOKEN。
        const int header = 40;
        var payloadLength = domain.Length + workstation.Length;
        var flags = Type1Flags ?? (uint)ClientFlags;

        var buffer = new byte[header + payloadLength];
        Signature.CopyTo(buffer, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12), flags);
        WriteField(buffer, 16, domain.Length, header);
        WriteField(buffer, 24, workstation.Length, header + domain.Length);
        WriteVersion(buffer, 32);

        domain.CopyTo(buffer, header);
        workstation.CopyTo(buffer, header + domain.Length);
        _negotiateMessage = buffer;
        return buffer;
    }

    /// <summary>
    /// 收到 CHALLENGE_MESSAGE(Type 2)后算出 AUTHENTICATE_MESSAGE(Type 3),
    /// 顺带把会话密钥与两个方向的 RC4 流准备好。
    /// </summary>
    public byte[] CreateAuthenticate(byte[] challenge)
    {
        if (challenge.Length < 32 || !challenge.AsSpan(0, 8).SequenceEqual(Signature))
            throw new RdpException("服务端回的 NTLM 挑战包格式不对");

        var messageType = BinaryPrimitives.ReadUInt32LittleEndian(challenge.AsSpan(8));
        if (messageType != 2)
            throw new RdpException($"NTLM 消息类型不对:期望 2(挑战),收到 {messageType}");

        var serverFlags = (NtlmFlags)BinaryPrimitives.ReadUInt32LittleEndian(challenge.AsSpan(20));
        ServerFlags = serverFlags;
        var serverChallenge = challenge.AsSpan(24, 8).ToArray();
        var targetInfo = ReadField(challenge, 40);

        // 服务端不支持 ESS 就没法按 NTLMv2 走;NLA 场景下不可能,真遇到直接报清楚。
        if ((serverFlags & NtlmFlags.ExtendedSessionSecurity) == 0)
            throw new RdpException("服务端不支持 NTLMv2(扩展会话安全),无法完成 CredSSP");

        // KEY_EXCH 只能照服务端的:它没在 Type 2 里声明,我们就得用会话基钥当最终密钥,
        // 也不能塞加密后的随机数 —— 两边对最终会话密钥的理解必须一字不差地对齐,
        // 差一点服务端就解不开后面的密封,还一声不吭地直接断 TLS。
        var keyExchange = (serverFlags & NtlmFlags.KeyExchange) != 0 && Keys != NtlmKeyLayout.SessionBase;
        var flags = (ClientFlags & serverFlags) |
                    NtlmFlags.ExtendedSessionSecurity | NtlmFlags.Unicode | NtlmFlags.Ntlm |
                    NtlmFlags.Sign | NtlmFlags.Seal |
                    (keyExchange ? NtlmFlags.KeyExchange : 0);
        EffectiveFlags = flags;

        var ntHash = Md4.Hash(Encoding.Unicode.GetBytes(_password));
        var responseKey = HmacMd5(ntHash, Encoding.Unicode.GetBytes(UserDomain));
        var clientChallenge = RandomNumberGenerator.GetBytes(8);
        var timestamp = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(timestamp, DateTime.UtcNow.ToFileTimeUtc());

        // NTLMv2 的 blob:两个版本字节 + 保留 + 时间戳 + 客户端随机 + 保留 +
        // 服务端给的目标信息 + 我们追加的目标信息 + 结束标记。
        // 服务端那份目标信息以 00 00 00 00 收尾,要往里追加就得先摘掉这个结束标记,
        // 否则服务端解到第一个空对就停了,我们补的 SPN 和标志它根本看不到。
        var blob = Der.Concat(
            [0x01, 0x01, 0x00, 0x00],
            [0x00, 0x00, 0x00, 0x00],
            timestamp,
            clientChallenge,
            [0x00, 0x00, 0x00, 0x00],
            TrimAvPairs(targetInfo),
            BuildExtraAvPairs(),
            [0x00, 0x00, 0x00, 0x00]);

        var ntProof = HmacMd5(responseKey, Der.Concat(serverChallenge, blob));
        var ntResponse = Der.Concat(ntProof, blob);

        var lmProof = HmacMd5(responseKey, Der.Concat(serverChallenge, clientChallenge));
        var lmResponse = Der.Concat(lmProof, clientChallenge);

        var sessionBaseKey = HmacMd5(responseKey, ntProof);
        _sessionBaseKey = sessionBaseKey;

        // 最终会话密钥:协商了密钥交换就用我们自己的 16 字节随机数(用会话基钥加密后附在包里),
        // 没协商就直接用会话基钥。
        byte[] finalKey;
        byte[] encryptedRandomKey;
        if (keyExchange)
        {
            var exportedKey = RandomNumberGenerator.GetBytes(16);
            finalKey = exportedKey;
            encryptedRandomKey = new Rc4(sessionBaseKey).Run(exportedKey);
        }
        else
        {
            finalKey = sessionBaseKey;
            encryptedRandomKey = [];
        }

        _sessionKey = ProbeFinalKey is { Length: > 0 } probeKey ? probeKey : finalKey;

        // 签名用签名钥、RC4 用密封钥,四个方向各自一把 —— 直接拿会话密钥原值是不对的。
        (_sendSignKey, _recvSignKey, _sendSealKey, _recvSealKey) = Keys switch
        {
            NtlmKeyLayout.RawKey => (finalKey, finalKey, finalKey, finalKey),
            // 探针:把两条后缀的作用对调,看 Windows 到底认哪一种。
            NtlmKeyLayout.SwappedMagics => (DeriveKey(finalKey, ClientSealingMagic), DeriveKey(finalKey, ServerSealingMagic),
                DeriveKey(finalKey, ClientSigningMagic), DeriveKey(finalKey, ServerSigningMagic)),
            // 探针:文档字面的 HMAC 派生,只用作对照。
            NtlmKeyLayout.HmacMagics => (HmacMd5(finalKey, ClientSigningMagic), HmacMd5(finalKey, ServerSigningMagic),
                HmacMd5(finalKey, ClientSealingMagic), HmacMd5(finalKey, ServerSealingMagic)),
            // 探针:把发送和接收两方向对调。
            NtlmKeyLayout.Inverted => (DeriveKey(finalKey, ServerSigningMagic), DeriveKey(finalKey, ClientSigningMagic),
                DeriveKey(finalKey, ServerSealingMagic), DeriveKey(finalKey, ClientSealingMagic)),
            _ => ComputeDirectionalKeys(finalKey),
        };
        if (RawSessionKeys)
            (_sendSignKey, _recvSignKey, _sendSealKey, _recvSealKey) = (finalKey, finalKey, finalKey, finalKey);

        _sendSeal = new Rc4(_sendSealKey);
        _recvSeal = new Rc4(_recvSealKey);
        if (PreAdvanceSendRc4 > 0)
            _sendSeal.Process(new byte[PreAdvanceSendRc4]);
        _sendSequence = 0;
        _recvSequence = 0;

        var domain = Encoding.Unicode.GetBytes(_domain);
        var user = Encoding.Unicode.GetBytes(_user);
        var workstation = Encoding.Unicode.GetBytes(_workstation.ToUpperInvariant());

        // 88 字节头:签名 8 + 类型 4 + 六个字段描述 48 + 标志 4 + Version 8 + MIC 16。
        // 六个字段描述的顺序是 MS-NLMP 2.2.1.3 写死的:LM 响应、NT 响应、域、用户、
        // 工作站、会话密钥 —— 不是我们手里这六个变量的自然顺序,排错了服务端会在
        // UserNameFields 里读到 NT 响应的头几个字节,直接报「用户名或口令不对」。
        const int header = 88;
        var offset = header;
        var parts = new List<byte[]>(6) { lmResponse, ntResponse, domain, user, workstation, encryptedRandomKey };
        var positions = new int[6];
        for (var i = 0; i < parts.Count; i++)
        {
            positions[i] = offset;
            offset += parts[i].Length;
        }

        var message = new byte[offset];
        Signature.CopyTo(message, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8), 3);
        for (var i = 0; i < 6; i++)
            WriteField(message, 12 + i * 8, parts[i].Length, positions[i]);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(60), (uint)flags);
        WriteVersion(message, 64);

        for (var i = 0; i < 6; i++)
            parts[i].CopyTo(message, positions[i]);

        // MIC(MS-NLMP 3.1.4.1.1):用会话基钥对「协商包 + 挑战包 + 认证包」做 HMAC-MD5,
        // 算的时候认证包里那 16 字节 MIC 留全零 —— 这就是为什么先算再写回。
        // 服务端看到 Version 就一定会验这一个,它是后面 SPNEGO 收尾时序的开关。
        // 服务端看到 MsvAvFlags 的 0x02 就一定会验这一个,它是后面 SPNEGO 收尾时序的开关。
        var mic = HmacMd5(MicWithFinalKey ? finalKey : sessionBaseKey,
            Der.Concat(_negotiateMessage, challenge, message));
        mic.CopyTo(message, 72);
        return message;
    }

    /// <summary>Version 字段:主/次/Build + 保留 3 字节 + NTLM 修订号。照 Windows 10 19041 写。</summary>
    private static void WriteVersion(byte[] buffer, int offset)
    {
        buffer[offset] = 10;
        buffer[offset + 1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset + 2), 19041);
        buffer[offset + 7] = 15;
    }

    /// <summary>
    /// 要追加到目标信息尾巴上的 AV 对:MsvAvFlags(0x0006)= 0x00000002 表示
    /// 「认证包里带 MIC」,再加上 MsvAvTargetName(0x0009)= 服务名。
    /// </summary>
    private byte[] BuildExtraAvPairs()
    {
        var parts = new List<byte[]>(2);
        if (AppendMicFlag)
            parts.Add(AvPair(0x0006, [0x02, 0x00, 0x00, 0x00]));
        if (AppendTargetName && !string.IsNullOrEmpty(ServicePrincipalName))
            parts.Add(AvPair(0x0009, Encoding.Unicode.GetBytes(ServicePrincipalName)));

        return parts.Count == 0 ? [] : Der.Concat([.. parts]);
    }

    private static byte[] AvPair(ushort id, byte[] value)
    {
        var buffer = new byte[4 + value.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0), id);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2), (ushort)value.Length);
        value.CopyTo(buffer, 4);
        return buffer;
    }

    /// <summary>AV 列表以「id 0 + 长度 0」四个零字节收尾,追加之前先把它摘掉。</summary>
    private static byte[] TrimAvPairs(byte[] avPairs)
    {
        if (avPairs.Length >= 4 && avPairs[^4] == 0 && avPairs[^3] == 0 && avPairs[^2] == 0 && avPairs[^1] == 0)
            return avPairs[..(avPairs.Length - 4)];

        return avPairs;
    }

    /// <summary>
    /// mechListMIC(MS-SPNG):只签名不加密,对应 SSPI 的 MakeSignature。
    ///
    /// 和 Seal 共用同一条发送 RC4 流,区别是只有 8 字节摘要过流、正文不过,
    /// 所以调过一次之后同一方向上的下一次 Seal 接在后面继续用这条流。
    /// </summary>
    public byte[] Sign(ReadOnlySpan<byte> data)
    {
        if (_sendSeal is null)
            throw new RdpException("NTLM 还没认证完,不能签名");

        var digest = HmacMd5(_sendSignKey, Der.Concat(SequenceBytes(_sendSequence), data.ToArray()));
        var head = digest.AsSpan(0, 8).ToArray();
        _sendSeal.Process(head);

        var signature = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(signature.AsSpan(0), 1);
        head.CopyTo(signature, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(signature.AsSpan(12), _sendSequence);
        _sendSequence++;
        return signature;
    }

    /// <summary>把发送方向重新对齐到指定序列号:RC4 流重建,序列号归位。</summary>
    public void ResetSeal(uint sequence)
    {
        if (_sessionKey.Length == 0)
            throw new RdpException("NTLM 还没认证完,不能复位");

        _sendSeal = new Rc4(_sendSealKey);
        _sendSequence = sequence;
    }

    /// <summary>只改发送序列号,不动 RC4 流。</summary>
    public void SetSendSequence(uint sequence) => _sendSequence = sequence;

    private (Rc4 Seal, uint Sequence)? _sealSnapshot;
    private (Rc4 Seal, uint Sequence)? _recvSnapshot;

    /// <summary>
    /// MS-SPNG「NTLM RC4 Key State for MechListMIC and First Signed Message」:
    /// mechListMIC 占用的那份密钥流状态**不带走** —— 服务端生成完 MIC 就把句柄还原,
    /// 所以它随后签给应用的第一条消息(pubKeyAuth 回显)用的还是同一格密钥流、同一个序列号;
    /// 它验我们那份 mechListMIC 时同样把接收句柄还原。两边签/验 MIC 都不许推进密钥流。
    /// 先 Snapshot 再 Restore 即可精确回到签名前的状态(不依赖序列号是不是 0)。
    /// </summary>
    public void SnapshotSendSeal() =>
        _sealSnapshot = (_sendSeal?.Clone()!, _sendSequence);

    public void RewindSendSeal()
    {
        if (_sealSnapshot is null)
            throw new RdpException("NTLM 没先快照,不能回卷发送密钥流");

        _sendSeal = _sealSnapshot.Value.Seal.Clone();
        _sendSequence = _sealSnapshot.Value.Sequence;
        _sealSnapshot = null;
    }

    /// <summary>接收方向同理:验完服务端那份 mechListMIC 之后把流和序列号退回去。</summary>
    public void SnapshotRecvSeal() =>
        _recvSnapshot = (_recvSeal?.Clone()!, _recvSequence);

    public void RewindRecvSeal()
    {
        if (_recvSnapshot is null)
            throw new RdpException("NTLM 没先快照,不能回卷接收密钥流");

        _recvSeal = _recvSnapshot.Value.Seal.Clone();
        _recvSequence = _recvSnapshot.Value.Sequence;
        _recvSnapshot = null;
    }

    /// <summary>把明文封成「签名 + 密文」,对应 SSPI 的 EncryptMessage。</summary>
    public byte[] Seal(ReadOnlySpan<byte> plaintext)
    {
        if (_sendSeal is null)
            throw new RdpException("NTLM 还没认证完,不能密封");

        var data = plaintext.ToArray();
        var digest = HmacMd5(_sendSignKey, Der.Concat(SequenceBytes(_sendSequence), data));

        _sendSeal.Process(data);
        var head = digest.AsSpan(0, 8).ToArray();
        _sendSeal.Process(head);

        var signature = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(signature.AsSpan(0), 1);
        head.CopyTo(signature, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(signature.AsSpan(12), _sendSequence);
        _sendSequence++;

        return Der.Concat(signature, data);
    }

    /// <summary>解开「签名 + 密文」,对应 SSPI 的 DecryptMessage。签名对不上就抛。</summary>
    public byte[] Unseal(byte[] sealedData)
    {
        if (_recvSeal is null)
            throw new RdpException("NTLM 还没认证完,不能解封");

        if (sealedData.Length < 16)
            throw new RdpException($"CredSSP 密文太短({sealedData.Length} 字节)");

        var data = sealedData.AsSpan(16).ToArray();

        // RC4 流是「先正文、后摘要」,所以解密正文之后再拿同一把钥匙流解签名里的那 8 字节。
        _recvSeal.Process(data);
        var digest = HmacMd5(_recvSignKey, Der.Concat(SequenceBytes(_recvSequence), data));
        var head = digest.AsSpan(0, 8).ToArray();
        _recvSeal.Process(head);

        var expected = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(0), 1);
        head.CopyTo(expected, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(12), _recvSequence);

        if (!sealedData.AsSpan(0, 16).SequenceEqual(expected))
            throw new RdpException("CredSSP 密文签名校验失败(会话密钥不一致)");

        _recvSequence++;
        return data;
    }

    /// <summary>
    /// 验对端的只签名不加密报文(对应 SSPI 的 VerifySignature),就是服务端那一份 mechListMIC。
    ///
    /// 重点不只是「对不对」:签名占了一个序列号,还让接收方向的 RC4 流走了 8 字节。
    /// 跳过不验,后面解 pubKeyAuth 的序列号和密钥流就会全错。
    /// </summary>
    public bool Verify(byte[] data, byte[] signature)
    {
        if (signature.Length < 16)
            return false;

        var expected = ComputeRecvSignature(data, advance: true);
        return expected.AsSpan().SequenceEqual(signature);
    }

    /// <summary>
    /// 只对答案、不推进接收流。服务端那 16 字节 MIC 到底签在哪串字节上,MS-SPNG 的文字
    /// 和各家实现不一致,得把候选逐个试一遍 —— 试中的那种写法才是要照抄的。
    /// 用克隆的密钥流是因为试错不能把真的接收流走脏,否则后面每一包都对不上。
    /// </summary>
    public bool TryVerify(byte[] data, byte[] signature) =>
        signature.Length >= 16 &&
        ComputeRecvSignature(data, advance: false).AsSpan().SequenceEqual(signature);

    /// <summary>按当前序列号算出「这一包应该长什么样的 16 字节签名」;advance 为真时同步走流和序列号。</summary>
    private byte[] ComputeRecvSignature(byte[] data, bool advance)
    {
        if (_recvSeal is null)
            throw new RdpException("NTLM 还没认证完,不能验签");

        var digest = HmacMd5(_recvSignKey, Der.Concat(SequenceBytes(_recvSequence), data));
        var head = digest.AsSpan(0, 8).ToArray();
        var stream = advance ? _recvSeal : _recvSeal.Clone();
        stream.Process(head);

        var expected = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(0), 1);
        head.CopyTo(expected, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(12), _recvSequence);
        if (advance)
            _recvSequence++;

        return expected;
    }

    /// <summary>接收方向当前的序列号,扫描候选签名时要一起打出来才对得上账。</summary>
    public uint RecvSequence => _recvSequence;

    /// <summary>NTLMv2 里参与哈希的「用户名 + 域」,用户名要转大写。</summary>
    private string UserDomain => _user.ToUpperInvariant() + _domain;

    /// <summary>NTOWFv2(MS-NLMP 3.3.2)。自检和排查用,不进生产路径。</summary>
    public static byte[] ComputeResponseKey(string user, string domain, string password)
    {
        var ntHash = Md4.Hash(Encoding.Unicode.GetBytes(password ?? string.Empty));
        return HmacMd5(ntHash, Encoding.Unicode.GetBytes((user ?? string.Empty).ToUpperInvariant() + (domain ?? string.Empty)));
    }

    /// <summary>NT 单向哈希(MD4(UTF-16LE(口令)))。</summary>
    public static byte[] ComputeNtHash(string password) => Md4.Hash(Encoding.Unicode.GetBytes(password ?? string.Empty));

    // MS-NLMP 3.1.4.1 的四条固定后缀。结尾的 \0 参与哈希,一个都不能少。
    private static readonly byte[] ClientSigningMagic = "session key to client-to-server signing key magic constant\0"u8.ToArray();
    private static readonly byte[] ServerSigningMagic = "session key to server-to-client signing key magic constant\0"u8.ToArray();
    private static readonly byte[] ClientSealingMagic = "session key to client-to-server sealing key magic constant\0"u8.ToArray();
    private static readonly byte[] ServerSealingMagic = "session key to server-to-client sealing key magic constant\0"u8.ToArray();

    /// <summary>
    /// 从最终会话密钥派四个方向密钥:发送签名钥、接收签名钥、发送密封钥、接收密封钥。
    /// 签名钥喂 HMAC-MD5,密封钥喂 RC4,两组是不同的固定后缀,所以值也不一样。
    ///
    /// 派生本身是 MD5(密钥 ‖ 后缀) 而不是文档写的 HMAC —— 这是本地回环实测的结论:
    /// 让系统 SSPI 自己当客户端和服务端各封一份已知明文,四个方向只有这一种取法
    /// 能把密文解回明文,并且把签名里那 8 字节 RC4 后的摘要逐字节对上。
    /// </summary>
    private static (byte[] SendSign, byte[] RecvSign, byte[] SendSeal, byte[] RecvSeal) ComputeDirectionalKeys(byte[] final)
        => (DeriveKey(final, ClientSigningMagic), DeriveKey(final, ServerSigningMagic),
            DeriveKey(final, ClientSealingMagic), DeriveKey(final, ServerSealingMagic));

    private static byte[] DeriveKey(byte[] key, byte[] magic) => MD5.HashData(Der.Concat(key, magic));

    private static byte[] SequenceBytes(uint sequence)
    {
        var raw = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(raw, sequence);
        return raw;
    }

    private static void WriteField(byte[] buffer, int offset, int length, int dataOffset)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset), (ushort)length);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset + 2), (ushort)length);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 4), (uint)dataOffset);
    }

    /// <summary>读一个「长度/长度/偏移」描述指向的负载;越界或为空都返回空数组。</summary>
    private static byte[] ReadField(byte[] message, int offset)
    {
        if (offset + 8 > message.Length)
            return [];

        var length = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(offset));
        var dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(offset + 4));
        if (length == 0 || dataOffset + length > message.Length)
            return [];

        return message.AsSpan((int)dataOffset, length).ToArray();
    }

    /// <summary>四条固定后缀的原值,对照台需要自己算一份候选密钥来做逐字节比对。</summary>
    internal static byte[] ClientSigningMagicBytes => ClientSigningMagic;
    internal static byte[] ServerSigningMagicBytes => ServerSigningMagic;
    internal static byte[] ClientSealingMagicBytes => ClientSealingMagic;
    internal static byte[] ServerSealingMagicBytes => ServerSealingMagic;
    internal static byte[] Hmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data) => HMACMD5.HashData(key, data);

    private static byte[] HmacMd5(byte[] key, byte[] data) => HMACMD5.HashData(key, data);
}

/// <summary>RC4。NTLM 的密封要一条连续的密钥流,所以不能每包重新初始化。</summary>
internal sealed class Rc4
{
    private readonly byte[] _state = new byte[256];
    private int _i;
    private int _j;

    public Rc4(ReadOnlySpan<byte> key)
    {
        if (key.Length == 0)
            throw new RdpException("RC4 密钥不能为空");

        for (var i = 0; i < 256; i++)
            _state[i] = (byte)i;

        int j = 0;
        for (var i = 0; i < 256; i++)
        {
            j = (j + _state[i] + key[i % key.Length]) & 0xFF;
            (_state[i], _state[j]) = (_state[j], _state[i]);
        }
    }

    public void Process(Span<byte> data)
    {
        for (var k = 0; k < data.Length; k++)
        {
            _i = (_i + 1) & 0xFF;
            _j = (_j + _state[_i]) & 0xFF;
            (_state[_i], _state[_j]) = (_state[_j], _state[_i]);
            data[k] ^= _state[(_state[_i] + _state[_j]) & 0xFF];
        }
    }

    public byte[] Run(ReadOnlySpan<byte> data)
    {
        var copy = data.ToArray();
        Process(copy);
        return copy;
    }

    /// <summary>复制一份当前密钥流状态。试探式的签名比对要用它,不能把真流走脏。</summary>
    public Rc4 Clone() => new(this);

    private Rc4(Rc4 source)
    {
        Buffer.BlockCopy(source._state, 0, _state, 0, _state.Length);
        _i = source._i;
        _j = source._j;
    }
}

/// <summary>
/// MD4(RFC 1320)。NTLM 的 NT 哈希是这个算法,而 .NET 从 3.0 起只留了 MD5,
/// 自己写一份比引一个只为 16 字节哈希的库划算。
/// </summary>
internal static class Md4
{
    public static byte[] Hash(ReadOnlySpan<byte> input)
    {
        var length = input.Length;
        var padded = new byte[((length + 8) / 64 + 1) * 64];
        input.CopyTo(padded);
        padded[length] = 0x80;
        BinaryPrimitives.WriteUInt64LittleEndian(padded.AsSpan(padded.Length - 8), (ulong)length * 8);

        uint a = 0x67452301, b = 0xEFCDAB89, c = 0x98BADCFE, d = 0x10325476;

        for (var block = 0; block < padded.Length; block += 64)
        {
            var x = new uint[16];
            for (var i = 0; i < 16; i++)
                x[i] = BinaryPrimitives.ReadUInt32LittleEndian(padded.AsSpan(block + i * 4));

            var (aa, bb, cc, dd) = (a, b, c, d);

            // 三轮:先 F/K1,再 G/K2,最后 H/K3。每轮 16 步。
            for (var i = 0; i < 16; i++)
            {
                var k = i;
                var s = R1[i];
                a = Rol(a + F(b, c, d) + x[k], s);
                (a, b, c, d) = (d, a, b, c);
            }

            for (var i = 0; i < 16; i++)
            {
                var k = (i % 4) * 4 + i / 4;
                var s = R2[i];
                a = Rol(a + G(b, c, d) + x[k] + 0x5A827999u, s);
                (a, b, c, d) = (d, a, b, c);
            }

            int[] order3 = [0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15];
            for (var i = 0; i < 16; i++)
            {
                var k = order3[i];
                var s = R3[i];
                a = Rol(a + H(b, c, d) + x[k] + 0x6ED9EBA1u, s);
                (a, b, c, d) = (d, a, b, c);
            }

            a += aa;
            b += bb;
            c += cc;
            d += dd;
        }

        var result = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0), a);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), b);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), c);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), d);
        return result;
    }

    private static readonly int[] R1 = [3, 7, 11, 19, 3, 7, 11, 19, 3, 7, 11, 19, 3, 7, 11, 19];
    private static readonly int[] R2 = [3, 5, 9, 13, 3, 5, 9, 13, 3, 5, 9, 13, 3, 5, 9, 13];
    private static readonly int[] R3 = [3, 9, 11, 15, 3, 9, 11, 15, 3, 9, 11, 15, 3, 9, 11, 15];

    private static uint F(uint x, uint y, uint z) => (x & y) | (~x & z);
    private static uint G(uint x, uint y, uint z) => (x & y) | (x & z) | (y & z);
    private static uint H(uint x, uint y, uint z) => x ^ y ^ z;
    private static uint Rol(uint value, int bits) => (value << bits) | (value >> (32 - bits));
}
