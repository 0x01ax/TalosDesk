using System.Reflection;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 跳板链的形状。成环与悬空引用都只看数据,所以这些检查必须在建任何连接之前完成 ——
/// 否则用户先等两轮超时,最后看到的还是"连不上"这种不痛不痒的错。
///
/// 这里把设备与代理设置临时塞进两个单例的私有列表(不落盘),用完拿掉。
/// </summary>
public class ProxyChainTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    [Fact]
    public void DeviceJumpingThroughItselfIsRejected()
    {
        var proxy = new ProxyRecord { Name = "自环档", Kind = ProxyKind.Jump, DeviceId = "loop-dev" };
        var device = new DeviceRecord
        {
            Id = "loop-dev",
            Name = "自环机",
            Host = "127.0.0.1",
            Port = 22,
            Protocol = HostProtocol.Ssh,
            ProxyId = proxy.Id,
        };

        using var _ = Stash(proxy);
        using var __ = Stash(device);

        var ex = Assert.Throws<SshException>(() => ProxyConnector.Connect(Options(proxy)));
        Assert.Contains("成环", ex.Message);
        Assert.Contains("自环机", ex.Message);
    }

    [Fact]
    public void TwoDevicesPointingAtEachOtherIsRejected()
    {
        // A 经 B,B 经 A —— 谁都没在指自己,但走两步就回来了
        var viaB = new ProxyRecord { Name = "经B", Kind = ProxyKind.Jump, DeviceId = "dev-b" };
        var viaA = new ProxyRecord { Name = "经A", Kind = ProxyKind.Jump, DeviceId = "dev-a" };
        var a = new DeviceRecord
        {
            Id = "dev-a", Name = "甲", Host = "127.0.0.1", Port = 22, Protocol = HostProtocol.Ssh, ProxyId = viaB.Id,
        };
        var b = new DeviceRecord
        {
            Id = "dev-b", Name = "乙", Host = "127.0.0.1", Port = 22, Protocol = HostProtocol.Ssh, ProxyId = viaA.Id,
        };

        using var _ = Stash(viaA);
        using var __ = Stash(viaB);
        using var ___ = Stash(a);
        using var ____ = Stash(b);

        var ex = Assert.Throws<SshException>(() => ProxyConnector.Connect(Options(viaB)));
        Assert.Contains("成环", ex.Message);
    }

    [Fact]
    public void DeletedJumpDeviceSaysToPickAnotherOne()
    {
        var proxy = new ProxyRecord { Name = "悬空档", Kind = ProxyKind.Jump, DeviceId = "gone-forever" };
        using var _ = Stash(proxy);

        var ex = Assert.Throws<SshException>(() => ProxyConnector.Connect(Options(proxy)));
        Assert.Contains("跳板设备已经不在主机清单", ex.Message);
        Assert.Contains("悬空档", ex.Message);
    }

    [Fact]
    public void StraightChainGetsPastTheCheckAndDials()
    {
        // 正例的意义:证明上面几条否定用例不是因为"什么都不通"才通过的。
        // 跳板机地址指向本机一个没人听的端口:消息里应该出现这个端点(真的去拨了),
        // 而不是成环或悬空引用。
        var proxy = new ProxyRecord { Name = "正常档", Kind = ProxyKind.Jump, DeviceId = "fine-dev" };
        var device = new DeviceRecord
        {
            Id = "fine-dev", Name = "正常跳板", Host = "127.0.0.1", Port = 1, Protocol = HostProtocol.Ssh,
        };

        using var _ = Stash(proxy);
        using var __ = Stash(device);

        var ex = Assert.Throws<SshException>(() => ProxyConnector.Connect(Options(proxy)));
        Assert.Contains("127.0.0.1:1", ex.Message);
        Assert.DoesNotContain("成环", ex.Message);
    }

    private static SshConnectOptions Options(ProxyRecord proxy) => new()
    {
        Host = "10.255.255.1",
        Port = 22,
        User = "root",
        Proxy = proxy,
        Timeout = Timeout,
    };

    [Fact]
    public void NeutralEntryAlsoRejectsCycleBeforeConnecting()
    {
        // RDP / VNC / Telnet 走的是不带 SshConnectOptions 的那个重载 ——
        // 成环也必须在建连之前拒掉,不能只给 SSH 做。
        var proxy = new ProxyRecord { Name = "自环档", Kind = ProxyKind.Jump, DeviceId = "neutral-loop" };
        var device = new DeviceRecord
        {
            Id = "neutral-loop", Name = "自环机", Host = "127.0.0.1", Port = 3389,
            Protocol = HostProtocol.Rdp, ProxyId = proxy.Id,
        };

        using var _ = Stash(proxy);
        using var __ = Stash(device);

        var ex = Assert.Throws<SshException>(() =>
            ProxyConnector.Connect("127.0.0.1", 3389, TimeSpan.FromSeconds(2), proxy));

        Assert.Contains("成环", ex.Message);
        Assert.Contains("自环机", ex.Message);
    }

    // ---- 临时塞进单例,真身走 Upsert 会写进 %APPDATA% 的清单文件 ----

    private static IDisposable Stash(ProxyRecord record)
    {
        var list = RawList<ProxyRecord>(typeof(ProxyStore), ProxyStore.Instance, "_proxies");
        list.Add(record);
        return new Drain(() => list.RemoveAll(p => p.Id == record.Id));
    }

    private static IDisposable Stash(DeviceRecord record)
    {
        var list = RawList<DeviceRecord>(typeof(DeviceStore), DeviceStore.Instance, "_devices");
        list.Add(record);
        return new Drain(() => list.RemoveAll(d => d.Id == record.Id));
    }

    /// <summary>必须拿到原件而不是副本 —— 副本里加了等于没加。</summary>
    private static List<T> RawList<T>(Type owner, object instance, string field)
    {
        var info = owner.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
                   ?? throw new InvalidOperationException($"{owner.Name}.{field} 改名了,改一下这个测试");
        return (List<T>)info.GetValue(instance)!;
    }

    private sealed class Drain : IDisposable
    {
        private readonly Action _action;

        public Drain(Action action) => _action = action;

        public void Dispose() => _action();
    }
}
