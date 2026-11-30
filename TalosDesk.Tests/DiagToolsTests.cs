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
}
