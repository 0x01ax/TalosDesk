using System.Text;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 目标地址编码:SS / Trojan 用 SOCKS5,VLESS / VMess 用另一套。
/// 两套标准的域名与 IPv6 类型值是交叉的 —— 写错不会抛异常,只会让服务端读到
/// 一段语法合法、语义全错的地址,表现是「TCP 能连、WS 101、发完请求立刻被 1000 关闭」。
/// 所以这里逐字节钉住,而不是只测长度。
/// </summary>
public class TunnelCryptoTests
{
    [Fact]
    public void VlessStyleTagsDomainAsTwoAndPutsPortFirst()
    {
        var bytes = TunnelCrypto.TargetAddress("example.com", 80, TargetStyle.Vless);

        var expected = new byte[] { 0x00, 0x50, 0x02, 0x0B }
            .Concat(Encoding.ASCII.GetBytes("example.com"))
            .ToArray();

        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void Socks5StyleTagsDomainAsThreeAndPutsPortLast()
    {
        var bytes = TunnelCrypto.TargetAddress("example.com", 80, TargetStyle.Socks5);

        var expected = new byte[] { 0x03, 0x0B }
            .Concat(Encoding.ASCII.GetBytes("example.com"))
            .Concat(new byte[] { 0x00, 0x50 })
            .ToArray();

        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void StylesDisagreeOnIpv6Type()
    {
        // SOCKS5 里 4 是 IPv6,VLESS 里 3 是 IPv6。这两个值曾经共用一份实现,
        // 结果是 VLESS 的域名被当成 IPv6 去读 16 字节地址。
        var vless = TunnelCrypto.TargetAddress("::1", 443, TargetStyle.Vless);
        var socks = TunnelCrypto.TargetAddress("::1", 443, TargetStyle.Socks5);

        Assert.Equal(0x03, vless[2]); // 端口在前,类型落在第 3 个字节
        Assert.Equal(0x04, socks[0]); // 类型在前
    }

    [Fact]
    public void Ipv4IsOneInBothStyles()
    {
        var vless = TunnelCrypto.TargetAddress("1.2.3.4", 443, TargetStyle.Vless);
        var socks = TunnelCrypto.TargetAddress("1.2.3.4", 443, TargetStyle.Socks5);

        Assert.Equal(new byte[] { 0x01, 0xBB, 0x01 }, vless[..3]);
        Assert.Equal(0x01, socks[0]);
    }

    [Fact]
    public void OverlongDomainIsRejected()
    {
        var host = new string('a', 256);

        Assert.Throws<TunnelException>(() => TunnelCrypto.TargetAddress(host, 443, TargetStyle.Vless));
    }
}
