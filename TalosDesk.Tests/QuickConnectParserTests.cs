using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 快速连接栏的地址解析:一行字符串 → 一台临时设备。
///
/// 【为什么值得单测】
/// 这是用户敲回车后「连去哪台机器」的唯一裁决 —— 解析错一个端口,
/// 就连到别的服务上去了。纯逻辑不碰 UI,直接喂字符串断言结果。
/// </summary>
public class QuickConnectParserTests
{
    [Fact]
    public void ParsesUserHostAndPort()
    {
        var record = QuickConnectParser.Parse("root@192.168.1.10:2222", HostProtocol.Ssh);

        Assert.NotNull(record);
        Assert.Equal(HostProtocol.Ssh, record.Protocol);
        Assert.Equal("root", record.User);
        Assert.Equal("192.168.1.10", record.Host);
        Assert.Equal(2222, record.Port);
    }

    [Fact]
    public void HostAndPortWithoutUser()
    {
        var record = QuickConnectParser.Parse("example.com:2200", HostProtocol.Ssh);

        Assert.NotNull(record);
        Assert.Equal("", record.User);
        Assert.Equal("example.com", record.Host);
        Assert.Equal(2200, record.Port);
    }

    [Theory]
    [InlineData(HostProtocol.Ssh, 22)]
    [InlineData(HostProtocol.Telnet, 23)]
    [InlineData(HostProtocol.Rdp, 3389)]
    [InlineData(HostProtocol.Vnc, 5900)]
    public void BareHostUsesFallbackProtocolAndItsDefaultPort(HostProtocol fallback, int port)
    {
        // 裸 IP 是最常见的敲法 —— 协议和端口都该由下拉框补齐,不该报错。
        var record = QuickConnectParser.Parse("192.168.1.10", fallback);

        Assert.NotNull(record);
        Assert.Equal(fallback, record.Protocol);
        Assert.Equal(port, record.Port);
    }

    [Theory]
    [InlineData("ssh://host", HostProtocol.Ssh)]
    [InlineData("telnet://host", HostProtocol.Telnet)]
    [InlineData("rdp://host", HostProtocol.Rdp)]
    [InlineData("vnc://host", HostProtocol.Vnc)]
    [InlineData("SSH://host", HostProtocol.Ssh)]
    public void ProtocolPrefixOverridesDropdown(string input, HostProtocol expected)
    {
        // 用户显式写了前缀就是想用那个协议,下拉框选的是什么不重要。
        var record = QuickConnectParser.Parse(input, HostProtocol.Telnet);

        Assert.NotNull(record);
        Assert.Equal(expected, record.Protocol);
    }

    [Fact]
    public void FullFormWithPrefix()
    {
        var record = QuickConnectParser.Parse("rdp://admin@10.0.0.8:3390", HostProtocol.Ssh);

        Assert.NotNull(record);
        Assert.Equal(HostProtocol.Rdp, record.Protocol);
        Assert.Equal("admin", record.User);
        Assert.Equal("10.0.0.8", record.Host);
        Assert.Equal(3390, record.Port);
    }

    [Theory]
    [InlineData("COM3")]
    [InlineData("com12")]
    public void ComPortIsAlwaysSerial(string input)
    {
        // COM 口一眼可辨,不管下拉框选的是什么都按串口走 —— 串口没有端口概念。
        var record = QuickConnectParser.Parse(input, HostProtocol.Ssh);

        Assert.NotNull(record);
        Assert.Equal(HostProtocol.Serial, record.Protocol);
        Assert.Equal(input, record.Host);
        Assert.Equal(0, record.Port);
    }

    [Fact]
    public void SerialFallbackKeepsNonComName()
    {
        // 下拉框选了串口,设备名不一定是 COM 开头(比如 /dev/ttyUSB0)。
        var record = QuickConnectParser.Parse("/dev/ttyUSB0", HostProtocol.Serial);

        Assert.NotNull(record);
        Assert.Equal(HostProtocol.Serial, record.Protocol);
        Assert.Equal("/dev/ttyUSB0", record.Host);
    }

    [Fact]
    public void BracketedIpv6WithPort()
    {
        var record = QuickConnectParser.Parse("[::1]:2222", HostProtocol.Ssh);

        Assert.NotNull(record);
        Assert.Equal("::1", record.Host);
        Assert.Equal(2222, record.Port);
    }

    [Fact]
    public void BareIpv6UsesDefaultPort()
    {
        // 多个冒号是裸 IPv6,不能再拿冒号拆端口。
        var record = QuickConnectParser.Parse("fe80::1", HostProtocol.Ssh);

        Assert.NotNull(record);
        Assert.Equal("fe80::1", record.Host);
        Assert.Equal(22, record.Port);
    }

    [Fact]
    public void SurroundingWhitespaceIsTrimmed()
    {
        var record = QuickConnectParser.Parse("  root@host:22  ", HostProtocol.Ssh);

        Assert.NotNull(record);
        Assert.Equal("root", record.User);
        Assert.Equal("host", record.Host);
        Assert.Equal(22, record.Port);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("@host")]          // @ 前面没有用户名
    [InlineData("host:0")]         // 端口越界
    [InlineData("host:65536")]
    [InlineData("host:-1")]
    [InlineData("host:abc")]       // 端口不是数字
    [InlineData(":22")]            // 主机为空
    [InlineData("[::1")]           // IPv6 方括号没闭合
    [InlineData("[::1]junk")]      // 方括号后面跟了别的东西
    public void RejectsBadInputWithReason(string? input)
    {
        var record = QuickConnectParser.Parse(input, HostProtocol.Ssh, out var error);

        Assert.Null(record);
        Assert.NotEqual("", error); // 失败原因要给输入框 ToolTip 用,不能是空的
    }

    [Fact]
    public void SuccessfulParseHasNoError()
    {
        var record = QuickConnectParser.Parse("host", HostProtocol.Ssh, out var error);

        Assert.NotNull(record);
        Assert.Equal("", error);
    }

    [Fact]
    public void RdpWithoutUserIsBlockedBeforeConnecting()
    {
        // RDP 没有只给口令就能进的情况 —— 裸 IP 不带用户名,
        // 该在输入框阶段拦下,而不是连过去卡在远端登录界面。
        var record = QuickConnectParser.Parse("192.168.1.10", HostProtocol.Rdp);

        Assert.NotNull(record);
        Assert.NotNull(QuickConnectParser.ConnectError(record));
    }

    [Fact]
    public void RdpWithUserPassesConnectCheck()
    {
        var record = QuickConnectParser.Parse("admin@192.168.1.10", HostProtocol.Rdp);

        Assert.NotNull(record);
        Assert.Null(QuickConnectParser.ConnectError(record));
    }

    [Theory]
    [InlineData(HostProtocol.Ssh)]
    [InlineData(HostProtocol.Telnet)]
    [InlineData(HostProtocol.Vnc)]
    public void OtherProtocolsDoNotRequireUser(HostProtocol protocol)
    {
        // SSH 可以连接时再问用户名,Telnet 在终端里交互登录,VNC 只有口令 ——
        // 这条校验只针对 RDP,不能误伤别的协议。
        var record = QuickConnectParser.Parse("192.168.1.10", protocol);

        Assert.NotNull(record);
        Assert.Null(QuickConnectParser.ConnectError(record));
    }
}