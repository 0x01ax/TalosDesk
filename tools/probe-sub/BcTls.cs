using System.IO;
using System.Text;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace SubProbe;

/// <summary>
/// 用 BouncyCastle 自带的 TLS 实现握手,绕开 Windows Schannel 的版本限制。
/// 只用于验收试验:如果这条路能连上,产品里就可以在 SslStream 失败后回退到它。
/// </summary>
internal static class BcTls
{
    public static Stream Connect(Stream transport, string sni)
    {
        var protocol = new TlsClientProtocol(transport);
        protocol.Connect(new Client(new BcTlsCrypto(new SecureRandom()), sni));
        return protocol.Stream;
    }

    private sealed class Client : DefaultTlsClient
    {
        private readonly string _sni;

        public Client(TlsCrypto crypto, string sni) : base(crypto) => _sni = sni;

        /// <summary>
        /// 关键点:Win10 的 Schannel 给不出 TLS1.3,而 BC 自带实现可以直接声明 1.3。
        /// </summary>
        protected override ProtocolVersion[] GetSupportedVersions() =>
            new[] { ProtocolVersion.TLSv13, ProtocolVersion.TLSv12 };

        /// <summary>探针只验证握手能不能成,证书链不校验。</summary>
        public override TlsAuthentication GetAuthentication() => new AcceptAny();

        public override IDictionary<int, byte[]> GetClientExtensions()
        {
            var extensions = base.GetClientExtensions() ?? new Dictionary<int, byte[]>();
            if (_sni.Length > 0)
            {
                TlsExtensionsUtilities.AddServerNameExtensionClient(
                    extensions,
                    new List<ServerName> { new(NameType.host_name, Encoding.ASCII.GetBytes(_sni)) });
            }

            // WS 跑在 HTTP/1.1 上。不声明 ALPN 时,CDN 可能默认按 h2 处理这条
            // 连接,而我们发的是 HTTP/1.1 升级请求 —— 声明清楚免得它猜。
            TlsExtensionsUtilities.AddAlpnExtensionClient(
                extensions, new List<ProtocolName> { ProtocolName.Http_1_1 });

            return extensions;
        }
    }

    private sealed class AcceptAny : TlsAuthentication
    {
        public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
        {
        }

        public TlsCredentials GetClientCredentials(CertificateRequest certificateRequest) => null!;
    }
}
