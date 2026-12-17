using System.IO;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Net;

namespace TalosDesk.Tunnel;

/// <summary>
/// 经一个普通 HTTP 代理开出隧道(CONNECT 方法)。
///
/// 【为什么只做 CONNECT】订阅、模型接口都是 https:加密握手要端到端跑在我们和目标之间,
/// 代理只能当一根哑管道。CONNECT 正好是这个语义,而「代理解析 URL」那种明文转发
/// 用不上,也不该用。
///
/// 【为什么不支持代理认证】系统代理带账号密码的情况在企业网里才有,而我们是在
/// 用户自己的机器上读自己的设置。真遇到 407,宁可报一句能看懂的话,也不猜凭据。
/// </summary>
public static class HttpProxyConnector
{
    private const int MaxHeadBytes = 8 * 1024;

    public static HostLink Connect(string proxyHost, int proxyPort, string host, int port, TimeSpan timeout)
    {
        var client = new TcpClient { NoDelay = true };
        var budget = timeout <= TimeSpan.Zero ? Timeout.InfiniteTimeSpan : timeout;

        try
        {
            if (!client.ConnectAsync(proxyHost, proxyPort).Wait(budget))
                throw new TunnelException($"连系统代理 {proxyHost}:{proxyPort} 超时");

            var stream = client.GetStream();
            var authority = $"{host}:{port}";
            var request = Encoding.ASCII.GetBytes(
                $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nProxy-Connection: keep-alive\r\n\r\n");

            stream.Write(request);
            stream.Flush();

            var head = ReadHead(stream);
            if (!IsSuccess(head))
                throw new TunnelException($"系统代理拒绝建立隧道({authority}):{FirstLine(head)}");

            return new HostLink(stream, $"经系统代理 {proxyHost}:{proxyPort}", client);
        }
        catch (Exception ex)
        {
            client.Dispose();

            // TcpClient.ConnectAsync 的失败被 Wait 包成了 AggregateException,
            // 直接抛上去,用户只会看到「One or more errors occurred」。
            if (ex is AggregateException { InnerException: { } inner })
                throw new TunnelException($"连系统代理 {proxyHost}:{proxyPort} 失败:{inner.Message}");

            throw;
        }
    }

    private static bool IsSuccess(string head)
    {
        var parts = FirstLine(head).Split(' ');
        return parts.Length >= 2 && parts[1] == "200";
    }

    private static string FirstLine(string head)
    {
        var end = head.IndexOf("\r\n", StringComparison.Ordinal);
        return end < 0 ? head : head[..end];
    }

    private static string ReadHead(Stream stream)
    {
        var buffer = new List<byte>(256);
        var one = new byte[1];

        while (buffer.Count < MaxHeadBytes)
        {
            if (stream.Read(one, 0, 1) == 0)
                break;

            buffer.Add(one[0]);

            if (buffer.Count >= 4
                && buffer[^1] == (byte)'\n' && buffer[^2] == (byte)'\r'
                && buffer[^3] == (byte)'\n' && buffer[^4] == (byte)'\r')
                break;
        }

        return Encoding.ASCII.GetString(buffer.ToArray());
    }
}
