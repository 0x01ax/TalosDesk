using System.IO;
using TalosDesk.Ssh;
using Xunit;
using Xunit.Abstractions;

namespace TalosDesk.Tests;

/// <summary>临时:验「下载一个本来就存在的远端文件」这条路径。</summary>
public class RealHostDownloadExistingTests
{
    private readonly ITestOutputHelper _out;
    public RealHostDownloadExistingTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void DownloadExistingRemoteFile()
    {
        var password = Environment.GetEnvironmentVariable("TALOS_SFTP_PASSWORD");
        if (string.IsNullOrEmpty(password))
            return;

        using var client = SftpClient.Open(new SshConnectOptions
        {
            Host = "203.0.113.27",
            Port = 22,
            User = "root",
            Password = password,
            VerifyHostKey = false,
        }, line => _out.WriteLine("[sftp] " + line));

        var home = client.Home;
        _out.WriteLine("HOME = " + home);

        var entries = client.ListDirectory(home);
        var target = entries.First(e => !e.IsDirectory && e.Name == ".bashrc");
        _out.WriteLine($"目标 = {target.FullPath} 大小={target.Size}");

        var local = Path.Combine(Path.GetTempPath(), "dl-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            client.Download(target.FullPath, local, done => _out.WriteLine("进度 " + done), CancellationToken.None);
            var text = File.ReadAllText(local);
            _out.WriteLine("下载完成,本机大小 = " + new FileInfo(local).Length);
            _out.WriteLine("内容前 80 字 = " + text.Substring(0, Math.Min(80, text.Length)));
        }
        catch (Exception ex)
        {
            _out.WriteLine("!!! " + ex);
            throw;
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
        }
    }
}
