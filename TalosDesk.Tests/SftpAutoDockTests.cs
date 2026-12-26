using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using TalosDesk.Hosts;
using TalosDesk.Sessions;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 用本机的假 SSH+SFTP 服务端(tools/stub_sftp_server.py)验证两件事:
/// 1. 连上一台支持 SFTP 的机器,终端面板会自动挂出底部的文件面板;
/// 2. 连上一台不支持 SFTP 的网络设备,文件面板安静地收起 —— 不弹错、不留残骸。
///
/// 第 2 条尤其重要:交换机上开 SSH 是常态,但它们基本都不带 SFTP 子系统。
/// 如果这种情况弹一个红框,用户会以为 TalosDesk 坏了。
///
/// 没装 python 或 paramiko 时整组空转,和实机测试一个路子。
/// </summary>
[Collection("KnownHosts")]
public class SftpAutoDockTests
{
    private const string Password = "talos-stub";

    [ParamikoFact]
    public void ProbeFindsSupportedServer()
    {
        using var stub = StubSftp.Start();

        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
        };

        Assert.Equal(SftpSupport.Supported, SftpCapability.Probe(options));
    }

    [ParamikoFact]
    public void ProbeFindsServerWithoutSftp()
    {
        using var stub = StubSftp.Start(noSftp: true);

        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
        };

        // 关键:不能是 Failed —— Failed 表示连不上,Unsupported 才表示"这台设备不提供文件服务"。
        Assert.Equal(SftpSupport.Unsupported, SftpCapability.Probe(options));
    }

    [Fact]
    public void ProbeOnDeadPortReportsFailureNotUnsupported()
    {
        // 端口没人听:这是"连接失败",不是"设备不支持 SFTP"。
        // 两者混为一谈会让能力缓存把可达的机器也标成不可用。
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
        };

        Assert.Equal(SftpSupport.Failed, SftpCapability.Probe(options));
    }

    [ParamikoFact]
    public void UnsupportedHostIsRememberedSoWeDoNotProbeAgain()
    {
        using var stub = StubSftp.Start(noSftp: true);

        var prefs = AppPreferences.Instance;
        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
        };
        var endpoint = EndpointIdentity.Create(options.ToConnectOptions(), TestHostKey.Fingerprint);
        Assert.False(prefs.IsSftpUnsupported(endpoint));

        Assert.Equal(SftpSupport.Unsupported, SftpCapability.Probe(options));
        Assert.True(prefs.IsSftpUnsupported(endpoint));
        Assert.False(prefs.IsSftpUnsupported(endpoint with { User = "other" }));
        Assert.False(prefs.IsSftpUnsupported(endpoint with { HostKeyFingerprint = "SHA256:different" }));

        // 缓存生效之后,再探一次直接给结论,不再去连服务端。
        Assert.Equal(SftpSupport.Unsupported, SftpCapability.Probe(options));
        var cached = Assert.Single(prefs.SftpUnsupportedEndpoints, entry => entry.CacheKey == endpoint.CacheKey);
        Assert.Equal(endpoint.User, cached.User);
        Assert.Equal(endpoint.HostKeyFingerprint, cached.HostKeyFingerprint);
        Assert.NotEmpty(cached.ServerVersion);
        Assert.InRange(cached.ExpiresUtc, DateTime.UtcNow.AddDays(29), DateTime.UtcNow.AddDays(31));

        Assert.True(prefs.ClearSftpUnsupported(options.Host, options.Port));
        Assert.False(prefs.IsSftpUnsupported(endpoint));
    }

    [Fact]
    public async Task ProbeCancellationDoesNotCreateCacheEntry()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
        };
        var endpoint = EndpointIdentity.Create(options.ToConnectOptions(), TestHostKey.Fingerprint);
        using var cancellation = new CancellationTokenSource();
        var probe = SftpCapability.ProbeAsync(options, null, cancellation.Token);
        using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
        Assert.False(AppPreferences.Instance.IsSftpUnsupported(endpoint));
        listener.Stop();
    }

    [ParamikoFact]
    public void SftpClientCanListAndTransferFiles()
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("hello.txt", "talos-sftp-ok");
        stub.MakeDirectory("subdir");

        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
        };

        using var client = SftpClient.Open(options.ToConnectOptions(), null, CancellationToken.None,
            TransferTicketStore.CreateInMemory());

        var entries = client.ListDirectory("/");
        Assert.Contains(entries, e => e.Name == "hello.txt" && !e.IsDirectory);
        Assert.Contains(entries, e => e.Name == "subdir" && e.IsDirectory);

        // 往回下载,内容得一模一样 —— 这是文件面板上传下载功能的底座。
        var local = Path.Combine(Path.GetTempPath(), "talos-dl-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            client.Download("/hello.txt", local, null, CancellationToken.None);
            Assert.Equal("talos-sftp-ok", File.ReadAllText(local));
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
        }
    }

    [ParamikoFact]
    public void SftpClientCanUploadAndCreateDirectories()
    {
        using var stub = StubSftp.Start();

        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            KnownFingerprint = TestHostKey.Fingerprint,
        };

        using var client = SftpClient.Open(options.ToConnectOptions(), null, CancellationToken.None,
            TransferTicketStore.CreateInMemory());

        // 建远端目录 —— 拖一个本机目录上去时要用。
        client.CreateDirectory("/dragged");

        var local = Path.Combine(Path.GetTempPath(), "talos-ul-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(local, "talos-drag-upload");
            client.Upload(local, "/dragged/pushed.txt", null, CancellationToken.None);

            var back = Path.Combine(Path.GetTempPath(), "talos-back-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                client.Download("/dragged/pushed.txt", back, null, CancellationToken.None);
                Assert.Equal("talos-drag-upload", File.ReadAllText(back));
            }
            finally
            {
                if (File.Exists(back))
                    File.Delete(back);
            }
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
        }
    }
}

/// <summary>把 tools/stub_sftp_server.py 拉起来,并负责退出时收尸。</summary>
internal sealed class StubSftp : IDisposable
{
    private readonly Process _process;
    private readonly string _root;

    private StubSftp(Process process, int port, string root)
    {
        _process = process;
        Port = port;
        _root = root;
    }

    public int Port { get; }

    /// <summary>假服务端的密码,两边必须一致。</summary>
    public const string Password = "talos-stub";

    public static StubSftp Start(bool noSftp = false, bool extendedData = false, bool readdirFailure = false,
        bool renameFailure = false, bool noLstat = false, bool noPosixRename = false,
        bool noLink = false, int? readFailureAfter = null, bool maliciousNames = false,
        bool fakeSymlink = false, bool noHash = false, int? writeFailureAfter = null,
        bool hashUnsupported = false, string? realpathHome = null, bool hardlinkOnly = false,
        bool closeFailure = false, bool editMutation = false, bool trace = false,
        [CallerFilePath] string sourceFile = "")
    {
        ParamikoIntegration.EnsureAvailable();
        var script = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "tools", "stub_sftp_server.py"));
        if (!File.Exists(script))
            throw new InvalidOperationException($"找不到假 SFTP 服务端脚本: {script}");

        var root = Path.Combine(Path.GetTempPath(), "talos-sftp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hostKey = Path.Combine(root, "host-key.pem");
        File.WriteAllText(hostKey, TestHostKey.PrivateKeyPem);

        Process process;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "python",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add(script);
            startInfo.ArgumentList.Add("--port");
            startInfo.ArgumentList.Add("0");
            startInfo.ArgumentList.Add("--root");
            startInfo.ArgumentList.Add(root);
            startInfo.ArgumentList.Add("--ready");
            startInfo.ArgumentList.Add(Path.Combine(root, "port.txt"));
            startInfo.ArgumentList.Add("--password");
            startInfo.ArgumentList.Add(Password);
            startInfo.ArgumentList.Add("--host-key");
            startInfo.ArgumentList.Add(hostKey);
            if (noSftp)
                startInfo.ArgumentList.Add("--no-sftp");
            if (extendedData)
                startInfo.ArgumentList.Add("--extended-data");
            if (readdirFailure)
                startInfo.ArgumentList.Add("--readdir-failure");
            if (renameFailure)
                startInfo.ArgumentList.Add("--rename-failure");
            if (noLstat)
                startInfo.ArgumentList.Add("--no-lstat");
            if (noPosixRename)
                startInfo.ArgumentList.Add("--no-posix-rename");
            if (noLink)
                startInfo.ArgumentList.Add("--no-link");
            if (readFailureAfter is int failures)
            {
                startInfo.ArgumentList.Add("--read-failure-after");
                startInfo.ArgumentList.Add(failures.ToString());
            }
            if (maliciousNames)
                startInfo.ArgumentList.Add("--malicious-names");
            if (fakeSymlink)
                startInfo.ArgumentList.Add("--fake-symlink");
            if (noHash)
                startInfo.ArgumentList.Add("--no-hash");
            if (writeFailureAfter is int writeFailures)
            {
                startInfo.ArgumentList.Add("--write-failure-after");
                startInfo.ArgumentList.Add(writeFailures.ToString());
            }
            if (hashUnsupported)
                startInfo.ArgumentList.Add("--hash-unsupported");
            if (!string.IsNullOrEmpty(realpathHome))
            {
                startInfo.ArgumentList.Add("--realpath-home");
                startInfo.ArgumentList.Add(realpathHome);
            }
            if (hardlinkOnly)
                startInfo.ArgumentList.Add("--hardlink-only");
            if (closeFailure)
                startInfo.ArgumentList.Add("--close-failure");
            if (editMutation)
                startInfo.ArgumentList.Add("--edit-mutation");
            if (trace)
                startInfo.ArgumentList.Add("--trace");

            process = Process.Start(startInfo)!;
        }
        catch (Exception ex)
        {
            TempClean.Delete(root);
            throw new InvalidOperationException("无法启动本机 Python 假 SFTP 服务端", ex);
        }

        // 端口 0 让系统挑一个,服务端把实际端口写回来。
        var portFile = Path.Combine(root, "port.txt");
        for (var i = 0; i < 240; i++)
        {
            if (TryReadPort(portFile, out var port))
                return new StubSftp(process, port, root);
            if (process.HasExited)
            {
                var error = process.StandardError.ReadToEnd();
                throw new InvalidOperationException($"假 SFTP 服务端提前退出:{error.Trim()}");
            }

            Thread.Sleep(100);
        }

        try { process.Kill(true); } catch (Exception) { }
        throw new InvalidOperationException("假 SFTP 服务端 24 秒内没有就绪");
    }

    /// <summary>
    /// 读 python 写回来的端口。服务端刚写完这个文件时句柄还没松,
    /// File.ReadAllText 会撞 IOException("being used by another process");
    /// 并行/满载时几乎必现,所以只当「还没就绪」继续轮询,不能让轮询本身抛成测试失败。
    /// </summary>
    private static bool TryReadPort(string portFile, out int port)
    {
        port = 0;
        // 与 StubSsh 同一套做法:共享读 + 失败重试。stub 进程正在写 port.txt 时
        // 独占读会撞 IOException(FileShare.None),不能把这种时序竞态当测试失败。
        try
        {
            if (!File.Exists(portFile))
                return false;
            using var fs = new FileStream(portFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var rd = new StreamReader(fs);
            return int.TryParse(rd.ReadToEnd().Trim(), out port) && port > 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void WriteFile(string name, string content)
    {
        File.WriteAllText(Path.Combine(_root, name), content);
    }

    /// <summary>根目录里某个名字对应的本机路径 —— 二进制内容直接落盘用。</summary>
    public string RootPath(string name) => Path.Combine(_root, name);

    public void MakeDirectory(string name)
    {
        Directory.CreateDirectory(Path.Combine(_root, name));
    }

    public void Dispose()
    {
        try { _process.Kill(true); } catch (Exception) { }
        try { _process.WaitForExit(3000); } catch (Exception) { }
        _process.Dispose();

        // 进程刚死时 python 还攥着 port.txt,一次性删会抛 IOException 漏目录。
        TempClean.Delete(_root);
    }
}
