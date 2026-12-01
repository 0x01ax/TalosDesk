using System.Net;
using System.Net.Sockets;
using TalosDesk.Net;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>UDP 探测:有回复、无回复、拒绝、取消和真实本机回环。</summary>
public class UdpProbeTests
{
    [Fact]
    public async Task IpLiteralSkipsDnsAndReportsReply()
    {
        var result = await UdpProbe.RunAsync(
            "127.0.0.1", 53, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => throw new InvalidOperationException("IP 字面量不应解析 DNS"),
            (_, _, _) => Task.FromResult(new UdpProbeReply(UdpProbeStatus.Replied, 7, null)));

        Assert.Equal(UdpProbeStatus.Replied, result.Status);
        Assert.Equal(IPAddress.Loopback, result.RepliedAddress);
        Assert.Equal(7, result.ResponseBytes);
        Assert.Contains("收到来自", result.Describe());
    }

    [Fact]
    public async Task DnsAddressesAreDeduplicatedAndFirstReplyStops()
    {
        var first = IPAddress.Parse("192.0.2.1");
        var second = IPAddress.Parse("192.0.2.2");
        var calls = 0;
        var result = await UdpProbe.RunAsync(
            "example.test", 53, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => Task.FromResult(new[] { first, first, second }),
            (_, _, _) =>
            {
                calls++;
                return Task.FromResult(new UdpProbeReply(UdpProbeStatus.Replied, 1, null));
            });

        Assert.Equal(UdpProbeStatus.Replied, result.Status);
        Assert.Equal(new[] { first, second }, result.Addresses);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task NoResponseIsReportedAsUncertain()
    {
        var result = await UdpProbe.RunAsync(
            "127.0.0.1", 53, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => throw new InvalidOperationException("IP 字面量不应解析 DNS"),
            (_, _, _) => Task.FromResult(new UdpProbeReply(UdpProbeStatus.NoResponse, null, null)));

        Assert.Equal(UdpProbeStatus.NoResponse, result.Status);
        Assert.Contains("不确定", result.Describe());
        Assert.Contains("无回复不能证明端口关闭", result.Describe());
    }

    [Fact]
    public async Task RefusedIsNotReportedAsNoResponse()
    {
        var result = await UdpProbe.RunAsync(
            "127.0.0.1", 53, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => throw new InvalidOperationException("IP 字面量不应解析 DNS"),
            (_, _, _) => Task.FromResult(
                new UdpProbeReply(UdpProbeStatus.ConnectionRefused, null, "refused")));

        Assert.Equal(UdpProbeStatus.ConnectionRefused, result.Status);
        Assert.Contains("拒绝", result.Describe());
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = UdpProbe.RunAsync(
            "127.0.0.1", 53, NetworkProbe.DefaultTimeoutMs, cts.Token,
            (_, _) => throw new InvalidOperationException("IP 字面量不应解析 DNS"),
            async (_, _, ct) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new UdpProbeReply(UdpProbeStatus.NoResponse, null, null);
            });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task RealLoopbackEchoGetsReply()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var receive = server.ReceiveAsync();

        var probe = UdpProbe.RunAsync("127.0.0.1", port, 1000);
        var request = await receive.WaitAsync(TimeSpan.FromSeconds(2));
        await server.SendAsync(new byte[] { 1, 2, 3 }, 3, request.RemoteEndPoint);
        var result = await probe.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(UdpProbeStatus.Replied, result.Status);
        Assert.Equal(3, result.ResponseBytes);
    }

    [Fact]
    public async Task RealSilentUdpPortIsUncertain()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;

        var result = await UdpProbe.RunAsync("127.0.0.1", port, 500);

        Assert.Equal(UdpProbeStatus.NoResponse, result.Status);
        Assert.Contains("不确定", result.Describe());
    }

    [Fact]
    public async Task CustomPayloadLengthIsEchoedInTheRawText()
    {
        var result = await UdpProbe.RunAsync(
            "127.0.0.1", 53, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => throw new InvalidOperationException("IP 字面量不应解析 DNS"),
            (_, _, _) => Task.FromResult(new UdpProbeReply(UdpProbeStatus.NoResponse, null, null)),
            payloadBytes: 5);

        Assert.Equal(5, result.PayloadBytes);
        Assert.Contains("发送 5 字节探测报文", result.RawText());
    }

    [Theory]
    [InlineData("")]
    [InlineData("ssh://example.com")]
    [InlineData("root@example.com")]
    public async Task InvalidHostIsRejected(string host) =>
        await Assert.ThrowsAnyAsync<ArgumentException>(() => UdpProbe.RunAsync(host, 53));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public async Task InvalidPortIsRejected(int port) =>
        await Assert.ThrowsAnyAsync<ArgumentOutOfRangeException>(() => UdpProbe.RunAsync("127.0.0.1", port));
}
