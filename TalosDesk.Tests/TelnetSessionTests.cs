using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Sessions;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Telnet 控制键语义的测试。
///
/// 【为什么用真实 TCP 回环】
/// 这一层的价值全在「线上字节」:Ctrl+C 必须变成 IAC IP 命令帧而不是裸 0x03,
/// 逃逸 quit 必须真的拆链让对端收到 FIN。mock 一个 Stream 只能证明代码调了 Write,
/// 证明不了设备那头收到的是什么 —— 所以起一个真的 TcpListener 在回环上当设备。
///
/// 【为什么不用 WPF 集合】
/// TelnetSession 是纯网络会话,不碰任何 UI 元素,不需要 STA。
/// </summary>
public class TelnetSessionTests
{
    [Fact]
    public void CtrlCBecomesIacInterrupt()
    {
        using var server = new FakeServer();
        using var session = Connect(server);

        session.Write("\x03");

        // 裸 0x03 对设备只是一个普通字符;协议里的中断是 IAC IP。
        Assert.Equal(new byte[] { 255, 244 }, server.ReadExact(2));
    }

    [Fact]
    public void CtrlZBecomesIacSuspend()
    {
        using var server = new FakeServer();
        using var session = Connect(server);

        session.Write("\x1a");

        Assert.Equal(new byte[] { 255, 237 }, server.ReadExact(2));
    }

    [Fact]
    public void EscapeQuitClosesConnection()
    {
        using var server = new FakeServer();
        using var session = Connect(server);

        var output = new StringBuilder();
        session.Output += data => { lock (output) output.Append(Encoding.UTF8.GetString(data)); };
        using var exited = new ManualResetEventSlim();
        session.Exited += _ => exited.Set();

        // 端口探测连上了一个不回话的服务:Ctrl+] 进逃逸,quit 直接断。
        session.Write("\u001dquit\r");

        Assert.True(server.WaitClosed(), "quit 之后对端应当收到 FIN");
        Assert.True(exited.Wait(3000), "quit 之后应当触发 Exited");
        Assert.False(session.IsAlive);
        var text = output.ToString();
        Assert.Contains("telnet>", text);
        Assert.Contains("[连接已断开]", text);
    }

    [Fact]
    public void EscapeEmptyEnterReturnsToSession()
    {
        using var server = new FakeServer();
        using var session = Connect(server);

        session.Write("\u001d\r");   // 进逃逸再空回车返回
        session.Write("hi\r");

        // 返回之后键盘数据原样上线,连接还活着。
        Assert.Equal(Encoding.UTF8.GetBytes("hi\r"), server.ReadExact(3));
        Assert.True(session.IsAlive);
    }

    [Fact]
    public void EscapeBrkSendsInterruptAndReturns()
    {
        using var server = new FakeServer();
        using var session = Connect(server);

        session.Write("\u001dbrk\r");
        Assert.Equal(new byte[] { 255, 243 }, server.ReadExact(2));

        // brk 发完自动退出逃逸模式,后续按键继续当数据。
        session.Write("x");
        Assert.Equal(new byte[] { (byte)'x' }, server.ReadExact(1));
    }

    [Fact]
    public void EscapeBackspaceEditsCommand()
    {
        using var server = new FakeServer();
        using var session = Connect(server);

        // qux ← 退格删掉 x,再补 it → quit。
        session.Write("\u001dqux\x7fit\r");

        Assert.True(server.WaitClosed(), "退格修正后的 quit 应当生效");
    }

    /// <summary>建会话并等它真的连上回环服务(拨号是后台线程,最多等 3 秒)。</summary>
    private static TelnetSession Connect(FakeServer server)
    {
        var session = new TelnetSession("127.0.0.1", server.Port, 80, 24, _ => { });
        var watch = Stopwatch.StartNew();
        while (!session.IsAlive && watch.Elapsed < TimeSpan.FromSeconds(3))
            Thread.Sleep(10);

        Assert.True(session.IsAlive, "3 秒内应当连上回环服务");
        server.Accept();
        return session;
    }

    /// <summary>回环上的假设备:只收字节、按需断言,不做任何协商。</summary>
    private sealed class FakeServer : IDisposable
    {
        private readonly TcpListener _listener;
        private TcpClient? _client;
        private NetworkStream? _stream;

        public int Port { get; }

        public FakeServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public void Accept()
        {
            var task = _listener.AcceptTcpClientAsync();
            Assert.True(task.Wait(3000), "3 秒内应当收到客户端连接");
            _client = task.Result;
            _stream = _client.GetStream();
            _stream.ReadTimeout = 3000;
        }

        /// <summary>读满 count 个字节;对端提前关或超时都算失败。</summary>
        public byte[] ReadExact(int count)
        {
            var buffer = new byte[count];
            var offset = 0;
            while (offset < count)
            {
                var read = _stream!.Read(buffer, offset, count - offset);
                if (read == 0)
                    throw new InvalidOperationException("对端提前关闭了连接");
                offset += read;
            }

            return buffer;
        }

        /// <summary>等对端关连接(读到 FIN)。超时返回 false。</summary>
        public bool WaitClosed()
        {
            try
            {
                return _stream!.Read(new byte[1], 0, 1) == 0;
            }
            catch (IOException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            _stream?.Dispose();
            _client?.Dispose();
            _listener.Stop();
        }
    }
}