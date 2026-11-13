using System.Diagnostics;
using System.IO;
using TalosDesk.Ssh;
using Xunit;
using Xunit.Abstractions;

namespace TalosDesk.Tests;

/// <summary>
/// 复现「界面上下载失败」的完整时序。
///
/// 【★ 为什么必须先列目录再下载】
/// 单元测试里单独下载是通的(见 RealHostDownloadExistingTests),
/// 但界面上是「先列目录 → 再下载」。
/// 列目录会和服务端交换一批包,下载紧跟着发生 ——
/// 如果前面的包有残留或者序号对不上,下载这一步就会卡住。
/// 所以这里照着界面上的顺序来:列 → 下载 → 再列一次。
/// </summary>
public class RealHostDownloadSequenceTests
{
    private readonly ITestOutputHelper _out;

    public RealHostDownloadSequenceTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task ListThenDownloadThenListAgain()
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

        // ---- 1. 列目录(界面上的第一步) ----
        var entries = client.ListDirectory(client.Home);
        _out.WriteLine($"① 列目录 = {entries.Count} 项");

        // ---- 2. 下载(界面上的第二步) ----
        var target = entries.First(e => !e.IsDirectory && e.Name == ".bashrc");
        var local = Path.Combine(Path.GetTempPath(), "dl-" + Guid.NewGuid().ToString("N") + ".txt");

        try
        {
            var sw = Stopwatch.StartNew();
            var done = 0L;

            // 用一个带超时的 Task 跑下载 —— 界面上的症状是「卡住不动」,
            // 而卡住和失败在日志里长得一样。这里必须能区分。
            var download = Task.Run(() => client.Download(target.FullPath, local,
                bytes => { done = bytes; }, CancellationToken.None));

            // 用一个带超时的 Task 跑下载 —— 界面上的症状是「卡住不动」,
            // 而卡住和失败在日志里长得一样。这里必须能区分。
            var finished = await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(30)));
            if (finished != download)
            {
                _out.WriteLine("!!! 下载卡住了(30 秒没回来),已传 " + done + " 字节");
                throw new TimeoutException("下载超时");
            }

            await download;
            sw.Stop();
            _out.WriteLine($"② 下载完成 用时 {sw.ElapsedMilliseconds}ms 大小 {new FileInfo(local).Length}");
            Assert.True(new FileInfo(local).Length > 0, "下载出来的文件不该是空的");
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
        }

        // ---- 3. 再列一次:下载之后连接还好不好用 ----
        var again = client.ListDirectory(client.Home);
        _out.WriteLine($"③ 下载后再列 = {again.Count} 项");
        Assert.NotEmpty(again);
    }
}
