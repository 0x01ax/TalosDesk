using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 主机清单导入:每个客户端只收「地址明确、协议明确」的会话。
///
/// 这些用例守的是「别往清单里丢垃圾」:通配块、跳板别名、对不上的会话类型
/// 都不许变成主机 —— 脏数据导入容易、清理很难。
/// </summary>
public class HostImportTests
{
    // ---- OpenSSH ----

    [Fact]
    public void OpenSshBlockBecomesOneHost()
    {
        const string config = """
            Host db1
                HostName 10.0.0.11
                User root
                Port 2222

            Host web1
                HostName 10.0.0.12
            """;

        var hosts = HostImport.FromOpenSsh(config, "~/.ssh/config");

        Assert.Equal(2, hosts.Count);
        Assert.Equal("db1", hosts[0].Device.Name);
        Assert.Equal("10.0.0.11", hosts[0].Device.Host);
        Assert.Equal(2222, hosts[0].Device.Port);
        Assert.Equal("root", hosts[0].Device.User);
        Assert.Equal(22, hosts[1].Device.Port);
    }

    [Fact]
    public void OpenSshWildcardBlocksAreSkipped()
    {
        const string config = """
            Host *
                ServerAliveInterval 30

            Host 10.0.0.*
                User root

            Host 192.168.1.10
            """;

        var hosts = HostImport.FromOpenSsh(config, "~/.ssh/config");

        Assert.Single(hosts);
        Assert.Equal("192.168.1.10", hosts[0].Device.Host);
    }

    [Fact]
    public void OpenSshAliasWithoutHostNameMustLookLikeAnAddress()
    {
        // 「Host jump」这种是跳板别名,不是主机 —— 收进来只会多一台连不上的机器。
        const string config = "Host jump";

        Assert.Empty(HostImport.FromOpenSsh(config, "~/.ssh/config"));
    }

    [Fact]
    public void OpenSshEqualsSyntaxIsUnderstood()
    {
        const string config = "Host h1\n  HostName=10.0.0.5\n  Port=2022\n";

        var hosts = HostImport.FromOpenSsh(config, "~/.ssh/config");

        Assert.Single(hosts);
        Assert.Equal(2022, hosts[0].Device.Port);
    }

    // ---- PuTTY ----

    [Fact]
    public void PuTTYProtocolsMapToOurHostProtocols()
    {
        var sessions = new[]
        {
            new HostImport.PuTTYSession("core-sw", "10.0.0.2", "admin", "22", "ssh", "", ""),
            new HostImport.PuTTYSession("console", "10.0.0.3", "", "-1", "telnet", "", ""),
            new HostImport.PuTTYSession("raw-console", "10.0.0.4", "", "-1", "raw", "", ""),
            new HostImport.PuTTYSession("console-line", "", "", "", "serial", "COM5", "115200"),
            new HostImport.PuTTYSession("rlogin", "10.0.0.5", "", "-1", "rlogin", "", ""),
        };

        var hosts = HostImport.FromPuTTY(sessions, "HKCU");

        Assert.Equal(4, hosts.Count);
        Assert.Equal(HostProtocol.Ssh, hosts[0].Device.Protocol);
        Assert.Equal(22, hosts[0].Device.Port);
        Assert.Equal(HostProtocol.Telnet, hosts[1].Device.Protocol);
        Assert.Equal(23, hosts[1].Device.Port);
        Assert.Equal(HostProtocol.Telnet, hosts[2].Device.Protocol);
        Assert.Equal(HostProtocol.Serial, hosts[3].Device.Protocol);
        Assert.Equal("COM5", hosts[3].Device.Host);
        Assert.Equal(115200, hosts[3].Device.BaudRate);
    }

    // ---- MobaXterm ----

    [Fact]
    public void MobaXtermBookmarksAndFoldersAreUnderstood()
    {
        const string ini = """
            [Bookmarks]
            SubRep=机房 A
            web01=#109#0%10.0.0.21%22%root%%-1%-1%%%%%0%0%0%%
            sw01=#98#0%10.0.0.22%23%%-1%-1%%%%%0%0%0%%
            rdp01=#91#0%10.0.0.23%3389%administrator%%%%-1%-1%%%0%0%0%%
            [Settings]
            web02=#109#0%10.0.0.24%22%root%%
            """;

        var hosts = HostImport.FromMobaXterm(ini, "MobaXterm.ini");

        Assert.Equal(2, hosts.Count);
        Assert.Equal("10.0.0.21", hosts[0].Device.Host);
        Assert.Equal("root", hosts[0].Device.User);
        Assert.Equal("机房 A", hosts[0].Device.Group);
        Assert.Equal(HostProtocol.Telnet, hosts[1].Device.Protocol);
    }

    // ---- Xshell ----

    [Fact]
    public void XshellSessionBecomesHost()
    {
        const string xsh = """
            [CONNECTION]
            Protocol=SSH
            Host=10.0.0.31
            Port=22
            UserName=root
            """;

        var hosts = HostImport.FromXshell(xsh, @"C:\Sessions\db.xsh");

        Assert.Single(hosts);
        Assert.Equal("10.0.0.31", hosts[0].Device.Host);
        Assert.Equal("db", hosts[0].Device.Name);
    }

    // ---- 粘贴 ----

    [Theory]
    [InlineData("ssh -p 2222 root@10.0.0.41", HostProtocol.Ssh, "10.0.0.41", 2222, "root")]
    [InlineData("ssh root@10.0.0.42", HostProtocol.Ssh, "10.0.0.42", 22, "root")]
    [InlineData("ssh://root@10.0.0.43:2022", HostProtocol.Ssh, "10.0.0.43", 2022, "root")]
    [InlineData("telnet 10.0.0.44", HostProtocol.Telnet, "10.0.0.44", 23, "")]
    [InlineData("10.0.0.45:23", HostProtocol.Telnet, "10.0.0.45", 23, "")]
    [InlineData("admin@10.0.0.46", HostProtocol.Ssh, "10.0.0.46", 22, "admin")]
    public void PastedLinesAreParsed(string line, HostProtocol protocol, string host, int port, string user)
    {
        var hosts = HostImport.FromLines(line);

        Assert.Single(hosts);
        Assert.Equal(protocol, hosts[0].Device.Protocol);
        Assert.Equal(host, hosts[0].Device.Host);
        Assert.Equal(port, hosts[0].Device.Port);
        Assert.Equal(user, hosts[0].Device.User);
    }

    [Fact]
    public void PastedNoiseIsDropped()
    {
        Assert.Empty(HostImport.FromLines("这是一行说明文字\n#注释\n"));
    }

    // ---- 去重与粗分 ----

    [Fact]
    public void DuplicateHostsCollapse()
    {
        var hosts = HostImport.Distinct(HostImport.FromLines("ssh root@10.0.0.9\nssh root@10.0.0.9\nssh admin@10.0.0.9"));

        Assert.Equal(2, hosts.Count);
    }

    [Fact]
    public void TelnetImportsLandInNetworkGroup()
    {
        var host = HostImport.FromLines("telnet 10.0.0.7")[0].Device;

        Assert.Equal("网络设备", host.Group);
        Assert.True(host.GroupAuto);
    }

    [Fact]
    public void SshImportsStayUngroupedUntilConnected()
    {
        // SSH 分不出服务器还是交换机:导入时就归组等于瞎猜,留给识别器。
        var host = HostImport.FromLines("ssh root@10.0.0.8")[0].Device;

        Assert.Equal("", host.Group);
        Assert.Equal(DeviceKind.Unknown, host.Kind);
    }
}
