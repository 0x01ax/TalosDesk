using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Net;
using TalosDesk.Tunnel;

namespace TalosDesk.Ssh;

/// <summary>
/// 按代理设置把连接铺到目标跟前。
///
/// 跳板机是拿另一台设备的 SSH 连接开一条 direct-tcpip 通道,而那条设备自己也可以挂代理设置,
/// 于是多跳是递归出来的,不需要"第几跳"这种字段。成环在建立时检测。
///
/// 出口只有一个(返回 HostLink),所以 SSH / RDP / VNC / Telnet 共用这一份代理语义,
/// 不用各自再实现一遍 SOCKS5 和 CONNECT。
/// </summary>
public static class ProxyConnector
{
    public static HostLink Connect(SshConnectOptions options, Action<string>? log = null,
        CancellationToken token = default) =>
        // timeout 用 SshConnectOptions.Timeout(TimeSpan.Zero 表示"用默认值");
        // 非 SSH 协议按自己的超时习惯显式给。
        Connect(options.Host, options.Port, options.Timeout, options.Proxy, log, token, options.HostKeyAcceptor,
            options.AutoAcceptHostKey);

    /// <summary>
    /// 协议无关的入口:RDP / VNC / Telnet 都从这里拿连路。
    /// proxy 为空就是直连,给了就按代理设置铺(SOCKS5 / HTTP CONNECT / 跳板机,可多跳)。
    /// </summary>
    public static HostLink Connect(string host, int port, TimeSpan timeout, ProxyRecord? proxy,
        Action<string>? log = null, CancellationToken token = default,
        Func<HostKeyVerification, bool>? hostKeyAcceptor = null, bool autoAcceptHostKey = true)
    {
        token.ThrowIfCancellationRequested();
        // 成环、跳板设备被删,这些光看引用关系就知道,没必要先连上第一跳再报 ——
        // A→B→A 要是等连上才发现,用户已经白等了两轮超时。
        CheckChain(proxy);

        return Open(proxy, host, port, timeout, log, new HashSet<string>(StringComparer.Ordinal), token, hostKeyAcceptor,
            autoAcceptHostKey);
    }

    /// <summary>
    /// 顺着 ProxyId / DeviceId 把整条链走一遍,只读数据,不建连接。
    /// 每跳都要落到一台设备上,所以设备一旦重复就是环,不用另外记代理设置。
    /// </summary>
    private static void CheckChain(ProxyRecord? start)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var proxy = start;

        while (proxy is not null && proxy.Kind == ProxyKind.Jump)
        {
            var device = FindJumpDevice(proxy);
            if (!visited.Add(device.Id))
                throw new SshException($"跳板链成环了:又回到了「{device.Name}」,请检查代理设置之间的引用");

            proxy = ProxyStore.Instance.Find(device.ProxyId);
        }
    }

    private static HostLink Open(ProxyRecord? proxy, string host, int port, TimeSpan timeout, Action<string>? log,
        HashSet<string> chain, CancellationToken token, Func<HostKeyVerification, bool>? hostKeyAcceptor,
        bool autoAcceptHostKey)
    {
        if (proxy is null)
            return Direct(host, port, timeout, token, log);

        return proxy.Kind switch
        {
            ProxyKind.Jump => ViaJump(proxy, host, port, timeout, log, chain, token, hostKeyAcceptor, autoAcceptHostKey),
            ProxyKind.Socks5 => ViaSocks5(proxy, host, port, timeout, token, log),
            ProxyKind.Http => ViaHttpProxy(proxy, host, port, timeout, token, log),
            ProxyKind.Tunnel => ViaTunnel(proxy, host, port, timeout, token),
            _ => throw new SshException($"不认识的代理类型 {proxy.Kind}"),
        };
    }

    // ---- 订阅节点隧道 ----

    /// <summary>
    /// 订阅节点:协议握手交给 Tunnel 层,这里只把它接进同一条连路。
    /// 于是 SSH / RDP / VNC / Telnet / 诊断 / Agent 模型请求全都自动获得支持。
    /// </summary>
    private static HostLink ViaTunnel(ProxyRecord proxy, string host, int port, TimeSpan timeout, CancellationToken token)
    {
        var node = proxy.Node
            ?? throw new SshException($"代理设置「{proxy.DisplayName}」里没有节点参数,请重新导入订阅");

        try
        {
            var stream = TunnelRegistry.Open(node, host, port, timeout, token);
            return new HostLink(stream, $"经 {node.ProtocolName} {node.Endpoint}", stream);
        }
        catch (TunnelException ex)
        {
            // 上层只认 SshException(它是所有连路失败的统一形状),在这里换一下。
            throw new SshException(ex.Message, ex);
        }
    }

    // ---- 直连 ----

    private static HostLink Direct(string host, int port, TimeSpan timeout, CancellationToken token, Action<string>? log)
    {
        var client = ConnectOrThrow(host, port, timeout, $"{host}:{port}", token, log);
        using var registration = token.Register(client.Dispose);
        try
        {
            return new HostLink(client.GetStream(), "直连", client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // ---- SOCKS5 ----

    private static HostLink ViaSocks5(ProxyRecord proxy, string host, int port, TimeSpan timeout, CancellationToken token, Action<string>? log)
    {
        var where = $"{proxy.Host}:{proxy.Port}";
        var client = ConnectOrThrow(proxy.Host, proxy.Port, timeout, $"SOCKS5 代理 {where}", token, log);
        using var registration = token.Register(client.Dispose);
        try
        {

            var stream = client.GetStream();
            stream.ReadTimeout = TimeoutMs(timeout);
            stream.WriteTimeout = TimeoutMs(timeout);

            // 方法协商(含用户名密码子协商),CONNECT 与 UDP ASSOCIATE 共用一份实现。
            Socks5.Negotiate(stream, proxy, where, token);

            // CONNECT:地址按 IP 还是域名分三种写法,RFC 1928 §4
            Socks5.SendRequest(stream, Socks5.CommandConnect, host, port, token);
            var reply = Socks5.ReadReply(stream, where, token);
            if (reply.Rep != 0)
                throw new SshException($"SOCKS5 代理 {where} 拒绝连接到 {host}:{port}:{Socks5.ReplyText(reply.Rep)}");

            // 握手结束就把超时撤掉:之后这条流跑的是 SSH 的长连接,不能带着握手的那点时限。
            // 复位是 Timeout.Infinite(-1),写 0 会被 NetworkStream 直接拒掉。
            stream.ReadTimeout = Timeout.Infinite;
            stream.WriteTimeout = Timeout.Infinite;
            return new HostLink(stream, $"经 SOCKS5 {where}", client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // ---- HTTP CONNECT ----

    private static HostLink ViaHttpProxy(ProxyRecord proxy, string host, int port, TimeSpan timeout, CancellationToken token, Action<string>? log)
    {
        var where = $"{proxy.Host}:{proxy.Port}";
        var client = ConnectOrThrow(proxy.Host, proxy.Port, timeout, $"HTTP 代理 {where}", token, log);
        using var registration = token.Register(client.Dispose);
        try
        {

            var stream = client.GetStream();
            stream.ReadTimeout = TimeoutMs(timeout);
            stream.WriteTimeout = TimeoutMs(timeout);

            var request = new StringBuilder();
            request.Append($"CONNECT {host}:{port} HTTP/1.1\r\n");
            request.Append($"Host: {host}:{port}\r\n");
            if (!string.IsNullOrEmpty(proxy.User))
            {
                var authToken = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{proxy.User}:{proxy.ReadPassword() ?? ""}"));
                request.Append($"Proxy-Authorization: Basic {authToken}\r\n");
            }
            request.Append("\r\n");

            var bytes = Encoding.ASCII.GetBytes(request.ToString());
            Socks5.WriteExactly(stream, bytes, token);

            // 逐字节读到空行为止:代理可能回 407 带一堆头,也可能直接回 200。
            var header = new StringBuilder();
            while (header.Length < 8192)
            {
                var one = Socks5.ReadExactly(stream, 1, token)[0];
                if (one < 0)
                    throw new SshException($"HTTP 代理 {where} 在应答中途断开");
                header.Append((char)one);
                if (header.Length >= 4 &&
                    header[^1] == '\n' && header[^2] == '\r' && header[^3] == '\n' && header[^4] == '\r')
                    break;
            }

            var firstLine = header.ToString().Split("\r\n", 2)[0];
            if (!IsHttpSuccess(firstLine))
            {
                var hint = firstLine.Contains(" 407", StringComparison.Ordinal)
                    ? "(代理要求认证,填上用户名与密码)"
                    : "";
                throw new SshException($"HTTP 代理 {where} 拒绝连接到 {host}:{port}:{firstLine}{hint}");
            }

            stream.ReadTimeout = Timeout.Infinite;
            stream.WriteTimeout = Timeout.Infinite;
            return new HostLink(stream, $"经 HTTP 代理 {where}", client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static bool IsHttpSuccess(string statusLine)
    {
        // "HTTP/1.1 200 Connection established"
        var parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[1].StartsWith("2", StringComparison.Ordinal);
    }

    // ---- 跳板机 ----

    private static DeviceRecord FindJumpDevice(ProxyRecord proxy) =>
        DeviceStore.Instance.Devices.FirstOrDefault(d => d.Id == proxy.DeviceId)
        ?? throw new SshException($"代理设置「{proxy.DisplayName}」的跳板设备已经不在主机清单里了,请重新选一台");

    private static HostLink ViaJump(ProxyRecord proxy, string host, int port, TimeSpan timeout, Action<string>? log,
        HashSet<string> chain, CancellationToken token, Func<HostKeyVerification, bool>? hostKeyAcceptor,
        bool autoAcceptHostKey)
    {
        var device = FindJumpDevice(proxy);

        // CheckChain 已经读过一遍了,这里是运行时护栏:设备清单在长命进程里会被改,
        // 真递归下去时再挡一次,免得两条路有一头漏掉。
        if (!chain.Add(device.Id))
            throw new SshException($"跳板链成环了:又回到了「{device.Name}」,请检查代理设置之间的引用");

        try
        {
            log?.Invoke($"[proxy] 经跳板机「{device.Name}」{device.Host}:{device.Port}");

            var options = new SshConnectOptions
            {
                Host = device.Host,
                Port = device.Port,
                User = device.User,
                Password = DeviceStore.ReadPassword(device) ?? "",
                KeyPath = string.IsNullOrWhiteSpace(device.KeyPath) ? null : device.KeyPath,
                KeyPassphrase = DeviceStore.ReadKeyPassphrase(device),
                VerifyHostKey = device.VerifyHostKey,
                AutoAcceptHostKey = autoAcceptHostKey,
                KnownFingerprint = KnownHosts.Get(device.Host, device.Port),
                HostKeyAcceptor = hostKeyAcceptor,
                // 跳板机自己也能挂代理设置 —— 多跳就是这里递归出来的
                Proxy = ProxyStore.Instance.Find(device.ProxyId),
                Timeout = timeout,
            };

            var forwarder = SshPortForwarder.Open(options, log, token: token);
            try
            {
                var tunnel = forwarder.OpenTunnel(host, port, token);
                return new HostLink(tunnel, $"经跳板机 {device.Name}", tunnel, forwarder);
            }
            catch
            {
                forwarder.Dispose();
                throw;
            }
        }
        finally
        {
            chain.Remove(device.Id);
        }
    }

    // ---- 小工具 ----

    /// <summary>
    /// Stream 的超时只认 Timeout.Infinite(-1) 或正数,给 0 会当场抛;
    /// 而调用方表达「不设超时」时用的是 TimeSpan.Zero,所以在这里统一翻译。
    /// </summary>
    private static int TimeoutMs(TimeSpan timeout) => timeout <= TimeSpan.Zero
        ? Timeout.Infinite
        : (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue);

    private static TcpClient ConnectOrThrow(string host, int port, TimeSpan timeout, string what,
        CancellationToken token, Action<string>? log)
    {
        token.ThrowIfCancellationRequested();
        // 没设超时的调用方(TimeSpan.Zero)不能变成"立刻算超时",给一份够用的默认值。
        if (timeout <= TimeSpan.Zero)
            timeout = TimeSpan.FromSeconds(15);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeout);
        try
        {
            return TcpConnector.ConnectAsync(host, port, timeout, budget.Token, log).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            throw new SshException($"连接 {what} 超时({timeout.TotalSeconds:0} 秒)");
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception ex) when (ex is SocketException or AggregateException or OperationCanceledException)
        {
            throw new SshException($"连不上 {what} —— {Describe(ex)}", ex);
        }
    }

    private static string Describe(Exception ex)
    {
        var inner = ex is AggregateException aggregate && aggregate.InnerException is not null
            ? aggregate.InnerException
            : ex;
        return inner is SocketException socket ? socket.Message : inner.Message;
    }

}
