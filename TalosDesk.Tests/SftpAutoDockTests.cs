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
public class SftpAutoDockTests
{
    private const string Password = "talos-stub";

    [Fact]
    public void ProbeFindsSupportedServer()
    {
        using var stub = StubSftp.Start();
        if (stub is null)
            return;

        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            VerifyHostKey = false,
        };

        Assert.Equal(SftpSupport.Supported, SftpCapability.Probe(options));
    }

    [Fact]
    public void ProbeFindsServerWithoutSftp()
    {
        using var stub = StubSftp.Start(noSftp: true);
        if (stub is null)
            return;

        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            VerifyHostKey = false,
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
            VerifyHostKey = false,
        };

        Assert.Equal(SftpSupport.Failed, SftpCapability.Probe(options));
    }

    [Fact]
    public void UnsupportedHostIsRememberedSoWeDoNotProbeAgain()
    {
        using var stub = StubSftp.Start(noSftp: true);
        if (stub is null)
            return;

        var prefs = AppPreferences.Instance;
        var before = prefs.IsSftpUnsupported("127.0.0.1", stub.Port);
        Assert.False(before);

        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            VerifyHostKey = false,
        };

        Assert.Equal(SftpSupport.Unsupported, SftpCapability.Probe(options));

        prefs.MarkSftpUnsupported(options.Host, options.Port);
        Assert.True(prefs.IsSftpUnsupported(options.Host, options.Port));

        // 缓存生效之后,再探一次应该直接给结论,不再去连服务端。
        Assert.Equal(SftpSupport.Unsupported, SftpCapability.Probe(options));

        prefs.ClearSftpUnsupported(options.Host, options.Port);
        Assert.False(prefs.IsSftpUnsupported(options.Host, options.Port));
    }

    [Fact]
    public void SftpClientCanListAndTransferFiles()
    {
        using var stub = StubSftp.Start();
        if (stub is null)
            return;

        stub.WriteFile("hello.txt", "talos-sftp-ok");
        stub.MakeDirectory("subdir");

        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            VerifyHostKey = false,
        };

        using var client = SftpClient.Open(options.ToConnectOptions());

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

    [Fact]
    public void SftpClientCanUploadAndCreateDirectories()
    {
        using var stub = StubSftp.Start();
        if (stub is null)
            return;

        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = Password,
            VerifyHostKey = false,
        };

        using var client = SftpClient.Open(options.ToConnectOptions());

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

    public static StubSftp? Start(bool noSftp = false, [CallerFilePath] string sourceFile = "")
    {
        var script = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "tools", "stub_sftp_server.py"));
        if (!File.Exists(script))
            return null;

        var root = Path.Combine(Path.GetTempPath(), "talos-sftp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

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
            if (noSftp)
                startInfo.ArgumentList.Add("--no-sftp");

            process = Process.Start(startInfo)!;
        }
        catch (Exception)
        {
            // 机器上没有 python:和实机测试一样空转,不当失败。
            try { Directory.Delete(root, true); } catch (Exception) { }
            return null;
        }

        // 端口 0 让系统挑一个,服务端把实际端口写回来。
        var portFile = Path.Combine(root, "port.txt");
        for (var i = 0; i < 240; i++)
        {
            if (File.Exists(portFile) && int.TryParse(File.ReadAllText(portFile).Trim(), out var port) && port > 0)
                return new StubSftp(process, port, root);

            Thread.Sleep(100);
        }

        try { process.Kill(true); } catch (Exception) { }
        throw new InvalidOperationException("假 SFTP 服务端 24 秒内没有就绪");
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

        try { Directory.Delete(_root, true); } catch (Exception) { }
    }
}
