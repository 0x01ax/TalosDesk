using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// SOCKS5 的 UDP ASSOCIATE:控制连接要一直开着,数据报要自己套一层 SOCKS5 UDP 头
/// (RSV/RSV/FRAG/ATYP/DST.ADDR/DST.PORT)。这里用一个跑在本机的假代理把
/// 「请求中继 — 封装发出 — 拆包收回」整条链路验完,不碰外网。
/// </summary>
public class Socks5UdpRelayTests
{
    [Fact]
    public async Task DatagramIsWrappedWithHeaderAndReplyIsUnwrapped()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        // 假代理的中继端点:UDP ASSOCIATE 的 BND 地址就指到这里。
        using var relaySocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var relayPort = ((IPEndPoint)relaySocket.Client.LocalEndPoint!).Port;

        var seen = new TaskCompletionSource<(string Host, int Port, byte[] Payload)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var server = Task.Run(async () =>
        {
            using var control = await listener.AcceptTcpClientAsync();
            var stream = control.GetStream();

            Negotiate(stream);
            var request = ReadRequest(stream);
            Assert.Equal(Socks5.CommandUdpAssociate, request.Command);

            stream.Write(new byte[]
            {
                5, 0, 0, 1, 127, 0, 0, 1, (byte)(relayPort >> 8), (byte)relayPort,
            });

            var datagram = await relaySocket.ReceiveAsync();
            var payload = ParseDatagram(datagram.Buffer, out var host, out var port);
            seen.TrySetResult((host, port, payload));

            // 回包:套一层自己的头(来自 127.0.0.1:53),载荷换成 "pong"。
            var reply = BuildDatagram(IPAddress.Loopback, 53, Encoding.ASCII.GetBytes("pong"));
            await relaySocket.SendAsync(reply, reply.Length, datagram.RemoteEndPoint);

            // 控制连接要保持到客户端用完之后,这里等它自然结束。
            await Task.Delay(300);
        });

        try
        {
            var proxy = new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = proxyPort };

            using var relay = Socks5UdpRelay.Open(proxy, TimeSpan.FromSeconds(3), CancellationToken.None);
            var ping = Encoding.ASCII.GetBytes("ping");
            var result = await relay.SendAsync("example.test", 9999, ping, 2000, CancellationToken.None);

            var request = await seen.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("example.test", request.Host);
            Assert.Equal(9999, request.Port);
            Assert.Equal(ping, request.Payload);

            Assert.NotNull(result);
            Assert.Null(result!.Error);
            Assert.Equal(4, result.PayloadBytes);
            Assert.Equal(IPAddress.Loopback, result.SourceAddress);
            Assert.Equal(53, result.SourcePort);
        }
        finally
        {
            await server.WaitAsync(TimeSpan.FromSeconds(5));
            listener.Stop();
        }
    }

    [Fact]
    public async Task RejectedUdpAssociateSaysWhy()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var server = Task.Run(async () =>
        {
            using var control = await listener.AcceptTcpClientAsync();
            var stream = control.GetStream();

            Negotiate(stream);
            ReadRequest(stream);

            // REP=7:代理不支持这种命令(只做 CONNECT 的代理常这么回)。
            stream.Write(new byte[] { 5, 7, 0, 1, 0, 0, 0, 0, 0, 0 });
            await Task.Delay(200);
        });

        try
        {
            var proxy = new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = proxyPort };

            var error = Assert.Throws<SshException>(() =>
                Socks5UdpRelay.Open(proxy, TimeSpan.FromSeconds(3), CancellationToken.None));

            Assert.Contains("不提供 UDP 转发", error.Message);
            Assert.Contains("代理不支持这种命令", error.Message);
        }
        finally
        {
            await server.WaitAsync(TimeSpan.FromSeconds(5));
            listener.Stop();
        }
    }

    [Fact]
    public async Task FragmentHeaderIsReportedInsteadOfGuessed()
    {
        // FRAG≠0 需要重组,探测报文用不上;遇到就如实说,而不是当成空载荷。
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var relaySocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var relayPort = ((IPEndPoint)relaySocket.Client.LocalEndPoint!).Port;

        var server = Task.Run(async () =>
        {
            using var control = await listener.AcceptTcpClientAsync();
            var stream = control.GetStream();

            Negotiate(stream);
            ReadRequest(stream);
            stream.Write(new byte[]
            {
                5, 0, 0, 1, 127, 0, 0, 1, (byte)(relayPort >> 8), (byte)relayPort,
            });

            var datagram = await relaySocket.ReceiveAsync();
            var fragment = BuildDatagram(IPAddress.Loopback, 53, Array.Empty<byte>());
            fragment[2] = 1; // FRAG=1
            await relaySocket.SendAsync(fragment, fragment.Length, datagram.RemoteEndPoint);

            await Task.Delay(300);
        });

        try
        {
            var proxy = new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = proxyPort };

            using var relay = Socks5UdpRelay.Open(proxy, TimeSpan.FromSeconds(3), CancellationToken.None);
            var result = await relay.SendAsync("127.0.0.1", 53, new byte[] { 1 }, 2000, CancellationToken.None);

            Assert.NotNull(result);
            Assert.Contains("分片", result!.Error);
        }
        finally
        {
            await server.WaitAsync(TimeSpan.FromSeconds(5));
            listener.Stop();
        }
    }

    // ---- 假代理侧的小工具 ----

    /// <summary>方法协商:客户端报方法列表,假代理一律回「无需认证」。</summary>
    private static void Negotiate(Stream stream)
    {
        var head = ReadExactly(stream, 2);
        Assert.Equal(5, head[0]);
        ReadExactly(stream, head[1]);
        stream.Write(new byte[] { 5, 0 });
    }

    private static (byte Command, string Host, int Port) ReadRequest(Stream stream)
    {
        var head = ReadExactly(stream, 4);
        Assert.Equal(5, head[0]);

        string host;
        switch (head[3])
        {
            case 1:
                host = new IPAddress(ReadExactly(stream, 4)).ToString();
                break;
            case 3:
                host = Encoding.ASCII.GetString(ReadExactly(stream, ReadExactly(stream, 1)[0]));
                break;
            case 4:
                host = new IPAddress(ReadExactly(stream, 16)).ToString();
                break;
            default:
                throw new InvalidOperationException($"不认识的地址类型 {head[3]}");
        }

        var portBytes = ReadExactly(stream, 2);
        return (head[1], host, (portBytes[0] << 8) | portBytes[1]);
    }

    /// <summary>拆客户端发来的 UDP 封装:断言 FRAG=0 与域名写法,返回载荷。</summary>
    private static byte[] ParseDatagram(byte[] datagram, out string host, out int port)
    {
        Assert.True(datagram.Length >= 7);
        Assert.Equal(0, datagram[2]);
        Assert.Equal(3, datagram[3]); // 域名:ATYP=3

        var length = datagram[4];
        host = Encoding.ASCII.GetString(datagram, 5, length);
        var portOffset = 5 + length;
        port = (datagram[portOffset] << 8) | datagram[portOffset + 1];
        return datagram[(portOffset + 2)..];
    }

    /// <summary>按 SOCKS5 UDP 头拼一个回包(IPv4 写法)。</summary>
    private static byte[] BuildDatagram(IPAddress address, int port, byte[] payload)
    {
        var head = new List<byte> { 0, 0, 0, 1 };
        head.AddRange(address.GetAddressBytes());
        head.Add((byte)(port >> 8));
        head.Add((byte)port);
        head.AddRange(payload);
        return head.ToArray();
    }

    private static byte[] ReadExactly(Stream stream, int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n <= 0)
                throw new EndOfStreamException("假代理在握手途中被断开");
            read += n;
        }

        return buffer;
    }
}
