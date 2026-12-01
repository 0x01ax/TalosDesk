using System.Net;
using System.Net.Sockets;
using TalosDesk.Net;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 连接网络诊断的确定性测试:真实本机端口只用来验证成功/拒绝,
/// DNS、多地址、超时和取消都走可注入入口,不依赖外部网络。
/// </summary>
public class NetworkProbeTests
{
    [Fact]
    public async Task DnsOnlyIpLiteralSkipsResolver()
    {
        var result = await NetworkProbe.ResolveAsync(
            "127.0.0.1", NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => throw new InvalidOperationException("IP 字面量不应解析 DNS"));

        Assert.Equal(DnsProbeStatus.Succeeded, result.Status);
        Assert.True(result.IsIpLiteral);
        Assert.Equal(IPAddress.Loopback, Assert.Single(result.Addresses));
        Assert.Contains("跳过解析", result.Describe());
    }

    [Fact]
    public async Task DnsOnlyDeduplicatesAddresses()
    {
        var first = IPAddress.Parse("192.0.2.1");
        var second = IPAddress.Parse("192.0.2.2");
        var result = await NetworkProbe.ResolveAsync(
            "example.test", NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => Task.FromResult(new[] { first, first, second }));

        Assert.Equal(DnsProbeStatus.Succeeded, result.Status);
        Assert.Equal(new[] { first, second }, result.Addresses);
        Assert.Contains("不连接任何端口", result.Describe());
    }

    [Fact]
    public async Task AddressFamilyFilterKeepsOnlyThatFamily()
    {
        var v4 = IPAddress.Parse("192.0.2.9");
        var v6 = IPAddress.Parse("2001:db8::9");
        var result = await NetworkProbe.ResolveAsync(
            "example.test", NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => Task.FromResult(new[] { v6, v4 }), AddressFamily.InterNetwork);

        Assert.Equal(DnsProbeStatus.Succeeded, result.Status);
        Assert.Equal(new[] { v4 }, result.Addresses);
    }

    [Fact]
    public async Task MissingAddressFamilyIsAFailureNotAnEmptySuccess()
    {
        var v6 = IPAddress.Parse("2001:db8::9");
        var result = await NetworkProbe.ResolveAsync(
            "example.test", NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => Task.FromResult(new[] { v6 }), AddressFamily.InterNetwork);

        Assert.Equal(DnsProbeStatus.DnsFailed, result.Status);
        Assert.Contains("IPv4", result.Error);
    }

    [Fact]
    public async Task DnsOnlyFailureIsReported()
    {
        var result = await NetworkProbe.ResolveAsync(
            "missing.invalid", NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => throw new SocketException((int)SocketError.HostNotFound));

        Assert.Equal(DnsProbeStatus.DnsFailed, result.Status);
        Assert.Empty(result.Addresses);
        Assert.Contains("DNS 解析失败", result.Describe());
    }

    [Fact]
    public async Task DnsOnlyTimeoutIsReported()
    {
        var result = await NetworkProbe.ResolveAsync(
            "example.test", 1, CancellationToken.None,
            async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return Array.Empty<IPAddress>();
            });

        Assert.Equal(DnsProbeStatus.TimedOut, result.Status);
        Assert.Contains("解析超时", result.Describe());
    }

    [Fact]
    public async Task DnsOnlyCallerCancellationPropagates()
    {
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = NetworkProbe.ResolveAsync(
            "example.test", NetworkProbe.DefaultTimeoutMs, cts.Token,
            async (_, ct) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return Array.Empty<IPAddress>();
            });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task DnsTimeoutIsNotReportedAsIpLiteral()
    {
        var result = await NetworkProbe.RunAsync(
            "example.test", 22, 1, CancellationToken.None,
            async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return Array.Empty<IPAddress>();
            },
            (_, _, _) => throw new InvalidOperationException("DNS 超时后不应探测端口"));

        Assert.Equal(NetworkProbeStatus.TimedOut, result.Status);
        Assert.False(result.IsIpLiteral);
        Assert.Contains("DNS 解析超时", result.Describe());
    }

    [Fact]
    public async Task IpLiteralSkipsDnsAndConnectsToLiteral()
    {
        IPAddress? connected = null;
        var result = await NetworkProbe.RunAsync(
            "127.0.0.1", 22, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => throw new InvalidOperationException("IP 字面量不应解析 DNS"),
            (address, _, _) =>
            {
                connected = address;
                return Task.CompletedTask;
            });

        Assert.Equal(NetworkProbeStatus.Succeeded, result.Status);
        Assert.True(result.IsIpLiteral);
        Assert.Equal(IPAddress.Loopback, connected);
        Assert.Single(result.Attempts);
    }

    [Fact]
    public async Task DnsResultsAreDeduplicatedAndFirstSuccessStops()
    {
        var first = IPAddress.Parse("192.0.2.1");
        var second = IPAddress.Parse("192.0.2.2");
        var calls = 0;
        var result = await NetworkProbe.RunAsync(
            "example.test", 22, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => Task.FromResult(new[] { first, first, second }),
            (_, _, _) =>
            {
                calls++;
                return Task.CompletedTask;
            });

        Assert.Equal(NetworkProbeStatus.Succeeded, result.Status);
        Assert.Equal(new[] { first, second }, result.Addresses);
        Assert.Equal(1, calls);
        Assert.Single(result.Attempts);
    }

    [Fact]
    public async Task DnsFailureIsReportedWithoutPortAttempts()
    {
        var result = await NetworkProbe.RunAsync(
            "missing.invalid", 22, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => throw new SocketException((int)SocketError.HostNotFound),
            (_, _, _) => throw new InvalidOperationException("DNS 失败后不应探测端口"));

        Assert.Equal(NetworkProbeStatus.DnsFailed, result.Status);
        Assert.Empty(result.Addresses);
        Assert.Empty(result.Attempts);
        Assert.Contains("DNS 解析失败", result.Describe());
    }

    [Fact]
    public async Task RefusedConnectionsAreClassifiedPerAddress()
    {
        var first = IPAddress.Parse("192.0.2.1");
        var second = IPAddress.Parse("192.0.2.2");
        var result = await NetworkProbe.RunAsync(
            "example.test", 22, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => Task.FromResult(new[] { first, second }),
            (_, _, _) => throw new SocketException((int)SocketError.ConnectionRefused));

        Assert.Equal(NetworkProbeStatus.ConnectionRefused, result.Status);
        Assert.Equal(2, result.Attempts.Count);
        Assert.All(result.Attempts, attempt =>
            Assert.Equal(NetworkProbeStatus.ConnectionRefused, attempt.Status));
        Assert.Contains("连接被拒绝", result.Describe());
    }

    [Fact]
    public async Task NetworkUnreachableIsNotReportedAsRefused()
    {
        var result = await NetworkProbe.RunAsync(
            "example.test", 22, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => Task.FromResult(new[] { IPAddress.Loopback }),
            (_, _, _) => throw new SocketException((int)SocketError.NetworkUnreachable));

        Assert.Equal(NetworkProbeStatus.NetworkUnreachable, result.Status);
        Assert.Contains("网络不可达", result.Describe());
    }

    [Fact]
    public async Task TimeoutUsesMinimumBudgetAndStopsRemainingAddresses()
    {
        var calls = 0;
        var result = await NetworkProbe.RunAsync(
            "example.test", 22, 1, CancellationToken.None,
            (_, _) => Task.FromResult(new[] { IPAddress.Loopback, IPAddress.Parse("192.0.2.1") }),
            (_, _, ct) =>
            {
                calls++;
                return Task.Delay(Timeout.Infinite, ct);
            });

        Assert.Equal(NetworkProbeStatus.TimedOut, result.Status);
        Assert.Equal(1, calls);
        Assert.True(result.ElapsedMilliseconds >= NetworkProbe.MinTimeoutMs - 100);
        Assert.Contains("超时", result.Describe());
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = NetworkProbe.RunAsync(
            "127.0.0.1", 22, NetworkProbe.DefaultTimeoutMs, cts.Token,
            (_, _) => throw new InvalidOperationException("IP 字面量不应解析 DNS"),
            async (_, _, ct) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task RealLoopbackListenerIsReachable()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptTcpClientAsync();
            var result = await NetworkProbe.RunAsync("127.0.0.1", port, 1000);
            using var client = await accept.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(NetworkProbeStatus.Succeeded, result.Status);
            Assert.Equal(IPAddress.Loopback, result.ConnectedAddress);
            Assert.Contains("可连接", result.Describe());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task RealClosedLoopbackPortIsRefused()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var result = await NetworkProbe.RunAsync("127.0.0.1", port, 1000);

        Assert.NotEqual(NetworkProbeStatus.Succeeded, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Contains("端口", result.Describe());
    }

    [Fact]
    public async Task Ipv6LiteralUsesIpv6SocketFamily()
    {
        AddressFamily? family = null;
        var result = await NetworkProbe.RunAsync(
            "[::1]", 22, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => throw new InvalidOperationException("IP 字面量不应解析 DNS"),
            (address, _, _) =>
            {
                family = address.AddressFamily;
                return Task.CompletedTask;
            });

        Assert.Equal(NetworkProbeStatus.Succeeded, result.Status);
        Assert.Equal(AddressFamily.InterNetworkV6, family);
        Assert.Equal("::1", result.Host);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ssh://example.com")]
    [InlineData("root@example.com")]
    [InlineData("example.com/path")]
    public async Task InvalidHostIsRejected(string host) =>
        await Assert.ThrowsAnyAsync<ArgumentException>(() => NetworkProbe.RunAsync(host, 22));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public async Task InvalidPortIsRejected(int port) =>
        await Assert.ThrowsAnyAsync<ArgumentOutOfRangeException>(() => NetworkProbe.RunAsync("127.0.0.1", port));
}
