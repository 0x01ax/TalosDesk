using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Net;

namespace TalosDesk.Ssh;

/// <summary>
/// 按代理档把连接铺到目标跟前。
///
/// 跳板机是拿另一台设备的 SSH 连接开一条 direct-tcpip 通道,而那条设备自己也可以挂代理档,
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
        Connect(options.Host, options.Port, options.Timeout, options.Proxy, log, token, options.HostKeyAcceptor);

    /// <summary>
    /// 协议无关的入口:RDP / VNC / Telnet 都从这里拿连路。
    /// proxy 为空就是直连,给了就按代理档铺(SOCKS5 / HTTP CONNECT / 跳板机,可多跳)。
    /// </summary>
    public static HostLink Connect(string host, int port, TimeSpan timeout, ProxyRecord? proxy,
        Action<string>? log = null, CancellationToken token = default,
        Func<HostKeyVerification, bool>? hostKeyAcceptor = null)
    {
        token.ThrowIfCancellationRequested();
        // 成环、跳板设备被删,这些光看引用关系就知道,没必要先连上第一跳再报 ——
        // A→B→A 要是等连上才发现,用户已经白等了两轮超时。
        CheckChain(proxy);

        return Open(proxy, host, port, timeout, log, new HashSet<string>(StringComparer.Ordinal), token, hostKeyAcceptor);
    }

    /// <summary>
    /// 顺着 ProxyId / DeviceId 把整条链走一遍,只读数据,不建连接。
    /// 每跳都要落到一台设备上,所以设备一旦重复就是环,不用另外记代理档。
    /// </summary>
    private static void CheckChain(ProxyRecord? start)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var proxy = start;

        while (proxy is not null && proxy.Kind == ProxyKind.Jump)
        {
            var device = FindJumpDevice(proxy);
            if (!visited.Add(device.Id))
                throw new SshException($"跳板链成环了:又回到了「{device.Name}」,请检查代理档之间的引用");

            proxy = ProxyStore.Instance.Find(device.ProxyId);
        }
    }

    private static HostLink Open(ProxyRecord? proxy, string host, int port, TimeSpan timeout, Action<string>? log,
        HashSet<string> chain, CancellationToken token, Func<HostKeyVerification, bool>? hostKeyAcceptor)
    {
        if (proxy is null)
            return Direct(host, port, timeout, token);

        return proxy.Kind switch
        {
            ProxyKind.Jump => ViaJump(proxy, host, port, timeout, log, chain, token, hostKeyAcceptor),
            ProxyKind.Socks5 => ViaSocks5(proxy, host, port, timeout, token),
            ProxyKind.Http => ViaHttpProxy(proxy, host, port, timeout, token),
            _ => throw new SshException($"不认识的代理类型 {proxy.Kind}"),
        };
    }

    // ---- 直连 ----

    private static HostLink Direct(string host, int port, TimeSpan timeout, CancellationToken token)
    {
        var client = new TcpClient { NoDelay = true };
        using var registration = token.Register(client.Dispose);
        try
        {
            ConnectOrThrow(client, host, port, timeout, $"{host}:{port}", token);
            return new HostLink(client.GetStream(), "直连", client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // ---- SOCKS5 ----

    private static HostLink ViaSocks5(ProxyRecord proxy, string host, int port, TimeSpan timeout, CancellationToken token)
    {
        var where = $"{proxy.Host}:{proxy.Port}";
        var client = new TcpClient { NoDelay = true };
        using var registration = token.Register(client.Dispose);
        try
        {
            ConnectOrThrow(client, proxy.Host, proxy.Port, timeout, $"SOCKS5 代理 {where}", token);

            var stream = client.GetStream();
            stream.ReadTimeout = TimeoutMs(timeout);
            stream.WriteTimeout = TimeoutMs(timeout);

            var user = proxy.User;
            var hasUser = !string.IsNullOrEmpty(user);
            var password = hasUser ? proxy.ReadPassword() ?? "" : "";

            // 方法协商:只提供「无认证」和「用户名密码」两种,其它方法(SOCKS4/GSSAPI)不支持。
            WriteExactly(stream, hasUser ? new byte[] { 5, 2, 0, 2 } : new byte[] { 5, 1, 0 }, token);
            var greeting = ReadExactly(stream, 2, token);
            if (greeting[0] != 5)
                throw new SshException($"SOCKS5 代理 {where} 回的版本是 {greeting[0]},不是 5");

            switch (greeting[1])
            {
                case 0x00:
                    break;

                case 0x02 when hasUser:
                    SocksAuth(stream, where, user, password, token);
                    break;

                case 0xFF:
                    throw new SshException(hasUser
                        ? $"SOCKS5 代理 {where} 不接受无认证,也不接受用户名密码"
                        : $"SOCKS5 代理 {where} 要求认证,请在这条代理档里填用户名和密码");

                default:
                    throw new SshException($"SOCKS5 代理 {where} 选了不支持的认证方法 0x{greeting[1]:X2}");
            }

            // CONNECT:地址按 IP 还是域名分三种写法,RFC 1928 §4
            var address = SocksAddress(host);
            var request = new byte[3 + address.Length + 2];
            request[0] = 5;
            request[1] = 1; // CONNECT
            request[2] = 0; // 保留位
            Buffer.BlockCopy(address, 0, request, 3, address.Length);
            request[^2] = (byte)(port >> 8);
            request[^1] = (byte)port;
            WriteExactly(stream, request, token);

            var head = ReadExactly(stream, 4, token);
            if (head[0] != 5)
                throw new SshException($"SOCKS5 代理 {where} 的 CONNECT 应答版本异常({head[0]})");
            if (head[1] != 0)
                throw new SshException($"SOCKS5 代理 {where} 拒绝连接到 {host}:{port}:{SocksReplyText(head[1])}");

            // 应答里带着它自己绑定的地址,长度随类型变化,必须读干净,否则隧道第一个字节就错位。
            var skip = head[3] switch
            {
                1 => 4 + 2,
                3 => 1 + ReadExactly(stream, 1, token)[0] + 2,
                4 => 16 + 2,
                _ => throw new SshException($"SOCKS5 代理 {where} 回了不认识的地址类型 {head[3]}"),
            };
            ReadExactly(stream, skip, token);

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

    private static void SocksAuth(Stream stream, string where, string user, string password, CancellationToken token)
    {
        var userBytes = Encoding.UTF8.GetBytes(user);
        var passBytes = Encoding.UTF8.GetBytes(password);
        if (userBytes.Length > 255 || passBytes.Length > 255)
            throw new SshException("SOCKS5 的用户名或密码超过 255 字节,代理装不下");

        var auth = new byte[3 + userBytes.Length + passBytes.Length];
        auth[0] = 1;
        auth[1] = (byte)userBytes.Length;
        Buffer.BlockCopy(userBytes, 0, auth, 2, userBytes.Length);
        auth[2 + userBytes.Length] = (byte)passBytes.Length;
        Buffer.BlockCopy(passBytes, 0, auth, 3 + userBytes.Length, passBytes.Length);
        WriteExactly(stream, auth, token);

        var reply = ReadExactly(stream, 2, token);
        if (reply[1] != 0)
            throw new SshException($"SOCKS5 代理 {where} 不接受这组用户名密码");
    }

    private static byte[] SocksAddress(string host)
    {
        if (IPAddress.TryParse(host, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            var buffer = new byte[1 + bytes.Length];
            buffer[0] = (byte)(ip.AddressFamily == AddressFamily.InterNetworkV6 ? 4 : 1);
            Buffer.BlockCopy(bytes, 0, buffer, 1, bytes.Length);
            return buffer;
        }

        var name = Encoding.ASCII.GetBytes(host);
        if (name.Length > 255)
            throw new SshException($"主机名太长({name.Length} 字节),SOCKS5 装不下");

        var result = new byte[2 + name.Length];
        result[0] = 3;
        result[1] = (byte)name.Length;
        Buffer.BlockCopy(name, 0, result, 2, name.Length);
        return result;
    }

    private static string SocksReplyText(byte code) => code switch
    {
        1 => "代理内部故障",
        2 => "代理的规则不允许连这个地址",
        3 => "网络不可达",
        4 => "主机不可达",
        5 => "目标拒绝连接",
        6 => "TTL 超时",
        7 => "代理不支持 CONNECT",
        8 => "代理不支持这种地址类型",
        _ => $"未知原因({code})",
    };

    // ---- HTTP CONNECT ----

    private static HostLink ViaHttpProxy(ProxyRecord proxy, string host, int port, TimeSpan timeout, CancellationToken token)
    {
        var where = $"{proxy.Host}:{proxy.Port}";
        var client = new TcpClient { NoDelay = true };
        using var registration = token.Register(client.Dispose);
        try
        {
            ConnectOrThrow(client, proxy.Host, proxy.Port, timeout, $"HTTP 代理 {where}", token);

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
            WriteExactly(stream, bytes, token);

            // 逐字节读到空行为止:代理可能回 407 带一堆头,也可能直接回 200。
            var header = new StringBuilder();
            while (header.Length < 8192)
            {
                var one = ReadExactly(stream, 1, token)[0];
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
        ?? throw new SshException($"代理档「{proxy.DisplayName}」的跳板设备已经不在主机清单里了,请重新选一台");

    private static HostLink ViaJump(ProxyRecord proxy, string host, int port, TimeSpan timeout, Action<string>? log,
        HashSet<string> chain, CancellationToken token, Func<HostKeyVerification, bool>? hostKeyAcceptor)
    {
        var device = FindJumpDevice(proxy);

        // CheckChain 已经读过一遍了,这里是运行时护栏:设备清单在长命进程里会被改,
        // 真递归下去时再挡一次,免得两条路有一头漏掉。
        if (!chain.Add(device.Id))
            throw new SshException($"跳板链成环了:又回到了「{device.Name}」,请检查代理档之间的引用");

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
                KnownFingerprint = KnownHosts.Get(device.Host, device.Port),
                HostKeyAcceptor = hostKeyAcceptor,
                // 跳板机自己也能挂代理档 —— 多跳就是这里递归出来的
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

    private static void ConnectOrThrow(TcpClient client, string host, int port, TimeSpan timeout, string what,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // 没设超时的调用方(TimeSpan.Zero)不能变成"立刻算超时",给一份够用的默认值。
        if (timeout <= TimeSpan.Zero)
            timeout = TimeSpan.FromSeconds(15);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeout);
        try
        {
            client.ConnectAsync(host, port, budget.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            client.Dispose();
            throw;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            client.Dispose();
            throw new SshException($"连接 {what} 超时({timeout.TotalSeconds:0} 秒)");
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            client.Dispose();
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

    private static byte[] ReadExactly(Stream stream, int count, CancellationToken token)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            token.ThrowIfCancellationRequested();
            int n;
            try
            {
                // NetworkStream 的同步握手读在 Windows 上更稳定;取消由外层注册的
                // client.Dispose 解除阻塞,不需要把 CancellationToken 传进 Stream 重载。
                n = stream.Read(buffer, read, count - read);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            if (n <= 0)
                throw new SshException("代理在握手应答中途断开");
            read += n;
        }

        return buffer;
    }

    private static void WriteExactly(Stream stream, byte[] buffer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            stream.Write(buffer, 0, buffer.Length);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }
}
