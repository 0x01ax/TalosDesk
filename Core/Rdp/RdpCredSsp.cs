using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>TSRequest 里服务端有可能带回来的东西(MS-CSSP 2.2.1.1)。</summary>
public sealed class TsRequest
{
    public int Version { get; init; }

    /// <summary>SPNEGO 令牌。第一轮是 NegTokenInit,后面都是 NegTokenResp。</summary>
    public byte[]? NegoToken { get; init; }

    public byte[]? AuthInfo { get; init; }

    public byte[]? PubKeyAuth { get; init; }

    /// <summary>0 表示这段成功;非 0 是 NTSTATUS(登录失败、密码过期之类)。</summary>
    public int ErrorCode { get; init; }

    public byte[]? ClientNonce { get; init; }
}

/// <summary>
/// CredSSP(NLA)客户端。
///
/// 整段跑在 TLS 之上,报文是裸的 DER(没有 TPKT 头),顺序固定:
///   ① 客户端发 NTLM 协商,服务端回挑战
///   ② 客户端发 NTLM 认证
///   ③ 客户端发 pubKeyAuth(把 TLS 通道绑定信息用会话密钥封起来)
///   ④ 客户端发 authInfo(真正的用户名密码,同样用会话密钥封)
/// 走到这里链路就干净了,后面的 MCS 直接接着这条 TLS 隧道跑。
///
/// 版本 >= 5 的服务端用的是「绑定哈希」而不是原始公钥 —— 两边算法不一样,
/// 用错了服务端会在第三步直接断连,所以这一步要按 peerVersion 分流。
/// </summary>
public static class RdpCredSsp
{
    /// <summary>客户端声明支持的最高 CredSSP 版本,和 Windows 一致。</summary>
    private const int ClientVersion = 6;

    private const string ClientBindingMagic = "CredSSP Client-To-Server Binding Hash\0";
    private const string ServerBindingMagic = "CredSSP Server-To-Client Binding Hash\0";

    /// <summary>
    /// 绑定哈希用 SHA256 还是 SHA384(MS-CSSP 1.3.2.2:版本 5 及以上,哈希算法跟着 TLS 协商出来的
    /// 密码套件走)。SHA384 套件出 48 字节,SHA256 套件出 32 字节 —— 服务端算的和我们算的差一半,
    /// 它就直接在 TLS 层甩一个致命告警下来,连 NTSTATUS 都不给。
    /// 套件的哈希名就在枚举名尾巴上(_AES_256_GCM_SHA384),不必再维护一张对照表。
    /// </summary>
    internal static bool BindingHashUsesSha384(TlsCipherSuite suite) =>
        suite.ToString().Contains("SHA384", StringComparison.OrdinalIgnoreCase);

    internal static byte[] BindingHash(string magic, byte[] clientNonce, byte[] publicKey, bool sha384)
    {
        var payload = Der.Concat(Encoding.ASCII.GetBytes(magic), clientNonce, publicKey);
        return sha384 ? SHA384.HashData(payload) : SHA256.HashData(payload);
    }

    /// <summary>
    /// 走完 CredSSP。成功返回时 TLS 隧道里已经通过了身份验证,可以直接发 MCS 报文。
    /// </summary>
    /// <param name="domain">本地账户传空字符串。</param>
    public static void Authenticate(RdpConnection connection, string user, string domain, string password, Action<string> log) =>
        Authenticate(connection.Stream, ReadPublicKey(connection), user, domain, password, log,
            spn: SpnFor(connection.Host), cipherSuite: connection.Tls?.NegotiatedCipherSuite ?? default);

    /// <summary>带探针开关的一遍。probeVariant 只给排查用,生产路径不调这个重载。</summary>
    public static void Authenticate(RdpConnection connection, string user, string domain, string password,
        Action<string> log, int probeVariant) =>
        Authenticate(connection.Stream, ReadPublicKey(connection), user, domain, password, log, probeVariant,
            connection.ServerCertificate?.RawData, SpnFor(connection.Host),
            connection.Tls?.NegotiatedCipherSuite ?? default);

    /// <summary>
    /// 按流走的 CredSSP。服务端证书里取出的公钥(SPKI)由调用方给,
    /// 这样探针可以拿自建的 TLS 流跑同一条代码路径。
    /// </summary>
    /// <param name="probeVariant">探针专用的实验开关:0 正常,1 服务端没要也补 mechListMIC,
    /// 2 绑定内容用完整证书 DER,3 pubKeyAuth 不密封直接发裸哈希,4 绑定用原始公钥不哈希,
    /// 11 mechListMIC 单独一条先发出,12/13/14 只换 mechListMIC 的 DER 形状。</param>
    public static void Authenticate(Stream stream, byte[] publicKey, string user, string domain, string password,
        Action<string> log, int probeVariant = 0, byte[]? certificateDer = null, string? spn = null,
        TlsCipherSuite cipherSuite = default)
    {
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        log($"CredSSP: 通道绑定公钥 {publicKey.Length} 字节");

        var ntlm = new RdpNtlm(user, domain, password, Environment.MachineName)
        {
            ServicePrincipalName = spn,
        };

        // 探针开关:这几项都只影响 NTLM 内部取法,不改时序。
        switch (probeVariant)
        {
            case 5:
            case 8:
                ntlm.Type1Flags = 0xE20882B7;
                log("CredSSP: [探针 5/8] Type1 标志改成 Windows 客户端原样 0xE20882B7");
                break;
            case 6:
                ntlm.Keys = NtlmKeyLayout.SwappedMagics;
                log("CredSSP: [探针 6] 两条派生后缀对调");
                break;
        }

        if (probeVariant is 7 or 8)
        {
            // 服务端那边如果先用自己的密钥流算过一份签名(哪怕没发出来),
            // 我们这边就得把同一段的 8 字节先空掉。
            ntlm.PreAdvanceSendRc4 = 8;
            log("CredSSP: [探针 7/8] 发送密钥流先走 8 字节");
        }

        // ① 协商
        var negotiate = ntlm.CreateNegotiate();

        // 变体 90..97:裸 NTLM 流 —— negoTokens 的 OCTET STRING 里直接放 NTLM 消息
        // (不包 SPNEGO NegTokenInit/NegTokenResp)。实测服务端能读通这条路一直到 Type3,
        // 卡点只剩 pubKeyAuth。把绑定的维度拆开扫:
        //   90 SHA256+SPKI      91 SHA384+SPKI
        //   92 SHA256+SPK-TLV   93 SHA384+SPK-TLV
        //   94 不发 pubKeyAuth(判别告警到底是「内容错」还是「这条不该带」)
        //   95 BIT STRING 正文(去掉 03/长度/unused 前缀,只留 00‖modulus)
        //   96 不哈希不密封,直接发裸 SPKI(对拍早期版本服务端)
        //   97 绑定哈希但不密封(看服务端是解不开还是解开后内容不对)
        //  120 = 95 的正确绑定(SHA256+BIT正文),但把 authInfo 回卷到 seq 0 密封
        //       (测「凭据被关连接」到底是发送密钥流序号差一格不是)
        //
        // 产品路径(变体 0)也走这条:实测温 Windows 服务端只认这种写法 ——
        // 把 Type3 套进完整 SPNEGO 外壳(变体 98..116)在公钥绑定那一步就被毙掉,
        // 回 SEC_E_INVALID_TOKEN 或 TLS 告警;只有裸 NTLM 能过绑定并接受凭据。
        if (probeVariant == 0 || probeVariant is >= 90 and <= 97 or 120 or >= 130 and <= 174)
        {
            log($"CredSSP: [裸 NTLM 流] 首令牌直接送原始 Type1({negotiate.Length} 字节)");
            Send(stream, ClientVersion, negoToken: negotiate, clientNonce: clientNonce, wire: log);

            var r2 = Receive(stream, log);
            EnsureSuccess(r2, "裸 NTLM 协商");
            var type2raw = ExtractNtlmToken(r2.NegoToken ?? []);
            var type3raw = ntlm.CreateAuthenticate(type2raw);

            var sha384 = probeVariant is 91 or 93;
            var src = probeVariant switch
            {
                // 只取 BIT STRING 这个 TLV(含 03 标签/长度/unused 字节)。
                92 or 93 => SubjectPublicKeyBits(publicKey),
                // 历史对照:直接拿整个 SPKI 当绑定内容(实测服务端不吃)。
                96 or 97 or 90 or 91 => publicKey,
                // 产品路径与其余变体:BIT STRING 正文(00 ‖ modulus ‖ exponent) ——
                // 实测唯一能让服务端接受 pubKeyAuth 并回显校验的形状。
                _ => BitStringContent(SubjectPublicKeyBits(publicKey)),
            };
            var hash = BindingHash(ClientBindingMagic, clientNonce, src, sha384);

            // 快照发送密钥流(seq 0 + RC4 现状),供 120 在发凭据前回卷。
            ntlm.SnapshotSendSeal();
            // 94:这条 TSRequest 只带 Type3,完全不发 pubKeyAuth。
            byte[]? seal94 = probeVariant == 94 ? null
                : probeVariant is 96 or 97 ? src
                : ntlm.Seal(hash);
            var hashName = sha384 ? "SHA384" : "SHA256";
            var srcName = probeVariant switch
            {
                92 or 93 => "SPK-TLV",
                96 or 97 => "不密封",
                94 => "无绑定",
                90 or 91 => "SPKI",
                _ => "BIT正文",
            };
            log($"CredSSP: [裸 NTLM {hashName}/{srcName}] Type3 同条发出"
                + (seal94 is null ? "" : $",pubKeyAuth {seal94.Length} 字节"));
            Send(stream, ClientVersion, negoToken: type3raw,
                pubKeyAuth: seal94, clientNonce: clientNonce, wire: log);

            var r3 = Receive(stream, log);
            EnsureSuccess(r3, "裸 NTLM 公钥绑定");
            if (r3.PubKeyAuth is { Length: > 0 } back)
            {
                var opened = ntlm.Unseal(back);
                var want = BindingHash(ServerBindingMagic, clientNonce, src, sha384);
                log(opened.AsSpan().SequenceEqual(want)
                    ? "CredSSP: 裸 NTLM 服务端回显校验通过 ★这条路是通的"
                    : $"CredSSP: 回显不一致 解出 {Convert.ToHexString(opened)} vs 期望 {Convert.ToHexString(want)}");
            }
            else
            {
                log("CredSSP: 裸 NTLM 这条没收到 pubKeyAuth 回显");
            }

            // ④ 密码 —— 绑定通过后,同一条 TLS 隧道里发 authInfo(用发送密钥流继续 Seal)。
            // 这是端到端验证的关键一步:服务端回 errorCode=0 才算 NLA 真通过。
            // 120:把 authInfo 回卷到 seq 0(与 pubKeyAuth 同格密钥流)再密封。
            if (probeVariant == 120)
                ntlm.RewindSendSeal();
            // 130 起只换凭据编码,绑定与密钥流沿用 95 那条已验证的路线。
            var credsEncoding = probeVariant switch
            {
                130 => 1,
                131 => 2,
                132 => 3,
                133 => 4,
                142 => 1,
                143 => 0,
                // 产品路径与其余变体:FreeRDP 形状(三字段全在,空串编成 0 长度)。
                _ => 5,
            };
            // 163:阴性对照 —— NTLM 照旧(服务端已经验过),只把 authInfo 里的密码换成错的。
            // 服务端对「错凭据」和「我们的凭据」反应一模一样,就说明卡点还在凭据这步。
            var credPassword = probeVariant == 163 ? "Bad#163#pw" : password;
            var credentialsRaw = BuildTsCredentials(domain, user, credPassword, credsEncoding);
            // 130..149 把 DER 形状扫完了,结构本身没问题(逐字节核过规范),服务端照样当场断连。
            // 所以这组 150+ 不再猜内容,只改框架 —— 拿失败形态当探针:
            //   150 authInfo 不密封,直接送裸 DER
            //   151 authInfo 那条同时带上 clientNonce
            //   152 authInfo 那条 version 写成 5
            //   153 密封照旧,但明文换成 8 字节随机垃圾(长度/格式都合法,内容必错)
            //   154 authInfo 那条同时再发一份 pubKeyAuth
            // 只要 150/153 里有任何一个不再断连而是回了 errorCode,就说明服务端能解开我们这条,
            // 卡点在凭据语义;若全是一模一样的断连,就要回头看服务端到底按什么序号/密钥在解。
            byte[] credentialsSealed = probeVariant switch
            {
                150 => credentialsRaw,
                153 => ntlm.Seal(RandomNumberGenerator.GetBytes(8)),
                _ => ntlm.Seal(credentialsRaw),
            };
            var echoAgain = probeVariant == 154 ? credentialsSealed : null;

            // 165:阴性对照 —— 凭据那条干脆不发,直接把 MCS Connect Initial 送进去。
            // 服务端要是回了 Connect Response,说明 NLA 本来就已过、卡的是凭据报文本身;
            // 要是照样 RST,说明它连 authInfo 都还没接完。
            if (probeVariant == 165)
            {
                log("CredSSP: [探针 165] 不发 authInfo,直接发 MCS");
                DrainRaw(stream, log, 165, 500);
                SendMcsAndDrain(stream, log, 165);
                return;
            }
            log($"CredSSP: 发送凭据 authInfo(编码 {credsEncoding},域 '{domain}',"
                + $"封后 {credentialsSealed.Length} 字节,明文 {credentialsRaw.Length})");
            // 结构猜错服务端只会静默断连,所以把 DER 明文摊出来对着规范核 —— 密码段打码。
            // 只摊探针变体:产品路径不重复写一遍日志。
            if (probeVariant != 0)
                log($"CredSSP: authInfo 明文 {MaskSecret(credentialsRaw, password)}");
            Send(stream, probeVariant == 152 ? 5 : ClientVersion,
                authInfo: credentialsSealed,
                clientNonce: probeVariant == 151 ? clientNonce : null,
                pubKeyAuth: echoAgain, wire: log);

            // MS-CSSP 到这一步客户端就完事了:凭据发出后直接在同一条 TLS 隧道上走 MCS,
            // 不等服务端回 TSRequest。服务端要么接着收 X.224/MCS,要么自己回 errorCode。
            // 之前在这里空等回复,等到的是服务端超时断连 —— 被误读成「凭据被拒」。
            if (probeVariant == 0)
            {
                log("CredSSP: 凭据已发出,按 MS-CSSP 直接进入 MCS(不等待服务端回复)");
                return;
            }

            // 160/161:不猜报文形状 —— 把凭据之后服务端发来的字节原样读一截出来。
            // 实测服务端回的是 00 00 00 00 开头,不是 DER 也不是 TPKT,得先看清它到底发了多少。
            // 161 是阴性对照:这边什么都不再发,长时间等,看服务端是持续挂着等 MCS,还是自己把连接拆了。
            if (probeVariant is 160 or 161)
            {
                DrainRaw(stream, log, probeVariant, probeVariant == 161 ? 15000 : 4000);
                return;
            }

            // 162/163:凭据之后先把服务端已经发来的字节排空,再按 MS-CSSP 发 MCS Connect Initial,
            // 把 MCS 这一步的原始回包(或者断连)如实记下来 —— 分清「NLA 没过」和「MCS 没接住」。
            if (probeVariant is 162 or 163)
            {
                DrainRaw(stream, log, probeVariant, 800);
                SendMcsAndDrain(stream, log, probeVariant);
                return;
            }

            // 166/167:服务端收起 authInfo 后第一时间发的是 T.125 MF_RR(00 00 00 00)。
            // 167 只回一份 MF_RR 看它接下来做什么;166 在 MF_RR 之后紧跟 MCS Connect Initial,
            // 验「分段状态要两边各自复位一次」这个猜测。
            if (probeVariant is 166 or 167)
            {
                DrainRaw(stream, log, probeVariant, 800);
                stream.Write([0x00, 0x00, 0x00, 0x00], 0, 4);
                stream.Flush();
                log($"CredSSP: [探针 {probeVariant}] 已回一份 MF_RR(00 00 00 00)");
                if (probeVariant == 166)
                    SendMcsAndDrain(stream, log, probeVariant);
                else
                    DrainRaw(stream, log, probeVariant, 5000);
                return;
            }

            // 168:把「MCS 发得太早」排除掉 —— authInfo 之后先安静等满 6 秒再发 MCS。
            if (probeVariant == 168)
            {
                DrainRaw(stream, log, 168, 6000);
                SendMcsAndDrain(stream, log, 168);
                return;
            }

            // 169/170:authInfo 之后服务端还收不收 CredSSP 报文 —— 收就说明它没把 authInfo 当终结消息。
            //   169 再发一条同形状的 authInfo(重复一次)
            //   170 补一条 SPNEGO 收尾令牌 NegTokenResp{negState=accept-completed}
            if (probeVariant is 169 or 170)
            {
                DrainRaw(stream, log, probeVariant, 800);
                if (probeVariant == 169)
                    Send(stream, ClientVersion, authInfo: ntlm.Seal(credentialsRaw), wire: log);
                else
                {
                    var acceptCompleted = Der.Context(1, Der.Sequence(Der.Context(0, [0x0A, 0x01, 0x00])));
                    Send(stream, ClientVersion, negoToken: acceptCompleted, wire: log);
                }

                DrainRaw(stream, log, probeVariant, 3000);
                SendMcsAndDrain(stream, log, probeVariant);
                return;
            }

            // 171:金标准走法 —— authInfo 之后先用 Receive 干净地把服务端的 CredSSP 收尾
            // TSRequest(version + errorCode=0)读掉、确认 NLA 真的过了,再在同一条 TLS 上发
            // MCS Connect Initial。对照 credssp.dll:它也是先收完服务端收尾报文才报 SEC_E_OK。
            // 之前 162/163 只 DrainRaw 原始字节、产品路径 0 干脆不收就发 MCS —— 都可能和这条
            // 收尾报文抢跑,把服务端 CredSSP 层的最后一条当成 MF_RR 或干脆越过。
            // 172:authInfo 之后不先读、立即发 MCS —— 按 MS-CSSP,clientInfo(=authInfo) 是
            // CredSSP 最后一条,之后客户端直接在同一条 TLS 上走 MCS,不等服务端回包。
            // 服务端侧已实测 FEventAuthorizeSuccess 后在 FStateProcessingData 空等 MCS 2s 超时,
            // 而 162 在 authInfo 后先 DrainRaw 就读到 0ms ConnectionReset —— 怀疑那条授权结果
            // 报文把我们的读取/写序搞坏了,故这条干脆不读、直接把 MCS 写出去看服务端怎么接。
            if (probeVariant == 174)
            {
                // 假设:服务端 authInfo 后回的那条短包(实测 4 字节 00 00 00 00)就是授权收尾,
                // 应按字节原样吞掉(不当 TSRequest 解),然后直接在同一条 TLS 上发 MCS。
                var swallow = new byte[256];
                stream.ReadTimeout = 1500;
                int gotSwallow = 0;
                try { gotSwallow = stream.Read(swallow, 0, swallow.Length); }
                catch (Exception ex)
                {
                    log($"CredSSP: [探针 174] 吞服务端回包异常 {ex.GetType().Name}: {ex.Message}(仍尝试发 MCS)");
                }

                log($"CredSSP: [探针 174] 已吞服务端收尾 {gotSwallow} 字节: {Convert.ToHexString(swallow[..Math.Max(gotSwallow, 0)])},再发 MCS");
                SendMcsAndDrain(stream, log, 174);
                return;
            }

            if (probeVariant == 172)
            {
                log("CredSSP: [探针 172] authInfo 之后不读、立即发 MCS");
                SendMcsAndDrain(stream, log, 172);
                return;
            }

            if (probeVariant == 173)
            {
                // 诊断:不解析,直接 raw 读一段,看服务端 authInfo 后到底发了什么解密明文。
                var peek = new byte[256];
                stream.ReadTimeout = 1500;
                int pn;
                try { pn = stream.Read(peek, 0, peek.Length); }
                catch (Exception ex)
                {
                    log($"CredSSP: [探针 173 raw] 读异常 {ex.GetType().Name}: {ex.Message}");
                    return;
                }

                log($"CredSSP: [探针 173 raw] 服务端 authInfo 后解密明文 {pn} 字节: {Convert.ToHexString(peek[..pn])}");
                return;
            }

            if (probeVariant == 171)
            {
                var rClose = Receive(stream, log);
                EnsureSuccess(rClose, "凭据提交后服务端收尾");
                log($"CredSSP: [探针 171] 已收服务端收尾(version {rClose.Version},"
                    + $"errorCode {rClose.ErrorCode}),再发 MCS");
                SendMcsAndDrain(stream, log, 171);
                return;
            }

            var r4 = Receive(stream, log);
            EnsureSuccess(r4, "凭据提交");
            log("CredSSP: ★ 端到端身份验证完成(服务端 errorCode=0)");
            return;
        }

        var negTokenInit = BuildNegTokenInit(negotiate);
        log($"CredSSP: 发送 NTLM 协商({negotiate.Length} 字节)");
        Send(stream, ClientVersion, negoToken: negTokenInit, clientNonce: clientNonce, wire: log);

        var response = Receive(stream, log);
        EnsureSuccess(response, "NTLM 协商");
        if (response.NegoToken is null)
            throw new RdpException("CredSSP: 服务端没有回 SPNEGO 挑战");

        var peerVersion = response.Version;
        log($"CredSSP: 服务端版本 {peerVersion},回包 {response.NegoToken.Length} 字节");

        // ② 认证
        var peerType2 = response.NegoToken ?? [];
        var challenge = ExtractNtlmToken(peerType2);
        var authenticate = ntlm.CreateAuthenticate(challenge);
        log($"CredSSP: 服务端标志 0x{(uint)ntlm.ServerFlags:X8},生效标志 0x{(uint)ntlm.EffectiveFlags:X8}");
        log($"CredSSP: 发送 NTLM 认证({authenticate.Length} 字节)");

        // 变体 80/81:合规走法 —— 把 Type3(最后一条 SPNEGO 令牌)、客户端 mechListMIC、
        // pubKeyAuth、clientNonce 全装进同一条 TSRequest。MS-CSSP 步骤 2/3 明确要求
        // 「客户端最后一条 SPNEGO 令牌必须和 pubKeyAuth 同条发出」。
        // 老走法把 Type3 单独发一条、等服务端回它的 mechListMIC 之后再补一条带 MIC+pubKeyAuth 的,
        // 服务端对我们第二条补发的那条无论 MIC 取什么值都回 SEC_E_INVALID_TOKEN —— 令牌本体被吐。
        if (probeVariant is >= 80 and <= 100 or 114 or 116)
        {
            // 客户端 mechListMIC:与服务端对称,签 MechTypes,用发送方向密钥 seq 0。
            // 签完按 MS-SPNG 回卷,保证 pubKeyAuth 密封与 MIC 同一格密钥流、同为 seq 0。
            // 只有真要用 MIC 的变体(80/81/99)才 Sign;其余变体不碰发送密钥流,
            // 让 pubKeyAuth 从 v95 那种原始 seq 0 状态密封(排除回卷 Clone 不干净的干扰)。
            var noNegState = probeVariant is >= 86 and <= 89 or 114;
            var completed = probeVariant == 100;   // negState = accept_completed
            var withType3Mic = probeVariant == 116;  // NegTokenResp{mechToken=Type3, mechListMIC}无 negState
            var withMic = probeVariant is 80 or 81 or 99 or 116;
            byte[] mergedMic = [];
            if (withMic)
            {
                ntlm.SnapshotSendSeal();
                mergedMic = ntlm.Sign(MechTypes);
                // 116:同条里 MIC(Sign 耗 8 字节 RC4)与 pubKeyAuth 并存,服务端验完 MIC
                // 后会把接收 RC4 推到 8 偏移再解 pubKeyAuth,所以这边不回卷,让 pubKeyAuth 续 seq 1/偏移 8。
                if (probeVariant != 116)
                    ntlm.RewindSendSeal();
            }
            var useBitBody = probeVariant is 98 or 99 or 100 or 114 or 116;   // BIT STRING 正文(去掉 03/长度/unused 前缀)
            var sha384 = probeVariant is 80 or 82 or 85 or 88 or 89;
            var useBits = probeVariant is 84 or 85 or 86 or 88;   // SubjectPublicKey BIT STRING TLV 而非整个 SPKI
            var bindingSourceM = useBitBody ? BitStringContent(SubjectPublicKeyBits(publicKey))
                : useBits ? SubjectPublicKeyBits(publicKey) : publicKey;
            var bindingHashM = BindingHash(ClientBindingMagic, clientNonce, bindingSourceM, sha384);
            // 82..85:只发 Type3(negState=incomplete)+ pubKeyAuth,不带客户端 mechListMIC。
            // 86..89:Type3 那条不带 negState(和协商/认证第二条完全同形),再叠 pubKeyAuth。
            var mergedToken = noNegState
                ? BuildNegTokenResp(authenticate)
                : withType3Mic
                    ? Der.Context(1, Der.Sequence(
                        Der.ContextOctetString(2, authenticate), Der.ContextOctetString(3, mergedMic)))
                    : withMic
                        ? MicNegotiationTokenWithMechToken(authenticate, mergedMic)
                        : Der.Context(1, Der.Sequence(
                            EnumState(completed ? NegTokenRespComplete : NegTokenRespIncomplete),
                            Der.ContextOctetString(2, authenticate)));
            log($"CredSSP: [合并 {(sha384 ? "SHA384" : "SHA256")}/"
                + $"{(useBitBody ? "BIT正文" : useBits ? "SPK-bit" : "SPKI")}"
                + $"{(withType3Mic ? ",Type3+MIC无状态" : withMic ? ",带MIC" : noNegState ? ",无negState" : completed ? ",completed" : ",无MIC")}] Type3+pubKeyAuth 同条发出");
            Send(stream, ClientVersion, negoToken: mergedToken,
                pubKeyAuth: ntlm.Seal(bindingHashM), clientNonce: clientNonce, wire: log);

            var resp = Receive(stream, log);
            EnsureSuccess(resp, "公钥绑定(合并)");
            if (resp.PubKeyAuth is { Length: > 0 } echoM)
            {
                var opened = ntlm.Unseal(echoM);
                var want = BindingHash(ServerBindingMagic, clientNonce, bindingSourceM, sha384);
                if (!opened.AsSpan().SequenceEqual(want))
                    throw new RdpException($"CredSSP: 回显不匹配(合并): 解出 {Convert.ToHexString(opened)} vs 期望 {Convert.ToHexString(want)}");
                log("CredSSP: 服务端公钥回显校验通过(合并流程)");
            }
            else
            {
                log("CredSSP: 合并流程未收到 pubKeyAuth 回显(可能已经通过)");
            }

            // 98..100 / 114:绑定回显都对了,按 MS-CSSP 只发 authInfo(不带 negoTokens/pubKeyAuth)。
            if (probeVariant is >= 98 and <= 100 or 114 or 116)
            {
                var credsRaw = BuildTsCredentials(domain, user, password);
                var credsSealed = ntlm.Seal(credsRaw);
                log($"CredSSP: [合并 {probeVariant}] 发送凭据 authInfo({credsSealed.Length} 字节,明文 {credsRaw.Length})");
                Send(stream, ClientVersion, authInfo: credsSealed, clientNonce: null, wire: log);
                var rf = Receive(stream, log);
                EnsureSuccess(rf, "合并流程凭据提交");
                log("CredSSP: ★ 合并 SPNEGO 流端到端身份验证完成(服务端 errorCode=0)");
                return;
            }

            log("CredSSP: 合并流程走到这里 —— SPNEGO 收尾不再报 INVALID_TOKEN");
            return;
        }

        Send(stream, ClientVersion, negoToken: BuildNegTokenResp(authenticate), clientNonce: clientNonce, wire: log);

        response = Receive(stream, log);
        EnsureSuccess(response, "NTLM 认证");

        var ack = response.NegoToken ?? [];
        if (ack.Length > 0)
            log($"CredSSP: 认证收尾令牌 {Convert.ToHexString(ack)}");

        // ②b SPNEGO 收尾。服务端回了 accept_incomplete + mechListMIC(MS-SPNG 2.2.1.1),
        // 就得先验它、再补上自己那一份。补的这份不单独发一条:
        // MS-CSSP 的走法是把它和下面的 pubKeyAuth 装进同一条 TSRequest,中间没有来回。
        byte[]? clientMic = null;
        var clientMicRaw = false;
        if (TryParseNegTokenResp(ack, out var negState, out var peerMic) &&
            negState == NegTokenRespIncomplete && peerMic.Length > 0)
        {
            // 服务端这 16 字节 MIC 签在哪串字节上,规范文字和各家实现并不一致:
            // 有人签 mechTypes 的 SEQUENCE,有人签带 [0] 标签的整段,还有人签上一条完整令牌。
            // 这些内容全是我们自己手里已有的字节,所以下一行不用猜:逐个试,验通的那种就是要照抄的。
            (string Name, byte[] Bytes)[] candidates =
            [
                ("mechTypes SEQUENCE", MechTypes),
                ("mechTypes [0]", Der.Context(0, MechTypes)),
                ("我们发的 NegTokenInit", negTokenInit),
                ("服务端回的 NTLM 挑战令牌", peerType2),
                ("我们的 Type1", negotiate),
                ("我们的 Type3", authenticate),
                ("服务端 Type2 里的 NTLM 裸包", challenge),
            ];

            var hit = -1;
            for (var i = 0; i < candidates.Length; i++)
            {
                var ok = ntlm.TryVerify(candidates[i].Bytes, peerMic);
                log($"CredSSP: mechListMIC 候选「{candidates[i].Name}」({candidates[i].Bytes.Length} 字节,"
                    + $"接收序号 {ntlm.RecvSequence}){(ok ? " ★验通" : " 不对")}");
                if (ok && hit < 0)
                    hit = i;
            }

            if (hit < 0)
                throw new RdpException("CredSSP: 服务端的 mechListMIC 谁都对不上,签名内容或密钥还得再查");

            // 验通不等于走流。MS-SPNG 明确写了 mechListMIC 不占用密钥流状态
            // (见 RdpNtlm.RewindSendSeal 的注释),所以 50 以上的变体验完就回卷;
            // 旧变体保持「吃掉一格」的写法当对照。
            ntlm.SnapshotRecvSeal();
            ntlm.Verify(candidates[hit].Bytes, peerMic);
            if (MicRecvRewind(probeVariant))
            {
                ntlm.RewindRecvSeal();
                log("CredSSP: [探针] 接收密钥流回卷到 mechListMIC 之前(解 pubKeyAuth 用 seq 0)");
            }

            var shape = MicShapeFor(probeVariant);
            log($"CredSSP: 服务端要 mechListMIC(签在「{candidates[hit].Name}」上,形状 {shape}),和公钥绑定同一条发出");
            ntlm.SnapshotSendSeal();
            var clientMicBytes = ntlm.Sign(candidates[hit].Bytes);
            var rewind = MicSendRewind(probeVariant);
            if (rewind)
                ntlm.RewindSendSeal();
            log($"CredSSP: 服务端 MIC={Convert.ToHexString(peerMic)} 我们算的 MIC={Convert.ToHexString(clientMicBytes)}"
                + $"{(rewind ? "(签完回卷,密封从 seq 0 重新开始)" : "(签完不回卷)")}");
            // 32 连令牌壳都不自己拼:把服务端那条 NegotiationToken 原路退回。
            clientMic = probeVariant == 32
                ? ack
                : MicNegotiationToken(shape, MicProbeOverride(probeVariant, clientMicBytes, peerMic, ack));
            clientMicRaw = MicShapeIsRawWrapper(shape);
        }

        if (probeVariant == 1 && clientMic is null)
        {
            log("CredSSP: [探针 1] 服务端没要 MIC,也强行补一份");
            clientMic = MicNegotiationToken(MicShapeFor(probeVariant), ntlm.Sign(MechTypes));
            clientMicRaw = MicShapeIsRawWrapper(MicShapeFor(probeVariant));
        }

        // 探针 33/34(以及 65..67):把 mechListMIC 整块省掉。历史对照 —— MS-CSSP 明确要求最后一条
        // SPNEGO 令牌必须和 pubKeyAuth 同条发出,省掉属于违规写法。
        // 33..38 是在「MIC 吃掉一格」的错密钥流上密封的,当时直接收到 TLS 告警;
        // 65..67 密钥流已按 MS-SPNG 回卷,重跑一次才能判「告警」到底是哪一步引起的。
        if (OmitNegoTokens(probeVariant) && clientMic is not null)
        {
            log($"CredSSP: [探针 {probeVariant}] 不收 mechListMIC,这条 TSRequest 里省略 negoTokens");
            clientMic = null;
            clientMicRaw = false;
        }

        // 探针 30/31/32:都把 MIC 那条单独发出去,只换内容,形状不动。
        // 目的是把「服务端读不进这个令牌」和「读得进但验不过」分开:
        // 只要错误码因为换了值而变了,就说明结构已经过关,问题在 MIC 的算法/密钥/序列号上。
        if (MicSentAlone(probeVariant) && clientMic is not null)
        {
            // 探针 11:把 MIC 单独发一条,公钥绑定下一跳再发。这样能把「MIC 形状/内容不对」
            // 和「绑定哈希不对」彻底分开 —— 混在一条里报错,永远说不清是哪个错。
            log($"CredSSP: [探针 {probeVariant}] mechListMIC 单独一条先发出");
            Send(stream, ClientVersion, negoToken: clientMicRaw ? null : clientMic,
                negoTokensRaw: clientMicRaw ? clientMic : null, wire: log);
            EnsureSuccess(Receive(stream, log), "mechListMIC 单独提交");
            log($"CredSSP: [探针 {probeVariant}] 单独提交被收下了");
            clientMic = null;
        }

        // ③ 通道绑定
        // 探针矩阵:20 强制 SHA384,21/34/38 强制 SHA256,其余跟着 TLS 协商出的套件走;
        // 绑定内容 2/35 用完整证书 DER,其余用 SPKI;
        // 36 = 不哈希直接密原始公钥,3/37 = 哈希不密封。
        // 33..38 都省略 negoTokens —— 不省的话会被 SPNEGO 先挡下,根本走不到这一步。
        var sha384Binding = probeVariant switch
        {
            20 or 35 or 72 => true,
            21 or 29 or 34 or 38 or 46 or 54 or 55 or 66 or 70 or 71 or 110 or 111 => false,
            _ => BindingHashUsesSha384(cipherSuite),
        };
        var useCertDer = probeVariant is 2 or 35 or 38;
        // 45/46:规范正文写的是「ASN.1 encoded SubjectPublicKey」而不是 SubjectPublicKeyInfo,
        // 这里只取 SPKI 尾部那个 BIT STRING TLV,看服务端认的是哪一个。
        // 70/72 同义:省略 negoTokens 那条合规路径 + SubjectPublicKey BIT STRING。
        var useSubjectPublicKeyBits = probeVariant is 45 or 46 or 70 or 72;
        // 110:v95 实测正确 —— 绑定内容取 SubjectPublicKey 的 BIT STRING 正文(去掉 03/长度/unused 前缀)。
        var useBitBodyN = probeVariant is 110 or 111;
        var bindingSource = useBitBodyN ? BitStringContent(SubjectPublicKeyBits(publicKey))
            : useSubjectPublicKeyBits ? SubjectPublicKeyBits(publicKey)
            : useCertDer && certificateDer is { Length: > 0 } ? certificateDer : publicKey;
        var bindingHash = BindingHash(ClientBindingMagic, clientNonce, bindingSource, sha384Binding);
        log($"CredSSP: 绑定哈希 {(sha384Binding ? "SHA384" : "SHA256")}({bindingHash.Length} 字节),"
            + $"内容 {(useBitBodyN ? "BIT 正文" : useSubjectPublicKeyBits ? "SubjectPublicKey BIT STRING" : useCertDer ? "完整证书 DER" : "SPKI 公钥")},"
            + $"套件 {cipherSuite}");
        var pubKeyAuth = probeVariant switch
        {
            // 不密封直接发:服务端要的是能解密的东西,这一步拿到的反应能区分
            // 「解不开」和「解开了但内容不对」。
            3 or 37 => bindingHash,
            4 or 36 => ntlm.Seal(bindingSource),
            // 判别用:令牌完全正常,但 pubKeyAuth 故意给一个不成签名/密文结构的短块。
            // 错误码与正常值一样 → 消息在 SPNEGO 收尾就被毙了,pubKeyAuth 根本没被读;
            // 错误码变了      → negoTokens 已被收下,卡点其实在绑定这一步。
            60 => [0x01, 0x02, 0x03],
            _ => peerVersion >= 5 ? ntlm.Seal(bindingHash) : ntlm.Seal(bindingSource),
        };

        var bindingKind = probeVariant switch
        {
            3 or 37 => "绑定哈希(不密封)",
            4 or 36 => "原始公钥",
            60 => "故意坏掉的短块(判别用)",
            _ => peerVersion >= 5 ? "绑定哈希" : "原始公钥",
        };
        log($"CredSSP: 发送公钥绑定({pubKeyAuth.Length} 字节,{bindingKind})");
        Send(stream, ClientVersion, negoToken: clientMicRaw ? null : clientMic,
            negoTokensRaw: clientMicRaw ? clientMic : null,
            pubKeyAuth: pubKeyAuth, clientNonce: clientNonce, wire: log);

        response = Receive(stream, log);
        EnsureSuccess(response, "公钥绑定");

        if (response.PubKeyAuth is { Length: > 0 })
        {
            var echo = ntlm.Unseal(response.PubKeyAuth);
            var expected = peerVersion >= 5
                ? BindingHash(ServerBindingMagic, clientNonce, bindingSource, sha384Binding)
                : publicKey;

            if (!echo.AsSpan().SequenceEqual(expected))
                throw new RdpException("CredSSP: 服务端回的公钥不匹配(可能有人在做中间人)");

            log("CredSSP: 服务端公钥回显校验通过");
        }

        // ④ 密码
        var credentials = ntlm.Seal(BuildTsCredentials(domain, user, password));
        log($"CredSSP: 发送凭据({credentials.Length} 字节)");
        Send(stream, ClientVersion, authInfo: credentials, clientNonce: null, wire: log);

        response = Receive(stream, log);
        EnsureSuccess(response, "凭据提交");
        log("CredSSP: 身份验证完成");
    }

    /// <summary>NegTokenResp 的 negState 取值。</summary>
    private const int NegTokenRespComplete = 0;
    private const int NegTokenRespIncomplete = 1;

    /// <summary>
    /// mechListMIC 那条令牌的 DER 形状。默认 1(完全照服务端的写法走通用包装),
    /// 探针变体 12..17/22/23 是历史对照(绕过包装直接交整块 negoTokens),24..27/40..44 是走包装但改内部字段。
    /// </summary>
    private static int MicShapeFor(int probeVariant) => probeVariant switch
    {
        12 => 2,
        13 => 3,
        14 => 4,
        15 => 5,
        16 => 6,
        17 => 7,
        22 => 8,
        23 => 9,
        24 => 10,
        25 => 11,
        26 => 12,
        27 => 13,
        // 40..44:和 40 以上的「单独发」配合,把 negState 取值与 acceptedMech 的有无拆成独立维度。
        40 => 11,
        41 => 10,
        42 => 13,
        43 => 14,
        44 => 1,
        29 => 11,
        // 62/63:令牌里只留 negState(不带 mechListMIC),单独一条先发。
        62 => 15,
        63 => 16,
        // 50..56:RC4 回卷这组。把「negState 取值」和「acceptedMech 有无」两个维度
        // 与回卷配平,全部走合规形态(negoTokens + pubKeyAuth 同条)。
        50 => 1,   // 回卷 + accept_incomplete,无 acceptedMech(基线:只比旧默认多一个回卷)
        51 => 1,   // 回卷 + accept_incomplete,无 acceptedMech
        52 => 14,  // 回卷 + accept_completed,无 acceptedMech
        53 => 13,  // 回卷 + accept_incomplete + acceptedMech
        54 => 14,  // 回卷 + accept_completed + SHA256 绑定
        55 => 1,   // 回卷 + accept_incomplete + SHA256 绑定
        56 => 14,  // 回卷 + accept_completed,但不回卷接收流(对照)
        60 => 1,   // 令牌正常 + pubKeyAuth 故意坏掉(判别卡点在哪一层)
        // 73/74:只给 negState(不给 mechListMIC),与 pubKeyAuth 同条发出。
        // 判别服务端毙的到底是 mechListMIC 本体,还是「这条不该再带 negoTokens」。
        73 => 16,  // accept_completed,无 MIC,同条带 pubKeyAuth
        74 => 15,  // accept_incomplete,无 MIC,同条带 pubKeyAuth
        // 110:v95 实测正确绑定(SHA256+BIT 正文)下,客户端最后一条 SPNEGO 令牌取
        // accept_completed + mechListMIC,和 pubKeyAuth 同条发出。
        110 => 11,
        _ => 1,
    };

    /// <summary>这条 TSRequest 要不要干脆省略 negoTokens(只交 pubKeyAuth)。</summary>
    private static bool OmitNegoTokens(int probeVariant) =>
        probeVariant is >= 33 and <= 38 or >= 65 and <= 67 or >= 70 and <= 72 or 111;

    /// <summary>
    /// 签完 mechListMIC 要不要把发送密钥流退回去(MS-SPNG:MIC 不带走密钥流状态,
    /// 后面第一条应用消息与 MIC 同格同序列号)。生产路径(变体 0)按规范回卷;
    /// 1..46 这些历史变体不回卷,留作「吃掉一格」的对照。
    /// </summary>
    private static bool MicSendRewind(int probeVariant) =>
        probeVariant == 0 || probeVariant is >= 50 and <= 56 or 60 or >= 65 and <= 67 or >= 70 and <= 72 or 73 or 74 or 110 or 111;

    /// <summary>验完服务端那份 mechListMIC 要不要回卷接收密钥流。56 故意不回,作对照。</summary>
    private static bool MicRecvRewind(int probeVariant) =>
        probeVariant == 0 || probeVariant is >= 50 and <= 55 or 60 or >= 65 and <= 67 or >= 70 and <= 72 or 73 or 74 or 110 or 111;

    /// <summary>
    /// 这一轮要不要把带 mechListMIC 的 negoTokens 单独发一条(不带 pubKeyAuth)。
    /// 混在一条里时,服务端报的 INVALID_TOKEN 永远说不清是 SPNEGO 收尾还是绑定哈希挡下的,
    /// 所以 40..44 这几个变体先只交令牌,看服端认不认这个 SPNEGO 收尾。
    /// </summary>
    private static bool MicSentAlone(int probeVariant) =>
        probeVariant == 11 || probeVariant is >= 30 and <= 32 or >= 40 and <= 44 or >= 62 and <= 63;

    /// <summary>
    /// 形状 2..9 交出来的是已经包好的整块 negoTokens [1](不经过 Send 的通用壳),
    /// 其余形状交出来的是 NegotiationToken 令牌本身,由 Send 按 [1]→SEQUENCE OF→NegoData→[0]→OCTET STRING 包好。
    /// </summary>
    private static bool MicShapeIsRawWrapper(int shape) => shape is >= 2 and <= 9;

    /// <summary>
    /// 拼带 mechListMIC 的令牌。
    ///
    /// 之前这里错在把「服务端那条的 negoTokens 内容」当成了「服务端没套壳」:
    /// 当时只截到最内层的 {@code A1 1B 30 19 A0 03 0A 01 01 A3 12 04 10 <mic>},
    /// 而完整的一整条 TSRequest 其实是
    /// {@code A1 25 30 23 30 21 A0 1F 04 1D | A1 1B 30 19 ...} —— 外面那层
    /// SEQUENCE OF / NegoData / [0] / OCTET STRING 一层都没省。
    /// 我们前两条(协商、认证)走的就是 Send 的通用包装,服务端都正常回了;
    /// 偏偏这一条改成了递「整块 negoTokens」,少了三层壳,服务端的 ASN.1 把
    /// NegTokenResp 的字段当成 NegoData 来读,直接报 SEC_E_INVALID_TOKEN(本机事件日志
    /// RdpCoreTS 139 实拿到的是这个码)。所以默认形状就是把服务端那串原样重发,
    /// 并且走和其他两条一模一样的通用包装。
    ///
    /// 另一个同批修掉的细节:negState 的内容是 ENUMERATED(0x0A) 不是 INTEGER(0x02)。
    /// </summary>
    private static byte[] MicNegotiationToken(int shape, byte[] mic) => shape switch
    {
        // 8/9:历史对照 —— 整块 negoTokens,accept_completed / 省 negState。
        8 => Der.Context(1, Der.Sequence(EnumState(NegTokenRespComplete), Der.ContextOctetString(3, mic))),
        9 => Der.Context(1, Der.Sequence(Der.ContextOctetString(3, mic))),
        // 2:整块 negoTokens,省 negState。
        2 => Der.Context(1, Der.Sequence(Der.ContextOctetString(3, mic))),
        // 3/6:RFC 4178 写法,多一层 [0] EXPLICIT 壳;negState 分别为 incomplete / completed。
        3 => Der.Context(1, Der.Sequence(Der.Context(0, Der.Sequence(
            EnumState(NegTokenRespIncomplete), Der.ContextOctetString(3, mic))))),
        6 => Der.Context(1, Der.Sequence(Der.Context(0, Der.Sequence(
            EnumState(NegTokenRespComplete), Der.ContextOctetString(3, mic))))),
        // 4:FreeRDP 写法 —— [1] SEQUENCE { SEQUENCE { [0] OCTET STRING mic } }。
        4 => Der.Context(1, Der.Sequence(Der.Sequence(Der.ContextOctetString(0, mic)))),
        // 5:整块 negoTokens + accept_completed。
        5 => Der.Context(1, Der.Sequence(EnumState(NegTokenRespComplete), Der.ContextOctetString(3, mic))),
        // 7:NegoData 位置按「[0] OCTET STRING 包住整段 DER 令牌」再套一层。
        7 => Der.Context(1, Der.Sequence(Der.ContextOctetString(0, Der.Sequence(
            EnumState(NegTokenRespComplete), Der.ContextOctetString(3, mic))))),
        // 10:走包装,NegTokenResp 里省 negState(它有默认值)。
        10 => Der.Context(1, Der.Sequence(Der.ContextOctetString(3, mic))),
        // 11:走包装,negState = accept_completed。
        11 => Der.Context(1, Der.Sequence(
            EnumState(NegTokenRespComplete), Der.ContextOctetString(3, mic))),
        // 12:走包装,但 negState/mechListMIC 按 RFC 4178 的隐式标签写(服务端用的是显式)。
        12 => Der.Context(1, Der.Sequence(
            Der.Tagged(0xA0, [(byte)NegTokenRespIncomplete]),
            Der.Tagged(0xA3, mic))),
        // 13:走包装,额外带上 acceptedMech [1] = NTLM 的 OID(和挑战那条里同一串)。
        13 => Der.Context(1, Der.Sequence(
            EnumState(NegTokenRespIncomplete), Der.Context(1, NtlmOid), Der.ContextOctetString(3, mic))),
        // 14:acceptedMech + accept_completed。
        14 => Der.Context(1, Der.Sequence(
            EnumState(NegTokenRespComplete), Der.Context(1, NtlmOid), Der.ContextOctetString(3, mic))),
        // 15/16:只给 negState,不给 mechListMIC(62/63 单独一条发出去做判别:
        // 若服务端收得下,就说明它毙的是 mechListMIC 本体而不是这条令牌)。
        15 => Der.Context(1, Der.Sequence(EnumState(NegTokenRespIncomplete))),
        16 => Der.Context(1, Der.Sequence(EnumState(NegTokenRespComplete))),
        // 1(默认):完全照服务端那条。
        _ => Der.Context(1, Der.Sequence(
            EnumState(NegTokenRespIncomplete), Der.ContextOctetString(3, mic))),
    };

    /// <summary>negState 是 ENUMERATED,不是 INTEGER —— 差一个 tag 字节服务端就判令牌非法。</summary>
    private static byte[] EnumState(int value) => Der.Context(0, Der.Enumerated(value));

    /// <summary>
    /// 合并流程用的 NegTokenResp:negState[0] + mechToken[2](Type3) + mechListMIC[3]。
    /// 这正好是「客户端最后一条 SPNEGO 令牌」的完整形态,按 MS-CSSP 与 pubKeyAuth 同条发出。
    /// </summary>
    private static byte[] MicNegotiationTokenWithMechToken(byte[] mechToken, byte[] mic) =>
        Der.Context(1, Der.Sequence(
            EnumState(NegTokenRespIncomplete),
            Der.ContextOctetString(2, mechToken),
            Der.ContextOctetString(3, mic)));

    /// <summary>
    /// 从 SubjectPublicKeyInfo(SPKI) 里取 SubjectPublicKey 那一个 TLV(以 0x03 BIT STRING 开头)。
    /// SPKI = SEQUENCE { SEQUENCE { AlgorithmIdentifier }, BIT STRING subjectPublicKey },
    /// 所以它就是最后一个元素。
    /// </summary>
    internal static byte[] SubjectPublicKeyBits(byte[] spki)
    {
        try
        {
            var outer = new DerReader(spki).ReadElement();
            var inner = new DerReader(outer.Body);
            byte[]? last = null;
            var lastTag = 0;
            while (inner.HasMore)
            {
                var (tag, body) = inner.ReadElement();
                last = Der.Tagged(tag, body);
                lastTag = tag;
            }

            // last 在空 SEQUENCE 时是 null:这时原样返回,交给上层按“不是 BIT STRING”处理。
            return lastTag == 0x03 && last is not null ? last : spki;
        }
        catch (Exception)
        {
            return spki;
        }
    }

    /// <summary>
    /// 从一个 BIT STRING TLV(03 &lt;len&gt; &lt;unused&gt; &lt;data&gt;) 里只取正文 data 部分
    /// (去掉标签、长度和那个 unused-bits 字节)。“ASN.1 encoded SubjectPublicKey” 的另一种读法。
    /// </summary>
    internal static byte[] BitStringContent(byte[] bitStringTlv)
    {
        try
        {
            var element = new DerReader(bitStringTlv).ReadElement();
            if (element.Tag != 0x03 || element.Body.Length == 0)
                return bitStringTlv;

            // Body[0] 是 unused-bits 计数,正文从第 1 字节起。
            return element.Body[1..];
        }
        catch (Exception)
        {
            return bitStringTlv;
        }
    }

    /// <summary>
    /// 探针 30/31/32:换掉我们交出去的 mechListMIC 内容(形状不变)。
    /// 30 = 16 个零(服务端一定验不过),31 = 把服务端那 16 字节原样抄回去,
    /// 32 = 把服务端整条 NegotiationToken 原样发回去(连 MIC 一起),那串字节是
    /// Windows 自己编的,服务端要还说不合法,就只能是「这一步不该发 negoTokens」或包装问题。
    /// </summary>
    private static byte[] MicProbeOverride(int probeVariant, byte[] mic, byte[] peerMic, byte[] peerToken) =>
        probeVariant switch
        {
            30 => new byte[16],
            31 => peerMic,
            32 => peerToken,
            _ => mic,
        };

    /// <summary>CredSSP 的服务名:Windows 自己也是用 IP/主机名直接拼,不做反向 DNS。</summary>
    internal static string? SpnFor(string host) =>
        string.IsNullOrWhiteSpace(host) ? null : $"TERMSRV/{host}";

    /// <summary>
    /// 认一下服务端的 NegTokenResp。它在 CredSSP 里被套了不止一层([1] → SEQUENCE OF → SEQUENCE),
    /// 而且各家实现省略的外层标签并不一致(实测 Windows 这条就是没有 [0] 外壳的裸 SEQUENCE),
    /// 所以这里不猜层次:把 DER 树整个走一遍,看见「[0] 且内容是短 INTEGER」就当 negState,
    /// 看见「[3] 且内容是 OCTET STRING」就当 mechListMIC。误闯进密文里读不动了就当没有。
    /// </summary>
    private static bool TryParseNegTokenResp(byte[] token, out int negState, out byte[] mechListMic)
    {
        negState = -1;
        mechListMic = [];
        ScanNegToken(token, ref negState, ref mechListMic);
        return negState >= 0 || mechListMic.Length > 0;
    }

    private static void ScanNegToken(byte[] der, ref int negState, ref byte[] mechListMic)
    {
        var reader = new DerReader(der);
        while (reader.HasMore)
        {
            int tag;
            byte[] body;
            try
            {
                (tag, body) = reader.ReadElement();
            }
            catch (Exception)
            {
                return;   // 剩下的字节不是 DER(典型情况:走到了密文或 OID 里面),到此为止。
            }

            switch (tag)
            {
                case 0xA0 when negState < 0:
                    if (TryReadSmallInteger(body, out var state))
                        negState = state;
                    else
                        ScanNegToken(body, ref negState, ref mechListMic);
                    break;
                case 0xA3 when mechListMic.Length == 0:
                    try
                    {
                        mechListMic = new DerReader(body).ReadOctetString();
                    }
                    catch (Exception)
                    {
                        ScanNegToken(body, ref negState, ref mechListMic);
                    }

                    break;
                case 0x30 or 0xA1 or 0xA2 or 0xA4 or 0xA5:
                    ScanNegToken(body, ref negState, ref mechListMic);
                    break;
            }
        }
    }

    /// <summary>negState 只会是 0..3 这几个小值,拿这个界限把它和同样挂在 [0] 上的其他整数分开。</summary>
    private static bool TryReadSmallInteger(byte[] der, out int value)
    {
        value = 0;
        try
        {
            var parsed = new DerReader(der).ReadInteger();
            if (parsed is not (>= 0 and <= 3))
                return false;

            value = parsed;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---- 报文 ----

    /// <summary>发一条 TSRequest。探针要用系统 SSPI 的令牌跑同一条收发路线,所以这几个成员不私有。</summary>
    /// <param name="negoToken">SPNEGO 令牌负载,按通用结构层层包好。</param>
    /// <param name="negoTokensRaw">已经拼好的 negoTokens [1] 整块,和 negoToken 互斥;
    /// mechListMIC 那一条要用它,因为那个形状的包装和通用令牌不一样。</param>
    internal static void Send(Stream stream, int version, byte[]? negoToken = null, byte[]? authInfo = null,
        byte[]? pubKeyAuth = null, byte[]? clientNonce = null, byte[]? negoTokensRaw = null,
        Action<string>? wire = null)
    {
        var parts = new List<byte[]> { Der.Context(0, Der.Integer(version)) };

        if (negoToken is not null)
            parts.Add(Der.Context(1, Der.Sequence(Der.Sequence(Der.ContextOctetString(0, negoToken)))));
        else if (negoTokensRaw is not null)
            parts.Add(negoTokensRaw);

        if (authInfo is not null)
            parts.Add(Der.ContextOctetString(2, authInfo));

        if (pubKeyAuth is not null)
            parts.Add(Der.ContextOctetString(3, pubKeyAuth));

        if (clientNonce is not null)
            parts.Add(Der.ContextOctetString(5, clientNonce));

        var message = Der.Sequence([.. parts]);
        wire?.Invoke($"TSRequest 发出 {Convert.ToHexString(message)}");
        stream.Write(message, 0, message.Length);
        stream.Flush();
    }

    internal static TsRequest Receive(Stream stream, Action<string>? wire = null)
    {
        var (tag, body) = ReadDerElement(stream);
        if (tag != 0x30)
            throw new RdpException($"CredSSP: 服务端回的报文不是 SEQUENCE(tag 0x{tag:X2})");

        wire?.Invoke($"TSRequest 收到 {Convert.ToHexString(Der.Tagged(tag, body))}");
        return ParseTsRequest(tag, body);
    }

    /// <summary>
    /// 解析一条 TSRequest(SEQUENCE)。NLA 收尾时服务端回的就是这个:errorCode 为 0 表示身份验证通过,
    /// 非 0 是 NTSTATUS。
    /// </summary>
    internal static TsRequest ParseTsRequest(byte tag, byte[] body)
    {
        if (tag != 0x30)
            throw new RdpException($"CredSSP: 服务端回的报文不是 SEQUENCE(tag 0x{tag:X2})");

        var reader = new DerReader(body);
        var version = 0;
        byte[]? negoToken = null;
        byte[]? authInfo = null;
        byte[]? pubKeyAuth = null;
        byte[]? clientNonce = null;
        var errorCode = 0;

        while (reader.HasMore)
        {
            var (itemTag, item) = reader.ReadElement();
            var inner = new DerReader(item);
            switch (itemTag)
            {
                case 0xA0:
                    version = inner.ReadInteger();
                    break;
                case 0xA1:
                    negoToken = ParseNegoData(item);
                    break;
                case 0xA2:
                    authInfo = inner.ReadOctetString();
                    break;
                case 0xA3:
                    pubKeyAuth = inner.ReadOctetString();
                    break;
                case 0xA4:
                    errorCode = inner.ReadInteger();
                    break;
                case 0xA5:
                    clientNonce = inner.ReadOctetString();
                    break;
            }
        }

        return new TsRequest
        {
            Version = version,
            NegoToken = negoToken,
            AuthInfo = authInfo,
            PubKeyAuth = pubKeyAuth,
            ErrorCode = errorCode,
            ClientNonce = clientNonce,
        };
    }

    /// <summary>
    /// 接住 NLA 之后服务端发来的收尾 TSRequest(不是 TPKT,开头是 DER 的 0x30)。
    /// errorCode 为 0:身份验证通过,吞掉后继续读 MCS 的 TPKT 回应(返回 null);
    /// 非 0:翻译成明确的中文错误抛出。
    /// </summary>
    internal static Exception? HandleServerFinal(Stream stream, Action<string> log)
    {
        var (tag, body) = ReadDerElement(stream);
        var request = ParseTsRequest(tag, body);
        if (request.ErrorCode == 0)
        {
            log($"CredSSP: 收到服务端收尾 TSRequest(version {request.Version}, errorCode 0),进入 MCS");
            return null;
        }

        var code = (uint)request.ErrorCode;
        log($"CredSSP: 服务端收尾返回 errorCode 0x{code:X8}({DescribeError(code)})");
        return new RdpException($"NLA 身份验证失败:{DescribeError(code)}(0x{code:X8})");
    }

    /// <summary>negoTokens [1] = SEQUENCE OF SEQUENCE { [0] OCTET STRING },取第一个令牌。</summary>
    private static byte[] ParseNegoData(byte[] contextBody)
    {
        var outer = new DerReader(contextBody);
        var (tag, listBody) = outer.ReadElement();
        if (tag != 0x30)
            throw new RdpException($"CredSSP: negoTokens 应该是 SEQUENCE(tag 0x{tag:X2})");

        var list = new DerReader(listBody);
        while (list.HasMore)
        {
            var (itemTag, itemBody) = list.ReadElement();
            if (itemTag != 0x30)
                continue;

            var item = new DerReader(itemBody);
            if (!item.HasMore)
                continue;

            var (tokenTag, tokenBody) = item.ReadElement();
            if (tokenTag != 0xA0)
                continue;

            return new DerReader(tokenBody).ReadOctetString();
        }

        throw new RdpException("CredSSP: negoTokens 里没有令牌");
    }

    /// <summary>
    /// 探针用:原样排空服务端字节,一个字都不解析。
    /// 每一片超时只记「这会儿安静」并继续 —— 只有真断(FIN/RST)或读满才停。
    /// 时间片取 2 秒:SslStream 读超时后续读可能错位,但这条路上服务端发的都是几百毫秒内到的短包,够用。
    /// </summary>
    private static void DrainRaw(Stream stream, Action<string> log, int variant, int totalMs)
    {
        var buffer = new byte[512];
        var got = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < totalMs && got < buffer.Length)
        {
            stream.ReadTimeout = got == 0 ? totalMs : 2000;
            int n;
            try
            {
                n = stream.Read(buffer, got, buffer.Length - got);
            }
            catch (Exception ex)
            {
                var sock = ex as System.Net.Sockets.SocketException ?? ex.InnerException as System.Net.Sockets.SocketException;
                if (sock?.SocketErrorCode is System.Net.Sockets.SocketError.TimedOut)
                {
                    log($"CredSSP: [探针 {variant}] {sw.ElapsedMilliseconds}ms 安静(已累计 {got} 字节)");
                    continue;
                }

                log($"CredSSP: [探针 {variant}] {sw.ElapsedMilliseconds}ms 读断:{ex.GetType().Name}"
                    + $"{(sock is null ? "" : $"[{sock.SocketErrorCode}]")} {ex.Message};"
                    + $"此前 {got} 字节:{Convert.ToHexString(buffer[..got])}");
                return;
            }

            if (n <= 0)
            {
                log($"CredSSP: [探针 {variant}] {sw.ElapsedMilliseconds}ms 服务端 FIN,"
                    + $"共 {got} 字节:{Convert.ToHexString(buffer[..got])}");
                return;
            }

            got += n;
            log($"CredSSP: [探针 {variant}] {sw.ElapsedMilliseconds}ms 收到 {n} 字节:{Convert.ToHexString(buffer[(got - n)..got])}");
        }

        log($"CredSSP: [探针 {variant}] {sw.ElapsedMilliseconds}ms 结束,共 {got} 字节:{Convert.ToHexString(buffer[..got])}");
    }

    /// <summary>探针用:发一条 MCS Connect Initial,然后把服务端的原始回包排空记下来。</summary>
    private static void SendMcsAndDrain(Stream stream, Action<string> log, int variant)
    {
        var initial = RdpMcs.BuildConnectInitial(1024, 768, serverSelectedProtocol: 0x00000002);
        var packet = new byte[4 + initial.Length];
        packet[0] = 0x03;
        packet[2] = (byte)(packet.Length >> 8);
        packet[3] = (byte)packet.Length;
        initial.CopyTo(packet, 4);
        stream.Write(packet, 0, packet.Length);
        stream.Flush();
        log($"CredSSP: [探针 {variant}] 已发 MCS Connect Initial({packet.Length} 字节),"
            + $"头 {Convert.ToHexString(packet[..System.Math.Min(64, packet.Length)])},读它的回包");
        DrainRaw(stream, log, variant, 6000);
    }

    /// <summary>从 TLS 流里读一个完整的 DER 元素(含 tag 与长度域)。</summary>
    private static (byte Tag, byte[] Body) ReadDerElement(Stream stream)
    {
        var head = new byte[2];
        ReadExactly(stream, head, 0, 2);
        var tag = head[0];

        int length;
        if (head[1] < 0x80)
        {
            length = head[1];
        }
        else
        {
            var count = head[1] & 0x7F;
            if (count is 0 or > 3)
                throw new RdpException($"CredSSP: 不支持的报文长度写法 0x{head[1]:X2}");

            var raw = new byte[count];
            ReadExactly(stream, raw, 0, count);
            length = 0;
            foreach (var b in raw)
                length = (length << 8) | b;
        }

        if (length <= 0 || length > 1 << 20)
            throw new RdpException($"CredSSP: 报文长度不合理({length}),头字节 0x{head[0]:X2} 0x{head[1]:X2}");

        var body = new byte[length];
        ReadExactly(stream, body, 0, length);
        return (tag, body);
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            var read = stream.Read(buffer, offset, count);
            if (read <= 0)
                throw new RdpException("CredSSP: 服务端提前关闭了连接");
            offset += read;
            count -= read;
        }
    }

    // ---- SPNEGO ----

    /// <summary>NTLMSSP 的机制 OID(1.3.6.1.4.1.311.2.2.10)。</summary>
    private static readonly byte[] NtlmOid = [0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A];

    /// <summary>SPNEGO 的 OID(1.3.6.1.5.5.2),GSS-API 包装里要用。</summary>
    private static readonly byte[] SpnegoOid = [0x06, 0x06, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x02];

    /// <summary>NegTokenInit 里 mechTypes [0] 的 DER,mechListMIC 就是对它做签名。</summary>
    private static readonly byte[] MechTypes = Der.Sequence(NtlmOid);

    /// <summary>
    /// 客户端第一条:NegTokenInit,外面再套一层 GSS-API 的 InitialContextToken(0x60)。
    /// Windows 客户端就是这么发的,少了外层 0x60 服务端会当格式错误。
    /// </summary>
    private static byte[] BuildNegTokenInit(byte[] ntlmMessage)
    {
        var mechTypes = Der.Context(0, Der.Sequence(NtlmOid));
        var mechToken = Der.ContextOctetString(2, ntlmMessage);
        var negTokenInit = Der.Sequence(mechTypes, mechToken);
        return Der.Tagged(0x60, Der.Concat(SpnegoOid, Der.Context(0, negTokenInit)));
    }

    /// <summary>客户端第二条:NegTokenResp [1] { SEQUENCE { [2] OCTET STRING 令牌 } }。</summary>
    private static byte[] BuildNegTokenResp(byte[] ntlmMessage) =>
        Der.Context(1, Der.Sequence(Der.ContextOctetString(2, ntlmMessage)));

    /// <summary>
    /// 从服务端的 SPNEGO 令牌里把 NTLM 挑战包捞出来。
    ///
    /// 这里不逐层解 SPNEGO:NegTokenResp 外面还有 [0] negState、[1] supportedMech、
    /// [2] responseToken 三层 context 标记,不同实现的可选字段有多有少,逐层走很容易漏。
    /// 改成直接在字节里找 "NTLMSSP\0" 签名,再按 Type 2 自己的字段描述算长度,皮实得多。
    /// </summary>
    private static byte[] ExtractNtlmToken(byte[] token)
    {
        var index = token.AsSpan().IndexOf("NTLMSSP\0"u8);
        if (index < 0)
            throw new RdpException("CredSSP: 服务端的 SPNEGO 令牌里找不到 NTLM 挑战包");

        var message = token.AsSpan(index);
        if (message.Length < 48)
            throw new RdpException($"CredSSP: NTLM 挑战包只有 {message.Length} 字节,不完整");

        // Type 2 头固定 48 字节,payload 里只有 TargetName(offset 12) 和 TargetInfo(offset 40)
        // 两块由偏移指过来,其余字段对我们都是空的。长度取这两块能到达的最远处。
        var length = 48;
        foreach (var field in (ReadOnlySpan<int>)[12, 40])
        {
            if (message.Length < field + 8)
                continue;

            var size = BinaryPrimitives.ReadUInt16LittleEndian(message[field..]);
            var start = BinaryPrimitives.ReadInt32LittleEndian(message[(field + 4)..]);
            if (size > 0 && start >= 48 && start + size > length && start + size <= message.Length)
                length = start + size;
        }

        return message[..length].ToArray();
    }

    // ---- 数据 ----

    /// <summary>
    /// authInfo 的明文:TSCredentials { credentialsType=1, credentials=DER(TSPasswordCreds) }。
    ///
    /// MS-CSSP 2.2.1.1.1 只给了 ASN.1 形状(OCTET STRING 装用户名密码),没把
    /// “要不要带结尾 \0” 和 “空域要不要省” 写死 —— 而这两点服务端实现不一样,
    /// 猜错了它只会静默关连接(实测如此),所以留 encoding 参数给探针扫。
    ///   0 = 裸 UTF-16LE(无结尾 0),三个字段全发
    ///   1 = 每个字符串带 UTF-16LE 结尾 0
    ///   2 = 半展结构:每字段 [字符数][字节数][含结尾 0 的正文],整块直接当 credentials
    ///   3 = 域为空时不写 domainName
    ///   4 = 3 + 带结尾 0
    ///   5 = FreeRDP 的形状:三个字段一定都在,空字符串编成 0 长度 OCTET STRING,
    ///       只有非空才带结尾 \0
    /// </summary>
    internal static byte[] BuildTsCredentials(string domain, string user, string password, int encoding = 0)
    {
        if (encoding == 2)
        {
            var flat = new RdpWriter()
                .Raw(FlatField(domain))
                .Raw(FlatField(user))
                .Raw(FlatField(password))
                .ToArray();
            return Der.Sequence(Der.Context(0, Der.Integer(1)), Der.ContextOctetString(1, flat));
        }

        var omitEmptyDomain = encoding is 3 or 4;
        var terminated = encoding is 1 or 4 or 5;
        var freeRdpStyle = encoding == 5;

        var fields = new List<byte[]>();
        if (!omitEmptyDomain || domain.Length > 0)
            fields.Add(Der.ContextOctetString(0, freeRdpStyle ? FieldAuto(domain) : Field(domain, terminated)));
        fields.Add(Der.ContextOctetString(1, freeRdpStyle ? FieldAuto(user) : Field(user, terminated)));
        fields.Add(Der.ContextOctetString(2, freeRdpStyle ? FieldAuto(password) : Field(password, terminated)));

        var creds = Der.Sequence(fields.ToArray());
        return Der.Sequence(Der.Context(0, Der.Integer(1)), Der.ContextOctetString(1, creds));
    }

    private static byte[] Field(string text, bool terminated)
    {
        var bytes = Encoding.Unicode.GetBytes(text);
        if (!terminated)
            return bytes;
        // UTF-16LE 的结尾 0 是两个字节。
        return [.. bytes, 0x00, 0x00];
    }

    /// <summary>FreeRDP 形状的空值写法:空字符串 = 0 长度正文,不写结尾 0。</summary>
    private static byte[] FieldAuto(string text) =>
        text.Length == 0 ? [] : Field(text, terminated: true);

    /// <summary>
    /// 把明文里的密码段换成 ?? 再转十六进制。authInfo 的 DER 结构需要逐字节对着规范核,
    /// 但不能把密码落进控制台和日志。
    /// </summary>
    internal static string MaskSecret(byte[] plain, string secret)
    {
        var hex = Convert.ToHexString(plain);
        var needle = Convert.ToHexString(Encoding.Unicode.GetBytes(secret));
        if (needle.Length == 0)
            return hex;
        var at = hex.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? hex : hex[..at] + new string('?', needle.Length) + hex[(at + needle.Length)..];
    }

    /// <summary>半展格式的单个字段:字符数 + 字节数 + 含结尾 0 的正文。</summary>
    private static byte[] FlatField(string text)
    {
        var bytes = Encoding.Unicode.GetBytes(text);
        return new RdpWriter()
            .UInt32((uint)text.Length)              // 长度:字符数
            .UInt32((uint)(bytes.Length + 2))       // 最大长度:字节数(含结尾 0)
            .Raw(bytes).UInt16(0)
            .ToArray();
    }

    /// <summary>
    /// 通道绑定用的公钥。
    ///
    /// 注意这里是完整的 SubjectPublicKeyInfo(带算法标识的那个 SEQUENCE),
    /// 不是 X.509 里 subjectPublicKey 那个 BIT STRING 的内容 —— 两边差一个
    /// AlgorithmIdentifier(约 24 字节)。虽然 MS-CSSP 的措辞写的是「subjectPublicKey」,
    /// 但 Windows 服务端实际校验的是整个 SubjectPublicKeyInfo
    /// (FreeRDP 用 i2d_PUBKEY 导出的就是这个)。用错了服务端会在第三步直接断连,
    /// 不给任何 errorCode,很难看出是为什么。
    /// </summary>
    private static byte[] ReadPublicKey(RdpConnection connection)
    {
        var certificate = connection.ServerCertificate
                          ?? throw new RdpException("CredSSP: 还没拿到服务端证书");

        // RSA 证书走 ExportSubjectPublicKeyInfo,正好就是 SPKI 的 DER。
        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is null)
            throw new RdpException("CredSSP: 服务端证书里没有 RSA 公钥");

        return rsa.ExportSubjectPublicKeyInfo();
    }

    internal static void EnsureSuccess(TsRequest request, string stage)
    {
        if (request.ErrorCode == 0)
            return;

        var code = (uint)request.ErrorCode;
        throw new RdpException($"CredSSP({stage})失败:{DescribeError(code)}(0x{code:X8})");
    }

    /// <summary>
    /// CredSSP 错误码(NTSTATUS / SEC_E_*)到中文的映射。
    /// 账户类的几个码是用户在「密码错误 / 被锁 / 密码过期」时真正会看到的,不能只报握手失败。
    /// </summary>
    internal static string DescribeError(uint code) => code switch
    {
        // NTLM / Winlogon 账户类 NTSTATUS
        0xC000006D => "用户名或密码错误",
        0xC000006A => "密码错误",
        0xC0000064 => "账户不存在",
        0xC000006E => "账户受限(例如要求修改密码或禁止本时段登录)",
        0xC000006F => "不在允许登录的时间段",
        0xC0000070 => "不允许从这台客户端登录",
        0xC0000071 => "密码已过期",
        0xC0000072 => "账户已被禁用",
        0xC000015B => "该账户不允许这种登录方式",
        0xC0000193 => "账户已过期",
        0xC0000224 => "要求先修改密码",
        0xC0000234 => "账户已被锁定",
        0xC0000133 => "客户端与服务端时钟相差太大",
        0xC000005E => "找不到可用的域控制器",
        0xC000018B => "域信任关系失败(检查域名是否正确)",
        // SSPI 安全包 SEC_E_*
        0x8009030C => "登录被拒绝(用户名、密码或域不正确)",
        0x8009030D => "服务端未识别本端凭据",
        0x8009030E => "没有可用的凭据",
        0x80090311 => "找不到域控制器/认证中心",
        0x80090322 => "服务端主体名不匹配(检查连接地址与证书)",
        0x80090308 => "身份验证令牌无效",
        0x80090303 => "服务端目标未知",
        0x80090302 => "服务端不支持该认证方式",
        0x80090304 => "安全包内部错误",
        0x80090346 => "通道绑定校验失败(服务端证书与通道不匹配)",
        _ => $"错误码 0x{code:X8}",
    };
}
