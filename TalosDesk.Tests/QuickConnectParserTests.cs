using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 快捷连接输入的解析测试。
///
/// 【为什么这些要测】
/// 用户在这一栏里敲的是「随手写的东西」:光 IP、IP 加端口、user@IP、
/// 甚至 IPv6。解析错了的表现是「连到别的机器上去」—— 那是很严重的事,
/// 不是「弹个错误提示」那么轻。所以每种写法都要钉死。
/// </summary>
public class QuickConnectParserTests
{
    [Fact]
    public void PlainIpUsesDefaultPort()
    {
        Assert.True(QuickConnectParser.TryParse("1.2.3.4", out var t, out _));

        Assert.Equal("1.2.3.4", t.Host);
        Assert.Null(t.Port);
        Assert.Equal(22, t.EffectivePort);
        Assert.Null(t.User);
    }

    [Fact]
    public void IpWithPortKeepsPort()
    {
        Assert.True(QuickConnectParser.TryParse("1.2.3.4:2222", out var t, out _));

        Assert.Equal("1.2.3.4", t.Host);
        Assert.Equal(2222, t.Port);
        Assert.Equal(2222, t.EffectivePort);
    }

    [Fact]
    public void UserAtIpKeepsUser()
    {
        Assert.True(QuickConnectParser.TryParse("root@1.2.3.4", out var t, out _));

        Assert.Equal("1.2.3.4", t.Host);
        Assert.Equal("root", t.User);
        Assert.Equal(22, t.EffectivePort);
    }

    [Fact]
    public void UserAtIpWithPortKeepsBoth()
    {
        Assert.True(QuickConnectParser.TryParse("admin@1.2.3.4:2200", out var t, out _));

        Assert.Equal("admin", t.User);
        Assert.Equal("1.2.3.4", t.Host);
        Assert.Equal(2200, t.Port);
    }

    [Fact]
    public void HostnameIsAccepted()
    {
        // 主机名不是地址,但它是合法的输入 —— 清单里可能就存着这个名字。
        Assert.True(QuickConnectParser.TryParse("nscA-01", out var t, out _));

        Assert.Equal("nscA-01", t.Host);
        Assert.True(t.MightBeSavedName);
    }

    [Fact]
    public void BracketedIpv6WithPort()
    {
        Assert.True(QuickConnectParser.TryParse("[2001:db8::1]:2222", out var t, out _));

        Assert.Equal("2001:db8::1", t.Host);
        Assert.Equal(2222, t.Port);
    }

    [Fact]
    public void BracketedIpv6WithoutPort()
    {
        Assert.True(QuickConnectParser.TryParse("[2001:db8::1]", out var t, out _));

        Assert.Equal("2001:db8::1", t.Host);
        Assert.Equal(22, t.EffectivePort);
    }

    [Fact]
    public void BareIpv6IsNotSplitOnLastColon()
    {
        // 【这是最容易错的一个】
        // "2001:db8::1" 全是冒号。按最后一个冒号切会切成 "2001:db8:" 和 "1",
        // 于是端口变成了 1 —— 然后连到一个根本不是用户意图的端口上。
        Assert.True(QuickConnectParser.TryParse("2001:db8::1", out var t, out _));

        Assert.Equal("2001:db8::1", t.Host);
        Assert.Null(t.Port);
        Assert.Equal(22, t.EffectivePort);
    }

    [Fact]
    public void BareIpv6WithUser()
    {
        Assert.True(QuickConnectParser.TryParse("root@2001:db8::1", out var t, out _));

        Assert.Equal("2001:db8::1", t.Host);
        Assert.Equal("root", t.User);
    }

    [Fact]
    public void EmptyInputFails()
    {
        Assert.False(QuickConnectParser.TryParse("", out _, out var error));
        Assert.NotEqual("", error);
    }

    [Fact]
    public void WhitespaceInputFails()
    {
        Assert.False(QuickConnectParser.TryParse("   ", out _, out _));
    }

    [Fact]
    public void NonNumericPortFails()
    {
        Assert.False(QuickConnectParser.TryParse("1.2.3.4:abc", out _, out var error));
        Assert.NotEqual("", error);
    }

    [Fact]
    public void PortOutOfRangeFails()
    {
        Assert.False(QuickConnectParser.TryParse("1.2.3.4:99999", out _, out _));
    }

    [Fact]
    public void InputWithSpaceFails()
    {
        Assert.False(QuickConnectParser.TryParse("root 1.2.3.4", out _, out _));
    }

    [Fact]
    public void SurroundingWhitespaceIsTrimmed()
    {
        Assert.True(QuickConnectParser.TryParse("  1.2.3.4  ", out var t, out _));
        Assert.Equal("1.2.3.4", t.Host);
    }

    [Fact]
    public void FormatFallsBackToGivenUser()
    {
        var t = new QuickTarget("1.2.3.4", null, null);

        Assert.Equal("root@1.2.3.4", QuickConnectParser.Format(t, "root"));
    }

    [Fact]
    public void FormatKeepsExplicitPort()
    {
        var t = new QuickTarget("1.2.3.4", 2222, "admin");

        Assert.Equal("admin@1.2.3.4:2222", QuickConnectParser.Format(t, "root"));
    }
}
