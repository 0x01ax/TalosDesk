using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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
/// 默认跳过;TALOS_REAL_HOST=1 时必须提供完整的主机、账号和 SHA256 指纹,
/// 缺配置直接失败,避免真机门禁静默空转。
/// </summary>
[Collection("KnownHosts")]
public class RealHostSftpTests
{
    private static SshOptions Options() => RealHostIntegration.CreateSshOptions();

    [RealHostFact]
    public void RealHostSupportsSftp()
    {
        var options = Options();
        var support = SftpCapability.Probe(options);

        // 关键:不能是 Failed。Failed 表示连不上(网络/认证问题),
        // Unsupported 才表示"这台设备不提供文件服务"。两者混为一谈
        // 会让能力缓存把可达的机器也标成不可用。
        Assert.NotEqual(SftpSupport.Failed, support);
    }

    [RealHostFact]
    public void RealHostCanListTransferAndUpload()
    {
        var options = Options();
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

                // 同一路径再次上传必须原子替换,不能先删目标再 rename。
                File.WriteAllText(local, "talos-real-sftp-overwritten");
                client.Upload(local, remote, null, CancellationToken.None);
                client.Download(remote, back, null, CancellationToken.None);
                Assert.Equal("talos-real-sftp-overwritten", File.ReadAllText(back));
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

    [RealHostFact]
    public void LargeUploadCancellationAndReconnectResume()
    {
        var options = Options();
        var connect = options.ToConnectOptions();
        var tickets = TransferTicketStore.CreateInMemory();
        var name = $"talos-resume-{Guid.NewGuid():N}.bin";
        var local = Path.Combine(Path.GetTempPath(), name);
        var back = Path.Combine(Path.GetTempPath(), "back-" + name);
        var payload = new byte[4 * 1024 * 1024];
        Random.Shared.NextBytes(payload);
        File.WriteAllBytes(local, payload);

        string? remote = null;
        string? partial = null;
        var cleanupNeeded = false;
        try
        {
            using (var client = SftpClient.Open(connect, null, CancellationToken.None, tickets))
            {
                cleanupNeeded = true;
                remote = (client.Home.EndsWith('/') ? client.Home : client.Home + "/") + name;
                using var cancellation = new CancellationTokenSource();
                Assert.Throws<OperationCanceledException>(() =>
                    client.Upload(local, remote, _ => cancellation.Cancel(), cancellation.Token));
            }

            // 取消会 abort 当前 transport,旧 client 必须丢弃;checkpoint 则保留供强校验续传。
            var ticket = Assert.Single(tickets.Tickets);
            Assert.Equal(TransferTicket.Upload, ticket.Direction);
            Assert.InRange(ticket.Offset, 1, payload.Length - 1);
            partial = ticket.PartialPath;

            using (var client = SftpClient.Open(connect, null, CancellationToken.None, tickets))
            {
                client.Upload(local, remote, null, CancellationToken.None, resume: true);
                Assert.Empty(tickets.Tickets);
                client.Download(remote, back, null, CancellationToken.None);
                Assert.Equal(SHA256.HashData(payload), SHA256.HashData(File.ReadAllBytes(back)));
            }
        }
        finally
        {
            if (cleanupNeeded)
            {
                using var cleanup = SftpClient.Open(connect);
                if (remote is not null && cleanup.Stat(remote) is not null)
                    cleanup.DeleteFile(remote);
                if (partial is not null && cleanup.Stat(partial) is not null)
                    cleanup.DeleteFile(partial);
            }

            if (File.Exists(local))
                File.Delete(local);
            if (File.Exists(back))
                File.Delete(back);
        }
    }

    [RealHostFact]
    public void EncryptedPrivateKeyUsesSeparatePassphraseWithoutPasswordFallback()
    {
        var options = Options();
        if (string.IsNullOrEmpty(options.KeyPath))
            throw new InvalidOperationException("真机加密私钥测试要求 TALOS_SFTP_KEY_PATH");
        if (string.IsNullOrEmpty(options.KeyPassphrase))
            throw new InvalidOperationException("真机加密私钥测试要求 TALOS_SFTP_KEY_PASSPHRASE");

        // 账户密码故意错误:能连上只可能走了私钥;私钥解析/口令失败也不能回退到它。
        var connect = (options with { Password = "intentionally-wrong-account-password" }).ToConnectOptions();
        using var client = SftpClient.Open(connect);
        Assert.False(string.IsNullOrEmpty(client.Home));
    }
}
