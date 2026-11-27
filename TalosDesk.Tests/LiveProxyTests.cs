using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 实机验证:真的连一台跳板机,真的让一整条 SSH 跑在 direct-tcpip 通道里。
///
/// 默认由 RealHostFact 显式跳过。TALOS_REAL_HOST=1 时必须提供完整主机、账号、
/// 密码和 SHA256 指纹;测试把指纹 Pin 到隔离的临时 KnownHosts,不碰用户真实记录。
/// </summary>
[Collection("KnownHosts")]
public class LiveProxyTests : IDisposable
{
    private static SshOptions LiveOptions() => RealHostIntegration.CreateSshOptions();

    /// <summary>目标也是跳板机自己:两段都落在同一台机器上,失败时不用猜是哪一段断的。</summary>
    private static string TargetHost => LiveOptions().Host;
    private static int TargetPort => LiveOptions().Port;
    private static string TargetUser => LiveOptions().User;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(25);
    private static readonly string JumpDeviceId = Guid.NewGuid().ToString("N");
    private readonly string _knownHostsFolder;

    public LiveProxyTests()
    {
        _knownHostsFolder = Path.Combine(Path.GetTempPath(), "talos-live-known-hosts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_knownHostsFolder);
        KnownHosts.ResetForTests(Path.Combine(_knownHostsFolder, "known_hosts.json"));
        var options = LiveOptions();
        KnownHosts.Pin(options.Host, options.Port, options.KnownFingerprint!);
    }

    public void Dispose()
    {
        KnownHosts.ResetForTests(null);
        try { Directory.Delete(_knownHostsFolder, recursive: true); } catch (Exception) { }
    }

    [RealHostFact]
    public void JumpHostCarriesAWholeSshSession()
    {
        using var _ = TemporaryDevice(JumpDevice());

        var output = SshCommand.Run(
            Options(new ProxyRecord { Kind = ProxyKind.Jump, DeviceId = JumpDeviceId }),
            "echo talos-via-jumpmark; hostname");

        Assert.Contains("talos-via-jumpmark", output);
    }

    [RealHostFact]
    public void JumpHostCarriesSftp()
    {
        using var _ = TemporaryDevice(JumpDevice());
        using var sftp = SftpClient.Open(Options(new ProxyRecord { Kind = ProxyKind.Jump, DeviceId = JumpDeviceId }));

        // 能列目录就说明通道上不只有一次短命令:SFTP 是长连接 + 双向请求应答。
        var entries = sftp.ListDirectory("/");
        Assert.NotEmpty(entries);
    }

    [RealHostFact]
    public void Socks5CarriesAWholeSshSession()
    {
        // 本机这个 SOCKS5 是按请求真的去连目标的,不是回环 echo ——
        // 这样"SSH 握手确实穿过了代理"才成立。
        using var socks = new ForwardingSocks5();
        var proxy = new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = socks.Port };

        var output = SshCommand.Run(Options(proxy), "echo talos-via-socks5mark");

        Assert.Contains("talos-via-socks5mark", output);
        Assert.Equal(TargetHost, socks.LastTarget);
        Assert.Equal(TargetPort, socks.LastTargetPort);
    }

    [RealHostFact]
    public void HttpConnectCarriesAWholeSshSession()
    {
        using var http = new ForwardingHttpProxy();
        var proxy = new ProxyRecord { Kind = ProxyKind.Http, Host = "127.0.0.1", Port = http.Port };

        var output = SshCommand.Run(Options(proxy), "echo talos-via-httpmark");

        Assert.Contains("talos-via-httpmark", output);
        Assert.Equal("CONNECT " + TargetHost + ":" + TargetPort, http.RequestLine);
    }

    [RealHostFact]
    public void JumpTunnelSurvivesAnIdleGap()
    {
        using var _ = TemporaryDevice(JumpDevice());
        using var sftp = SftpClient.Open(Options(new ProxyRecord { Kind = ProxyKind.Jump, DeviceId = JumpDeviceId }));

        Assert.NotEmpty(sftp.ListDirectory("/"));

        // 通道的下行泵以前 250ms 没数据就把线程收了:空闲一次之后这条隧道再也不通,
        // 界面上的表现是"跳板连上就僵住"。等过那个门槛再发一次请求,能回来才算真修好。
        Thread.Sleep(1500);

        Assert.NotEmpty(sftp.ListDirectory("/"));
    }

    [RealHostFact]
    public void LocalForwardCarriesRealBytes()
    {
        using var forwarder = SshPortForwarder.Open(Options(null), null);

        // 目标写成服务端自己的 22:从本机监听端口读到回来的必须是服务端 sshd 的横幅。
        // "端口能连上"说明不了什么,真正的字节得是那台机器吐出来的。
        var local = forwarder.AddLocalForward("127.0.0.1", 0, "127.0.0.1", 22);
        Assert.True(local.ListenPort > 0);

        using var client = new TcpClient();
        client.Connect("127.0.0.1", local.ListenPort);
        client.ReceiveTimeout = 8000;

        var banner = ReadBanner(client.GetStream());
        Assert.StartsWith("SSH-2.0-", banner);
    }

    [RealHostFact]
    public void RemoteForwardReachesLocalTarget()
    {
        using var echo = new EchoServer();
        using var forwarder = SshPortForwarder.Open(Options(null), null);

        var remote = forwarder.AddRemoteForward("127.0.0.1", 0, "127.0.0.1", echo.Port);
        Assert.True(remote.ListenPort > 0);

        // 从服务端那一侧回连它自己刚开的监听端口,字节送进本机目标再原样带回来。
        // 走的是另一条 exec 连接,顺带证明转发不绑在某一个会话上。
        var output = SshCommand.Run(Options(null),
            $"exec 3<>/dev/tcp/127.0.0.1/{remote.ListenPort}; printf talos-r-mark >&3; head -c 12 <&3");

        Assert.Contains("talos-r-mark", output);
    }

    private static string ReadBanner(Stream stream)
    {
        var buffer = new byte[128];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = stream.Read(buffer, length, 1);
            if (read <= 0)
                break;
            if (buffer[length] == (byte)'\n')
                break;
            length++;
        }

        return Encoding.ASCII.GetString(buffer, 0, length).TrimEnd('\r');
    }

    [RealHostFact]
    public async Task SilentLinkIsCaughtByHeartbeat()
    {
        using var socks = new ForwardingSocks5();

        // 1 秒一个探活、3 秒判死:真机上默认是 30 秒 / 90 秒,这里只是把等待压缩到测试能接受的程度。
        var options = Options(new ProxyRecord { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = socks.Port });
        using var forwarder = SshPortForwarder.Open(options, null, TimeSpan.FromSeconds(1));

        var local = forwarder.AddLocalForward("127.0.0.1", 0, "127.0.0.1", 22);
        Assert.True(local.ListenPort > 0);

        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        forwarder.Disconnected += reason => reported.TrySetResult(reason);

        // 冻结代理:连接还在,字节不再流动。这正是 NAT / 安全组把会话表清掉之后的样子 ——
        // 两个方向都收不到任何东西,也不会抛异常。没有心跳的话读循环会一直卡在那儿。
        socks.Freeze();

        // 别用 Task.Wait 堵测试线程(xUnit1031):等超时就等超时,把等待交回给调度器。
        var finished = await Task.WhenAny(reported.Task, Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.True(finished == reported.Task, "链路静默 20 秒仍未上报断开,心跳没起作用");
        Assert.Contains("心跳超时", await reported.Task);
    }

    private static DeviceRecord JumpDevice()
    {
        var options = LiveOptions();
        var device = new DeviceRecord
        {
            Id = JumpDeviceId,
            Name = "实机跳板(临时)",
            Host = options.Host,
            Port = options.Port,
            Protocol = HostProtocol.Ssh,
            User = options.User,
            VerifyHostKey = true,
            RememberPassword = true,
        };

        // 跳板那一跳的凭据是从设备记录里取的,所以要和真实使用一样写进去。
        DeviceStore.WritePassword(device, options.Password);
        return device;
    }

    private static SshConnectOptions Options(ProxyRecord? proxy)
    {
        var options = LiveOptions();
        return new SshConnectOptions
        {
            Host = options.Host,
            Port = options.Port,
            User = options.User,
            Password = options.Password,
            KeyPath = options.KeyPath,
            KeyPassphrase = options.KeyPassphrase,
            VerifyHostKey = true,
            KnownFingerprint = options.KnownFingerprint,
            HostKeyAcceptor = null,
            Proxy = proxy,
            Timeout = Timeout,
        };
    }

    /// <summary>
    /// 临时把设备塞进单例清单,用完拿掉。
    ///
    /// 走 Upsert/Remove 会把东西写进真实的 devices.json —— 实机验证不该动用户的清单,
    /// 所以这里直接改私有列表:只活在当前测试进程里,进程退出就没了。
    /// </summary>
    private static IDisposable TemporaryDevice(DeviceRecord record)
    {
        var field = typeof(DeviceStore).GetField("_devices", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("DeviceStore 的字段名变了,改一下这个测试");
        var devices = (List<DeviceRecord>)field.GetValue(DeviceStore.Instance)!;
        devices.Add(record);
        return new Drain(() => devices.RemoveAll(d => d.Id == record.Id));
    }

    private sealed class Drain : IDisposable
    {
        private readonly Action _action;

        public Drain(Action action) => _action = action;

        public void Dispose() => _action();
    }
}

/// <summary>
/// 会真的转发的本机 SOCKS5。生产代码里那句"目标地址原样交给代理,由代理去解析"
/// 只有对着一个真代理才验得出来。
/// </summary>
internal sealed class ForwardingSocks5 : IDisposable
{
    private readonly TcpListener _listener;
    private readonly Thread _accept;
    private volatile bool _frozen;

    public ForwardingSocks5()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _accept = new Thread(AcceptLoop) { IsBackground = true };
        _accept.Start();
    }

    public int Port { get; }
    public string LastTarget { get; private set; } = "";
    public int LastTargetPort { get; private set; }

    /// <summary>
    /// 停止转发,但不关连接 —— 这正是中间设备清掉会话表的样子:两端都以为链路还在,
    /// 数据就是不再流动,也不会收到任何异常。用来验证心跳能不能把这种"半死"状态发现出来。
    /// </summary>
    public void Freeze() => _frozen = true;

    public void Dispose()
    {
        try { _listener.Stop(); } catch (Exception) { }
        _accept.Join(TimeSpan.FromSeconds(2));
    }

    private void AcceptLoop()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (Exception)
            {
                return;
            }

            new Thread(() => Handle(client)) { IsBackground = true }.Start();
        }
    }

    private void Handle(TcpClient client)
    {
        using var _ = client;

        try
        {
            var stream = client.GetStream();

            var greeting = Read(stream, 2);
            Read(stream, greeting[1]);
            stream.Write(new byte[] { 5, 0 });

            var head = Read(stream, 4);
            var target = head[3] switch
            {
                1 => new IPAddress(Read(stream, 4)).ToString(),
                3 => Encoding.ASCII.GetString(Read(stream, Read(stream, 1)[0])),
                4 => new IPAddress(Read(stream, 16)).ToString(),
                _ => "",
            };

            var portBytes = Read(stream, 2);
            var port = (portBytes[0] << 8) | portBytes[1];
            LastTarget = target;
            LastTargetPort = port;

            using var upstream = new TcpClient { NoDelay = true };
            try
            {
                upstream.Connect(target, port);
            }
            catch (SocketException)
            {
                stream.Write(new byte[] { 5, 4, 0, 1, 0, 0, 0, 0, 0, 0 });
                return;
            }

            stream.Write(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });

            var back = upstream.GetStream();
            var down = new Thread(() => Pump(stream, back, IsFrozen)) { IsBackground = true };
            down.Start();
            Pump(back, stream, IsFrozen);
            down.Join(TimeSpan.FromSeconds(1));
        }
        catch (Exception)
        {
            // 断开就是收尾,不需要额外处理
        }
    }

    private bool IsFrozen() => _frozen;

    internal static void Pump(Stream from, Stream to, Func<bool>? frozen = null)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                // 冻结期间收到的数据直接丢掉:链路还在,但字节到不了对端。
                while (frozen?.Invoke() == true)
                    Thread.Sleep(20);

                var read = from.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    return;

                to.Write(buffer, 0, read);
            }
        }
        catch (Exception)
        {
            // 一侧断开后另一侧也随之收尾
        }
    }

    internal static byte[] Read(Stream stream, int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n <= 0)
                throw new IOException("对端断开");
            read += n;
        }

        return buffer;
    }
}

/// <summary>会真的转发的本机 HTTP 代理,只认 CONNECT。</summary>
internal sealed class ForwardingHttpProxy : IDisposable
{
    private readonly TcpListener _listener;
    private readonly Thread _accept;

    public ForwardingHttpProxy()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _accept = new Thread(AcceptLoop) { IsBackground = true };
        _accept.Start();
    }

    public int Port { get; }
    public string RequestLine { get; private set; } = "";

    public void Dispose()
    {
        try { _listener.Stop(); } catch (Exception) { }
        _accept.Join(TimeSpan.FromSeconds(2));
    }

    private void AcceptLoop()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (Exception)
            {
                return;
            }

            new Thread(() => Handle(client)) { IsBackground = true }.Start();
        }
    }

    private void Handle(TcpClient client)
    {
        using var _ = client;

        try
        {
            var stream = client.GetStream();

            var header = new StringBuilder();
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                var one = stream.ReadByte();
                if (one < 0)
                    return;
                header.Append((char)one);
                if (header.Length > 8192)
                    return;
            }

            var first = header.ToString().Split("\r\n", 2)[0];
            RequestLine = first[..first.LastIndexOf(' ')];
            var target = RequestLine["CONNECT ".Length..];
            var split = target.LastIndexOf(':');
            var host = target[..split];
            var port = int.Parse(target[(split + 1)..]);

            using var upstream = new TcpClient { NoDelay = true };
            try
            {
                upstream.Connect(host, port);
            }
            catch (SocketException)
            {
                var refused = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\n\r\n");
                stream.Write(refused, 0, refused.Length);
                return;
            }

            var ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n");
            stream.Write(ok, 0, ok.Length);

            var back = upstream.GetStream();
            var down = new Thread(() => ForwardingSocks5.Pump(stream, back)) { IsBackground = true };
            down.Start();
            ForwardingSocks5.Pump(back, stream);
            down.Join(TimeSpan.FromSeconds(1));
        }
        catch (Exception)
        {
            // 断开就是收尾
        }
    }
}
