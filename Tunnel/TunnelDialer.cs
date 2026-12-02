using System.IO;
using System.Net.Sockets;
using TalosDesk.Net;

namespace TalosDesk.Tunnel;

/// <summary>
/// 把一个节点的外层连路铺好:TCP →(可选)TLS 或 REALITY →(可选)WebSocket / gRPC。
///
/// 【出口只有一个 Stream】
/// 五种协议在上面只负责写自己的握手/加密,不再各自关心代理怎么连、证书怎么校验。
/// 这一层与 SSH 的 HostLink 是同一个思路:上层拿到字节流就够了。
///
/// 【TLS 为什么不用系统的】
/// Windows 10 的 Schannel 没有可用的 TLS 1.3 客户端(显式要 1.3 报「因为算法不同」,
/// 默认协商又被服务端回 ProtocolVersion alert),而机场的伪装站点常常只谈 1.3。
/// 系统栈也谈不下 TLS 指纹伪装。所以这里一律用自带的 BouncyCastle TLS ——
/// 一套实现、一种行为,不因用户的操作系统版本而变成两种产品。
/// 代价是纯托管加解密的吞吐不如 Schannel,换来的是「装在 Win10 上也能连」。
/// </summary>
public static class TunnelDialer
{
    /// <summary>建连 + 握手的默认超时。给足 TLS 与 WS 的时间,又不至于让人干等。</summary>
    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromSeconds(15);

    public static async Task<Stream> DialAsync(TunnelNode node, CancellationToken ct) =>
        (await DialExAsync(node, ct, captureRaw: false).ConfigureAwait(false)).Stream;

    /// <summary>
    /// 同 <see cref="DialAsync"/>,但可以额外交出「TLS 之下那一层」的裸字节流。
    /// xtls-rprx-vision 切直连时要绕开自己建的外层 TLS 直接从 socket 读,
    /// 没有这个句柄就只能把裸字节当 TLS 记录去解。
    /// </summary>
    internal static async Task<DialedStream> DialExAsync(TunnelNode node, CancellationToken ct, bool captureRaw)
    {
        if (string.IsNullOrWhiteSpace(node.Server) || node.Port is < 1 or > 65535)
            throw new TunnelException("节点地址或端口不完整");

        // gRPC 必须跑 HTTP/2,帧与流控都由 SocketsHttpHandler 接管;
        // 它那边同样只接我们给的连路,自己不再碰系统 TLS(见 GrpcClientStream)。
        if (node.Transport == TunnelTransport.Grpc)
            return new DialedStream(await GrpcClientStream.ConnectAsync(node, ct).ConfigureAwait(false), null);

        var client = new TcpClient { NoDelay = true };
        HostLink? relayed = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(DefaultTimeout);

        try
        {
            Stream stream;
            if (TrySystemProxy(node, out var relay))
            {
                // CONNECT 是同步的,投到线程池里,别堵着调用方(可能正是 UI 线程)。
                relayed = await Task.Run(
                    () => HttpProxyConnector.Connect(relay.Host, relay.Port, node.Server, node.Port, DefaultTimeout),
                    budget.Token).ConfigureAwait(false);
                stream = relayed.Stream;
            }
            else
            {
                await client.ConnectAsync(node.Server, node.Port, budget.Token).ConfigureAwait(false);
                stream = client.GetStream();
            }

            // 交给调用方的是「TLS 之前」那一层:vision 切直连要的就是它。
            var raw = captureRaw ? stream : null;

            // REALITY 必须自己发 ClientHello(认证信息在 session id 里,指纹也得自己挑),
            // 所以它走 "TLS" 那一档 —— 只是不经过 BouncyCastle。
            if (node.Reality)
            {
                stream = await Task
                    .Run(() => RealityTls.Connect(stream, node), budget.Token)
                    .ConfigureAwait(false);
            }
            else if (node.UseTls)
            {
                // 同步握手,丢到线程池里跑,别堵着调用方(可能正是 UI 线程)。
                stream = await Task
                    .Run(() => BouncyCastleTlsStream.Wrap(stream, node), budget.Token)
                    .ConfigureAwait(false);
            }

            if (node.Transport == TunnelTransport.WebSocket)
                stream = await WebSocketClientStream.ConnectAsync(stream, node, budget.Token).ConfigureAwait(false);

            // WS 之后裸流已经没有意义(vision 不允许 WS,规则层已经拦了),这里仍按原样交出。
            return new DialedStream(new OwnedStream(stream, (IDisposable?)relayed ?? client), raw);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Dispose(relayed, client);
            throw new TunnelException($"连接 {node.Endpoint} 超时({DefaultTimeout.TotalSeconds:0} 秒)");
        }
        catch (Exception)
        {
            Dispose(relayed, client);
            throw;
        }
    }

    private static void Dispose(HostLink? relayed, TcpClient client)
    {
        if (relayed is not null)
            relayed.Dispose();
        else
            client.Dispose();
    }

    /// <summary>
    /// 这个节点要不要经系统代理出去:<see cref="TunnelNode.ViaSystemProxy"/> 只有诊断探针
    /// (tools/probe-sub)会置上,用来复现「经系统代理拨号」;产品里测延迟与会话拨号一律直连。
    /// 要探测得出代理、且 PAC 没把节点地址判直连;探测失败就当直连(不能因此连不上)。
    /// </summary>
    private static bool TrySystemProxy(TunnelNode node, out (string Host, int Port) relay)
    {
        relay = default;
        if (!node.ViaSystemProxy)
            return false;

        // 探测看的是「发往这个地址要不要经代理」,所以给它一个和实际拨号一致的 https 目标;
        // IPv6 字面量在 Uri 里必须带方括号。
        var literal = node.Server.Contains(':', StringComparison.Ordinal) ? $"[{node.Server}]" : node.Server;
        if (!Uri.TryCreate($"https://{literal}:{node.Port}/", UriKind.Absolute, out var target))
            return false;

        var found = SystemProxyProbe.Resolve(target);
        if (found is null)
            return false;

        relay = found.Value;
        return true;
    }
}

/// <summary>建好的一条连路:TLS 之上的流,以及(可选)TLS 之下的裸字节流。</summary>
internal sealed record DialedStream(Stream Stream, Stream? Raw);

/// <summary>
/// 把「底层流 + 它的所有者」绑成一个。谁关这个流,谁负责把 TcpClient 也关掉 ——
/// 只关 NetworkStream 不关 TcpClient 会漏 socket。
/// </summary>
internal sealed class OwnedStream : Stream
{
    private readonly Stream _inner;
    private readonly IDisposable _owner;

    public OwnedStream(Stream inner, IDisposable owner)
    {
        _inner = inner;
        _owner = owner;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        _inner.ReadAsync(buffer, offset, count, ct);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        _inner.ReadAsync(buffer, ct);
    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        _inner.WriteAsync(buffer, offset, count, ct);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        _inner.WriteAsync(buffer, ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _inner.Dispose(); } catch (Exception) { /* 已经断了 */ }
            try { _owner.Dispose(); } catch (Exception) { /* 已经断了 */ }
        }
        base.Dispose(disposing);
    }
}

/// <summary>隧道层的失败。消息直接给用户看,所以每条都说清是哪个环节、下一步该改什么。</summary>
public sealed class TunnelException : Exception
{
    public TunnelException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
