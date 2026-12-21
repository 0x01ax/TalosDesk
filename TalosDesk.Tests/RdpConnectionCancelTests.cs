using System.IO;
using System.Net;
using System.Net.Sockets;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// RDP 建连取消:RdpConnection.Connect 与 RdpClient.Connect 拿到已取消令牌要立刻失败;
/// 卡在等服务端 X.224 确认包时取消,也要把阻塞读叫醒并抛 OperationCanceledException。
/// </summary>
public class RdpConnectionCancelTests
{
    [Fact]
    public void PreCancelledTokenFailsBeforeTouchingTheNetwork()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var ex = Assert.Throws<OperationCanceledException>(() => RdpConnection.Connect(new RdpConnectOptions
        {
            Host = "192.0.2.10",
            Port = 3389,
            TimeoutSeconds = 5,
            CancellationToken = cts.Token,
        }));

        Assert.Equal(cts.Token, ex.CancellationToken);
    }

    [Fact]
    public Task CancellingDuringSilentX224UnblocksConnection() =>
        AssertCancelUnblocksStalledConnect((port, token) =>
        {
            using var conn = RdpConnection.Connect(new RdpConnectOptions
            {
                Host = "127.0.0.1",
                Port = port,
                TimeoutSeconds = 30,
                CancellationToken = token,
            });
            return Task.CompletedTask;
        });

    [Fact]
    public Task CancellingDuringSilentX224UnblocksClientConnect() =>
        AssertCancelUnblocksStalledConnect((port, token) =>
        {
            using var client = RdpClient.Connect(
                "127.0.0.1", port, "user", "pass", _ => { },
                timeoutSeconds: 30, cancellationToken: token);
            return Task.CompletedTask;
        });

    /// <summary>
    /// 起一个只接连接、不回 X.224 确认包的本机服务端;等客户端把请求写出来后取消令牌,
    /// 断言阻塞中的建连在限定时间内以 OperationCanceledException 结束。
    /// </summary>
    private static async Task AssertCancelUnblocksStalledConnect(Func<int, CancellationToken, Task> connect)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptTcpClientAsync();

        using var cts = new CancellationTokenSource();
        var task = Task.Run(() => connect(port, cts.Token));

        using var server = await accept.WaitAsync(TimeSpan.FromSeconds(5));
        using var stream = server.GetStream();

        // 客户端写出 X.224 连接请求后就卡在等确认包上
        var buffer = new byte[64];
        var read = await stream.ReadAsync(buffer, 0, buffer.Length).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(read > 0, "客户端没有发出 X.224 连接请求");
        Assert.False(task.IsCompleted, "服务端还没回确认包,建连不该已经结束");

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            task.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
