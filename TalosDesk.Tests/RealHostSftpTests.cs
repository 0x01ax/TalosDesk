using System.IO;
using System.Runtime.CompilerServices;
using TalosDesk.Hosts;
using TalosDesk.Sessions;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 对着真机验 SFTP 文件面板的底座:探得到、列得出、传得回。
///
/// 【为什么要有这一组】
/// 假服务端(stub_sftp_server.py)是 paramiko 实现的,行为跟真机有差别。
/// 真机上最容易翻车的两件事:
///   · 设备给不给 SFTP 子系统(有些交换机只给 shell)
///   · REALPATH "." 返回的起始目录是什么(有些设备返回 "/",有些返回用户家目录)
/// 这两点假服务端给不出真相,只能上真机验。
///
/// 口令从环境变量 TALOS_SFTP_PASSWORD 读 —— 不写进代码,也不进仓库。
/// 没设这个变量就整组空转,和实机测试一个路子。
/// </summary>
public class RealHostSftpTests
{
    private static string? Password =>
        Environment.GetEnvironmentVariable("TALOS_SFTP_PASSWORD");

    private static string Host => Environment.GetEnvironmentVariable("TALOS_SFTP_HOST") ?? "203.0.113.27";

    private static int Port =>
        int.TryParse(Environment.GetEnvironmentVariable("TALOS_SFTP_PORT"), out var p) ? p : 22;

    private static SshOptions? Options()
    {
        var password = Password;
        if (string.IsNullOrEmpty(password))
            return null;

        return new SshOptions
        {
            Host = Host,
            Port = Port,
            User = Environment.GetEnvironmentVariable("TALOS_SFTP_USER") ?? "root",
            Password = password,
            VerifyHostKey = false,
        };
    }

    [Fact]
    public void RealHostSupportsSftp()
    {
        var options = Options();
        if (options is null)
            return;

        var support = SftpCapability.Probe(options);

        // 关键:不能是 Failed。Failed 表示连不上(网络/认证问题),
        // Unsupported 才表示"这台设备不提供文件服务"。两者混为一谈
        // 会让能力缓存把可达的机器也标成不可用。
        Assert.NotEqual(SftpSupport.Failed, support);
    }

    [Fact]
    public void RealHostCanListTransferAndUpload()
    {
        var options = Options();
        if (options is null)
            return;

        using var client = SftpClient.Open(options.ToConnectOptions());

        // 起始目录:REALPATH "." 拿到的。设备不同结果不同,但不能是空的。
        Assert.False(string.IsNullOrEmpty(client.Home));

        var entries = client.ListDirectory(client.Home);
        Assert.NotNull(entries);

        // 往返一次:写一个临时文件,读回来,内容得一样。
        // 这是拖拽上传/下载走的同一条路。
        var name = $"talos-probe-{Guid.NewGuid():N}.txt";
        var remote = (client.Home.EndsWith('/') ? client.Home : client.Home + "/") + name;
        var local = Path.Combine(Path.GetTempPath(), name);

        try
        {
            File.WriteAllText(local, "talos-real-sftp-ok");
            client.Upload(local, remote, null, CancellationToken.None);

            var back = Path.Combine(Path.GetTempPath(), "back-" + name);
            try
            {
                client.Download(remote, back, null, CancellationToken.None);
                Assert.Equal("talos-real-sftp-ok", File.ReadAllText(back));
            }
            finally
            {
                if (File.Exists(back))
                    File.Delete(back);
            }

            // 探完把痕迹擦掉,别在人家设备上留垃圾。
            try { client.DeleteFile(remote); } catch (Exception) { }
        }
        finally
        {
            if (File.Exists(local))
                File.Delete(local);
        }
    }
}
