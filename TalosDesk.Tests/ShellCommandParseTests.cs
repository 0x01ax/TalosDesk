using TalosDesk.Hosts;
using TalosDesk.Net;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// shell 内置连接命令的解析:一个 CLI 操作所有协议。
///
/// 【★ 钉的是「和 shell 命令同一套地址写法」】
/// ssh/rdp/vnc 的地址写法复用 QuickConnectParser,这里验证折旗标、
/// 串口波特率、以及各协议的缺省端口/前置校验真的接上了 ——
/// 解析纯函数,不碰管道也不碰 UI。
/// </summary>
public class ShellCommandParseTests
{
    [Theory]
    [InlineData("ssh root@10.0.0.1", "root", "10.0.0.1", 22)]
    [InlineData("ssh 10.0.0.1:2222", "", "10.0.0.1", 2222)]
    [InlineData("ssh -p 2222 -l admin host", "admin", "host", 2222)]
    [InlineData("ssh -p2222 -ladmin host", "admin", "host", 2222)]
    [InlineData("ssh -l admin root@host:2200", "root", "host", 2200)] // 地址里的用户优先
    [InlineData("ssh -p 2222 host:2200", "", "host", 2200)] // 地址里的端口优先
    public void SshForms(string line, string user, string host, int port)
    {
        var device = ShellBridge.ParseCommand(line, out var error);
        Assert.NotNull(device);
        Assert.Equal("", error);
        Assert.Equal(HostProtocol.Ssh, device!.Protocol);
        Assert.Equal(user, device.User);
        Assert.Equal(host, device.Host);
        Assert.Equal(port, device.Port);
    }

    [Fact]
    public void RdpUsesDefaultPortAndBareIpDefersUserToPrompt()
    {
        var ok = ShellBridge.ParseCommand("rdp administrator@10.0.0.1", out _);
        Assert.NotNull(ok);
        Assert.Equal(HostProtocol.Rdp, ok!.Protocol);
        Assert.Equal(3389, ok.Port);

        // 裸 IP 不带用户名:shell 放行,用户名/密码由连接前弹窗补;
        // 其他命令(ssh/vnc)仍在解析阶段拦(见 QuickConnectParserTests)。
        var bare = ShellBridge.ParseCommand("rdp 10.0.0.1", out var error);
        Assert.NotNull(bare);
        Assert.Equal("", error);
        Assert.Equal("10.0.0.1", bare!.Host);
        Assert.Equal("", bare.User);
    }

    [Fact]
    public void VncAndTelnetDefaults()
    {
        var vnc = ShellBridge.ParseCommand("vnc 10.0.0.1", out _);
        Assert.NotNull(vnc);
        Assert.Equal(HostProtocol.Vnc, vnc!.Protocol);
        Assert.Equal(5900, vnc.Port);

        var telnet = ShellBridge.ParseCommand("telnet 10.0.0.1 2323", out _);
        Assert.NotNull(telnet);
        Assert.Equal(HostProtocol.Telnet, telnet!.Protocol);
        Assert.Equal(2323, telnet.Port);
    }

    [Theory]
    [InlineData("com COM3", 9600)]
    [InlineData("com COM3 115200", 115200)]
    [InlineData("serial com12 9600", 9600)]
    public void SerialForms(string line, int baud)
    {
        var device = ShellBridge.ParseCommand(line, out var error);
        Assert.NotNull(device);
        Assert.Equal("", error);
        Assert.Equal(HostProtocol.Serial, device!.Protocol);
        Assert.Equal(baud, device.BaudRate);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp host")]
    [InlineData("ssh -p 0 host")]
    [InlineData("ssh -p abc host")]
    [InlineData("ssh a b")]
    [InlineData("com USB3")]
    [InlineData("com COM3 abc")]
    public void BadCommandsCarryUsageError(string line)
    {
        var device = ShellBridge.ParseCommand(line, out var error);
        Assert.Null(device);
        Assert.NotEmpty(error);
    }

    [Fact]
    public void Ipv6AddressKeepsBracketsAndAcceptsPortFlag()
    {
        var device = ShellBridge.ParseCommand("ssh -p 2222 [::1]", out _);
        Assert.NotNull(device);
        Assert.Equal("::1", device!.Host);
        Assert.Equal(2222, device.Port);
    }

    [Theory]
    [InlineData("ssh", HostProtocol.Ssh)]
    [InlineData("telnet", HostProtocol.Telnet)]
    [InlineData("rdp", HostProtocol.Rdp)]
    [InlineData("vnc", HostProtocol.Vnc)]
    [InlineData("com", HostProtocol.Serial)]
    [InlineData("serial", HostProtocol.Serial)]
    [InlineData("SSH", HostProtocol.Ssh)]
    [InlineData("  rdp  ", HostProtocol.Rdp)]
    public void BareVerbMapsToDialogPreset(string line, HostProtocol protocol)
    {
        Assert.Equal(protocol, ShellBridge.BareProtocol(line));
        // 带参数就走解析路,不再弹窗。
        Assert.Null(ShellBridge.BareProtocol(line + " 10.0.0.1"));
    }

    [Fact]
    public void NonProtocolVerbsDoNotOpenDialog()
    {
        Assert.Null(ShellBridge.BareProtocol(""));
        Assert.Null(ShellBridge.BareProtocol("ftp"));
        Assert.Null(ShellBridge.BareProtocol("talos"));
    }

    [Theory]
    [InlineData("ssh")]
    [InlineData("telnet")]
    [InlineData("rdp")]
    [InlineData("vnc")]
    [InlineData("com")]
    public void BareCommandParsesToDialogIntent(string line)
    {
        // 裸命令 = null + 空 error:MainWindow 见空 error 开手动连接弹窗,
        // 跟真解析失败(error 非空)区分开。
        var device = ShellBridge.ParseCommand(line, out var error);
        Assert.Null(device);
        Assert.Equal("", error);
    }
}