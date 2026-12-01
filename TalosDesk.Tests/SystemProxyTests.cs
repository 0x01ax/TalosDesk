using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 系统代理这一层:怎么判断「该不该经代理」、怎么经普通 HTTP 代理开隧道(CONNECT)、
/// 以及 handler 打开 UseSystemProxy 时真的走没走代理。
/// </summary>
public sealed class SystemProxyTests
{
    [Fact]
    public void ReturnsConfiguredProxy()
    {
        var found = SystemProxyProbe.Resolve(
            new Uri("https://example.com/sub"), new WebProxy("http://127.0.0.1:8899"));

        Assert.NotNull(found);
        Assert.Equal("127.0.0.1", found!.Value.Host);
        Assert.Equal(8899, found.Value.Port);
    }

    [Fact]
    public void BypassedTargetMeansDirect()
    {
        var proxy = new WebProxy("http://127.0.0.1:8899") { BypassList = new[] { ".*" } };
        Assert.Null(SystemProxyProbe.Resolve(new Uri("https://example.com/sub"), proxy));
    }

    [Fact]
    public void UnconfiguredProxyMeansDirect()
    {
        // 没有配置的 WebProxy 会把目标地址原样返回,那必须认成直连而不是「代理指向自己」。
        Assert.Null(SystemProxyProbe.Resolve(new Uri("https://example.com/sub"), new WebProxy()));
    }

    [Fact]
    public async Task ConnectorOpensTunnelWithConnect()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            var head = await ReadHeadAsync(stream);
            await WriteAsync(stream, "HTTP/1.1 200 Connection established\r\n\r\n");

            // 隧道通了之后这条流就是哑管道:写什么回什么。
            var buffer = new byte[16];
            var read = await stream.ReadAsync(buffer, 0, buffer.Length);
            await stream.WriteAsync(buffer, 0, read);
            await stream.FlushAsync();
            return head;
        });

        using var link = await Task.Run(() =>
            HttpProxyConnector.Connect("127.0.0.1", port, "example.com", 443, TimeSpan.FromSeconds(5)));

        var ping = Encoding.ASCII.GetBytes("ping");
        await link.Stream.WriteAsync(ping);
        await link.Stream.FlushAsync();

        var echo = new byte[4];
        var got = 0;
        while (got < echo.Length)
        {
            var read = await link.Stream.ReadAsync(echo.AsMemory(got));
            if (read == 0)
                break;
            got += read;
        }

        Assert.Equal("ping", Encoding.ASCII.GetString(echo, 0, got));

        var head = await server.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("CONNECT example.com:443 HTTP/1.1", head);
    }

    [Fact]
    public async Task ConnectorReportsProxyRefusal()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            await ReadHeadAsync(stream);
            await WriteAsync(stream, "HTTP/1.1 407 Proxy Authentication Required\r\n\r\n");
        });

        var ex = await Assert.ThrowsAsync<TunnelException>(() => Task.Run(() =>
            HttpProxyConnector.Connect("127.0.0.1", port, "example.com", 443, TimeSpan.FromSeconds(5))));

        Assert.Contains("407", ex.Message);
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task HandlerGoesThroughSystemProxyWhenEnabled()
    {
        // 目标服务:只回一句话。
        var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        var targetPort = ((IPEndPoint)target.LocalEndpoint).Port;

        var targetServer = Task.Run(async () =>
        {
            using var client = await target.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            await ReadHeadAsync(stream);
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 9\r\n\r\nvia-proxy");
        });

        using var proxy = new FakeConnectProxy();

        using var http = new HttpClient(new BuiltInHttpHandler(new BuiltInHttpOptions
        {
            UseSystemProxy = true,
            SystemProxy = _ => ("127.0.0.1", proxy.Port),
        }));

        using var response = await http
            .GetAsync($"http://127.0.0.1:{targetPort}/probe")
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("via-proxy", await response.Content.ReadAsStringAsync());

        // 本机直连也能到目标,所以要靠代理自己记账,才能证明「确实绕了一圈」。
        Assert.Equal(1, proxy.Accepted);
        Assert.Equal($"127.0.0.1:{targetPort}", proxy.LastAuthority);

        await targetServer.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task<string> ReadHeadAsync(Stream stream)
    {
        var head = new StringBuilder();

        while (true)
        {
            var one = new byte[1];
            if (await stream.ReadAsync(one, 0, 1) == 0)
                return head.ToString();

            head.Append((char)one[0]);
            if (head.Length >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n')
                return head.ToString();
        }
    }

    private static async Task WriteAsync(Stream stream, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        await stream.WriteAsync(bytes, 0, bytes.Length);
        await stream.FlushAsync();
    }

    /// <summary>本地假 HTTP 代理:认 CONNECT,真去连目标,然后双向当哑管道,并记下被叫过几次。</summary>
    private sealed class FakeConnectProxy : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private int _accepted;

        public FakeConnectProxy()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public int Accepted => Volatile.Read(ref _accepted);

        public string LastAuthority { get; private set; } = "";

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(() => ForwardAsync(client));
            }
        }

        private async Task ForwardAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                var head = await ReadHeadAsync(stream);
                if (!head.StartsWith("CONNECT ", StringComparison.Ordinal))
                    return;

                var authority = head["CONNECT ".Length..].Split(' ')[0];
                var colon = authority.LastIndexOf(':');
                var host = authority[..colon];
                var port = int.Parse(authority[(colon + 1)..]);

                Interlocked.Increment(ref _accepted);
                LastAuthority = authority;

                using var upstream = new TcpClient();
                await upstream.ConnectAsync(host, port);
                await WriteAsync(stream, "HTTP/1.1 200 Connection established\r\n\r\n");

                var up = upstream.GetStream();
                await Task.WhenAny(stream.CopyToAsync(up), up.CopyToAsync(stream));
            }
        }
    }
}
