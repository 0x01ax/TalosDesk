using System.IO;
using System.Net.Sockets;

namespace TalosDesk.Tunnel;

/// <summary>
/// 把一个节点的外层连路铺好:TCP →(可选)TLS →(可选)WebSocket / gRPC。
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

    public static async Task<Stream> DialAsync(TunnelNode node, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(node.Server) || node.Port is < 1 or > 65535)
            throw new TunnelException("节点地址或端口不完整");

        // gRPC 必须跑 HTTP/2,帧与流控都由 SocketsHttpHandler 接管;
        // 它那边同样只接我们给的连路,自己不再碰系统 TLS(见 GrpcClientStream)。
        if (node.Transport == TunnelTransport.Grpc)
            return await GrpcClientStream.ConnectAsync(node, ct).ConfigureAwait(false);

        var client = new TcpClient { NoDelay = true };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(DefaultTimeout);

        try
        {
            await client.ConnectAsync(node.Server, node.Port, budget.Token).ConfigureAwait(false);
            Stream stream = client.GetStream();

            // BC 的握手是同步的,丢到线程池里跑,别堵着调用方(可能正是 UI 线程)。
            if (node.UseTls)
            {
                stream = await Task
                    .Run(() => BouncyCastleTlsStream.Wrap(stream, node), budget.Token)
                    .ConfigureAwait(false);
            }

            if (node.Transport == TunnelTransport.WebSocket)
                stream = await WebSocketClientStream.ConnectAsync(stream, node, budget.Token).ConfigureAwait(false);

            return new OwnedStream(stream, client);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new TunnelException($"连接 {node.Endpoint} 超时({DefaultTimeout.TotalSeconds:0} 秒)");
        }
        catch (Exception)
        {
            client.Dispose();
            throw;
        }
    }
}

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
