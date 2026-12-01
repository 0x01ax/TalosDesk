using System.Net;
using System.Net.Sockets;
using TalosDesk.Hosts;
using TalosDesk.Net;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 经代理探测:能力边界(谁能过、谁不能)与归因(代理本身不通 vs 目标不通)必须写实。
/// 代理侧只连本机,不出外网。
/// </summary>
public class ProxyProbeTests
{
    [Fact]
    public void DescribeViaNamesEachKind()
    {
        Assert.Equal("SOCKS5 10.0.0.9:1080", ProxyProbe.DescribeVia(
            new ProxyRecord { Kind = ProxyKind.Socks5, Host = "10.0.0.9", Port = 1080 }));
        Assert.Equal("HTTP 代理 10.0.0.9:8080", ProxyProbe.DescribeVia(
            new ProxyRecord { Kind = ProxyKind.Http, Host = "10.0.0.9", Port = 8080 }));
        Assert.StartsWith("跳板机", ProxyProbe.DescribeVia(new ProxyRecord { Kind = ProxyKind.Jump }));
    }

    [Fact]
    public async Task UdpOverHttpProxyIsRejectedWithAReason()
    {
        var proxy = new ProxyRecord { Kind = ProxyKind.Http, Host = "127.0.0.1", Port = 8080 };

        var result = await ProxyProbe.RunUdpAsync("127.0.0.1", 53, 800, null, proxy);

        // 边界是协议定的:HTTP CONNECT 只转 TCP,不能假装 UDP 也能过。
        Assert.Equal(UdpProbeStatus.Failed, result.Status);
        Assert.Contains("UDP 只能经 SOCKS5 代理", result.Error);
        Assert.Equal("HTTP 代理 127.0.0.1:8080", result.Via);
        Assert.Contains("经 HTTP 代理", result.Meta());
    }

    [Fact]
    public async Task DeadProxyIsBlamedBeforeTheTarget()
    {
        var proxy = new ProxyRecord
        {
            Kind = ProxyKind.Socks5,
            Host = "127.0.0.1",
            Port = ClosedLoopbackPort(),
        };

        var result = await ProxyProbe.RunTcpAsync("127.0.0.1", 22, 1200, proxy);

        // 代理端点就连不上时,不能把它说成「目标端口不通」。
        Assert.Equal(NetworkProbeStatus.Failed, result.Status);
        Assert.Contains("代理本身连不上", result.Error);
        Assert.Contains("经 SOCKS5", result.Meta());
    }

    /// <summary>绑一个端口再放开,拿到一个确定没人听的端口号。</summary>
    private static int ClosedLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
