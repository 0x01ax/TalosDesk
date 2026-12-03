using System.Linq;
using System.Net;
using TalosDesk.Sys;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 网络设置页的解析层回归。
///
/// 这些解析面对的是系统命令的文本输出:中文列名、带空格的接口名、
/// 两种掩码写法、活动与永久两张路由表。喂样例字符串比在真机上碰运气稳。
/// </summary>
public class HostNetworkTests
{
    private const string RoutePrint = """
===========================================================================
接口列表
  3...a4 0c 66 21 be 64 ......Realtek PCIe GbE Family Controller #6
===========================================================================
IPv4 路由表
===========================================================================
活动路由:
网络目标        网络掩码          网关       接口   跃点数
          0.0.0.0          0.0.0.0  192.168.185.129  192.168.185.131   281
        127.0.0.0        255.0.0.0            在链路上         127.0.0.1   331
       172.16.1.0    255.255.255.0            在链路上        172.16.1.1   291
       192.168.8.0    255.255.255.0            在链路上       192.168.8.1   291
===========================================================================
永久路由:
  网络地址          网络掩码  网关地址  跃点数
         10.0.0.0        255.0.0.0      192.168.1.1      1
===========================================================================
""";

    [Fact]
    public void ParseRoutesReadsActiveAndPersistentRows()
    {
        var routes = HostNetwork.ParseRoutes(RoutePrint);

        Assert.Equal(5, routes.Count);

        // 默认路由永远排在最前,它是排查「上不了网」的第一眼。
        Assert.Equal("0.0.0.0", routes[0].Destination);
        Assert.False(routes[0].OnLink);
        Assert.Equal("192.168.185.129", routes[0].Gateway);
        Assert.Equal(281, routes[0].Metric);

        Assert.True(routes.Single(route => route.Destination == "127.0.0.0").OnLink);

        var persistent = routes.Single(route => route.Persistent);
        Assert.Equal("10.0.0.0", persistent.Destination);
        Assert.Equal("192.168.1.1", persistent.Gateway);
        Assert.Equal(1, persistent.Metric);
    }

    [Fact]
    public void ParseRoutesIgnoresHeadersAndInterfaceList() =>
        Assert.Empty(HostNetwork.ParseRoutes("""
网络目标        网络掩码          网关       接口   跃点数
  3...a4 0c 66 21 be 64 ......Realtek PCIe GbE Family Controller #6
===========================================================================
"""));

    [Fact]
    public void ParseInterfaceStatesUnderstandsChineseAndEnglish()
    {
        const string text = """
管理员状态     状态           类型             接口名称
-------------------------------------------------------------------------
已启用            已断开连接          专用               以太网 7
已启用            已连接            专用               VMware Network Adapter VMnet1
已禁用            已断开连接          专用               以太网 15
Disabled        Disconnected    Dedicated        Ethernet 5
""";

        var states = HostNetwork.ParseInterfaceStates(text);

        Assert.Equal(4, states.Count);
        Assert.True(states["以太网 7"].Enabled);
        Assert.False(states["以太网 7"].Connected);
        Assert.True(states["VMware Network Adapter VMnet1"].Connected);
        Assert.False(states["以太网 15"].Enabled);
        Assert.False(states["Ethernet 5"].Enabled);
        Assert.False(states["Ethernet 5"].Connected);
    }

    [Theory]
    [InlineData("24", "255.255.255.0")]
    [InlineData("0", "0.0.0.0")]
    [InlineData("32", "255.255.255.255")]
    [InlineData("255.255.0.0", "255.255.0.0")]
    public void NormalizeMaskAcceptsPrefixAndDotted(string input, string expected)
    {
        Assert.True(HostNetwork.TryNormalizeMask(input, out var mask));
        Assert.Equal(expected, mask);
    }

    [Theory]
    [InlineData("33")]
    [InlineData("abc")]
    [InlineData("::1")]
    public void NormalizeMaskRejectsInvalidInput(string input) =>
        Assert.False(HostNetwork.TryNormalizeMask(input, out _));

    [Fact]
    public void PrefixLengthCountsLeadingBits() =>
        Assert.Equal(24, HostNetwork.PrefixLength(IPAddress.Parse("255.255.255.0")));

    [Theory]
    [InlineData("192.168.1.1", true)]
    [InlineData(" 10.0.0.1 ", true)]
    [InlineData("::1", false)]
    [InlineData("router", false)]
    public void IsIPv4AcceptsOnlyDottedQuad(string input, bool expected) =>
        Assert.Equal(expected, HostNetwork.IsIPv4(input));
}
