using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using TalosDesk.Sessions;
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
[Collection("KnownHosts")]
public class StubSshTests
{
    private const string Password = "talos-stub";

    [ParamikoFact]
    public async Task SilentLinkIsCaughtByHeartbeat()
    {
        using var stub = StubSsh.Start();
        using var forwarder = OpenForwarder(stub, TimeSpan.FromSeconds(1));

        var reported = Watch(forwarder);

        // 连接还在,字节不再流动 —— 没有心跳的话读循环会在这里一直卡到超时。
        stub.Freeze();

        Assert.True(await Within(reported.Task, 20), "链路静默 20 秒仍未上报断开,心跳没起作用");
        Assert.Contains("心跳超时", await reported.Task);
    }

    [ParamikoFact]
    public async Task LinkThatActuallyBreaksIsReportedRightAway()
    {
        using var stub = StubSsh.Start();
        using var forwarder = OpenForwarder(stub, TimeSpan.FromSeconds(1));
        var reported = Watch(forwarder);

        stub.Drop();

        Assert.True(await Within(reported.Task, 10), "链路断开 10 秒内没有上报");
        // 这条走的是读循环抛异常那条路,不是心跳判定 —— 两者不能混为一谈。
        Assert.DoesNotContain("心跳超时", await reported.Task);
    }

    [ParamikoFact]
    public void LocalRuleActuallyCarriesBytes()
    {
        using var stub = StubSsh.Start();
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

    /// <summary>
    /// 老 Comware(H3C S5560 真机踩过):服务端只收密码,先收到 publickey 探测就把
    /// 认证状态机卡死 —— 之后正确密码也一律拒。客户端必须先 none 拿方式清单,
    /// 服务端没提供 publickey 就碰都不碰,哪怕设备记录里挂着私钥。
    /// 旧代码无条件先探公钥,在这个 stub 上必失败;修复后密码首试即过。
    /// </summary>
    [ParamikoFact]
    public void PasswordOnlyServerNeverSeesPublicKeyProbe()
    {
        using var stub = StubSsh.Start(quirk: true);
        var keyPath = Path.Combine(Path.GetTempPath(), "talos-quirk-" + Guid.NewGuid().ToString("N") + ".pem");
        using (var rsa = RSA.Create(2048))
            File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        try
        {
            var options = new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = stub.Port,
                User = "root",
                Password = Password,
                KeyPath = keyPath,
                KnownFingerprint = TestHostKey.Fingerprint,
                Timeout = TimeSpan.FromSeconds(15),
            };

            using var forwarder = SshPortForwarder.Open(options, null, TimeSpan.FromSeconds(5));

            var trace = stub.AuthTrace();
            Assert.DoesNotContain("publickey", trace);
            Assert.Contains("password ok", trace);
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    /// <summary>对照:服务端真提供 publickey 时,配了私钥就该走公钥,别把修复矫枉过正。</summary>
    [ParamikoFact]
    public void PublicKeyStillUsedWhenServerOffersIt()
    {
        using var stub = StubSsh.Start();
        var keyPath = Path.Combine(Path.GetTempPath(), "talos-pk-" + Guid.NewGuid().ToString("N") + ".pem");
        using (var rsa = RSA.Create(2048))
            File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        try
        {
            var options = new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = stub.Port,
                User = "root",
                Password = Password,
                KeyPath = keyPath,
                KnownFingerprint = TestHostKey.Fingerprint,
                Timeout = TimeSpan.FromSeconds(15),
            };

            using var forwarder = SshPortForwarder.Open(options, null, TimeSpan.FromSeconds(5));

            var trace = stub.AuthTrace();
            Assert.Contains("publickey ok", trace);
            Assert.DoesNotContain("password", trace);
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [ParamikoFact]
    public void KeyProbeAcceptsKeyWithoutPasswordOrAgent()
    {
        using var stub = StubSsh.Start();
        var keyPath = Path.Combine(Path.GetTempPath(), "talos-probe-ok-" + Guid.NewGuid().ToString("N") + ".pem");
        using (var rsa = RSA.Create(2048))
            File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        try
        {
            var result = SshConnection.ProbePublicKey(new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = stub.Port,
                User = "root",
                KeyPath = keyPath,
                KnownFingerprint = TestHostKey.Fingerprint,
                Timeout = TimeSpan.FromSeconds(15),
            });

            Assert.Equal(SshKeyProbeOutcome.Accepted, result.Outcome);
            Assert.Equal(TestHostKey.Fingerprint, result.HostKeyFingerprint);
            Assert.Contains("publickey", result.Methods);
            var trace = stub.AuthTrace();
            Assert.Contains("publickey ok", trace);
            Assert.DoesNotContain("password", trace);
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [ParamikoFact]
    public void KeyProbeReportsRejectedKeyWithoutFallingBackToPassword()
    {
        using var stub = StubSsh.Start(rejectKey: true);
        var keyPath = Path.Combine(Path.GetTempPath(), "talos-probe-reject-" + Guid.NewGuid().ToString("N") + ".pem");
        using (var rsa = RSA.Create(2048))
            File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        try
        {
            var result = SshConnection.ProbePublicKey(new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = stub.Port,
                User = "root",
                KeyPath = keyPath,
                KnownFingerprint = TestHostKey.Fingerprint,
                Timeout = TimeSpan.FromSeconds(15),
            });

            Assert.Equal(SshKeyProbeOutcome.Rejected, result.Outcome);
            var trace = stub.AuthTrace();
            Assert.Contains("publickey fail", trace);
            Assert.DoesNotContain("password", trace);
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [ParamikoFact]
    public void KeyProbeReportsServerWithoutPublicKeySupport()
    {
        using var stub = StubSsh.Start(quirk: true);
        var keyPath = Path.Combine(Path.GetTempPath(), "talos-probe-quirk-" + Guid.NewGuid().ToString("N") + ".pem");
        using (var rsa = RSA.Create(2048))
            File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        try
        {
            var result = SshConnection.ProbePublicKey(new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = stub.Port,
                User = "root",
                KeyPath = keyPath,
                KnownFingerprint = TestHostKey.Fingerprint,
                Timeout = TimeSpan.FromSeconds(15),
            });

            Assert.Equal(SshKeyProbeOutcome.PublicKeyNotOffered, result.Outcome);
            Assert.DoesNotContain("publickey", result.Methods);
            Assert.DoesNotContain("publickey", stub.AuthTrace());
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    /// <summary>
    /// 华为 USG(真机踩过):服务端同时广告 password 与 keyboard-interactive。
    /// 密码被拒后不能在同一连接上换 KI 再试一次 —— 同一串密码换个通道几乎不会翻盘,
    /// 设备却实打实多记一次失败;几次重连就把账号锁死,锁定期内连正确密码也一律被拒,
    /// 在客户端看来与"密码错"完全同形。
    /// </summary>
    [ParamikoFact]
    public void PasswordRejectionDoesNotFallThroughToKeyboardInteractive()
    {
        // rejectKey: 密码被拒后客户端会回退试自研公钥链;stub 默认对任何公钥放行,这里关掉公钥放行,
        // 避免测试意外用开发机 ~/.ssh 下的真实私钥登录成功而掩盖「是否回落 keyboard-interactive」的断言。
        using var stub = StubSsh.Start(offerKeyboardInteractive: true, rejectKey: true);

        var options = new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = "definitely-not-the-password",
            KnownFingerprint = TestHostKey.Fingerprint,
            Timeout = TimeSpan.FromSeconds(15),
        };

        var error = Assert.Throws<SshException>(() => SshPortForwarder.Open(options, null, TimeSpan.FromSeconds(5)));
        Assert.Contains("认证失败", error.Message);

        var trace = stub.AuthTrace();
        Assert.Contains("password fail", trace);
        Assert.DoesNotContain("keyboard-interactive", trace);
    }

    [ParamikoFact]
    public void EncryptedPrivateKeyUsesSeparatePassphraseAndSkipsAccountPassword()
    {
        using var stub = StubSsh.Start();
        var keyPath = Path.Combine(Path.GetTempPath(), "talos-encrypted-" + Guid.NewGuid().ToString("N") + ".pem");
        using (var rsa = RSA.Create(2048))
            File.WriteAllText(keyPath, rsa.ExportEncryptedPkcs8PrivateKeyPem(
                "key-passphrase", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10_000)));

        try
        {
            using var forwarder = SshPortForwarder.Open(new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = stub.Port,
                User = "root",
                Password = Password,
                KeyPath = keyPath,
                KeyPassphrase = "key-passphrase",
                KnownFingerprint = TestHostKey.Fingerprint,
                Timeout = TimeSpan.FromSeconds(15),
            }, null, TimeSpan.FromSeconds(5));

            var trace = stub.AuthTrace();
            Assert.Contains("publickey ok", trace);
            Assert.DoesNotContain("password", trace);
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    [ParamikoFact]
    public void WrongPrivateKeyPassphraseDoesNotFallBackToAccountPassword()
    {
        using var stub = StubSsh.Start();
        var keyPath = Path.Combine(Path.GetTempPath(), "talos-wrong-key-pass-" + Guid.NewGuid().ToString("N") + ".pem");
        using (var rsa = RSA.Create(2048))
            File.WriteAllText(keyPath, rsa.ExportEncryptedPkcs8PrivateKeyPem(
                "key-passphrase", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10_000)));

        try
        {
            var options = new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = stub.Port,
                User = "root",
                Password = Password,
                KeyPath = keyPath,
                KeyPassphrase = "wrong-passphrase",
                KnownFingerprint = TestHostKey.Fingerprint,
                Timeout = TimeSpan.FromSeconds(15),
            };

            var error = Assert.Throws<SshException>(() => SshPortForwarder.Open(options, null, TimeSpan.FromSeconds(5)));
            Assert.Contains("私钥解析失败或口令不正确", error.Message);
            Assert.DoesNotContain("password", stub.AuthTrace());
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    /// <summary>认证成功只递增一次 generation;远端断开和 Dispose 都清掉认证状态,且不重复上报。</summary>
    [ParamikoFact]
    public async Task SshSessionTracksAuthenticationGenerationAndDisconnect()
    {
        using var stub = StubSsh.Start();
        var options = new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
            Timeout = TimeSpan.FromSeconds(15),
        };
        var connected = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectCount = 0;

        using var session = new SshSession(options, _ => { });
        session.Connected += () => connected.TrySetResult(session.ConnectionGeneration);
        session.Disconnected += () =>
        {
            Interlocked.Increment(ref disconnectCount);
            disconnected.TrySetResult(true);
        };
        // 本机 stub 可能快过订阅:补查一次,避免把已完成认证误判成没有事件。
        if (session.IsAuthenticated)
            connected.TrySetResult(session.ConnectionGeneration);

        var generation = await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(generation > 0);
        Assert.True(session.IsAuthenticated);

        stub.Drop();
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(session.IsAuthenticated);
        Assert.Equal(generation, session.ConnectionGeneration);
        Assert.Equal(1, Volatile.Read(ref disconnectCount));

        session.Dispose();
        Assert.False(session.IsAuthenticated);
        Assert.Equal(generation, session.ConnectionGeneration);
        Assert.Equal(1, Volatile.Read(ref disconnectCount));
    }

    [ParamikoFact]
    public async Task SilentTerminalSessionIsCaughtByHeartbeat()
    {
        using var stub = StubSsh.Start();
        var options = new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
            Timeout = TimeSpan.FromSeconds(15),
            KeepAlive = TimeSpan.FromSeconds(1),
        };
        var output = new StringBuilder();
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var session = new SshSession(options, _ => { });
        session.Output += chunk =>
        {
            lock (output)
                output.Append(Encoding.UTF8.GetString(chunk));
        };
        session.Connected += () => connected.TrySetResult(true);
        session.Disconnected += () => disconnected.TrySetResult(true);
        if (session.IsAuthenticated)
            connected.TrySetResult(true);

        Assert.True(await Within(connected.Task, 10), "终端会话没有连上假 SSH 服务端");

        // 链路还在,字节不再流动 —— 没有探活的终端会话会一直显示连着。
        stub.Freeze();

        Assert.True(await Within(disconnected.Task, 20), "终端链路静默 20 秒仍未断开,探活没起作用");

        string text;
        lock (output)
            text = output.ToString();
        Assert.Contains("心跳超时", text);
    }

    /// <summary>对照:链路正常时,探活回包会刷新存活时间,不能把空闲会话误判成死链。</summary>
    [ParamikoFact]
    public async Task IdleTerminalSessionSurvivesKeepAlive()
    {
        using var stub = StubSsh.Start();
        var options = new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
            Timeout = TimeSpan.FromSeconds(15),
            KeepAlive = TimeSpan.FromSeconds(1),
        };
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var session = new SshSession(options, _ => { });
        session.Connected += () => connected.TrySetResult(true);
        if (session.IsAuthenticated)
            connected.TrySetResult(true);

        Assert.True(await Within(connected.Task, 10), "终端会话没有连上假 SSH 服务端");

        // 空闲超过心跳判定阈值(三倍间隔),链路正常就不该被切断。
        await Task.Delay(TimeSpan.FromSeconds(5));

        Assert.True(session.IsAuthenticated);
        Assert.True(session.IsAlive);
    }

    /// <summary>
    /// 服务端主动重协商:KEX 期间 strict kex 序列号清零与密钥切换都必须正确,否则后续报文 MAC/序号会错。
    /// 重协商前后 shell 数据都不能丢,会话也不能被误踢断。
    /// </summary>
    [ParamikoFact]
    public void RekeyKeepsShellDataAndNegotiatesCleanly()
    {
        using var stub = StubSsh.Start(rekeyShell: true);
        var sync = new object();
        var text = new StringBuilder();
        using var gotAfter = new ManualResetEventSlim(false);
        var options = new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
            Timeout = TimeSpan.FromSeconds(15),
        };

        using var connection = SshConnection.Open(options, data =>
        {
            lock (sync)
            {
                text.Append(Encoding.UTF8.GetString(data));
                if (text.ToString().Contains("rekey-after"))
                    gotAfter.Set();
            }
        }, _ => { });

        Assert.True(gotAfter.Wait(TimeSpan.FromSeconds(15)), "重协商后的 shell 数据没有送达");
        Assert.Contains("rekey-before", text.ToString());
        Assert.Contains("rekey ok", stub.AuthTrace());
    }

    /// <summary>声明 ext-info-c 后服务端下发 server-sig-algs,RSA 公钥签名应优先选 rsa-sha2-512。</summary>
    [ParamikoFact]
    public void RsaPublicKeyUsesServerSigAlgsFromExtInfo()
    {
        using var stub = StubSsh.Start(logPkAlg: true);
        var keyPath = Path.Combine(Path.GetTempPath(), "talos-rsa512-" + Guid.NewGuid().ToString("N") + ".pem");
        using (var rsa = RSA.Create(2048))
            File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        try
        {
            var options = new SshConnectOptions
            {
                Host = "127.0.0.1",
                Port = stub.Port,
                User = "root",
                KeyPath = keyPath,
                KnownFingerprint = TestHostKey.Fingerprint,
                Timeout = TimeSpan.FromSeconds(15),
            };

            using var forwarder = SshPortForwarder.Open(options, null, TimeSpan.FromSeconds(5));
            var trace = stub.AuthTrace();
            Assert.Contains("pkalg rsa-sha2-512", trace);
            Assert.Contains("publickey ok", trace);
            Assert.DoesNotContain("password", trace);
        }
        finally
        {
            File.Delete(keyPath);
        }
    }

    /// <summary>OTP + 密码双提示:客户端必须明确拒绝自动填密码,不能把账户密码发进 OTP。</summary>
    [ParamikoFact]
    public void KeyboardInteractiveOtpPromptNeverGetsAccountPassword()
    {
        using var stub = StubSsh.Start(otp: true);
        var options = new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
            Timeout = TimeSpan.FromSeconds(15),
        };

        var ex = Assert.Throws<SshException>(() => SshConnection.Open(options, _ => { }));
        Assert.Contains("Verification code", ex.Message);
        var trace = stub.AuthTrace();
        Assert.Contains("keyboard-interactive-prompt ok", trace);
        Assert.DoesNotContain("interactive-response", trace);
        Assert.DoesNotContain("password ok", trace);
    }

    /// <summary>exec 非零退出码:RunWithExitCode 如实返回,Run 抛出含退出码与 stderr 的 SshException。</summary>
    [ParamikoFact]
    public void SshCommandNonZeroExitCodeIsReported()
    {
        using var stub = StubSsh.Start(execNonzero: true);
        var options = new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
            Timeout = TimeSpan.FromSeconds(15),
        };

        var result = SshCommand.RunWithExitCode(options, "bad-cmd", timeoutMs: 20000);
        Assert.Equal(7, result.ExitCode);
        Assert.Contains("partial-output", result.Output);

        var ex = Assert.Throws<SshException>(() => SshCommand.Run(options, "bad-cmd", timeoutMs: 20000));
        Assert.Contains("7", ex.Message);
        Assert.Contains("stub failure detail", ex.Message);
    }

    private static SshPortForwarder OpenForwarder(StubSsh stub, TimeSpan heartbeat)
    {
        var options = new SshConnectOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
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
    private readonly string? _authLog;
    private readonly string _folder;

    private StubSsh(Process process, int port, string control, string? authLog, string folder)
    {
        _process = process;
        Port = port;
        _control = control;
        _authLog = authLog;
        _folder = folder;
    }

    public int Port { get; }

    /// <summary>服务端记录的认证轨迹(每行"方式 结果")。没开 authlog 时为空。</summary>
    public string AuthTrace() =>
        _authLog is not null && File.Exists(_authLog) ? File.ReadAllText(_authLog) : "";

    public static StubSsh Start(bool quirk = false, bool offerKeyboardInteractive = false,
        bool rejectKey = false, bool rekeyShell = false, bool otp = false, bool execNonzero = false,
        bool logPkAlg = false, [CallerFilePath] string sourceFile = "")
    {
        ParamikoIntegration.EnsureAvailable();
        var script = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "tools", "stub_ssh.py"));
        if (!File.Exists(script))
            throw new InvalidOperationException($"找不到假 SSH 服务端脚本: {script}");

        var folder = Path.Combine(Path.GetTempPath(), "talos-stub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var ready = Path.Combine(folder, "ready.txt");
        var control = Path.Combine(folder, "mode.json");
        var hostKey = Path.Combine(folder, "host-key.pem");
        File.WriteAllText(hostKey, TestHostKey.PrivateKeyPem);
        File.WriteAllText(control, "{\"mode\":\"ok\"}");
        var authLog = Path.Combine(folder, "auth.log");

        Process process;
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "python",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(script);
            start.ArgumentList.Add("--password");
            start.ArgumentList.Add("talos-stub");
            start.ArgumentList.Add("--control");
            start.ArgumentList.Add(control);
            start.ArgumentList.Add("--ready");
            start.ArgumentList.Add(ready);
            start.ArgumentList.Add("--authlog");
            start.ArgumentList.Add(authLog);
            start.ArgumentList.Add("--host-key");
            start.ArgumentList.Add(hostKey);
            if (quirk)
                start.ArgumentList.Add("--quirk");
            if (offerKeyboardInteractive)
                start.ArgumentList.Add("--offer-ki");
            if (rejectKey)
                start.ArgumentList.Add("--reject-key");
            if (rekeyShell)
                start.ArgumentList.Add("--rekey-shell");
            if (otp)
                start.ArgumentList.Add("--otp");
            if (execNonzero)
                start.ArgumentList.Add("--exec-nonzero");
            if (logPkAlg)
                start.ArgumentList.Add("--log-pkalg");
            process = Process.Start(start)!;
        }
        catch (Exception ex)
        {
            TempClean.Delete(folder);
            throw new InvalidOperationException("无法启动本机 Python 假 SSH 服务端", ex);
        }

        // 固定密钥省去现场生成时间,给服务端启动留足余量。
        for (var i = 0; i < 240; i++)
        {
            // 共享读 + 失败重试:stub 进程正在写 ready.txt 时独占读会撞
            // IOException(FileShare.None),不能把这种时序竞态当测试失败。
            try
            {
                if (File.Exists(ready))
                {
                    using var fs = new FileStream(ready, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var rd = new StreamReader(fs);
                    if (int.TryParse(rd.ReadToEnd().Trim(), out var port))
                        return new StubSsh(process, port, control, authLog, folder);
                }
            }
            catch (IOException)
            {
                // 正被写:下一轮再读。
            }

            Thread.Sleep(100);
        }

        try { process.Kill(true); } catch (Exception) { }
        try { process.WaitForExit(); } catch (Exception) { }
        var error = process.StandardError.ReadToEnd();
        process.Dispose();
        TempClean.Delete(folder);
        throw new InvalidOperationException($"假 SSH 服务端 24 秒内没有就绪: {error}");
    }

    public void Freeze() => File.WriteAllText(_control, "{\"mode\":\"freeze\"}");

    public void Drop() => File.WriteAllText(_control, "{\"mode\":\"drop\"}");

    public void Dispose()
    {
        try { _process.Kill(true); } catch (Exception) { }
        try { _process.WaitForExit(3000); } catch (Exception) { }
        _process.Dispose();

        // 以前这里不收尸,folder 里四个文件连同目录一直留在 %TEMP%。
        TempClean.Delete(_folder);
    }
}
