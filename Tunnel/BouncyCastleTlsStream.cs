using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using BcCertificateRequest = Org.BouncyCastle.Tls.CertificateRequest;

namespace TalosDesk.Tunnel;

/// <summary>
/// 用 BouncyCastle 自带的 TLS 栈兜底。
///
/// 【为什么要它】Windows 10 的 Schannel 没有可用的 TLS 1.3 客户端,而不少机场的
/// 伪装站点只谈 TLS 1.3 —— 此时 <see cref="System.Net.Security.SslStream"/> 只会吐
/// 「要求的函数不受支持」或收到服务端的 ProtocolVersion alert。Clash 们能连,
/// 正是因为它们自带 TLS 实现,不依赖系统栈。
///
/// 【它是唯一路径】隧道层不再碰系统 TLS:Win7/8/10 到 11 跑的是同一套代码,
/// 不会出现「同一条订阅在 A 机器能连、B 机器连不上」这种看系统脸色的事。
///
/// 【代价】BC 是纯托管实现:记录层加解密比 Schannel 慢,而且它的 Stream 只有同步
/// 读写 —— 所以外面还得包一层投到线程池的适配(见 <see cref="BlockingToAsyncStream"/>)。
/// </summary>
public static class BouncyCastleTlsStream
{
    /// <summary>
    /// 在已连通的裸字节流上跑一次 TLS 握手,返回该字节流之上的应用数据流。
    /// onNegotiated 用来把「到底谈成了 1.2 还是 1.3」带出去:日志里没有这一行,
    /// 「连不上」和「降到了 1.2」就只能靠猜。
    /// </summary>
    public static Stream Wrap(Stream transport, TunnelNode node, Action<ProtocolVersion>? onNegotiated = null)
    {
        var sni = ServerNameOf(node);
        var protocol = new TlsClientProtocol(transport);

        try
        {
            protocol.Connect(new Client(node, sni, onNegotiated));
            return new BlockingToAsyncStream(protocol.Stream);
        }
        catch
        {
            try { protocol.Stream.Dispose(); } catch (Exception) { /* 握手失败时已经半死 */ }
            throw;
        }
    }

    /// <summary>SNI 与证书校验都按这个名字:节点显式给的 > ws 的 Host 头 > 服务器地址。</summary>
    private static string ServerNameOf(TunnelNode node) =>
        !string.IsNullOrWhiteSpace(node.Sni) ? node.Sni
        : !string.IsNullOrWhiteSpace(node.HostHeader) ? node.HostHeader
        : node.Server;

    private sealed class Client : DefaultTlsClient
    {
        private readonly TunnelNode _node;
        private readonly string _sni;
        private readonly Action<ProtocolVersion>? _onNegotiated;

        public Client(TunnelNode node, string sni, Action<ProtocolVersion>? onNegotiated)
            : base(new BcTlsCrypto(new SecureRandom()))
        {
            _node = node;
            _sni = sni;
            _onNegotiated = onNegotiated;
        }

        /// <summary>服务端选定的版本在这里就能拿到,不必再去内部上下文里挖。</summary>
        public override void NotifyServerVersion(ProtocolVersion serverVersion)
        {
            base.NotifyServerVersion(serverVersion);
            _onNegotiated?.Invoke(serverVersion);
        }

        /// <summary>1.3 优先,但 1.2 也留着:老节点不至于因此连不上。</summary>
        protected override ProtocolVersion[] GetSupportedVersions() =>
            new[] { ProtocolVersion.TLSv13, ProtocolVersion.TLSv12 };

        public override TlsAuthentication GetAuthentication() =>
            _node.AllowInsecure ? new AcceptAny() : new Verify(_sni);

        public override IDictionary<int, byte[]> GetClientExtensions()
        {
            var extensions = base.GetClientExtensions() ?? new Dictionary<int, byte[]>();

            if (_sni.Length > 0)
            {
                TlsExtensionsUtilities.AddServerNameExtensionClient(
                    extensions,
                    new List<ServerName> { new(NameType.host_name, Encoding.ASCII.GetBytes(_sni)) });
            }

            // WebSocket 跑在 HTTP/1.1 上,gRPC(gun)只谈 h2;节点显式写了 alpn 就按它来。
            var protocols = AlpnOf(_node);
            if (protocols.Count > 0)
                TlsExtensionsUtilities.AddAlpnExtensionClient(extensions, protocols);

            return extensions;
        }

        private static List<ProtocolName> AlpnOf(TunnelNode node)
        {
            var names = new List<ProtocolName>();
            if (!string.IsNullOrWhiteSpace(node.Alpn))
            {
                foreach (var name in node.Alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    names.Add(NameOf(name));
                return names;
            }

            if (node.Transport == TunnelTransport.WebSocket)
                names.Add(ProtocolName.Http_1_1);
            else if (node.Transport == TunnelTransport.Grpc)
                names.Add(ProtocolName.Http_2_Tls);

            return names;
        }

        private static ProtocolName NameOf(string name) => name switch
        {
            "h2" => ProtocolName.Http_2_Tls,
            "http/1.1" => ProtocolName.Http_1_1,
            _ => throw new TunnelException($"不认识的 ALPN:{name}"),
        };
    }

    /// <summary>节点允许自签时走这里:不做任何证书判断。</summary>
    private sealed class AcceptAny : TlsAuthentication
    {
        public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
        {
        }

        public TlsCredentials GetClientCredentials(BcCertificateRequest certificateRequest) => null!;
    }

    /// <summary>
    /// 默认路径的证书校验:链要能建起来,名字要对得上。
    /// 这里不图方便一律放行 —— 放行等于把中间人攻击的门打开。
    /// </summary>
    private sealed class Verify : TlsAuthentication
    {
        private readonly string _host;

        public Verify(string host) => _host = host;

        public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
        {
            var chain = serverCertificate.Certificate?.GetCertificateList();
            if (chain is null || chain.Length == 0)
                throw new TunnelException("对方没有提供证书");

            using var leaf = X509CertificateLoader.LoadCertificate(chain[0].GetEncoded());

            if (!NameMatches(leaf, _host))
            {
                throw new TunnelException(
                    $"证书与 {_host} 不匹配(证书签给 {leaf.GetNameInfo(X509NameType.DnsName, false)})");
            }

            using var verifier = new X509Chain();
            // 机场多在内网/自签环境做中转,吊销列表基本查不到,查了只会误杀。
            verifier.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            if (!verifier.Build(leaf))
            {
                var reason = verifier.ChainStatus
                    .Select(s => s.StatusInformation.Trim())
                    .FirstOrDefault(s => s.Length > 0) ?? "证书链不完整";
                throw new TunnelException($"{_host} 的证书校验失败:{reason}");
            }
        }

        public TlsCredentials GetClientCredentials(BcCertificateRequest certificateRequest) => null!;

        /// <summary>按 SAN(退回到 CN)比对主机名,支持一级通配。</summary>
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

            // 通配只能盖一级:*.example.com 匹配 a.example.com,不匹配 a.b.example.com。
            if (!pattern.StartsWith("*.", StringComparison.Ordinal))
                return false;

            var suffix = pattern[1..];
            var dot = host.IndexOf('.', StringComparison.Ordinal);
            return dot > 0
                && host.Length > dot
                && host[dot..].Equals(suffix, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 把 BC 那个只有同步读写的 Stream 包成异步友好的流。
    ///
    /// 【为什么必须包】.NET 的 Stream.ReadAsync 默认实现会在调用线程上同步把 Read 跑完 ——
    /// 隧道读写一旦落在 UI 线程上,整个界面就卡死。这里显式投到线程池,
    /// 代价是每条隧道长期占一个阻塞线程;相比卡死界面,这个交换是值得的。
    /// </summary>
    private sealed class BlockingToAsyncStream : Stream
    {
        private readonly Stream _inner;

        public BlockingToAsyncStream(Stream inner) => _inner = inner;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => Task.Run(_inner.Flush, ct);

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => _inner.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested)
                return ValueTask.FromCanceled<int>(ct);

            // 取消不了已经阻塞在 socket 上的 Read,靠调用方 Dispose 把它顶出来。
            return new ValueTask<int>(Task.Run(() => _inner.Read(buffer.Span), CancellationToken.None));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested)
                return ValueTask.FromCanceled(ct);

            return new ValueTask(Task.Run(() => _inner.Write(buffer.Span), CancellationToken.None));
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _inner.Dispose(); } catch (Exception) { /* 对端已断 */ }
            }

            base.Dispose(disposing);
        }
    }
}
