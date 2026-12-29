using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TalosDesk.Hosts;
using TalosDesk.Net;
using TalosDesk.Ssh;

namespace TalosDesk.Rdp;

/// <summary>连 RDP 时能调的参数。</summary>
public sealed class RdpConnectOptions
{
    public required string Host { get; init; }

    public int Port { get; init; } = 3389;

    /// <summary>我们能接受的安全层。服务端会在其中挑一个。</summary>
    public RdpProtocol RequestedProtocols { get; init; } = RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx;

    /// <summary>上次记住的服务端证书 SHA-256(大写十六进制)。留空表示走 TOFU(首次记录,变化时询问)。</summary>
    public string? ExpectedFingerprint { get; init; }

    /// <summary>服务端证书指纹变化时的人工确认入口(界面层提供);为空或返回 false 则拒绝连接。</summary>
    public Func<RdpCertificateVerification, bool>? CertificateAcceptor { get; init; }

    public int TimeoutSeconds { get; init; } = 10;

    /// <summary>
    /// 连路:设备挂了代理设置就把它传进来,为空就是直连。
    ///
    /// RDP 不关心代理是 SOCKS5、HTTP CONNECT 还是跳板机 —— 拿到一条流之后
    /// X.224 / TLS / MCS 全跑在它上面,和直连时没有区别。代理语义只在这一处收口,
    /// 免得 RDP、VNC、Telnet 各写一套。
    /// </summary>
    public ProxyRecord? Proxy { get; init; }

    /// <summary>
    /// 取消令牌:连接阶段(含 DNS/TCP 建连、代理握手、X.224 协商、TLS 握手)被取消时立刻
    /// dispose 连路并抛 <see cref="OperationCanceledException"/>。
    /// 建连完成后的会话读写不再受它影响。
    /// </summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>是否在 X.224 协商里请求扩展客户端数据(0x01);RDP-UDP 需要它来带 CS_MULTITRANSPORT。</summary>
    public bool ExtendedClientData { get; init; }

    public Action<string>? Log { get; init; }
}

/// <summary>
/// RDP 链路的第一段:TCP → X.224 协商 → TLS。
/// 后面的 MCS / CredSSP / 图形都跑在这个 <see cref="Stream"/> 上。
/// </summary>
public sealed class RdpConnection : IDisposable
{
    private readonly HostLink _link;
    private bool _disposed;

    private RdpConnection(HostLink link, Stream stream, SslStream? tls, RdpConnectResult result)
    {
        _link = link;
        Stream = stream;
        Tls = tls;
        Result = result;
    }

    /// <summary>后续阶段读写用这个流:选中的协议不是标准安全层时它是 TLS。</summary>
    public Stream Stream { get; }

    /// <summary>连接时用的主机名或地址。CredSSP 要拿它拼 TERMSRV/... 服务名。</summary>
    public string Host { get; private set; } = "";

    /// <summary>连接用的端口。RDP-UDP 隧道连同一地址的同一端口(UDP)。</summary>
    public int Port { get; private set; }

    /// <summary>是否经代理/跳板机建连;UDP 到不了服务端,隧道协商据此拒绝。</summary>
    public bool UsesProxy { get; private set; }

    public SslStream? Tls { get; }

    public RdpConnectResult Result { get; }

    /// <summary>服务端证书的 SHA-256(大写十六进制,不带分隔符)。</summary>
    public string CertificateSha256 { get; private set; } = "";

    public X509Certificate2? ServerCertificate { get; private set; }

    /// <summary>这条连接走的是哪条连路(直连 / SOCKS5 / HTTP 代理 / 跳板机),日志和状态栏用。</summary>
    public string Route => _link.Route;

    public static RdpConnection Connect(RdpConnectOptions options)
    {
        var log = options.Log ?? (_ => { });
        var token = options.CancellationToken;
        var timing = Stopwatch.StartNew();
        HostLink? link = null;
        CancellationTokenRegistration interrupt = default;
        try
        {
            token.ThrowIfCancellationRequested();
            link = ProxyConnector.Connect(options.Host, options.Port,
                TimeSpan.FromSeconds(options.TimeoutSeconds), options.Proxy, log, token);
            token.ThrowIfCancellationRequested();
            log($"连路 {link.Route} → {options.Host}:{options.Port}");
            log($"[rdp-timing] transport={timing.ElapsedMilliseconds}ms");
            timing.Restart();

            var stream = link.Stream;

            // 取消时直接关掉底层连路:后面 X.224 确认与 TLS 握手都是同步 Read,
            // 没法传令牌,只能靠关流把它们从阻塞中叫醒。
            interrupt = token.Register(() =>
            {
                try
                {
                    link.Dispose();
                }
                catch
                {
                    // 关流只是为了让阻塞读提前返回
                }
            });

            // 裸 TCP 才有时限可设。跳板机交回来的是自定义隧道流,超时跟着那条 SSH 连接走,
            // 在这里硬设反而会抛 NotSupportedException。
            if (stream is NetworkStream net)
            {
                net.ReadTimeout = options.TimeoutSeconds * 1000;
                net.WriteTimeout = options.TimeoutSeconds * 1000;
            }

            var request = RdpNegotiation.BuildConnectionRequest(options.RequestedProtocols, options.ExtendedClientData);
            stream.Write(request, 0, request.Length);
            token.ThrowIfCancellationRequested();
            log($"发出 X.224 连接请求({request.Length} 字节),请求协议 0x{(int)options.RequestedProtocols:X}");

            byte[] confirm;
            try
            {
                confirm = ReadTpkt(stream);
            }
            catch (IOException ex)
            {
                // 包格式不对、或者对面根本不是 RDP,服务端会直接关连接而不回确认包。
                throw new RdpException("服务端在协商阶段直接断开了连接,没有回 X.224 确认包。", ex);
            }
            token.ThrowIfCancellationRequested();

            var result = RdpNegotiation.ParseConnectionConfirm(confirm);
            log($"[rdp-timing] x224={timing.ElapsedMilliseconds}ms");
            timing.Restart();
            if (result.Failure is { } failure)
                throw new RdpException($"服务端拒绝了协商:{RdpNegotiation.Describe(failure)}(失败码 {(int)failure})");

            log($"服务端选择:{RdpNegotiation.Describe(result.Protocol)}");

            if (result.Protocol == RdpProtocol.Standard)
                throw new RdpException(
                    "服务端要求标准 RDP 安全层(RC4 自协商密钥),这一层目前没有实现。\n" +
                    "请在服务端开启「要求使用网络级别身份验证」或用 TLS/Hybrid 的策略。");

            var (tls, certificate, fingerprint) = StartTls(stream, options.Host, log);
            log($"[rdp-timing] tls={timing.ElapsedMilliseconds}ms");
            timing.Restart();
            token.ThrowIfCancellationRequested();

            // 和 SSH 的主机密钥一样做 TOFU:首次记录,之后一致放行,变化时人工确认。
            try
            {
                RdpCertificateVerifier.Verify(options.Host, options.Port, fingerprint, certificate.Subject,
                    options.ExpectedFingerprint, options.CertificateAcceptor, log);
                log($"[rdp-timing] certificate={timing.ElapsedMilliseconds}ms");
            }
            catch
            {
                tls.Dispose();
                throw;
            }

            interrupt.Dispose();
            return new RdpConnection(link, tls, tls, result)
            {
                Host = options.Host,
                Port = options.Port,
                UsesProxy = options.Proxy is not null,
                CertificateSha256 = fingerprint,
                ServerCertificate = certificate,
            };
        }
        catch (Exception ex) when (token.IsCancellationRequested)
        {
            interrupt.Dispose();
            link?.Dispose();
            throw new OperationCanceledException("RDP 连接已取消", ex, token);
        }
        catch
        {
            interrupt.Dispose();
            link?.Dispose();
            throw;
        }
    }

    /// <summary>把异常链里最后一句有用的描述挑出来:外层通常只是「认证失败」。</summary>
    private static string Describe(Exception ex)
    {
        var last = ex;
        while (last.InnerException is { } inner)
            last = inner;

        return last is Win32Exception ? $"{last.Message}(Win32 0x{last.HResult:X8})" : last.Message;
    }

    private static (SslStream Tls, X509Certificate2 Certificate, string Fingerprint) StartTls(Stream inner, string host, Action<string> log)
    {
        // 诊断:RDP_TAP=1 时在裸网络流外贴一层字节旁路,按 TLS 记录成帧打印 RX/TX。
        // 用于钉死 CredSSP→MCS 在同一 TLS 上的交接点(亚因 a 我方 MCS 封装 vs b 服务端 auth 后再发 TLS 报文)。
        // 默认不设该环境变量时完全不参与数据路径,产品行为不变。
        if (Environment.GetEnvironmentVariable("RDP_TAP") == "1")
        {
            log("RDP_TAP=1:已挂裸流 TLS 记录旁路");
            inner = new RdpTap(inner, log);
        }

        X509Certificate2? captured = null;
        var tls = new SslStream(
            inner,
            leaveInnerStreamOpen: true,
            (_, certificate, _, _) =>
            {
                // RDP 服务端用的是机器自签名的证书,系统信任链本来就过不了。
                // 和 SSH 的主机密钥一样处理:先记下来,下次连同一个指纹才算同机。
                if (certificate is not null)
                    captured = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                return true;
            });

        var protocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        try
        {
            tls.AuthenticateAsClient(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = protocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // 关掉 TLS 会话恢复(.NET 10 的 AllowTlsResume)。Schannel 按进程缓存
                // 会话票据,同进程里「连上→关掉→再连同一台」时第二次握手会带上票据
                // 试图恢复,但 RDP 服务端每条连接都建全新密钥上下文、并不认这份缓存:
                // 双方密钥流错位,服务端回的 CredSSP Type2 直接解不开,表现为偶发的
                // "The decryption operation failed"(0x80090304)。系统自带远程桌面也是每次全新握手。
                AllowTlsResume = false,
            });
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            tls.Dispose();
            // 外层永远只有一句 Authentication failed,根因(Win32 码、安全包没有凭据之类)在内层。
            // 不把最内层那句带出来,用户只能看到「失败」而拿不到任何线索。
            throw new RdpException($"TLS 握手失败:{Describe(ex)}", ex);
        }

        var certificate = captured;
        if (certificate is null && tls.RemoteCertificate is { } remote)
            certificate = X509CertificateLoader.LoadCertificate(remote.GetRawCertData());

        if (certificate is null)
        {
            tls.Dispose();
            throw new RdpException("TLS 握完了但服务端没给证书");
        }

        var fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        log($"TLS 已建立({tls.SslProtocol}),服务端证书 {certificate.Subject}");
        log($"证书 SHA-256 {fingerprint}");
        return (tls, certificate, fingerprint);
    }

    /// <summary>
    /// 按 TPKT 读一整包(头是 03 00 + 大端长度)。log 给了就把跳过的 MF_RR 报一声。
    /// onNonTpkt 用于接住上一阶段(如 NLA 收尾)没被读走的报文:它拿到的是「已读出的 4 字节 +
    /// 底层流」拼成的流;返回 null 表示这段已消化、继续读下一包 TPKT,返回异常则抛出。
    /// </summary>
    public static byte[] ReadTpkt(Stream stream, Action<string>? log = null, Func<Stream, Exception?>? onNonTpkt = null)
    {
        while (true)
        {
            var header = ReadExactly(stream, 4);

            // T.125 的 Multi Fragment Restart(MF_RR)编码就四个 0 字节,不带 TPKT 头。
            // NLA 走完时 Windows 服务端会先发它一下复位分段状态,再等客户端的 MCS Connect Initial;
            // 把它当坏包报出去,就会把「身份验证其实已经过了」误读成连接被断。
            if (header is [0x00, 0x00, 0x00, 0x00])
            {
                log?.Invoke("读到 T.125 MF_RR(00 00 00 00),跳过,继续读下一包");
                continue;
            }

            if (header[0] != 0x03)
            {
                if (onNonTpkt is not null)
                {
                    Exception? failure;
                    using (var prefixed = new PrefixedStream(stream, header))
                    {
                        try
                        {
                            failure = onNonTpkt(prefixed);
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }
                    }

                    if (failure is not null)
                        throw failure;
                    continue;
                }

                // 对端在这里发过来的多半不是 TPKT,而是上一阶段没被接走的字节。
                // 只报一个版本号看不出名堂,顺手再读一截原文贴进异常里。
                var extra = "";
                try
                {
                    extra = " 后续 " + Convert.ToHexString(ReadExactly(stream, 28));
                }
                catch
                {
                    // 读不到就算了,不影响原来的结论。
                }

                throw new RdpException($"TPKT 版本不对:0x{header[0]:X2}({Convert.ToHexString(header)}){extra}");
            }

            var length = (header[2] << 8) | header[3];
            if (length < 7)
                throw new RdpException($"TPKT 长度不合理:{length}");

            var body = ReadExactly(stream, length - 4);
            var packet = new byte[length];
            header.CopyTo(packet, 0);
            body.CopyTo(packet, 4);
            return packet;
        }
    }

    /// <summary>把数据按 TPKT 包一封写出去。</summary>
    public void WriteTpkt(ReadOnlySpan<byte> payload)
    {
        var total = 4 + payload.Length;
        // 头 + 正文合成一个缓冲一次性写:SslStream 每次 Write 会切成独立 TLS 记录。
        // 若把 4 字节 TPKT 头和正文分两次写,就会发出「一条只有头的记录 + 一条正文记录」,
        // Windows RDS 的 MCS 读取要求每个 TPKT PDU 完整落在单条 TLS 记录里,拆开会导致它
        // 在解析 Connect Initial 时立即断连。参照 FreeRDP/系统自带远程桌面:整包一次发。
        var packet = new byte[total];
        packet[0] = 0x03;
        packet[1] = 0x00;
        packet[2] = (byte)(total >> 8);
        packet[3] = (byte)total;
        payload.CopyTo(packet.AsSpan(4));
        Stream.Write(packet, 0, total);
        Stream.Flush();
    }

    /// <summary>
    /// 不做任何封装，把字节原样写到流上。
    /// FastPath 输入 PDU 只能这样发:它自己就是最外层，取代了 TPKT/X.224/MCS 三层。
    /// </summary>
    public void WriteRaw(ReadOnlySpan<byte> payload)
    {
        Stream.Write(payload);
        Stream.Flush();
    }

    /// <summary>已读出的前缀字节 + 底层流,供 onNonTpkt 回调从报文的第一个字节开始重新解析。</summary>
    private sealed class PrefixedStream : Stream
    {
        private readonly Stream _inner;
        private readonly byte[] _prefix;
        private int _position;

        public PrefixedStream(Stream inner, byte[] prefix)
        {
            _inner = inner;
            _prefix = prefix;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
                return 0;

            if (_position < _prefix.Length)
            {
                var take = Math.Min(count, _prefix.Length - _position);
                Array.Copy(_prefix, _position, buffer, offset, take);
                _position += take;
                return take;
            }

            return _inner.Read(buffer, offset, count);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] ReadExactly(Stream stream, int count)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = stream.Read(buffer, offset, count - offset);
            if (read <= 0)
                throw new RdpException("服务端提前关闭了连接");
            offset += read;
        }

        return buffer;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Tls?.Dispose();
        _link.Dispose();
    }
}
