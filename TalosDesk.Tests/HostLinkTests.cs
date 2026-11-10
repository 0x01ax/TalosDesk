using System.IO;
using TalosDesk.Net;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 连路本身只是一条流 + 一串要拆的东西,但「拆的顺序」是硬约束:
/// 跳板隧道下面还压着那条 SSH 连接,先关连接就再也发不出拆隧道的报文了。
/// 这个顺序以前写在 SSH 的私有类里,现在搬到 Net 层,用测试钉住免得搬动时悄悄丢了。
/// </summary>
public class HostLinkTests
{
    [Fact]
    public void OwnersAreDisposedInReverseOrder()
    {
        var order = new List<string>();
        var link = new HostLink(new MemoryStream(), "经跳板机 堡垒-1",
            new Watcher("socket", order), new Watcher("transport", order), new Watcher("tunnel", order));

        Assert.Equal("经跳板机 堡垒-1", link.Route);

        link.Dispose();

        Assert.Equal(["tunnel", "transport", "socket"], order);
    }

    [Fact]
    public void OneOwnerThrowingDoesNotSkipTheRest()
    {
        var order = new List<string>();
        var link = new HostLink(new MemoryStream(), "直连",
            new Watcher("socket", order), new Watcher("tunnel", order, throwOnDispose: true));

        // 已在拆了:tunnel 抛异常,底下的 socket 照样得关,否则端口就漏了
        link.Dispose();

        Assert.Equal(["tunnel", "socket"], order);
    }

    private sealed class Watcher(string name, List<string> order, bool throwOnDispose = false) : IDisposable
    {
        public void Dispose()
        {
            order.Add(name);
            if (throwOnDispose)
                throw new InvalidOperationException($"{name} 拆不动");
        }
    }
}
