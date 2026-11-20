using System.IO;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;
using Xunit.Abstractions;

namespace TalosDesk.Tests;

/// <summary>
/// 复现应用里文件面板走的那条完整路径,抓真机上的异常堆栈。
///
/// 【为什么单独写一个】
/// 应用里的路径是:SshOptions.FromDevice/FromQuick → ToConnectOptions → SftpClient.Open。
/// 前两步会读 known_hosts、代理档这些全局状态,
/// 单元测试里那条「裸 options」的路径覆盖不到 —— 真机上出问题的正是这一段。
///
/// 密码从环境变量读,没设就整组空转。
/// </summary>
public class RealHostAppPathTests
{
    private readonly ITestOutputHelper _out;

    public RealHostAppPathTests(ITestOutputHelper output) => _out = output;

    private static string? Password => Environment.GetEnvironmentVariable("TALOS_SFTP_PASSWORD");

    [Fact]
    public void AppPathOpensSftpAgainstRealHost()
    {
        var password = Password;
        if (string.IsNullOrEmpty(password))
            return;

        // 跟应用里「快捷连接条」建出来的那份一模一样。
        var options = SshOptions.FromQuick("203.0.113.27", 22, "root", password);

        // 这一步会碰 known_hosts / 代理档 —— 应用里也是在这条路上出的事。
        var connect = options.ToConnectOptions();
        _out.WriteLine($"host={connect.Host} port={connect.Port} user={connect.User} " +
                       $"verify={connect.VerifyHostKey} fp={connect.KnownFingerprint ?? "(空)"}");

        try
        {
            using var client = SftpClient.Open(connect, line => _out.WriteLine("[sftp] " + line));
            _out.WriteLine("HOME = " + client.Home);
            var entries = client.ListDirectory(client.Home);
            _out.WriteLine($"条目 {entries.Count} 个");
            foreach (var e in entries.Take(10))
                _out.WriteLine($"  {(e.IsDirectory ? "[D]" : "[F]")} {e.Name} {e.SizeText}");
        }
        catch (Exception ex)
        {
            // 完整堆栈 —— 这正是应用里那个「另一个线程拥有」异常的出处。
            _out.WriteLine("!!! " + ex);
            throw;
        }
    }
}
