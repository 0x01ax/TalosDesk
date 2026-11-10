using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 用本机的假 SSH 服务端(tools/stub_ssh.py)验证探活和断开上报。
///
/// 为什么值得单独做一套:这两件事的失败方式都是"看起来一切正常" —— 链路死了界面还写运行中,
/// 或者反过来,活得好好的一直在重连。而且它们在真机上根本没法精确复现:
/// 你没法让 NAT 在某一秒把会话表清掉。
///
/// 拓扑:测试 → 可冻结的网关 → paramiko sshd。
/// 冻结网关 = 链路静默但仍然连着(丢表),掐断网关 = 网络真的断了。
///
/// 没装 python 或 paramiko 时整组空转,和实机测试一个路子。
/// </summary>
public class StubSshTests
{
    private const string Password = "talos-stub";

    [Fact]
    public async Task SilentLinkIsCaughtByHeartbeat()
    {
        using var stub = StubSsh.Start();
        if (stub is null)
            return;

        using var forwarder = OpenForwarder(stub, TimeSpan.FromSeconds(1));

        var reported = Watch(forwarder);

        // 连接还在,字节不再流动 —— 没有心跳的话读循环会在这里一直卡到超时。
        stub.Freeze();

        Assert.True(await Within(reported.Task, 20), "链路静默 20 秒仍未上报断开,心跳没起作用");
        Assert.Contains("心跳超时", await reported.Task);
    }

    [Fact]
    public async Task LinkThatActuallyBreaksIsReportedRightAway()
    {
        using var stub = StubSsh.Start();
        if (stub is null)
            return;

        using var forwarder = OpenForwarder(stub, TimeSpan.FromSeconds(1));
        var reported = Watch(forwarder);

        stub.Drop();

        Assert.True(await Within(reported.Task, 10), "链路断开 10 秒内没有上报");
        // 这条走的是读循环抛异常那条路,不是心跳判定 —— 两者不能混为一谈。
        Assert.DoesNotContain("心跳超时", await reported.Task);
    }

    [Fact]
    public void LocalRuleActuallyCarriesBytes()
    {
        using var stub = StubSsh.Start();
        if (stub is null)
            return;

        using var echo = new EchoServer();
        using var forwarder = OpenForwarder(stub, TimeSpan.FromSeconds(1));

        var local = forwarder.AddLocalForward("127.0.0.1", 0, "127.0.0.1", echo.Port);
        Assert.True(local.ListenPort > 0);

        using var client = new System.Net.Sockets.TcpClient();
        client.Connect("127.0.0.1", local.ListenPort);
        client.ReceiveTimeout = 8000;

        var stream = client.GetStream();
        var payload = Encoding.ASCII.GetBytes("talos-forward-echo");
        stream.Write(payload, 0, payload.Length);

        var buffer = new byte[payload.Length];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            Assert.True(n > 0, "转发链路上的回显被截断了");
            read += n;
        }

        Assert.Equal("talos-forward-echo", Encoding.ASCII.GetString(buffer));
    }

    private static SshPortForwarder OpenForwarder(StubSsh stub, TimeSpan heartbeat)
    {
        var options = new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            VerifyHostKey = false,
            Timeout = TimeSpan.FromSeconds(15),
        };

        return SshPortForwarder.Open(options, null, heartbeat);
    }

    private static TaskCompletionSource<string> Watch(SshPortForwarder forwarder)
    {
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        forwarder.Disconnected += reason => reported.TrySetResult(reason);
        return reported;
    }

    /// <summary>
    /// 等 <paramref name="task"/> 落定,最多等 <paramref name="seconds"/> 秒。
    /// 不用 <c>Task.Wait</c>/<c>.Result</c> 阻塞测试线程 ——
    /// 那是 xUnit1031 警告的由来,真碰上调度不巧时还会把测试自己卡死。
    /// </summary>
    private static async Task<bool> Within(Task task, int seconds) =>
        await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds))) == task;
}

/// <summary>本机回显服务:-L 的另一头,用来证明转发链路上真的能过字节。</summary>
internal sealed class EchoServer : IDisposable
{
    private readonly System.Net.Sockets.TcpListener _listener;

    public EchoServer()
    {
        _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;

        new Thread(AcceptLoop) { IsBackground = true }.Start();
    }

    public int Port { get; }

    public void Dispose()
    {
        try { _listener.Stop(); } catch (Exception) { }
    }

    private void AcceptLoop()
    {
        while (true)
        {
            System.Net.Sockets.TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (Exception)
            {
                return;
            }

            new Thread(() => Echo(client)) { IsBackground = true }.Start();
        }
    }

    private static void Echo(System.Net.Sockets.TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var buffer = new byte[4096];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                stream.Write(buffer, 0, read);
        }
        catch (Exception)
        {
            // 连接断了就是收尾
        }
    }
}

/// <summary>把 tools/stub_ssh.py 拉起来,并负责改控制文件、退出时收尸。</summary>
internal sealed class StubSsh : IDisposable
{
    private readonly Process _process;
    private readonly string _control;

    private StubSsh(Process process, int port, string control)
    {
        _process = process;
        Port = port;
        _control = control;
    }

    public int Port { get; }

    public static StubSsh? Start([CallerFilePath] string sourceFile = "")
    {
        var script = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "tools", "stub_ssh.py"));
        if (!File.Exists(script))
            return null;

        var folder = Path.Combine(Path.GetTempPath(), "talos-stub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var ready = Path.Combine(folder, "ready.txt");
        var control = Path.Combine(folder, "mode.json");
        File.WriteAllText(control, "{\"mode\":\"ok\"}");

        Process process;
        try
        {
            process = Process.Start(new ProcessStartInfo
            {
                FileName = "python",
                ArgumentList =
                {
                    script,
                    "--password", "talos-stub",
                    "--control", control,
                    "--ready", ready,
                },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
        }
        catch (Exception)
        {
            // 机器上没有 python:和实机测试一样空转,不当失败。
            Directory.Delete(folder, true);
            return null;
        }

        // 生成 2048 位主机密钥要一两秒,给足余量。
        for (var i = 0; i < 240; i++)
        {
            if (File.Exists(ready) && int.TryParse(File.ReadAllText(ready).Trim(), out var port))
                return new StubSsh(process, port, control);

            Thread.Sleep(100);
        }

        try { process.Kill(true); } catch (Exception) { }
        throw new InvalidOperationException("假 SSH 服务端 24 秒内没有就绪");
    }

    public void Freeze() => File.WriteAllText(_control, "{\"mode\":\"freeze\"}");

    public void Drop() => File.WriteAllText(_control, "{\"mode\":\"drop\"}");

    public void Dispose()
    {
        try { _process.Kill(true); } catch (Exception) { }
        try { _process.WaitForExit(3000); } catch (Exception) { }
        _process.Dispose();
    }
}
