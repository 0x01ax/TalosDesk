using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using TalosDesk.Rdp;

namespace RdpMitm;

/// <summary>
/// 降级式 RDP 中间人代理:让系统自带远程桌面的 MCS/cliprdr 报文在代理手里变成明文。
///
/// 用法:
///   dotnet rdpmitm.dll --listen 127.0.0.1:3390 --target 198.51.100.59:3389 `
///                      --user 用户名 --pass 密码 [--log mitm.bin]
/// 然后系统自带远程桌面连 127.0.0.1:3390,用同一套凭据。
///
/// 为什么不能直接对 TLS 做中间人:靶机强制 NLA,而 CredSSP 的通道绑定是对服务端
/// 证书字节算哈希的,只有 .cer(公钥)、没有私钥就冒充不了。所以 NLA 只发生在
/// 「代理 → 靶机」这一段,「系统自带远程桌面 → 代理」这一段只报 PROTOCOL_SSL(1)。
/// </summary>
internal static class Program
{
    private static string _logPath = "mitm.bin";
    private static readonly object LogLock = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private static int Main(string[] args)
    {
        var listen = ParseFlag(args, "--listen") ?? "127.0.0.1:3390";
        var target = ParseFlag(args, "--target") ?? "198.51.100.59:3389";
        var user = ParseFlag(args, "--user") ?? "";
        var pass = ParseFlag(args, "--pass") ?? "";
        _logPath = ParseFlag(args, "--log") ?? _logPath;
        _forceSsl = args.Contains("--ssl");
        _upSsl = args.Contains("--up-ssl");

        // 代理要真的过一遍 NLA,所以必须有靶机凭据。设备清单里已经存了一份
        // (DPAPI、仅当前用户可解),--vault 直接拿过来用,省得在命令行里漏密码。
        var vaultHost = ParseFlag(args, "--vault");
        if (vaultHost is not null && !Vault.TryGet(vaultHost, out user, out pass))
        {
            Console.Error.WriteLine($"设备清单里没有 {vaultHost} 的凭据,改用 --user/--pass。");
            return 2;
        }

        var (lhost, lport) = SplitEndpoint(listen);
        var (thost, tport) = SplitEndpoint(target);

        // --probe:只问一次靶机的协商结果就退出,不需要系统自带远程桌面配合。用来回答
        // 「靶机肯不肯收没有 NLA 的 TLS 会话」这个前置问题。
        if (args.Contains("--probe"))
        {
            try
            {
                var probe = RdpConnection.Connect(new RdpConnectOptions
                {
                    Host = thost,
                    Port = tport,
                    RequestedProtocols = _upSsl ? RdpProtocol.Tls : RdpProtocol.Hybrid,
                    TimeoutSeconds = 15,
                    Log = Console.WriteLine,
                });
                Console.WriteLine($"探测结果:只请求 0x{(_upSsl ? 1 : 2):X} → 靶机选 {RdpNegotiation.Describe(probe.Result.Protocol)}" +
                    $"(raw 0x{probe.Result.SelectedProtocolRaw:X})");
                probe.Dispose();
            }
            catch (Exception ex)
            {
                Console.WriteLine("探测失败:" + ex.Message);
                for (var e = ex.InnerException; e is not null; e = e.InnerException)
                    Console.WriteLine("  └ " + e.Message);
                return 3;
            }
            return 0;
        }

        if (user.Length == 0)
        {
            Console.Error.WriteLine("必须给 --user 和 --pass:代理要真的过一遍 NLA,靶机才肯把会话建起来。");
            return 2;
        }

        // 落盘先截断,免得上一轮的报文混进来被当成这一轮的证据。
        File.WriteAllBytes(_logPath, Array.Empty<byte>());
        Note($"启动 listen={listen} target={target} user={user}");

        var listener = new TcpListener(IPAddress.Parse(lhost), lport);
        listener.Start();
        Console.WriteLine($"代理已监听 {listen},请在系统自带远程桌面里连 {listen}(用同一套账号密码)。Ctrl+C 结束。");

        while (true)
        {
            var client = listener.AcceptTcpClient();
            _ = Task.Run(() => Handle(client, thost, tport, user, pass));
        }
    }

    private static void Handle(TcpClient client, string thost, int tport, string user, string pass)
    {
        try
        {
            Console.WriteLine($"来自 {client.Client.RemoteEndPoint} 的连接");
            var down = client.GetStream();

            // ① 读系统自带远程桌面的 X.224 Connect Request,取出它请求的安全层。
            var cr = ReadTpktBytes(down);
            Dump("C-X224-CR", cr);
            var requested = ReadRequestedProtocol(cr);
            _clientRequested = requested;
            Note($"系统自带远程桌面请求安全层 0x{requested:X}");

            // 降级有两跳,取决于系统自带远程桌面这次请求了什么:
            //   · 请求里有 PROTOCOL_SSL(0x01) → 回 selectedProtocol=1,下行用临时自签证书
            //     做真 TLS。这是 PyRDP 那一脉的正路:NLA 不做了,但系统自带远程桌面当正常连接跑,
            //     cliprdr 什么都照常发,我们只是能在 TLS 里拿到明文。
            //   · 否则(credssp 关掉时系统自带远程桌面只报 0x00) → 回 selectedProtocol=0,下行根本不
            //     进 TLS。实测这条路系统自带远程桌面收到靶机的 MCS Connect Response 后不到一秒就自己
            //     发 Disconnect Provider Ultimatum 走了,所以只当对比用。
            var selected = (requested & 0x00000001) != 0 ? 0x00000001u
                : (requested & 0x00000002) != 0 && _forceSsl ? 0x00000001u
                : 0x00000000u;
            Note($"系统自带远程桌面请求 0x{requested:X},代理选定 0x{selected:X}");

            // ② 对靶机协商 + TLS(+ 视情况 CredSSP)。RdpConnection 已经把
            //    X.224/TLS/证书捕获都做好了,CredSSP 用产品代码同一条路径。
            //    --up-ssl 时只请求 TLS(0x01):靶机肯收,两头就是同一套 SSL 层,
            //    Connect Initial 里的 serverSelectedProtocol 一个字都不用改。
            var up = RdpConnection.Connect(new RdpConnectOptions
            {
                Host = thost,
                Port = tport,
                RequestedProtocols = _upSsl ? RdpProtocol.Tls : RdpProtocol.Hybrid,
                TimeoutSeconds = 15,
                Log = line => Note("上游 " + line),
            });
            Note($"靶机选择 {RdpNegotiation.Describe(up.Result.Protocol)}");
            _upstreamSelected = up.Result.SelectedProtocolRaw != 0
                ? up.Result.SelectedProtocolRaw
                : (uint)up.Result.Protocol;
            if (_upstreamSelected == 0x00000001)
            {
                Note("上游是纯 TLS(无 NLA),不做 CredSSP;TLS 里接下来就是明文 RDP PDU");
            }
            else
            {
                RdpCredSsp.Authenticate(up, user, "", pass, line => Note("CredSSP " + line));
                Note("上游 NLA 已通过,TLS 里接下来就是明文 RDP PDU");
            }

            // ③ 回确认包,选定上面那个层。
            var cc = BuildNegotiationConfirm(cr, selected);
            down.Write(cc, 0, cc.Length);
            down.Flush();
            Dump("P-X224-CC", cc);

            // ④ 选了 SSL 就要先把系统自带远程桌面那头的 TLS 撑起来,才能读到里面的裸 PDU。
            Stream downstream = down;
            if (selected == 0x00000001)
            {
                var tls = new SslStream(down, false);
                tls.AuthenticateAsServer(new SslServerAuthenticationOptions
                {
                    ServerCertificate = EphemeralCertificate(),
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false,
                });
                Note($"下行 TLS 已建立({tls.NegotiatedCipherSuite}),等系统自带远程桌面发 MCS Connect Initial");
                downstream = tls;
            }

            // ⑤ 双向中继。下行是系统自带远程桌面的 TPKT 帧(可TLS 可明文),上行是 CredSSP 后 TLS 里的裸 RDP PDU。
            var a = Task.Run(() => Relay(downstream, up.Stream, "C>S"));
            var b = Task.Run(() => Relay(up.Stream, downstream, "S>C"));
            Task.WaitAny(a, b);
            Note("一侧断开,结束本次会话");
            try { down.Dispose(); } catch { /* 收尾不影响结论 */ }
            up.Dispose();
            client.Dispose();
        }
        catch (Exception ex)
        {
            Console.WriteLine("会话失败:" + ex.Message);
            Note("异常 " + ex);
            try { client.Dispose(); } catch { /* 同上 */ }
        }
    }

    /// <summary>
    /// 原样搬运一个方向,只对「每个方向的第一帧」动手(补协议字段 / 丢 Client Random),
    /// 之后一律按到达的字节直通,不再按帧切开转发。
    ///
    /// 为什么不能按帧转发:系统自带远程桌面的 FastPath **输入**事件(客户端→服务端)头里的
    /// 「长度」是**事件个数**,不是字节数(MS-RDPBCGR 2.2.8.1.2.1):低 2 bit 是 action,
    /// 中间 2 bit 是 flags,高 2 bit 是事件个数,而 3 表示「后面另有一个字节给真实个数」。
    /// 只有 FastPath **输出**(服务端→客户端,2.2.9.1.1.1)的那个长度才是字节数。
    /// 用字节长度去切输入事件必然错位,一错位后面整条上行流就全是乱码 —— mitm-12 里
    /// 那条 16071 字节的「帧」和夹在中间的 16 字节乱码就是这么来的。靶机收到乱码之后
    /// 立刻停发图形(031 秒后再无位图),25 秒后把会话踢掉,系统自带远程桌面就弹「正在重新连接」。
    ///
    /// 所以:转发走原始字节直通(谁来都不改),解析放到只读旁路 <see cref="StreamAnalyzer"/>
    /// 里 —— 它解析错位最多是把日志记乱,绝不会再拖坏会话。
    /// </summary>
    private static void Relay(Stream from, Stream to, string tag)
    {
        var analyzer = new StreamAnalyzer(tag);
        List<byte>? pending = new();      // 首帧阶段攒字节;处理完置 null 表示进入直通
        var buffer = new byte[64 * 1024];

        try
        {
            while (true)
            {
                var read = from.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    Note($"{tag} 方向对端已关闭");
                    return;
                }

                var chunk = buffer.AsSpan(0, read).ToArray();
                if (pending is null)
                {
                    // 直通:不解析、不改写,到多少转多少。
                    Forward(to, analyzer, chunk);
                    continue;
                }

                pending.AddRange(chunk);
                var total = TotalTpktLength(pending);
                if (total == 0)
                    continue;                                   // 头还没攒全,再等
                if (total < 0)
                {
                    // 首帧根本不是 TPKT(理论上不会),不猜了,整段原样放行。
                    var all = pending.ToArray();
                    pending = null;
                    Forward(to, analyzer, all);
                    continue;
                }
                if (pending.Count < total)
                    continue;                                   // 整帧还没到齐

                var rewritten = RewriteFirstFrame(tag, pending.GetRange(0, total).ToArray());
                var rest = pending.GetRange(total, pending.Count - total).ToArray();
                if (rewritten is null)
                {
                    // 这一帧被丢掉了,首帧阶段继续等下一帧。
                    pending = new List<byte>(rest);
                    continue;
                }

                pending = null;
                Forward(to, analyzer, rewritten);
                if (rest.Length > 0)
                    Forward(to, analyzer, rest);
            }
        }
        catch (IOException)
        {
            // 对端关闭是正常收尾,不当错误报。
            Note($"{tag} 方向连接被断开");
        }
        catch (Exception ex)
        {
            Note($"{tag} 中继中断:{ex.Message}");
        }
    }

    private static void Forward(Stream to, StreamAnalyzer analyzer, byte[] data)
    {
        to.Write(data, 0, data.Length);
        to.Flush();
        analyzer.Push(data);
    }

    /// <summary>
    /// 首帧改写。上行要补 CS_CORE.serverSelectedProtocol(我们告诉系统自带远程桌面的是 SSL,
    /// 靶机那边是按 NLA 建的会话),下行要补 SC_CORE.clientRequestedProtocols。
    /// 返回 null 表示这一帧该丢弃。
    /// </summary>
    private static byte[]? RewriteFirstFrame(string tag, byte[] frame)
    {
        if (tag != "C>S")
            return PatchClientRequestedProtocols(frame, _clientRequested);

        // 标准安全层下系统自带远程桌面会先交一份 Client Random(MS-RDPBCGR 2.2.1.9.1.2,
        // 结构里带 "rcst" 魔数)要做 RC4 密钥交换。但靶机是按 NLA 建的会话,
        // 它只期待 TLS 里的裸 RDP PDU,这条意外报文会把 MCS 交接直接弄断。
        if (IndexOfClientRandom(frame) >= 0)
        {
            Note($"丢弃系统自带远程桌面的 Client Random 交块({frame.Length} 字节):上行是 TLS,不需要它");
            return null;
        }
        return PatchServerSelectedProtocol(frame, _upstreamSelected);
    }

    /// <summary>攒够一帧 TPKT 就返回它的总长;首字节不是 0x03 返回 -1;长度还没读全返回 0。</summary>
    private static int TotalTpktLength(List<byte> buffer)
    {
        if (buffer.Count == 0)
            return 0;
        if (buffer[0] != 0x03)
            return -1;
        if (buffer.Count < 4)
            return 0;
        var total = (buffer[2] << 8) | buffer[3];
        return total < 4 ? -1 : total;
    }

    /// <summary>
    /// 只读旁路:从到达的字节流里捞出完整 TPKT 帧写进日志。
    ///
    /// FastPath 那部分(图形输出、键鼠输入)直接跳过 —— 它们的「长度」语义在收发两个
    /// 方向上还不一样,不值得为了记日志去猜;而剪贴板这类虚拟通道数据永远走 TPKT,
    /// 一条都不会漏。对齐靠「TPKT 头 + 紧随其后的 02 F0 80」两重校验,错位了也能自己找回来。
    /// </summary>
    private sealed class StreamAnalyzer
    {
        private readonly string _tag;
        private readonly List<byte> _buffer = new();

        public StreamAnalyzer(string tag) => _tag = tag;

        public void Push(byte[] data)
        {
            _buffer.AddRange(data);
            while (true)
            {
                var start = FindTpktStart(out var total);
                if (start < 0)
                {
                    // 整个缓冲都不是帧头:只留最后 3 字节(可能正卡在 03 00 LL LL 中间)。
                    if (_buffer.Count > 3)
                        _buffer.RemoveRange(0, _buffer.Count - 3);
                    return;
                }

                if (start > 0)
                    _buffer.RemoveRange(0, start);
                if (total == 0 || _buffer.Count < total)
                    return;

                var frame = _buffer.GetRange(0, total).ToArray();
                _buffer.RemoveRange(0, total);
                Dump(_tag, frame);
            }
        }

        /// <summary>找下一个说得通的 TPKT 起点;<paramref name="total"/> 给出该帧总长,0 表示头还没读全。</summary>
        private int FindTpktStart(out int total)
        {
            total = 0;
            for (var i = 0; i < _buffer.Count; i++)
            {
                if (_buffer[i] != 0x03)
                    continue;
                if (i + 4 > _buffer.Count)
                    return i;                                   // 长度字段还没到
                if (_buffer[i + 1] != 0x00)
                    continue;
                var len = (_buffer[i + 2] << 8) | _buffer[i + 3];
                if (len < 12)
                    continue;
                // RDP 慢路径帧在 TPKT 之后一定是 X.224 Data(02 F0 80)。用这三个字节
                // 挡掉 FastPath 载荷里偶然出现的 03 00。
                if (i + 7 > _buffer.Count)
                    return i;
                if (_buffer[i + 4] != 0x02 || _buffer[i + 5] != 0xF0 || _buffer[i + 6] != 0x80)
                    continue;
                total = len;
                return i;
            }
            return -1;
        }
    }

    private static uint _upstreamSelected = 0x00000002;

    /// <summary>系统自带远程桌面在 X.224 Connect Request 里报的 requestedProtocols,用来回写靶机的 SC_CORE。</summary>
    private static uint _clientRequested;

    /// <summary>
    /// 把靶机 MCS Connect Response 里 SC_CORE.clientRequestedProtocols 改回系统自带远程桌面
    /// 真正请求过的值(实测 0xB = SSL|HYBRID|HYBRID_EX)。
    ///
    /// 为什么必须改:系统自带远程桌面会拿这个字段和自己发出的 requestedProtocols 对,不一致就在
    /// 收到 Connect Response 后不到 1ms 发 Disconnect Provider Ultimatum 走人,弹
    /// 「发生身份验证错误(代码: 0x609)」。KDE krdp bug 526514 里代理只请求 0x3 时
    /// 踩的是同一个坑(原话:「the Windows client compares it with the 0xb it sent, and it
    /// disconnects with error 0x609 after Erect Domain」)。我们上行请求的是 0x2,
    /// 靶机回的就是 0x2,而系统自带远程桌面发的是 0xB。
    ///
    /// SC_CORE 块头是 01 0C(客户端那边是 01 C0,不会撞),数据 = version(4) +
    /// clientRequestedProtocols(4)[+ earlyUserAuthResult(4)]。同样用 version 主版本号
    /// 0x08 做准入。
    /// </summary>
    private static byte[] PatchClientRequestedProtocols(byte[] frame, uint requested)
    {
        if (requested == 0)
            return frame;
        // X.224 Data + Connect-Response[MCS],只有这一帧里会有 SC_CORE。
        if (frame.Length < 16 || frame[4] != 0x02 || frame[5] != 0xF0 || frame[6] != 0x80
            || frame[7] != 0x7F || frame[8] != 0x66)
            return frame;

        for (var i = 10; i + 12 <= frame.Length; i++)
        {
            if (frame[i] != 0x01 || frame[i + 1] != 0x0C)
                continue;
            var blockLen = (ushort)(frame[i + 2] | (frame[i + 3] << 8));
            if (blockLen < 12 || i + blockLen > frame.Length)
                continue;
            if (frame[i + 4 + 2] != 0x08)
                continue;                                   // version 主版本号不是 8,不是 SC_CORE

            var at = i + 8;
            var old = (uint)(frame[at] | (frame[at + 1] << 8) | (frame[at + 2] << 16) | (frame[at + 3] << 24));
            if (old > 0x1F)
                continue;                                   // 不像个协议选型值,再找
            if (old == requested)
                return frame;

            var patched = (byte[])frame.Clone();
            patched[at] = (byte)requested;
            patched[at + 1] = (byte)(requested >> 8);
            patched[at + 2] = (byte)(requested >> 16);
            patched[at + 3] = (byte)(requested >> 24);
            Note($"已把 Connect Response 里的 clientRequestedProtocols 从 0x{old:X} 改成 0x{requested:X}(偏移 {at})");
            return patched;
        }
        Note("Connect Response 里没定位到 clientRequestedProtocols,原样转发(系统自带远程桌面大概会 0x609 走人)。");
        return frame;
    }

    /// <summary>对靶机也只请求 TLS(0x01),即彻底不做 NLA。用来验证靶机肯不肯收非 NLA 会话。</summary>
    private static bool _upSsl;

    /// <summary>强行对系统自带远程桌面报 SSL(即使它只请求了 HYBRID),用来试系统自带远程桌面会不会接受。</summary>
    private static bool _forceSsl;

    /// <summary>
    /// 把系统自带远程桌面的 MCS Connect Initial 里 CS_CORE.serverSelectedProtocol 改成上行
    /// 靶机真正选中的值(实测 0x02 = HYBRID)。
    ///
    /// 为什么非改不可:下行我们故意让系统自带远程桌面走标准安全层,它就在 CS_CORE 里回了 0x00;
    /// 而靶机是按 NLA 建的会话,它校验这个字段 —— 对不上就在 MCS 交接处直接断连
    /// (产品代码 RdpClient.Handshake 里对同一个坑写了注释)。
    ///
    /// 为什么不能整条换成我们生成的那份:靶机的 MCS Connect Response 只回一串
    /// channel id,顺序 = 它收到的声明顺序;而系统自带远程桌面是按自己发出的顺序去下标配号的。
    /// 系统自带远程桌面摆的是 rdpdr→rdpsnd→cliprdr→drdynvc,我们摆的是 rdpdr→cliprdr→rdpsnd→drdynvc,
    /// 一替换系统自带远程桌面就把 cliprdr 的数据写到 rdpsnd 的通道号上,后面的报文全乱。
    /// 所以只改这一位,其余字节原样留着。
    ///
    /// 定位用 spec 固定偏移(MS-RDPBCGR 2.2.1.3.1,相对 CS_CORE 数据起点):
    /// serverSelectedProtocol 在 +208。绝对位置 = 块起点 + 4(块头) + 208 = 块起点 + 212。
    /// 实测系统自带远程桌面的 CS_CORE 在 132,132+212 = 344 处正是 00 00 00 00;
    /// 同帧 272 = 18 00(highColorDepth)、276 = AF 07(earlyCapabilityFlags),
    /// 前面对得上就说明排布没飘。用 version 高字节 0x08 做准入(不校低字节,
    /// 系统自带远程桌面是 0x0008000D、我们是 0x00080004)。
    /// </summary>
    private static byte[] PatchServerSelectedProtocol(byte[] frame, uint selected)
    {
        // X.224 Data + Connect-Initial[MCS] + BER + GCC,只有这一帧里会有 CS_CORE。
        if (frame.Length < 16 || frame[4] != 0x02 || frame[5] != 0xF0 || frame[6] != 0x80
            || frame[7] != 0x7F || frame[8] != 0x65)
            return frame;

        for (var i = 10; i + 216 <= frame.Length; i++)
        {
            if (frame[i] != 0x01 || frame[i + 1] != 0xC0)
                continue;
            var blockLen = (ushort)(frame[i + 2] | (frame[i + 3] << 8));
            if (blockLen < 216 || i + blockLen > frame.Length)
                continue;
            if (frame[i + 4 + 2] != 0x08)
                continue;                                   // version 主版本号不是 8(系统自带远程桌面 0x0008000D / 我们 0x00080004),不是 CS_CORE

            var at = i + 212;
            var old = (uint)(frame[at] | (frame[at + 1] << 8) | (frame[at + 2] << 16) | (frame[at + 3] << 24));
            if (old > 0x08)
                continue;                                   // 不像个协议选型值,再找
            if (old == selected)
                return frame;

            var patched = (byte[])frame.Clone();
            patched[at] = (byte)selected;
            patched[at + 1] = (byte)(selected >> 8);
            patched[at + 2] = (byte)(selected >> 16);
            patched[at + 3] = (byte)(selected >> 24);
            Note($"已把 Connect Initial 里的 serverSelectedProtocol 从 0x{old:X} 改成 0x{selected:X}(偏移 {at})");
            return patched;
        }
        Note("Connect Initial 里没定位到 serverSelectedProtocol,原样转发(靶机很可能拒接)。");
        return frame;
    }

    /// <summary>
    /// 找 Client Random 结构里的 "rcst" 魔数。光比四个字符不行 —— 后面 cliprdr 携带的
    /// 文本里完全可能出现这四个字节,误判会把正经报文丢了。所以再要求往前 40 字节
    /// 正好是 header(0x00000001) + length(0x00000104 = 260):中间那 32 字节是随机数。
    /// </summary>
    private static int IndexOfClientRandom(byte[] frame)
    {
        for (var i = 40; i + 4 <= frame.Length; i++)
        {
            if (frame[i] != (byte)'r' || frame[i + 1] != (byte)'c' || frame[i + 2] != (byte)'s' || frame[i + 3] != (byte)'t')
                continue;
            if (frame[i - 40] == 0x01 && frame[i - 39] == 0x00 && frame[i - 38] == 0x00 && frame[i - 37] == 0x00
                && frame[i - 36] == 0x04 && frame[i - 35] == 0x01 && frame[i - 34] == 0x00 && frame[i - 33] == 0x00)
                return i;
        }
        return -1;
    }

    /// <summary>
    /// 读一整包:TPKT 头 = 03 00 + 大端总长。NLA 之后服务端还会发 T.125 MF_RR
    /// (四个 0 字节,没有 TPKT 头),这里把它当成一个合法帧原样带走。
    /// 只留给「握手开始前读 X.224 连接请求」那一处,中继循环走 <see cref="Relay"/> 的原始直通。
    /// </summary>
    private static byte[] ReadTpktBytes(Stream s)
    {
        var head = ReadExact(s, 4) ?? throw new IOException("对端已关闭");
        if (head is [0x00, 0x00, 0x00, 0x00])
            return head;
        if (head[0] != 3)
            return head;   // 不是 TPKT:原样带走,别把流读乱

        var total = (head[2] << 8) | head[3];
        if (total < 4)
            return head;

        var rest = ReadExact(s, total - 4) ?? throw new IOException("包被截断");
        return head.Concat(rest).ToArray();
    }

    private static byte[]? ReadExact(Stream s, int n)
    {
        var buf = new byte[n];
        var got = 0;
        while (got < n)
        {
            var read = s.Read(buf, got, n - got);
            if (read <= 0)
                return got == 0 ? null : buf.AsSpan(0, got).ToArray();
            got += read;
        }
        return buf;
    }

    /// <summary>
    /// X.224 CR 尾部的 RDP Negotiation Request。位置不是写死的:X.224 头的长短
    /// 取决于有没有 explicit-sequence 那四个字节,而 LI 记的是它自己之后还剩多少字节,
    /// 所以协商数据固定是最后 8 字节、头长 = LI - 7(1 字节 code + 4 字节 ref/class + 8 字节协商)。
    /// 早先按 02 00 02 00 从尾部扫是不行的 —— 请求包的 type 是 01,不是 02。
    /// </summary>
    private static uint ReadRequestedProtocol(byte[] cr)
    {
        var nego = 4 + X224HeaderLength(cr);
        if (nego + 8 > cr.Length || cr[nego] != TypeNegotiationRequest)
            return 0;
        return (uint)(cr[nego + 4] | (cr[nego + 5] << 8) | (cr[nego + 6] << 16) | (cr[nego + 7] << 24));
    }

    private const byte TypeNegotiationRequest = 0x01;
    private const byte TypeNegotiationResponse = 0x02;
    private const byte TypeNegotiationFailure = 0x03;
    private const uint SslRequiredByServer = 0x00000001;

    /// <summary>
    /// X.224 RDP_NEG_FAILURE:协商没谈成,但报文形状和 Confirm 一样
    /// (LI/code/ref/class 照拄 CR,把 code 改成 0xD0),末尾换成失败数据。
    /// </summary>
    private static byte[] BuildNegotiationFailure(byte[] clientCr, uint failureCode)
    {
        var x224 = clientCr[4..(4 + X224HeaderLength(clientCr))].ToArray();
        x224[1] = 0xD0;
        var nego = new byte[]
        {
            TypeNegotiationFailure, 0x00,     // type = RDP_NEG_FAILURE, flags = 0
            0x08, 0x00,                       // length = 8
            (byte)failureCode, (byte)(failureCode >> 8),
            (byte)(failureCode >> 16), (byte)(failureCode >> 24),
        };
        var total = 4 + x224.Length + nego.Length;
        return new byte[] { 3, 0, (byte)(total >> 8), (byte)total }
            .Concat(x224).Concat(nego).ToArray();
    }

    /// <summary>TPKT 之后、协商数据之前的那段 X.224 头有多长(含 LI 自己)。</summary>
    private static int X224HeaderLength(byte[] cr)
    {
        if (cr.Length < 12)
            throw new IOException($"X.224 CR 只有 {cr.Length} 字节,不像样的协商包");
        if (cr[0] != 3 || cr[5] != 0xE0)
            throw new IOException($"收到的不是 X.224 Connection Request(头 {Convert.ToHexString(cr[..Math.Min(12, cr.Length)])})");

        var li = cr[4];
        var len = li - 7;
        if (len is not (7 or 11) || 4 + len + 8 > cr.Length)
            throw new IOException($"X.224 LI=0x{li:X2} 推出来的头长 {len} 不对");
        return len;
    }

    /// <summary>
    /// 伪造一个 X.224 Connect Confirm,把协商结果写成 selectedProtocol。
    ///
    /// 头照抄 CR 的那 7~11 字节(把 code 0xE0 改成 0xD0),协商数据自己摆:
    /// type=02 + flags=00 + length=08 00 + selectedProtocol。
    /// LI 不用重算,它记的是「LI 之后还剩多少字节」,而 CR 和 CC 的 头+协商数据 一样长。
    /// 注意别把 CR 的 TPKT 头一起拄进来 —— 那样等于套了两层 TPKT,系统自带远程桌面直接 RST。
    /// </summary>
    private static byte[] BuildNegotiationConfirm(byte[] clientCr, uint selectedProtocol)
    {
        var x224 = clientCr[4..(4 + X224HeaderLength(clientCr))].ToArray();
        x224[1] = 0xD0;                       // Connection Confirm
        var nego = new byte[]
        {
            TypeNegotiationResponse, 0x00,    // type = RDP_NEG_RSP, flags = 0
            0x08, 0x00,                       // length = 8
            (byte)selectedProtocol, (byte)(selectedProtocol >> 8),
            (byte)(selectedProtocol >> 16), (byte)(selectedProtocol >> 24),
        };
        var total = 4 + x224.Length + nego.Length;
        return new byte[] { 3, 0, (byte)(total >> 8), (byte)total }
            .Concat(x224).Concat(nego).ToArray();
    }

    private static X509Certificate2? _cert;

    /// <summary>
    /// 一张临时自签证书。系统自带远程桌面在 authentication level:i:0 下既不校验信任链、
    /// 也因为没有 CredSSP 而不会做公钥绑定,所以内容无所谓,能撑起 TLS 就行。
    /// </summary>
    private static X509Certificate2 EphemeralCertificate()
    {
        if (_cert is not null)
            return _cert;

        using var rsaKey = RSA.Create(2048);
        var req = new CertificateRequest("CN=rdpmitm", rsaKey,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        var self = req.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
        // Schannel 要一个带私钥上下文的副本,导一遍再读回来最稳。
        _cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pfx), (string?)null);
        return _cert;
    }

    private static void Dump(string tag, byte[] data)
    {
        var text = $"[{Clock.Elapsed.TotalSeconds:000.000}] {tag} len={data.Length}\n{Convert.ToHexString(data)}\n";
        var bytes = System.Text.Encoding.ASCII.GetBytes(text);
        lock (LogLock)
            File.AppendAllBytes(_logPath, bytes);
    }

    private static void Note(string msg)
    {
        Console.WriteLine(msg);
        var bytes = System.Text.Encoding.UTF8.GetBytes($"[{Clock.Elapsed.TotalSeconds:000.000}] # {msg}\n");
        lock (LogLock)
            File.AppendAllBytes(_logPath, bytes);
    }

    private static string? ParseFlag(string[] args, string name)
    {
        for (var i = 0; i + 1 < args.Length; i++)
            if (args[i] == name)
                return args[i + 1];
        return null;
    }

    private static (string Host, int Port) SplitEndpoint(string value)
    {
        var at = value.LastIndexOf(':');
        return at < 0 ? (value, 3389) : (value[..at], int.Parse(value[(at + 1)..]));
    }
}

/// <summary>从 TalosDesk 设备清单(%APPDATA%\TalosDesk\devices.json)读某台机器的凭据。</summary>
internal static class Vault
{
    public static bool TryGet(string host, out string user, out string password)
    {
        user = "";
        password = "";
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TalosDesk", "devices.json");
        if (!File.Exists(path))
            return false;

        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        foreach (var element in document.RootElement.EnumerateArray())
        {
            var deviceHost = element.TryGetProperty("Host", out var h) ? h.GetString() ?? "" : "";
            if (!string.Equals(deviceHost, host, StringComparison.OrdinalIgnoreCase))
                continue;

            user = element.TryGetProperty("User", out var u) ? u.GetString() ?? "" : "";
            var cipher = element.TryGetProperty("PasswordCipher", out var c) ? c.GetString() : null;
            if (string.IsNullOrEmpty(cipher))
                return false;

            var plain = ProtectedData.Unprotect(Convert.FromBase64String(cipher), null,
                DataProtectionScope.CurrentUser);
            password = System.Text.Encoding.UTF8.GetString(plain);
            return true;
        }

        return false;
    }
}
