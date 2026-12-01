using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 订阅解析:一份文本 → 节点列表。这里钉住四类真实形状
/// (分享链接 / base64 包裹 / Clash YAML / 代理池行)与几条「认不出要说明白」的边界。
///
/// 【为什么不用真订阅做夹具】机场的订阅时刻在变,拿一份贴进代码里第二天就过期;
/// 这里只放最小可复现的片段,真实订阅留给人肉验收。
/// </summary>
public class SubscriptionParserTests
{
    private const string Uuid = "11111111-2222-3333-4444-555555555555";

    // ---- 分享链接 ----

    [Fact]
    public void SsSip002LinkKeepsMethodAndPassword()
    {
        // userinfo 是 method:password 的 base64(URL-safe,无 padding),这是 SIP002 的写法。
        var line = $"ss://{B64("aes-256-gcm:pa55")}@1.2.3.4:8888#hongkong";

        var entries = SubscriptionParser.Parse(line);

        var entry = Assert.Single(entries);
        Assert.True(entry.Usable, entry.Unsupported);
        Assert.Equal("hongkong", entry.Name);
        Assert.Equal(TunnelProtocol.Shadowsocks, entry.Node!.Protocol);
        Assert.Equal("aes-256-gcm", entry.Node.Method);
        Assert.Equal("pa55", entry.Node.ReadPassword());
        Assert.Equal(("1.2.3.4", 8888), (entry.Node.Server, entry.Node.Port));
    }

    [Fact]
    public void SsLegacyLinkBase64WrapsWholeAuthority()
    {
        // 老写法:ss://base64(method:password@host:port)
        var line = $"ss://{B64("aes-128-gcm:pw@legacy.example.com:8388").Replace('-', '+').Replace('_', '/')}";

        var entries = SubscriptionParser.Parse(line);

        var entry = Assert.Single(entries);
        Assert.True(entry.Usable, entry.Unsupported);
        Assert.Equal("legacy.example.com", entry.Node!.Server);
        Assert.Equal(8388, entry.Node.Port);
        Assert.Equal("pw", entry.Node.ReadPassword());
    }

    [Fact]
    public void Ss2022IsNotMistakenForClassicShadowsocks()
    {
        // 两者口令派生完全不同:判错成 aes-256-gcm 就会一直握手失败。
        var line = $"ss://{B64("2022-blake3-aes-256-gcm:cGFzc3dvcmQ=")}@5.6.7.8:8443#ss2022";

        var entry = Assert.Single(SubscriptionParser.Parse(line));

        Assert.Equal(TunnelProtocol.Shadowsocks2022, entry.Node!.Protocol);
        Assert.True(entry.Usable, entry.Unsupported);
    }

    [Fact]
    public void SsWithPluginIsReportedInsteadOfSilentlyDropped()
    {
        var line = $"ss://{B64("aes-256-gcm:pw")}@1.2.3.4:8388?plugin=obfs-local%3Bobfs%3Dhttp#o";

        var entry = Assert.Single(SubscriptionParser.Parse(line));

        Assert.False(entry.Usable);
        Assert.Contains("插件", entry.Unsupported);
    }

    [Fact]
    public void TrojanLinkCarriesTlsAndWebSocketOptions()
    {
        var line = "trojan://pa%40ss@trojan.example.com:443" +
                   "?security=tls&type=ws&path=%2Fws&sni=cdn.example.com&host=cdn.example.com#relay1";

        var entry = Assert.Single(SubscriptionParser.Parse(line));

        Assert.True(entry.Usable, entry.Unsupported);
        Assert.Equal(TunnelProtocol.Trojan, entry.Node!.Protocol);
        Assert.True(entry.Node.UseTls);
        Assert.Equal(TunnelTransport.WebSocket, entry.Node.Transport);
        Assert.Equal("/ws", entry.Node.Path);
        Assert.Equal("cdn.example.com", entry.Node.Sni);
        Assert.Equal("cdn.example.com", entry.Node.HostHeader);
        Assert.Equal("pa@ss", entry.Node.ReadPassword());
    }

    [Fact]
    public void VlessRealityIsRejectedWithReason()
    {
        var line = $"vless://{Uuid}@v.example.com:443?security=reality&pbk=abc&fp=chrome#r";

        var entry = Assert.Single(SubscriptionParser.Parse(line));

        Assert.False(entry.Usable);
        Assert.Contains("REALITY", entry.Unsupported);
    }

    [Fact]
    public void VlessVisionFlowIsRejectedWithReason()
    {
        // 我们不实现 xtls-rprx-vision:建连必然失败,不如在导入时就写清楚。
        var line = $"vless://{Uuid}@v.example.com:443?security=tls&flow=xtls-rprx-vision#vision";

        var entry = Assert.Single(SubscriptionParser.Parse(line));

        Assert.False(entry.Usable);
        Assert.Contains("vision", entry.Unsupported);
    }

    [Fact]
    public void VmessLinkDecodesBase64Json()
    {
        var json = $$"""
            {"v":"2","ps":"vm-node","add":"vm.example.com","port":"443","id":"{{Uuid}}",
             "aid":"0","net":"ws","host":"cdn.example.com","path":"/ray","tls":"tls","sni":"cdn.example.com"}
            """;
        var line = "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

        var entry = Assert.Single(SubscriptionParser.Parse(line));

        Assert.True(entry.Usable, entry.Unsupported);
        Assert.Equal("vm-node", entry.Name);
        Assert.Equal(TunnelProtocol.Vmess, entry.Node!.Protocol);
        Assert.Equal(TunnelTransport.WebSocket, entry.Node.Transport);
        Assert.Equal("/ray", entry.Node.Path);
        Assert.True(entry.Node.UseTls);
    }

    // ---- Clash YAML ----

    [Fact]
    public void ClashBlockStyleReadsNestedWebSocketOptions()
    {
        var yaml = """
            proxies:
              - name: "香港 01"
                type: vless
                server: hk.example.com
                port: 443
                uuid: 11111111-2222-3333-4444-555555555555
                network: ws
                tls: true
                servername: cdn.example.com
                ws-opts:
                  path: "/ray"
                  headers:
                    Host: cdn.example.com
              - name: "备用 ss"
                type: ss
                server: ss.example.com
                port: 8388
                cipher: aes-256-gcm
                password: pw2
            proxy-groups:
              - name: auto
            """;

        var entries = SubscriptionParser.Parse(yaml);

        Assert.Equal(2, entries.Count);
        var vless = entries[0].Node!;
        Assert.Equal(TunnelTransport.WebSocket, vless.Transport);
        Assert.Equal("/ray", vless.Path);
        Assert.Equal("cdn.example.com", vless.HostHeader);
        Assert.Equal("cdn.example.com", vless.Sni);
        Assert.True(entries[0].Usable, entries[0].Unsupported);

        Assert.Equal("ss.example.com", entries[1].Node!.Server);
        Assert.Equal("pw2", entries[1].Node!.ReadPassword());
    }

    [Fact]
    public void ClashFlowMapStyleIsReadToo()
    {
        var yaml = """
            proxies:
              - {name: flow1, type: ss, server: 9.9.9.9, port: 8388, cipher: aes-256-gcm, password: p1}
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        Assert.Equal("flow1", entry.Name);
        Assert.Equal("9.9.9.9:8388", entry.Endpoint);
        Assert.True(entry.Usable, entry.Unsupported);
    }

    [Fact]
    public void ClashFlowMapStyleReadsNestedWebSocketOptions()
    {
        // 真实机场(UA 认成 clash 时)返回的就是这种一行一个节点的 flow map。
        // ws-opts 里又嵌了一层 headers:只按逗号切会把 path 和 Host 一起丢掉,
        // WS 请求打到默认路径上被拒 —— 所以这里必须把三层都读出来。
        var yaml = $$"""
            proxies:
              - { name: "美国洛杉矶01号-0.1倍", type: vless, server: 104.18.37.188, port: 443, uuid: {{Uuid}}, network: ws, tls: true, servername: d2-us1.djwstlsweb.top, ws-opts: { path: /djjc/us1, headers: { Host: d2-us1.djwstlsweb.top } } }
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        Assert.True(entry.Usable, entry.Unsupported);
        Assert.Equal(TunnelTransport.WebSocket, entry.Node!.Transport);
        Assert.Equal("/djjc/us1", entry.Node.Path);
        Assert.Equal("d2-us1.djwstlsweb.top", entry.Node.HostHeader);
        Assert.Equal("d2-us1.djwstlsweb.top", entry.Node.Sni);
    }

    [Fact]
    public void ClashSs2022CipherUpgradesProtocol()
    {
        // Clash 里 SS2022 也写 type: ss,只靠 cipher 的 2022- 前缀区分。
        var yaml = """
            proxies:
              - name: "2022"
                type: ss
                server: 5.6.7.8
                port: 8443
                cipher: 2022-blake3-aes-128-gcm
                password: cGFzc3dvcmQ=
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        Assert.Equal(TunnelProtocol.Shadowsocks2022, entry.Node!.Protocol);
        Assert.True(entry.Usable, entry.Unsupported);
    }

    [Fact]
    public void ClashHysteria2IsKeptWithReason()
    {
        var yaml = """
            proxies:
              - name: hy2
                type: hysteria2
                server: h.example.com
                port: 443
                password: x
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        Assert.False(entry.Usable);
        Assert.Contains("hysteria2", entry.Unsupported);
    }

    [Fact]
    public void ClashGrpcWithoutServiceNameIsUnusable()
    {
        var yaml = $"""
            proxies:
              - name: g
                type: vless
                server: g.example.com
                port: 443
                uuid: {Uuid}
                network: grpc
                tls: true
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        Assert.False(entry.Usable);
        Assert.Contains("serviceName", entry.Unsupported);
    }

    // ---- base64 包裹的链接列表 ----

    [Fact]
    public void Base64WrappedLinkListIsDecodedOnce()
    {
        var plain = $"ss://{B64("aes-256-gcm:a")}@1.1.1.1:8388#a\nss://{B64("aes-256-gcm:b")}@2.2.2.2:8388#b";
        var wrapped = Convert.ToBase64String(Encoding.UTF8.GetBytes(plain));

        var entries = SubscriptionParser.Parse(wrapped);

        Assert.Equal(2, entries.Count);
        Assert.Equal(new[] { "a", "b" }, entries.Select(e => e.Name));
        Assert.All(entries, e => Assert.True(e.Usable, e.Unsupported));
    }

    // ---- 代理池行 ----

    [Fact]
    public void Socks5PoolLineBecomesPlainProxyRecord()
    {
        var entry = Assert.Single(SubscriptionParser.Parse("socks5://alice:s3cret@10.0.0.5:1080#%E5%87%BA%E5%8F%A3"));

        Assert.True(entry.Usable, entry.Unsupported);
        Assert.Null(entry.Node);
        Assert.Equal(ProxyKind.Socks5, entry.Proxy!.Kind);
        Assert.Equal("10.0.0.5", entry.Proxy.Host);
        Assert.Equal(1080, entry.Proxy.Port);
        Assert.Equal("alice", entry.Proxy.User);
        Assert.Equal("s3cret", entry.Proxy.ReadPassword());
        Assert.Equal("出口", entry.Name);
    }

    [Fact]
    public void HttpPoolLineKeepsIpv6Host()
    {
        var entry = Assert.Single(SubscriptionParser.Parse("http://u:p@[2001:db8::1]:8080"));

        Assert.Equal(ProxyKind.Http, entry.Proxy!.Kind);
        Assert.Equal("2001:db8::1", entry.Proxy.Host);
        Assert.Equal(8080, entry.Proxy.Port);
    }

    [Fact]
    public void BareHostPortUserPassIsNotGuessed()
    {
        // 裸的 host:port:user:pass 与 IPv6、链接残片都长得像,猜错会把用户导到别的机器上。
        Assert.Empty(SubscriptionParser.Parse("1.2.3.4:1080:user:pass"));
    }

    // ---- 其它 ----

    [Fact]
    public void MaskedLineHidesCredentials()
    {
        var masked = SubscriptionParser.Mask("trojan://topsecret@host.example.com:443#x");

        Assert.DoesNotContain("topsecret", masked);
        Assert.Contains("***", masked);
        Assert.Contains("host.example.com:443", masked);
    }

    [Fact]
    public void EmptyOrGarbageYieldsNoEntries()
    {
        Assert.Empty(SubscriptionParser.Parse(""));
        Assert.Empty(SubscriptionParser.Parse("   \n\t \n"));
        Assert.Empty(SubscriptionParser.Parse("hello world"));
    }

    /// <summary>base64(URL-safe,去掉 padding),与机场给的分享链接一致。</summary>
    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');
}
