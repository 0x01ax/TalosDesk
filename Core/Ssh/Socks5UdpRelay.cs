using System.Net;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Net;

namespace TalosDesk.Ssh;

/// <summary>
/// SOCKS5 的 UDP ASSOCIATE 隧道(RFC 1928 §7)。
///
/// 和 CONNECT 不一样:UDP 没有连接,必须先开一条 TCP 控制连接问代理要中继端点,
/// 这条控制连接要一直开着 —— 它一关,关联就结束。之后每个数据报都要自己套一层
/// SOCKS5 UDP 头(RSV/FRAG/目标地址/端口),回包再把这层头拆掉。
///
/// 这里只管「封装、收发、拆包」;发什么、结果怎么解读由 UdpProbe/ProxyProbe 决定。
/// 分片(FRAG≠0)不实现:探测报文都是小包,用不上,遇到就如实报错而不是猜。
/// </summary>
public sealed class Socks5UdpRelay : IDisposable
{
    private readonly TcpClient _control;
    private readonly UdpClient _udp;
    private readonly IPEndPoint _relay;

    private Socks5UdpRelay(TcpClient control, UdpClient udp, IPEndPoint relay, string where)
    {
        _control = control;
        _udp = udp;
        _relay = relay;
        Where = where;
    }

    /// <summary>代理端点(卡片和原始输出里要写清楚经的是谁)。</summary>
    public string Where { get; }

    public IPEndPoint RelayEndpoint => _relay;

    /// <summary>
    /// 连上代理、完成方法协商,然后要一个 UDP 中继端点。
    /// 先绑本地 UDP 端口再发请求:有的代理会用请求里的端口回过滤。
    /// </summary>
    public static Socks5UdpRelay Open(ProxyRecord proxy, TimeSpan timeout, CancellationToken token)
    {
        var where = $"{proxy.Host}:{proxy.Port}";
        var control = new TcpClient { NoDelay = true };
        var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        try
        {
            ConnectOrThrow(control, proxy.Host, proxy.Port, timeout, $"SOCKS5 代理 {where}", token);

            var stream = control.GetStream();
            stream.ReadTimeout = TimeoutMs(timeout);
            stream.WriteTimeout = TimeoutMs(timeout);

            Socks5.Negotiate(stream, proxy, where, token);

            // DST.ADDR/DST.PORT 在 UDP ASSOCIATE 里表示"客户端将从哪发",全 0 表示不限定。
            var localPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            Socks5.SendRequest(stream, Socks5.CommandUdpAssociate, "0.0.0.0", localPort, token);

            var reply = Socks5.ReadReply(stream, where, token);
            if (reply.Rep != 0)
                throw new SshException(
                    $"SOCKS5 代理 {where} 不提供 UDP 转发:{Socks5.ReplyText(reply.Rep)}");

            var address = reply.BoundAddress;
            if (address is null || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            {
                // 不少代理按 RFC 回 0.0.0.0:0,真正的中继地址就是代理自己。
                address = ((IPEndPoint)control.Client.RemoteEndPoint!).Address;
            }

            if (address.AddressFamily != AddressFamily.InterNetwork)
                throw new SshException($"SOCKS5 代理 {where} 的 UDP 中继是 IPv6 地址,当前不支持");

            var relay = new IPEndPoint(address, reply.BoundPort);
            if (relay.Port == 0)
                throw new SshException($"SOCKS5 代理 {where} 回的 UDP 中继端口是 0,没法发");

            // 绑到中继上:内核帮我们丢掉不是它发来的数据报,不用自己比对来源。
            udp.Connect(relay);

            // 控制连接接下来只负责"别断",不再发数据。
            stream.ReadTimeout = Timeout.Infinite;
            stream.WriteTimeout = Timeout.Infinite;

            return new Socks5UdpRelay(control, udp, relay, where);
        }
        catch
        {
            control.Dispose();
            udp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 发一个探测报文并等第一个回包;超时返回 null。
    /// 无回复在 UDP 里本来就是"不确定",这里不做任何悲观加速。
    /// </summary>
    public async Task<Socks5UdpReply?> SendAsync(
        string host, int port, byte[] payload, int timeoutMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var address = Socks5.Address(host);
        var datagram = new byte[3 + address.Length + 2 + payload.Length];
        datagram[0] = 0; // RSV
        datagram[1] = 0; // RSV
        datagram[2] = 0; // FRAG
        Buffer.BlockCopy(address, 0, datagram, 3, address.Length);
        var portOffset = 3 + address.Length;
        datagram[portOffset] = (byte)(port >> 8);
        datagram[portOffset + 1] = (byte)port;
        Buffer.BlockCopy(payload, 0, datagram, portOffset + 2, payload.Length);

        // UdpClient 的 SendAsync 没有 CancellationToken 重载;连接已绑定,发送不会阻塞。
        await _udp.SendAsync(datagram, datagram.Length).ConfigureAwait(false);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Math.Clamp(timeoutMs, NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs));

        while (true)
        {
            UdpReceiveResult received;
            try
            {
                received = await _udp.ReceiveAsync(budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            var reply = Parse(received.Buffer);
            if (reply is not null)
                return reply;
            // 解析不出来就继续等:可能只是代理发来的噪声包。
        }
    }

    /// <summary>拆 UDP 头;FRAG 非 0 或头太短都返回一条带错误说明的回复,不静默重试。</summary>
    private static Socks5UdpReply? Parse(byte[] datagram)
    {
        if (datagram.Length < 4)
            return null;

        if (datagram[2] != 0)
            return new Socks5UdpReply(0, null, "", 0, $"回包被分片(FRAG={datagram[2]}),暂不支持重组");

        IPAddress? address = null;
        string hostText = "";
        var offset = 3;
        switch (datagram[offset])
        {
            case 1:
                if (datagram.Length < offset + 1 + 4 + 2)
                    return null;
                address = new IPAddress(datagram.AsSpan(offset + 1, 4).ToArray());
                offset += 1 + 4;
                break;

            case 3:
                if (datagram.Length < offset + 2)
                    return null;
                var length = datagram[offset + 1];
                if (datagram.Length < offset + 2 + length + 2)
                    return null;
                hostText = Encoding.ASCII.GetString(datagram, offset + 2, length);
                offset += 2 + length;
                break;

            case 4:
                if (datagram.Length < offset + 1 + 16 + 2)
                    return null;
                address = new IPAddress(datagram.AsSpan(offset + 1, 16).ToArray());
                offset += 1 + 16;
                break;

            default:
                return new Socks5UdpReply(0, null, "", 0, $"回包里是不认识的地址类型 {datagram[offset]}");
        }

        var port = (datagram[offset] << 8) | datagram[offset + 1];
        offset += 2;
        return new Socks5UdpReply(datagram.Length - offset, address, hostText, port, null);
    }

    private static void ConnectOrThrow(
        TcpClient client, string host, int port, TimeSpan timeout, string what, CancellationToken token)
    {
        var budget = TimeSpan.FromMilliseconds(Math.Max(timeout.TotalMilliseconds, 1000));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(budget);
        try
        {
            client.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            client.Dispose();
            throw;
        }
        catch (OperationCanceledException)
        {
            client.Dispose();
            throw new SshException($"连接 {what} 超时({budget.TotalSeconds:0} 秒)");
        }
        catch (Exception ex) when (ex is SocketException or AggregateException)
        {
            client.Dispose();
            var inner = ex is AggregateException aggregate && aggregate.InnerException is not null
                ? aggregate.InnerException
                : ex;
            throw new SshException($"连不上 {what} —— {inner.Message}", ex);
        }
    }

    private static int TimeoutMs(TimeSpan timeout) => timeout <= TimeSpan.Zero
        ? Timeout.Infinite
        : (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue);

    public void Dispose()
    {
        _udp.Dispose();
        _control.Dispose();
    }
}

/// <summary>UDP 中继回包:去掉 SOCKS5 头之后的载荷长度与来源。</summary>
public sealed record Socks5UdpReply(
    int PayloadBytes, IPAddress? SourceAddress, string SourceHost, int SourcePort, string? Error);
