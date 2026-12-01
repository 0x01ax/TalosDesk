using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>Agent 网络诊断工具:只读、无需会话/凭据,并复用核心探测结果。</summary>
public class DiagToolsTests
{
    private static ToolContext Context() => new()
    {
        Sessions = () => throw new InvalidOperationException("网络探测不应读取会话"),
        ActivePane = () => throw new InvalidOperationException("网络探测不应读取终端"),
        Settings = new Settings(),
    };

    private static ToolCall Probe(string arguments) => new()
    {
        Function = new FunctionCall { Name = "probe_connection", Arguments = arguments },
    };

    [Fact]
    public void ProbeConnectionIsRegisteredWithHostSchema()
    {
        var spec = Assert.Single(DiagTools.Specs, tool => tool.Name == "probe_connection");

        Assert.Contains("\"host\"", spec.ParametersJson);
        Assert.Contains("\"protocol\"", spec.ParametersJson);
        Assert.Contains("\"udp\"", spec.ParametersJson);
        Assert.Contains("\"tracepath\"", spec.ParametersJson);
        Assert.Contains("\"proxy_id\"", spec.ParametersJson);
        Assert.Contains("\"max_hops\"", spec.ParametersJson);
        Assert.Contains("connect_session", spec.Description);
    }

    [Fact]
    public async Task ProbeConnectionReturnsLoopbackResultWithoutSession()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptTcpClientAsync();
            var arguments = JsonSerializer.Serialize(new { host = "127.0.0.1", port, timeout_ms = 1000 });

            var result = await DiagTools.ExecuteAsync(Probe(arguments), Context(), CancellationToken.None);
            using var client = await accept.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Contains("可连接", result);
            Assert.Contains("本机直连 TCP 探测", result);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ProbeConnectionSupportsDnsWithoutPort()
    {
        var result = await DiagTools.ExecuteAsync(
            Probe("""{"host":"127.0.0.1","protocol":"dns","port":70000}"""),
            Context(), CancellationToken.None);

        Assert.Contains("DNS:使用 IP 字面量", result);
        Assert.Contains("不连接任何端口", result);
    }

    [Fact]
    public async Task ProbeConnectionSupportsUdpEcho()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var receive = server.ReceiveAsync();
        var arguments = JsonSerializer.Serialize(new
        {
            host = "127.0.0.1", port, protocol = "udp", timeout_ms = 1000,
        });

        var probe = DiagTools.ExecuteAsync(Probe(arguments), Context(), CancellationToken.None);
        var request = await receive.WaitAsync(TimeSpan.FromSeconds(2));
        await server.SendAsync(new byte[] { 1, 2, 3 }, 3, request.RemoteEndPoint);
        var result = await probe.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains("UDP:收到来自", result);
        Assert.Contains("无回复不能证明端口关闭", result);
    }

    [Fact]
    public async Task ProbeConnectionRejectsUnknownProtocol()
    {
        var result = await DiagTools.ExecuteAsync(
            Probe("""{"host":"127.0.0.1","protocol":"icmp"}"""),
            Context(), CancellationToken.None);

        Assert.Contains("protocol 只能是", result);
    }

    [Fact]
    public async Task ProbeConnectionRejectsMissingHost()
    {
        var result = await DiagTools.ExecuteAsync(Probe("{}"), Context(), CancellationToken.None);

        Assert.Contains("host 不能空", result);
    }

    [Fact]
    public async Task ProbeConnectionRejectsOutOfRangePort()
    {
        var result = await DiagTools.ExecuteAsync(
            Probe("""{"host":"127.0.0.1","port":70000}"""), Context(), CancellationToken.None);

        Assert.Contains("1-65535", result);
    }

    [Fact]
    public async Task ProbeConnectionReportsCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await DiagTools.ExecuteAsync(
            Probe("""{"host":"127.0.0.1","port":22}"""), Context(), cts.Token);

        Assert.Equal("已取消", result);
    }

    [Fact]
    public async Task ProbeConnectionRejectsUnknownProxyInsteadOfSilentlyGoingDirect()
    {
        // 代理设置写错时不能默默直连:那样模型会把「直连通了」当成「经代理通了」。
        var result = await DiagTools.ExecuteAsync(
            Probe("""{"host":"127.0.0.1","proxy_id":"没有这一条"}"""),
            Context(), CancellationToken.None);

        Assert.Contains("找不到代理设置", result);
    }
}
