using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 代理设置本身是纯数据,但卡片上显示的每一行都从这些派生属性来,
/// 「跳板设备被删了」这类状态更要准 —— 写错就是把一条走不通的路显示成可用。
/// </summary>
public class ProxyRecordTests
{
    [Fact]
    public void MissingJumpDeviceIsReported()
    {
        // 设备 Id 是 Guid,这个值不可能撞上真记录 —— 断言的是"指针悬空"这一支
        var proxy = new ProxyRecord { Kind = ProxyKind.Jump, DeviceId = "gone-forever" };

        // 设备清单里没有这台,必须如实说"已删除",不能显示成空
        Assert.Equal("(跳板设备已删除)", proxy.JumpDeviceName);
        Assert.Equal("(跳板设备已删除)", proxy.Endpoint);
    }

    [Fact]
    public void JumpWithoutDeviceSaysSo()
    {
        var proxy = new ProxyRecord { Kind = ProxyKind.Jump };

        Assert.Equal("(还没选跳板设备)", proxy.Endpoint);
    }

    [Fact]
    public void SocketEndpointIsHostAndPort()
    {
        var proxy = new ProxyRecord { Kind = ProxyKind.Socks5, Host = "10.0.0.9", Port = 1080 };

        Assert.Equal("10.0.0.9:1080", proxy.Endpoint);
        Assert.Contains("SOCKS5", proxy.MenuLabel);
    }

    [Theory]
    [InlineData(ProxyKind.Socks5, 1080)]
    [InlineData(ProxyKind.Http, 8080)]
    [InlineData(ProxyKind.Jump, 22)]
    public void DefaultPortFollowsKind(ProxyKind kind, int expected)
    {
        Assert.Equal(expected, new ProxyRecord { Kind = kind }.DefaultPort);
    }

    [Fact]
    public void NameFallsBackToKindAndEndpoint()
    {
        var proxy = new ProxyRecord { Kind = ProxyKind.Http, Host = "192.168.1.1", Port = 8080 };

        Assert.Equal("HTTP 代理 192.168.1.1:8080", proxy.DisplayName);
    }

    [Fact]
    public void ProxyPasswordRoundTripsThroughDpapi()
    {
        var proxy = new ProxyRecord();
        Assert.Null(proxy.ReadPassword());

        proxy.WritePassword("proxy-pass");
        Assert.Equal("proxy-pass", proxy.ReadPassword());

        proxy.WritePassword("");
        Assert.Null(proxy.PasswordCipher);
    }
}

/// <summary>
/// 三条建连路径:直连、SOCKS5、HTTP CONNECT。用本进程里的假代理跑,不依赖外网,
/// 这样握手细节(必须读干净应答里的变长地址、必须处理 407)每次提交都能验一遍。
/// </summary>
public class ProxyConnectorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void DirectLinkReadsAndWrites()
    {
        using var echo = new FakeServer(s => Echo(s));

        var link = ProxyConnector.Connect(new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = echo.Port,
            Timeout = Timeout,
        });

        using (link)
        {
            Assert.Equal("直连", link.Route);
            Assert.Equal("ping", RoundTrip(link.Stream, "ping"));
        }
    }

    [Fact]
    public void Socks5SendsHostNameAsDomainType()
    {
        using var socks = new FakeSocks5();
        using var link = ProxyConnector.Connect(new SshConnectOptions
        {
            Host = "switch.example",
            Port = 2222,
            Timeout = Timeout,
            Proxy = new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = socks.Port },
        });

        // 域名必须走 ATYP=3,不能本地解析成 IP —— 目标只有代理那一侧才解析得出来
        Assert.Equal("switch.example", socks.RequestedTarget);
        Assert.Equal(2222, socks.RequestedPort);
        Assert.StartsWith("经 SOCKS5", link.Route);
        Assert.Equal("hello", RoundTrip(link.Stream, "hello"));
    }

    [Fact]
    public void Socks5TargetFailureIsReportedInPlainWords()
    {
        using var socks = new FakeSocks5 { ReplyCode = 5 };

        var ex = Assert.Throws<SshException>(() =>
        {
            using var _ = ProxyConnector.Connect(new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = 80,
                Timeout = Timeout,
                Proxy = new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = socks.Port },
            });
        });

        Assert.Contains("目标拒绝连接", ex.Message);
    }

    [Fact]
    public void Socks5UsernamePasswordIsSentWhenProxyAsks()
    {
        using var socks = new FakeSocks5 { RequireAuth = true };
        var proxy = new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = socks.Port, User = "ops" };
        proxy.WritePassword("s3cret");

        using var link = ProxyConnector.Connect(new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = 22,
            Timeout = Timeout,
            Proxy = proxy,
        });

        Assert.Equal("ops", socks.LastUser);
        Assert.Equal("s3cret", socks.LastPassword);
    }

    [Fact]
    public void Socks5WithoutCredentialsTellsUserToFillThem()
    {
        using var socks = new FakeSocks5 { RequireAuth = true };

        var ex = Assert.Throws<SshException>(() =>
        {
            using var _ = ProxyConnector.Connect(new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = 22,
                Timeout = Timeout,
                Proxy = new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = socks.Port },
            });
        });

        Assert.Contains("要求认证", ex.Message);
    }

    [Fact]
    public void HttpConnectTunnelsAfterTwoHundred()
    {
        using var http = new FakeHttpProxy();
        using var link = ProxyConnector.Connect(new SshConnectOptions
        {
            Host = "10.1.1.1",
            Port = 3389,
            Timeout = Timeout,
            Proxy = new ProxyRecord { Kind = ProxyKind.Http, Host = "127.0.0.1", Port = http.Port },
        });

        Assert.Equal("CONNECT 10.1.1.1:3389", http.RequestLine);
        Assert.Equal("abc", RoundTrip(link.Stream, "abc"));
    }

    [Fact]
    public void HttpProxyAuthIsBasicAndUrlIsNot()
    {
        using var http = new FakeHttpProxy();
        var proxy = new ProxyRecord { Kind = ProxyKind.Http, Host = "127.0.0.1", Port = http.Port, User = "alice" };
        proxy.WritePassword("secret");

        using var _ = ProxyConnector.Connect(new SshConnectOptions
        {
            Host = "10.1.1.1",
            Port = 22,
            Timeout = Timeout,
            Proxy = proxy,
        });

        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret"));
        Assert.Equal(expected, http.Authorization);
    }

    [Fact]
    public void HttpProxy407PointsAtCredentials()
    {
        using var http = new FakeHttpProxy { Status = "407 Proxy Authentication Required" };

        var ex = Assert.Throws<SshException>(() =>
        {
            using var _ = ProxyConnector.Connect(new SshConnectOptions
            {
                Host = "10.1.1.1",
                Port = 22,
                Timeout = Timeout,
                Proxy = new ProxyRecord { Kind = ProxyKind.Http, Host = "127.0.0.1", Port = http.Port },
            });
        });

        Assert.Contains("要求认证", ex.Message);
    }

    [Fact]
    public void RefusedTargetNamesTheEndpoint()
    {
        // 先占一个端口再放掉,拿到的端口号肯定没人监听
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var ex = Assert.Throws<SshException>(() =>
        {
            using var _ = ProxyConnector.Connect(new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = port,
                Timeout = Timeout,
            });
        });

        Assert.Contains($"127.0.0.1:{port}", ex.Message);
    }

    // ---- 协议无关入口:RDP / VNC / Telnet 走的就是这三条 ----

    [Fact]
    public void NeutralEntryIsDirectWhenNoProxyGiven()
    {
        using var echo = new FakeServer(s => Echo(s));

        // 不传代理设置就是直连 —— RDP/VNC/Telnet 的默认路径,行为必须和以前手写 TcpClient 一致
        using var link = ProxyConnector.Connect("127.0.0.1", echo.Port, Timeout, proxy: null);

        Assert.Equal("直连", link.Route);
        Assert.Equal("ping", RoundTrip(link.Stream, "ping"));
    }

    [Fact]
    public void NeutralEntryRoutesNonSshProtocolThroughSocks5()
    {
        using var socks = new FakeSocks5();

        // 目标写成 3389:这条测试断的就是「RDP 也能挂代理设置」——
        // 以前 RdpConnection 自己 new TcpClient,代理只在 SSH 系生效。
        using var link = ProxyConnector.Connect("rdp.example", 3389, Timeout,
            new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = socks.Port });

        Assert.StartsWith("经 SOCKS5", link.Route);
        Assert.Equal("rdp.example", socks.RequestedTarget);
        Assert.Equal(3389, socks.RequestedPort);
        Assert.Equal("x", RoundTrip(link.Stream, "x"));
    }

    [Fact]
    public void NeutralEntryNamesTheProxyThatRefused()
    {
        // 先占一个端口再放掉,拿到的端口肯定没人监听
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var ex = Assert.Throws<SshException>(() =>
        {
            using var _ = ProxyConnector.Connect("127.0.0.1", 3389, Timeout,
                new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = port });
        });

        // 报错要说清哪一段挂了:是代理连不上,不是目标连不上
        Assert.Contains("SOCKS5", ex.Message);
        Assert.Contains($"127.0.0.1:{port}", ex.Message);
    }

    // ---- 工具 ----

    private static string RoundTrip(Stream stream, string text)
    {
        stream.ReadTimeout = 3000;
        var bytes = Encoding.UTF8.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);

        var buffer = new byte[bytes.Length];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n <= 0)
                break;
            read += n;
        }

        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private static void Echo(Stream stream)
    {
        var buffer = new byte[1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            stream.Write(buffer, 0, read);
    }
}

/// <summary>接受一个连接,交给回调,然后收摊。回调负责把会话跑完。</summary>
internal sealed class FakeServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly Thread _thread;

    public FakeServer(Action<Stream> serve)
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _thread = new Thread(() =>
        {
            try
            {
                using var client = _listener.AcceptTcpClient();
                client.ReceiveTimeout = 5000;
                serve(client.GetStream());
            }
            catch (Exception)
            {
                // 测试结束时对端先断开,这里静默收摊
            }
        })
        { IsBackground = true };

        _thread.Start();
    }

    public int Port { get; }

    public void Dispose()
    {
        try { _listener.Stop(); } catch (Exception) { }
        _thread.Join(TimeSpan.FromSeconds(2));
    }
}

/// <summary>够接一次 SOCKS5 握手的假代理,握手完就把后面的字节原样回送。</summary>
internal sealed class FakeSocks5 : IDisposable
{
    private readonly FakeServer _server;

    public FakeSocks5()
    {
        _server = new FakeServer(Serve);
    }

    public int Port => _server.Port;
    public byte ReplyCode { get; init; }
    public bool RequireAuth { get; init; }
    public string RequestedTarget { get; private set; } = "";
    public int RequestedPort { get; private set; }
    public string LastUser { get; private set; } = "";
    public string LastPassword { get; private set; } = "";

    public void Dispose() => _server.Dispose();

    private void Serve(Stream stream)
    {
        var greeting = Read(stream, 2);
        var methods = Read(stream, greeting[1]);

        var chosen = (byte)0;
        if (RequireAuth)
            chosen = methods.Contains((byte)2) ? (byte)2 : (byte)0xFF;
        stream.Write(new[] { (byte)5, chosen });

        if (chosen == 0xFF)
            return;

        if (chosen == 2)
        {
            var authHead = Read(stream, 2);
            LastUser = Encoding.UTF8.GetString(Read(stream, authHead[1]));
            var passLength = Read(stream, 1)[0];
            LastPassword = Encoding.UTF8.GetString(Read(stream, passLength));
            stream.Write(new byte[] { 1, 0 });
        }

        var head = Read(stream, 4);
        RequestedTarget = head[3] switch
        {
            1 => new IPAddress(Read(stream, 4)).ToString(),
            3 => Encoding.ASCII.GetString(Read(stream, Read(stream, 1)[0])),
            4 => new IPAddress(Read(stream, 16)).ToString(),
            _ => throw new InvalidOperationException("bad atyp"),
        };

        var portBytes = Read(stream, 2);
        RequestedPort = (portBytes[0] << 8) | portBytes[1];

        // 应答里必须带一个地址,长度随类型变化 —— 客户端要把它读完才能开始传数据
        stream.Write(new byte[] { 5, ReplyCode, 0, 1, 0, 0, 0, 0, 0, 0 });
        if (ReplyCode != 0)
            return;

        var buffer = new byte[1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            stream.Write(buffer, 0, read);
    }

    private static byte[] Read(Stream stream, int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n <= 0)
                throw new IOException("对端断开");
            read += n;
        }

        return buffer;
    }
}

/// <summary>回一行状态就转成隧道,或者回 407 看客户端怎么解释。</summary>
internal sealed class FakeHttpProxy : IDisposable
{
    private readonly FakeServer _server;

    public FakeHttpProxy()
    {
        _server = new FakeServer(Serve);
    }

    public int Port => _server.Port;
    public string Status { get; init; } = "200 Connection established";
    public string RequestLine { get; private set; } = "";
    public string Authorization { get; private set; } = "";

    public void Dispose() => _server.Dispose();

    private void Serve(Stream stream)
    {
        var header = new StringBuilder();
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            var one = stream.ReadByte();
            if (one < 0)
                return;
            header.Append((char)one);
            if (header.Length > 8192)
                return;
        }

        foreach (var line in header.ToString().Split("\r\n"))
        {
            if (line.StartsWith("CONNECT ", StringComparison.Ordinal))
                RequestLine = line[..line.LastIndexOf(' ')];
            else if (line.StartsWith("Proxy-Authorization: ", StringComparison.Ordinal))
                Authorization = line["Proxy-Authorization: ".Length..];
        }

        var reply = Encoding.ASCII.GetBytes($"HTTP/1.1 {Status}\r\n\r\n");
        stream.Write(reply, 0, reply.Length);

        if (!Status.StartsWith("200", StringComparison.Ordinal))
            return;

        var buffer = new byte[1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            stream.Write(buffer, 0, read);
    }
}
