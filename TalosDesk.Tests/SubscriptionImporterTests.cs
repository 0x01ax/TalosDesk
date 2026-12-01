using TalosDesk.Hosts;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 订阅增量导入:预演怎么分类、入库怎么保住记录 Id 与用户改过的名字、
/// 消失的节点只报告不删。
///
/// 【为什么不用真的 ProxyStore】<see cref="ProxyStore.Upsert"/> 会写进
/// %APPDATA%\TalosDesk\proxies.json —— 单测跑一遍就把用户手里的代理清单冲掉了。
/// 这里走 <c>ApplyTo</c> 的重载,清单与落盘动作都换成内存里的。
/// </summary>
public class SubscriptionImporterTests
{
    // ---- 预演 ----

    [Fact]
    public void PlanSortsIntoFourBuckets()
    {
        var existing = new List<ProxyRecord>
        {
            RecordOf(SsEntry("香港 01", "1.1.1.1", 8388, "pw")),
            RecordOf(SsEntry("香港 02", "2.2.2.2", 8388, "pw2", sni: "old.example.com")),
        };

        var plan = SubscriptionImporter.Plan(
            new[]
            {
                SsEntry("香港 01", "1.1.1.1", 8388, "pw"),                                   // 原样
                SsEntry("香港 02", "2.2.2.2", 8388, "pw2", sni: "new.example.com"),          // 换了 SNI
                SsEntry("新落地", "3.3.3.3", 8388, "pw3"),                                   // 没见过
                Unusable("hy2", "hysteria2"),                                                // 不支持
            },
            existing);

        Assert.Single(plan.Unchanged);
        Assert.Single(plan.Refreshed);
        Assert.Single(plan.New);
        Assert.Single(plan.Unsupported);
        Assert.Equal(2, plan.ImportableCount);
        Assert.Equal("新增 1 · 更新 1 · 不变 1 · 不可用 1", plan.Summary);
    }

    [Fact]
    public void PlanCountsRepeatedLineOnce()
    {
        var plan = SubscriptionImporter.Plan(
            new[] { SsEntry("a", "1.1.1.1", 8388, "pw"), SsEntry("同一个", "1.1.1.1", 8388, "pw") },
            Array.Empty<ProxyRecord>());

        // 机场偶尔把同一节点写两遍:名字不同,但身份相同,只该算一条。
        Assert.Single(plan.New);
    }

    [Fact]
    public void PlanSeesPortChangeAsDifferentNode()
    {
        // 身份里有端口:换了端口就是另一条,不能拿旧记录去刷新。
        var plan = SubscriptionImporter.Plan(
            new[] { SsEntry("a", "1.1.1.1", 8389, "pw") },
            new[] { RecordOf(SsEntry("a", "1.1.1.1", 8388, "pw")) });

        Assert.Single(plan.New);
        Assert.Empty(plan.Refreshed);
    }

    // ---- 入库 ----

    [Fact]
    public void ApplyKeepsRecordIdAndUserRenamedLabel()
    {
        var original = RecordOf(SsEntry("香港 01", "1.1.1.1", 8388, "pw", sni: "old.example.com"));
        original.Name = "机房 A 出口"; // 用户自己改过名
        var recordId = original.Id;
        var nodeId = original.Node!.Id;

        var list = new List<ProxyRecord> { original };
        var result = SubscriptionImporter.ApplyTo(
            new[] { SsEntry("香港 02", "1.1.1.1", 8388, "pw", sni: "new.example.com") },
            list, Save(list), "s1", "测试订阅");

        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Added);
        Assert.Same(original, Assert.Single(list));

        // Id 是设备上挂着的 ProxyId、日志里引用的节点 Id:一次刷新不能把它们断掉。
        Assert.Equal(recordId, list[0].Id);
        Assert.Equal(nodeId, list[0].Node!.Id);

        // 订阅里改了名字,但用户已经改过 —— 以用户改的为准。
        Assert.Equal("机房 A 出口", list[0].Name);
        Assert.Equal("new.example.com", list[0].Node!.Sni);
    }

    [Fact]
    public void ApplyAddsNewNodeAndStampsSource()
    {
        var list = new List<ProxyRecord>();
        var result = SubscriptionImporter.ApplyTo(
            new[] { SsEntry("东京", "4.4.4.4", 8388, "pw") },
            list, Save(list), "src-1", "测试订阅");

        Assert.Equal(1, result.Added);
        var record = Assert.Single(list);
        Assert.Equal(ProxyKind.Tunnel, record.Kind);
        Assert.Equal("东京", record.Name);
        Assert.Equal("src-1", record.Node!.SourceId);
        Assert.Contains("测试订阅", record.Note);
    }

    [Fact]
    public void ApplyWithoutSourceNameLeavesNoteEmpty()
    {
        // 手工粘贴一次性导入:不该留下「来自订阅「」」这种残缺备注。
        var list = new List<ProxyRecord>();
        SubscriptionImporter.ApplyTo(
            new[] { SsEntry("x", "5.5.5.5", 8388, "pw") },
            list, Save(list), "", "");

        Assert.Equal("", Assert.Single(list).Note);
    }

    [Fact]
    public void ApplySkipsUnusableAndNeverWritesIt()
    {
        var list = new List<ProxyRecord>();
        var writes = 0;

        var result = SubscriptionImporter.ApplyTo(
            new[] { Unusable("hy2", "hysteria2") },
            list, r => { writes++; list.Add(r); }, "", "");

        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, writes);
        Assert.Empty(list);
    }

    [Fact]
    public void ApplyHandlesPlainProxyEntries()
    {
        var entry = PlainEntry();
        var list = new List<ProxyRecord>();

        var result = SubscriptionImporter.ApplyTo(new[] { entry }, list, Save(list), "", "");

        Assert.Equal(1, result.Added);
        var record = Assert.Single(list);
        Assert.Equal(ProxyKind.Socks5, record.Kind);
        Assert.Equal("10.0.0.5", record.Host);
        Assert.Equal(1080, record.Port);
        Assert.Equal("alice", record.User);
        Assert.Equal("s3cret", record.ReadPassword());
        Assert.Null(record.Node);
    }

    [Fact]
    public void ApplyRefreshesPlainProxyInPlace()
    {
        var existing = PlainSocks5();
        existing.ImportName = "池"; // 订阅导入时记下的原名
        existing.Name = "我自己起的名字";
        var list = new List<ProxyRecord> { existing };

        var result = SubscriptionImporter.ApplyTo(
            new[] { PlainEntry("新口令") }, list, Save(list), "", "");

        Assert.Equal(1, result.Updated);
        Assert.Equal("新口令", list[0].ReadPassword());
        Assert.Equal("我自己起的名字", list[0].Name);
    }

    // ---- 消失的节点 ----

    [Fact]
    public void VanishedReportsMissingWithoutDeleting()
    {
        var kept = RecordOf(SsEntry("还在", "1.1.1.1", 8388, "pw"));
        kept.Node!.SourceId = "s1";
        var lost = RecordOf(SsEntry("没了", "2.2.2.2", 8388, "pw"));
        lost.Node!.SourceId = "s1";
        var otherSource = RecordOf(SsEntry("别的订阅", "3.3.3.3", 8388, "pw"));
        otherSource.Node!.SourceId = "s2";

        var list = new List<ProxyRecord> { kept, lost, otherSource };
        var gone = SubscriptionImporter.Vanished(
            "s1", new[] { SsEntry("还在", "1.1.1.1", 8388, "pw") }, list);

        var report = Assert.Single(gone);
        Assert.Same(lost, report);

        // 只报告不删除:那条可能是用户眼下唯一能用的出口。
        Assert.Equal(3, list.Count);
    }

    // ---- 夹具 ----

    private static Action<ProxyRecord> Save(List<ProxyRecord> list) => record =>
    {
        if (!list.Contains(record))
            list.Add(record);
    };

    private static SubscriptionEntry SsEntry(string name, string server, int port, string password,
        string sni = "", TunnelTransport transport = TunnelTransport.Tcp)
    {
        var node = new TunnelNode
        {
            Protocol = TunnelProtocol.Shadowsocks,
            Name = name,
            Server = server,
            Port = port,
            Method = "aes-256-gcm",
            Sni = sni,
            Transport = transport,
        };
        node.WritePassword(password);

        return new SubscriptionEntry
        {
            Name = name,
            RawType = "ss",
            Endpoint = $"{server}:{port}",
            Node = node,
        };
    }

    private static SubscriptionEntry Unusable(string name, string rawType) => new()
    {
        Name = name,
        RawType = rawType,
        Endpoint = "h.example.com:443",
        Unsupported = $"暂不支持 {rawType} 协议",
    };

    private static SubscriptionEntry PlainEntry(string password = "s3cret")
    {
        var proxy = PlainSocks5(password);
        return new SubscriptionEntry
        {
            Name = proxy.Name,
            RawType = "socks5",
            Endpoint = $"{proxy.Host}:{proxy.Port}",
            Proxy = proxy,
        };
    }

    private static ProxyRecord PlainSocks5(string password = "s3cret")
    {
        var proxy = new ProxyRecord
        {
            Name = "池",
            Kind = ProxyKind.Socks5,
            Host = "10.0.0.5",
            Port = 1080,
            User = "alice",
        };
        proxy.WritePassword(password);

        return proxy;
    }

    private static ProxyRecord RecordOf(SubscriptionEntry entry) => new()
    {
        Name = entry.Name,
        Kind = ProxyKind.Tunnel,
        Node = entry.Node!.Clone(),
    };
}

