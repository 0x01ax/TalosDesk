using System.Text;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// salamander 混淆:钉死「密钥流怎么来」和「线上形状」。
///
/// 【为什么必须有向量】它没有 AEAD 标签,写错了不会报错 —— 服务端只是静默丢包,
/// 表现成「握手超时」。没有权威向量,任何一处顺序错了都要靠抓包猜。
/// 这里的向量来自 Python 的 hashlib.blake2b(digest_size=32),也就是参考实现所用的同一个函数。
/// </summary>
public class SalamanderTests
{
    [Fact]
    public void KeyIsBlake2b256OfPasswordFollowedBySalt()
    {
        // keyInput = "secret" ‖ 00 01 02 03 04 05 06 07
        var key = Salamander.DeriveKey(
            Encoding.ASCII.GetBytes("secret"),
            new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 });

        Assert.Equal(
            "8B28E4246EC81FBD323A37496B1E4A92312BB23E4D70A120CBAB8F03C8AF1617",
            Convert.ToHexString(key));
    }

    [Fact]
    public void KeyUsesPasswordBeforeSaltNotAfter()
    {
        // 顺序写反是这类协议最典型的错法,而且看上去「两个都参与了」。
        var key = Salamander.DeriveKey(
            new byte[] { 0x41, 0x41, 0x41, 0x41 },
            new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

        Assert.Equal(
            "D734B99B183E2F7EACED284F687DA8D553C025B5CCA04A03120B8FDB455825B1",
            Convert.ToHexString(key));
    }

    [Fact]
    public void WireIsSaltThenPayloadXoredWithKeyStream()
    {
        var obfs = new Salamander("secret");
        var payload = Encoding.ASCII.GetBytes("hysteria2 handshake bytes");

        var wire = obfs.Wrap(payload);

        Assert.Equal(Salamander.SaltLength + payload.Length, wire.Length);

        var salt = wire.AsSpan(0, Salamander.SaltLength).ToArray();
        var key = Salamander.DeriveKey(Encoding.ASCII.GetBytes("secret"), salt);
        Assert.Equal(Salamander.Xor(key, payload), wire[Salamander.SaltLength..]);
    }

    [Fact]
    public void SaltChangesEveryPacket()
    {
        var obfs = new Salamander("secret");
        var payload = new byte[] { 1, 2, 3, 4 };

        // 盐随机 → 同一个包发两次线上字节不同;否则按内容比对的 DPI 一眼认出来。
        Assert.NotEqual(obfs.Wrap(payload), obfs.Wrap(payload));
    }

    [Fact]
    public void WrapThenUnwrapReturnsOriginal()
    {
        var obfs = new Salamander("obfs-password");
        var payload = new byte[300];
        Random.Shared.NextBytes(payload);

        var back = obfs.Unwrap(obfs.Wrap(payload));

        Assert.Equal(payload, back);
    }

    [Fact]
    public void DatagramTooShortToCarrySaltIsDropped()
    {
        var obfs = new Salamander("secret");

        // UDP 上什么垃圾都可能来;回 null 表示「当丢包」,不能当成错误把连接判死。
        Assert.Null(obfs.Unwrap(new byte[Salamander.SaltLength]));
        Assert.Null(obfs.Unwrap(new byte[] { 1, 2 }));
    }

    [Fact]
    public void PasswordShorterThanFourBytesIsRejected()
    {
        // 参考实现硬性要求 len(psk) >= 4;少了服务端会拒链,而错误只会是「连不上」。
        var error = Assert.Throws<TunnelException>(() => new Salamander("abc"));
        Assert.Contains("4", error.Message);
    }
}
