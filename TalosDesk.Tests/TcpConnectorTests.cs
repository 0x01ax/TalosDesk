using System.Net;
using System.Net.Sockets;
using TalosDesk.Net;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

public sealed class TcpConnectorTests
{
    [Fact]
    public async Task ClosingSshDuringInitialBannerWaitClosesTheSocket()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepting = listener.AcceptTcpClientAsync();
        using var session = new TalosDesk.Sessions.SshSession(new TalosDesk.Ssh.SshConnectOptions
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            User = "test", Timeout = TimeSpan.FromSeconds(30)
        }, _ => { });
        using var peer = await accepting.WaitAsync(TimeSpan.FromSeconds(5));
        var stream = peer.GetStream();
        var buffer = new byte[1024];
        Assert.True(await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5)) > 0);
        session.Dispose();
        Assert.Equal(0, await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task UnreachableFirstAddressDoesNotBlockSecondFamilyAndLoserIsCanceled()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = listener.AcceptTcpClientAsync(deadline.Token);
        using var result = await TcpConnector.ConnectAsync("example.invalid", ((IPEndPoint)listener.LocalEndpoint).Port,
            TimeSpan.FromSeconds(4), deadline.Token,
            resolve: (_, _) => Task.FromResult(new[] { IPAddress.IPv6Loopback, IPAddress.Loopback }),
            dial: async (ip, port, ct) =>
            {
                if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    finally { canceled.TrySetResult(); }
                }
                var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
                return tcp;
            });
        using var server = await accepted;
        await canceled.Task.WaitAsync(deadline.Token);
        Assert.True(result.Connected);
        Assert.Equal(AddressFamily.InterNetwork, result.Client.AddressFamily);
    }

    [Fact]
    public async Task DnsSharesTheConnectionBudgetAndCancellationRemainsCancellation()
    {
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TcpConnector.ConnectAsync("example.invalid", 22,
            TimeSpan.FromSeconds(5), caller.Token,
            resolve: async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return []; }));
        Assert.True(caller.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TcpConnector.ConnectAsync("example.invalid", 22,
            TimeSpan.FromMilliseconds(100), CancellationToken.None,
            resolve: async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return []; }));
    }

    [Fact]
    public void RdpSendsEveryChannelJoinBeforeReadingConfirmations()
    {
        ushort[] channels = [1001, 1003, 1004, 1005];
        var sent = new List<byte[]>();
        var received = 0;
        RdpClient.JoinChannels(1001, channels, sent.Add, () =>
        {
            Assert.Equal(channels.Length, sent.Count);
            var channel = channels[received++];
            // ReadTpkt 保留四字节头，以下对应 X.224 + MCS ChannelJoinConfirm。
            return [3, 0, 0, 15, 2, 0xf0, 0x80, 0x3e, 0, 0, 0, (byte)(channel >> 8), (byte)channel, (byte)(channel >> 8), (byte)channel];
        }, _ => throw new InvalidOperationException("合法回执不应被判错"));
        Assert.Equal(channels.Length, received);
        for (var i = 0; i < channels.Length; i++)
            Assert.Equal(RdpMcs.BuildChannelJoinRequest(1001, channels[i]), sent[i]);
    }
}
