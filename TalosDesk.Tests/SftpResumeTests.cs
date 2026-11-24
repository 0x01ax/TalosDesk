using System.IO;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// SFTP 续传与 STAT:对着假服务端(tools/stub_sftp_server.py)验协议行为。
///
/// 续传的约定:
///   · 下载从本机已有文件的末尾接着拉,已经齐了就直接收尾;
///   · 上传从远端已有文件的末尾接着写,已经齐了就直接收尾;
///   · 对面比手里这份还长(旧文件/脏数据)时不硬接,从头重来。
/// 没装 python 或 paramiko 时整组空转,和 SftpAutoDockTests 一个路子。
/// </summary>
public class SftpResumeTests
{
    private static SshOptions Options(StubSftp stub) => new()
    {
        Host = "127.0.0.1",
        Port = stub.Port,
        User = "root",
        Password = StubSftp.Password,
        VerifyHostKey = false,
    };

    /// <summary>跨块边界的确定性内容:70000 字节 > 两个 32KB 块。</summary>
    private static byte[] Payload() => Enumerable.Range(0, 70000).Select(i => (byte)(i % 251)).ToArray();

    private static string TempFile() =>
        Path.Combine(Path.GetTempPath(), "talos-resume-" + Guid.NewGuid().ToString("N") + ".bin");

    [Fact]
    public void StatReportsSizeAndMissingPathReturnsNull()
    {
        using var stub = StubSftp.Start();
        if (stub is null)
            return;

        stub.WriteFile("sized.bin", "0123456789");
        stub.MakeDirectory("adir");

        using var client = SftpClient.Open(Options(stub).ToConnectOptions());

        var file = client.Stat("/sized.bin");
        Assert.NotNull(file);
        Assert.Equal(10, file!.Size);
        Assert.False(file.IsDirectory);

        var dir = client.Stat("/adir");
        Assert.NotNull(dir);
        Assert.True(dir!.IsDirectory);

        Assert.Null(client.Stat("/not-there.bin"));
    }

    [Fact]
    public void DownloadResumeFetchesOnlyTheMissingTail()
    {
        using var stub = StubSftp.Start();
        if (stub is null)
            return;

        var full = Payload();
        WriteRemoteBytes(stub, "big.bin", full);

        var local = TempFile();
        try
        {
            // 本机已经有前 30000 字节 —— 续传只该拉剩下的 40000。
            File.WriteAllBytes(local, full[..30000]);

            using var client = SftpClient.Open(Options(stub).ToConnectOptions());
            long firstReport = -1;
            client.Download("/big.bin", local, done => { if (firstReport < 0) firstReport = done; },
                CancellationToken.None, resume: true);

            Assert.Equal(full, File.ReadAllBytes(local));
            Assert.True(firstReport > 30000, $"续传不该从头报进度,首次报告 {firstReport}");
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
        }
    }

    [Fact]
    public void DownloadResumeOnCompleteFileIsNoop()
    {
        using var stub = StubSftp.Start();
        if (stub is null)
            return;

        var full = Payload();
        WriteRemoteBytes(stub, "done.bin", full);

        var local = TempFile();
        try
        {
            File.WriteAllBytes(local, full);

            using var client = SftpClient.Open(Options(stub).ToConnectOptions());
            var reports = new List<long>();
            client.Download("/done.bin", local, reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(full, File.ReadAllBytes(local));
            Assert.Equal(new[] { (long)full.Length }, reports);   // 只收尾报一次,不再拉数据
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
        }
    }

    [Fact]
    public void DownloadResumeRestartsWhenLocalIsLongerThanRemote()
    {
        using var stub = StubSftp.Start();
        if (stub is null)
            return;

        var full = Payload();
        WriteRemoteBytes(stub, "short.bin", full[..1000]);

        var local = TempFile();
        try
        {
            // 本机这份比对面的长 —— 说明不是同一次传输的断点,从头重下。
            File.WriteAllBytes(local, full[..5000]);

            using var client = SftpClient.Open(Options(stub).ToConnectOptions());
            client.Download("/short.bin", local, null, CancellationToken.None, resume: true);

            Assert.Equal(full[..1000], File.ReadAllBytes(local));
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
        }
    }

    [Fact]
    public void UploadResumeWritesOnlyTheMissingTail()
    {
        using var stub = StubSftp.Start();
        if (stub is null)
            return;

        var full = Payload();
        WriteRemoteBytes(stub, "half.bin", full[..30000]);

        var local = TempFile();
        var back = TempFile();
        try
        {
            File.WriteAllBytes(local, full);

            using var client = SftpClient.Open(Options(stub).ToConnectOptions());
            long firstReport = -1;
            client.Upload(local, "/half.bin", done => { if (firstReport < 0) firstReport = done; },
                CancellationToken.None, resume: true);

            client.Download("/half.bin", back, null, CancellationToken.None);
            Assert.Equal(full, File.ReadAllBytes(back));
            Assert.True(firstReport > 30000, $"续传不该从头报进度,首次报告 {firstReport}");
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
            if (File.Exists(back))
                File.Delete(back);
        }
    }

    [Fact]
    public void UploadResumeOnCompleteRemoteIsNoop()
    {
        using var stub = StubSftp.Start();
        if (stub is null)
            return;

        var full = Payload();
        WriteRemoteBytes(stub, "whole.bin", full);

        var local = TempFile();
        var back = TempFile();
        try
        {
            File.WriteAllBytes(local, full);

            using var client = SftpClient.Open(Options(stub).ToConnectOptions());
            var reports = new List<long>();
            client.Upload(local, "/whole.bin", reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(new[] { (long)full.Length }, reports);
            client.Download("/whole.bin", back, null, CancellationToken.None);
            Assert.Equal(full, File.ReadAllBytes(back));
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
            if (File.Exists(back))
                File.Delete(back);
        }
    }

    [Fact]
    public void UploadResumeRestartsWhenRemoteIsLongerThanLocal()
    {
        using var stub = StubSftp.Start();
        if (stub is null)
            return;

        var full = Payload();
        WriteRemoteBytes(stub, "stale.bin", full);

        var local = TempFile();
        var back = TempFile();
        try
        {
            // 远端那份比本机长 —— 是旧文件,不能接着写,截掉重传。
            File.WriteAllBytes(local, full[..1000]);

            using var client = SftpClient.Open(Options(stub).ToConnectOptions());
            client.Upload(local, "/stale.bin", null, CancellationToken.None, resume: true);

            client.Download("/stale.bin", back, null, CancellationToken.None);
            Assert.Equal(full[..1000], File.ReadAllBytes(back));
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
            if (File.Exists(back))
                File.Delete(back);
        }
    }

    /// <summary>
    /// 往假服务端的根目录写字节。StubSftp.WriteFile 只收字符串,
    /// 二进制内容得绕一下 —— 这里借它暴露的根目录路径直接落盘。
    /// </summary>
    private static void WriteRemoteBytes(StubSftp stub, string name, byte[] bytes)
        => File.WriteAllBytes(stub.RootPath(name), bytes);
}