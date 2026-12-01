using System.Text;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Hysteria2 与上层相接的那一层:请求帧的字节形状、节点可用性判定、注册表分派。
/// 真正的握手要靠一台能用的节点,这里只钉「不需要网络就能确定」的部分。
/// </summary>
public class Hysteria2TunnelTests
{
    private static TunnelNode Node(string server, int port = 443, string obfs = "")
    {
        var node = new TunnelNode
        {
            Name = "hy2",
            Protocol = TunnelProtocol.Hysteria2,
            Server = server,
            Port = port,
            Obfs = obfs,
        };
        node.WritePassword("pw");
        if (obfs.Length > 0)
            node.WriteObfsPassword("obfs");

        return node;
    }

    [Fact]
    public void TcpRequestFrameCarriesPlainAddress()
    {
        var request = Hysteria2Tunnel.BuildTcpRequest("example.com", 443);

        var expected = new List<byte>
        {
            0x44, 0x01,   // 帧类型 0x401 的 varint 形式
            0x0F,         // 地址长度 15
        };
        expected.AddRange(Encoding.ASCII.GetBytes("example.com:443"));
        expected.Add(0x00);   // 填充长度 0

        Assert.Equal(expected.ToArray(), request);
    }

    [Fact]
    public void Ipv6TargetIsBracketed()
    {
        // IPv6 字面量不加方括号的话,服务端按 "host:port" 拆分会拆错。
        var text = Encoding.ASCII.GetString(Hysteria2Tunnel.BuildTcpRequest("2001:db8::1", 8080));

        Assert.Contains("[2001:db8::1]:8080", text);
    }

    [Fact]
    public void PlainNodeIsUsable()
    {
        Assert.Null(TunnelRules.Unusable(Node("h.example.com")));
    }

    [Fact]
    public void SalamanderNodeIsUsable()
    {
        // 混淆已经接进 QUIC 的收发(见 QuicConnectOptions.Obfuscator),不再是一段缺口。
        Assert.Null(TunnelRules.Unusable(Node("h.example.com", obfs: "salamander")));
    }

    [Fact]
    public void UnknownObfsIsReportedWithReason()
    {
        // 认不出的混淆不能默默直连 —— 直连的版本号是不带混淆的,服务端根本不会回。
        var reason = TunnelRules.Unusable(Node("h.example.com", obfs: "gecko"));

        Assert.NotNull(reason);
        Assert.Contains("gecko", reason);
    }

    [Fact]
    public void SalamanderIsActuallyAttachedToTheQuicOptions()
    {
        var options = Hysteria2Tunnel.OptionsFor(Node("h.example.com", obfs: "salamander"));

        Assert.IsType<Salamander>(options.Obfuscator);
    }

    [Fact]
    public void PlainNodeHasNoObfuscator()
    {
        Assert.Null(Hysteria2Tunnel.OptionsFor(Node("h.example.com")).Obfuscator);
    }

    [Fact]
    public void ObfsPasswordShorterThanFourBytesIsReportedBeforeDialing()
    {
        // 混淆口令短于 4 字节时服务端只会丢包,表现为「握手超时」——不如在列表里就写清。
        var node = Node("h.example.com", obfs: "salamander");
        node.WriteObfsPassword("ob");

        var reason = TunnelRules.Unusable(node);

        Assert.NotNull(reason);
        Assert.Contains("salamander", reason);
    }

    [Fact]
    public void MissingAuthPasswordIsReported()
    {
        var node = new TunnelNode
        {
            Protocol = TunnelProtocol.Hysteria2,
            Server = "h.example.com",
            Port = 443,
        };

        Assert.Equal("Hysteria2 缺少认证口令", TunnelRules.Unusable(node));
    }

    [Fact]
    public void RegistryDispatchesHysteria2()
    {
        Assert.IsType<Hysteria2Tunnel>(TunnelRegistry.For(Node("h.example.com")));
    }
}
