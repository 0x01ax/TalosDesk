using System.IO;
using System.Text;
using TalosDesk.Quic;

namespace TalosDesk.Tunnel;

/// <summary>
/// Hysteria2:整条链路活在一个 QUIC 连接里 —— UDP 之上 TLS 1.3,认证走 HTTP/3,
/// 认证过了以后每一条 TCP 连接开一条双向流:流里先说目标地址,之后纯字节透传。
///
/// 【为什么它不走 TunnelDialer】
/// 其余四种协议都是「TCP →(可选)TLS →(可选)WS/gRPC」,一条 Stream 铺完。
/// Hysteria2 跑在 UDP 上,而且 TLS 在 QUIC 内部由我们自己的握手实现,
/// 与 BouncyCastle 的流式 TLS 是两套东西 —— 硬塞进同一条管道只会让两边都变形。
///
/// 【为什么一条 TCP 连接独占一条 QUIC 连接】
/// QUIC 本来是为了复用:一个连接上挂几十条流,握手只做一次。但 TalosDesk 里
/// 「开一条隧道」等于「开一条会话流」,流的生命期就是会话的生命期 ——
/// 复用要引入一份跨会话的连接池、空闲回收和失效重连,而这些状态的 bug
/// 表现为「新会话莫名用了旧连接的密钥」。这里先用最简单也最不会错的做法:
/// 一条流一个连接,谁关流谁关 UDP socket。多花一次往返,换掉一整类竞态。
///
/// 【这个协议穿不了系统代理】系统代理是 HTTP CONNECT,只能承载 TCP;
/// 节点这一跳是 QUIC(UDP),没法塞进去。所以 <see cref="TunnelNode.ViaSystemProxy"/>
/// 对 Hysteria2 节点无效 —— 一律直连。
/// </summary>
public sealed class Hysteria2Tunnel : ITunnel
{
    /// <summary>Hysteria2 自己的请求帧类型(不在 QUIC 的帧空间里,所以从 0x401 起)。</summary>
    private const ulong TcpRequestFrame = 0x401;

    /// <summary>认证成功的状态码。不是 200 —— Hysteria2 用一个非标准码明确区分「代理通了」。</summary>
    private const int AuthOkStatus = 233;

    /// <summary>TCP 状态:0 是成功,其余都是服务端给的失败原因。</summary>
    private const byte TcpStatusSuccess = 0;

    /// <summary>试探响应尾部 padding 字段的等待上限,见 <see cref="SkipOptionalPaddingAsync"/>。</summary>
    private static readonly TimeSpan PaddingProbe = TimeSpan.FromSeconds(2);

    private readonly TunnelNode _node;

    public Hysteria2Tunnel(TunnelNode node) => _node = node;

    public string Describe => $"Hysteria2 {_node.Endpoint}";

    /// <summary>
    /// 握手时服务端出示的叶子证书。给排障与「取 pinSHA256 指纹」用;
    /// 握手还没完成时为 null。
    /// </summary>
    public System.Security.Cryptography.X509Certificates.X509Certificate2? ServerCertificate { get; private set; }

    public async Task<Stream> OpenAsync(string host, int port, CancellationToken ct)
    {
        var password = _node.ReadPassword();
        if (string.IsNullOrEmpty(password))
            throw new TunnelException($"{_node.Name}: 缺少 Hysteria2 认证口令");

        var options = OptionsFor(_node);

        QuicConnection connection;
        try
        {
            connection = await QuicConnection
                .ConnectAsync(_node.Server, _node.Port, options, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is QuicException or System.Net.Sockets.SocketException)
        {
            throw new TunnelException($"{_node.Name}: QUIC 握手失败({ex.Message})", ex);
        }

        ServerCertificate = connection.ServerCertificate;

        try
        {
            var http = new Http3Client(connection);
            await http.InitializeAsync(ct).ConfigureAwait(false);
            await AuthenticateAsync(http, password, ct).ConfigureAwait(false);

            var stream = await OpenTcpStreamAsync(connection, host, port, ct).ConfigureAwait(false);

            // 流与 QUIC 连接同寿:上层关流时把 UDP socket 一起收掉,否则每次建连漏一个。
            return new OwnedStream(stream, connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static QuicConnectOptions OptionsFor(TunnelNode node) => new()
    {
        ServerName = string.IsNullOrWhiteSpace(node.Sni) ? node.Server : node.Sni,
        // Hysteria2 服务端只认 h3:认证本身就是一个 HTTP/3 请求。
        AlpnProtocols = new[] { "h3" },
        AllowInsecure = node.AllowInsecure,
        PinSha256 = node.PinSha256,
        Timeout = TunnelDialer.DefaultTimeout,
        Obfuscator = ObfuscatorFor(node),
    };

    /// <summary>
    /// 混淆这一层不认得节点,只认得口令:订阅里的 obfs 与 obfs-password 是两个字段,
    /// 缺哪个都不算数(口令为空时 Salamander 会直接报错,比握手超时好排查得多)。
    /// </summary>
    private static IQuicDatagramCodec? ObfuscatorFor(TunnelNode node)
    {
        if (node.Obfs.Length == 0)
            return null;

        if (!node.Obfs.Equals("salamander", StringComparison.OrdinalIgnoreCase))
            throw new TunnelException($"{node.Name}: 不认识的 Hysteria2 混淆 {node.Obfs}");

        var obfsPassword = node.ReadObfsPassword();
        if (string.IsNullOrEmpty(obfsPassword))
            throw new TunnelException($"{node.Name}: {node.Obfs} 混淆缺少 obfs-password");

        return new Salamander(obfsPassword);
    }

    /// <summary>
    /// 认证:POST https://hysteria/auth,口令放在 Hysteria-Auth 头里。
    /// :authority 必须是协议写死的主机名 hysteria,不是节点的真实地址。
    /// </summary>
    private async Task AuthenticateAsync(Http3Client http, string password, CancellationToken ct)
    {
        var request = new List<(string Name, string Value)>
        {
            (":method", "POST"),
            (":scheme", "https"),
            (":authority", "hysteria"),
            (":path", "/auth"),
            ("hysteria-auth", password),
            ("user-agent", "TalosDesk"),
        };

        Http3Response response;
        try
        {
            response = await http.SendAsync(request, body: null, ct).ConfigureAwait(false);
        }
        catch (QuicException ex)
        {
            throw new TunnelException($"{_node.Name}: Hysteria2 认证没有回音({ex.Message})", ex);
        }

        if (response.Status != AuthOkStatus)
            throw new TunnelException($"{_node.Name}: Hysteria2 认证被拒(HTTP {response.Status})");
    }

    /// <summary>开一条 bidi 流,写完目标地址、读完应答,把流原样交给上层透传。</summary>
    private async Task<Stream> OpenTcpStreamAsync(
        QuicConnection connection,
        string host,
        int port,
        CancellationToken ct)
    {
        var stream = connection.OpenStream();

        try
        {
            await stream.WriteAsync(BuildTcpRequest(host, port), ct).ConfigureAwait(false);

            var (status, message) = await ReadTcpResponseAsync(stream, ct).ConfigureAwait(false);
            if (status != TcpStatusSuccess)
            {
                throw new TunnelException(string.IsNullOrEmpty(message)
                    ? $"{_node.Name}: 节点拒绝连接 {host}:{port}"
                    : $"{_node.Name}: 节点拒绝连接 {host}:{port} —— {message}");
            }

            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// TCPRequest 帧:帧类型 0x401 + 地址长度 + 地址 + 填充长度 + 填充。
    /// 地址是纯文本 "host:port"(IPv6 加方括号):域名交给节点自己解析,
    /// 不像 SOCKS5 那样还得先选一个地址类型字节。
    /// </summary>
    internal static byte[] BuildTcpRequest(string host, int port, ReadOnlySpan<byte> padding = default)
    {
        var address = Encoding.ASCII.GetBytes(host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}");

        var request = new QuicWriter(16 + address.Length + padding.Length);
        request.WriteVarint(TcpRequestFrame);
        request.WriteVarint((ulong)address.Length);
        request.WriteBytes(address);
        // 填充只为打散包长(避开按长度指纹的 DPI),不参与语义,这里不掺。
        request.WriteVarint((ulong)padding.Length);
        request.WriteBytes(padding);
        return request.ToArray();
    }

    /// <summary>响应 = 状态(1 字节)+ 消息长度 + 消息 + 填充长度 + 填充。</summary>
    private static async Task<(byte Status, string Message)> ReadTcpResponseAsync(
        Stream stream,
        CancellationToken ct)
    {
        var status = new byte[1];
        await stream.ReadExactlyAsync(status, ct).ConfigureAwait(false);

        var length = await ReadVarintAsync(stream, ct).ConfigureAwait(false);
        if (length > 4096)
            throw new QuicException($"Hysteria2 响应消息过长:{length}");

        var message = new byte[(int)length];
        if (message.Length > 0)
            await stream.ReadExactlyAsync(message, ct).ConfigureAwait(false);

        await SkipOptionalPaddingAsync(stream, ct).ConfigureAwait(false);

        return (status[0], Encoding.UTF8.GetString(message));
    }

    /// <summary>
    /// 扔掉响应尾部的填充。这一步不能省:填充字节留在流里会被上层当成
    /// 目标站回的第一段数据,HTTPS 握手从此错位,而错位在加密链路里极难看出源头。
    ///
    /// 用短超时试探是因为「某些服务端不发这个字段」—— 发了立刻就能读到,
    /// 没发则等一小会放行,不让一个可选字段把整条连接吊死。
    /// </summary>
    private static async Task SkipOptionalPaddingAsync(Stream stream, CancellationToken ct)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(PaddingProbe);

        ulong length;
        try
        {
            length = await ReadVarintAsync(stream, probe.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return;   // 没有填充字段,后面就是纯数据
        }

        var buffer = new byte[256];
        var remaining = (long)length;
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(remaining, buffer.Length);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, chunk), ct).ConfigureAwait(false);
            remaining -= chunk;
        }
    }

    /// <summary>
    /// 从流里读一个 QUIC 可变长整数。不能用 <see cref="QuicReader"/> ——
    /// 那个要一整段缓冲,而流上的数据是陆续到的。
    /// </summary>
    private static async Task<ulong> ReadVarintAsync(Stream stream, CancellationToken ct)
    {
        var head = new byte[1];
        await stream.ReadExactlyAsync(head, ct).ConfigureAwait(false);

        var size = 1 << (head[0] >> 6);
        var value = (ulong)(head[0] & 0x3F);

        if (size == 1)
            return value;

        var rest = new byte[size - 1];
        await stream.ReadExactlyAsync(rest, ct).ConfigureAwait(false);
        foreach (var next in rest)
            value = (value << 8) | next;

        return value;
    }
}
