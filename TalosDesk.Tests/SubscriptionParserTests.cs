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

    /// <summary>32 字节的假公钥:解析只校验长度,不校验它是不是合法的曲线点。</summary>
    private static readonly string Pbk = Convert.ToBase64String(new byte[32]);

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
    public void VlessRealityParsesKeyShortIdAndFingerprint()
    {
        var line = $"vless://{Uuid}@v.example.com:443?security=reality" +
                   $"&pbk={Uri.EscapeDataString(Pbk)}&sid=0123456789abcdef&fp=firefox" +
                   "&sni=www.example.com#r";

        var entry = Assert.Single(SubscriptionParser.Parse(line));

        Assert.True(entry.Usable, entry.Unsupported);
        Assert.True(entry.Node!.Reality);
        Assert.Equal(32, entry.Node.RealityPublicKey!.Length);
        Assert.Equal("0123456789abcdef", entry.Node.RealityShortId);
        Assert.Equal("firefox", entry.Node.ClientFingerprint);
        Assert.Equal("www.example.com", entry.Node.Sni);
        Assert.Equal("REALITY", entry.Node.TransportName);
    }

    [Fact]
    public void VlessRealityWithBrokenPublicKeyIsReported()
    {
        // pbk 写错在拨号时的表现是「对面给了一张真证书」—— 和 shortId 写错根本区分不了,
        // 所以在导入时就把解码错误说清楚。
        var line = $"vless://{Uuid}@v.example.com:443?security=reality&pbk=abc&fp=chrome#r";

        var entry = Assert.Single(SubscriptionParser.Parse(line));

        Assert.False(entry.Usable);
        Assert.Contains("公钥", entry.Unsupported);
    }

    [Fact]
    public void ClashVlessRealityReadsRealityOpts()
    {
        var yaml = $"""
            proxies:
              - name: r1
                type: vless
                server: v.example.com
                port: 443
                uuid: {Uuid}
                tls: true
                servername: www.example.com
                network: tcp
                reality-opts:
                  public-key: {Pbk}
                  short-id: abcd
                client-fingerprint: safari
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        Assert.True(entry.Usable, entry.Unsupported);
        Assert.True(entry.Node!.Reality);
        Assert.Equal("abcd", entry.Node.RealityShortId);
        Assert.Equal("safari", entry.Node.ClientFingerprint);
        Assert.Equal("www.example.com", entry.Node.Sni);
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
    public void ClashBareDashSequenceIsReadToo()
    {
        // 第三种真实写法:短横线**自己占一行**,map 全在下面更深的缩进里。
        // 只认 "- " 开头的实现会把整份订阅读成 0 个节点 —— 而它看起来完全像
        // 正常的 YAML,没有任何报错。
        var yaml = """
            proxies:
              -
                name: 香港A1
                type: vmess
                server: a-hk-1.example.com
                port: 10887
                uuid: 11111111-2222-3333-4444-555555555555
                cipher: auto
                network: ws
                ws-opts:
                  path: /abc
                  headers:
                    Host: example.com
              -
                name: 香港A2
                type: ss
                server: a-hk-2.example.com
                port: 10888
                cipher: aes-256-gcm
                password: pw
            """;

        var entries = SubscriptionParser.Parse(yaml);

        Assert.Equal(2, entries.Count);
        Assert.Equal("香港A1", entries[0].Name);
        Assert.Equal("a-hk-1.example.com:10887", entries[0].Endpoint);
        Assert.Equal("/abc", entries[0].Node!.Path);
        Assert.Equal("example.com", entries[0].Node!.HostHeader);
        Assert.Equal("香港A2", entries[1].Name);
        Assert.Equal("a-hk-2.example.com:10888", entries[1].Endpoint);
        Assert.True(entries.All(e => e.Usable), string.Join("; ", entries.Select(e => e.Unsupported)));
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
                port: 443,5000-6000
                password: x
                sni: a.example.com
                obfs: salamander
                obfs-password: obfspass
                skip-cert-verify: true
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        // 节点本身认出来了(QUIC 栈接好后就不会再是不可用);不可用的原因要说得出是什么。
        Assert.NotNull(entry.Node);
        Assert.Equal(TunnelProtocol.Hysteria2, entry.Node!.Protocol);
        Assert.Equal(443, entry.Node.Port); // 端口跳跃写成一串时取第一个
        Assert.Equal("a.example.com", entry.Node.Sni);
        Assert.Equal("salamander", entry.Node.Obfs);
        Assert.Equal("obfspass", entry.Node.ReadObfsPassword());
        Assert.True(entry.Node.AllowInsecure);
        Assert.Equal("h3", entry.Node.Alpn);
        // 混淆已经接进 QUIC 收发(Salamander + QuicConnectOptions.Obfuscator),节点可用。
        Assert.True(entry.Usable, entry.Unsupported);
    }

    [Fact]
    public void Hysteria2UriParsesAuthSniAndObfs()
    {
        var entry = Assert.Single(SubscriptionParser.Parse(
            "hy2://user%3Apass@192.168.1.9:8443/?insecure=1&sni=h.example.com&obfs=salamander&obfs-password=ob#东京"));

        Assert.NotNull(entry.Node);
        Assert.Equal("东京", entry.Node!.Name);
        Assert.Equal("192.168.1.9", entry.Node.Server);
        Assert.Equal(8443, entry.Node.Port);
        Assert.Equal("user:pass", entry.Node.ReadPassword());
        Assert.Equal("h.example.com", entry.Node.Sni);
        Assert.True(entry.Node.AllowInsecure);
        Assert.Equal("salamander", entry.Node.Obfs);
        Assert.Equal("ob", entry.Node.ReadObfsPassword());
    }

    [Fact]
    public void Hysteria2WithoutObfsIsUsable()
    {
        var entry = Assert.Single(SubscriptionParser.Parse(
            "hysteria2://pw@1.2.3.4:443/?sni=h.example.com#东京 01"));

        // 不开混淆的节点这一版就是能用的;ALPN 没在订阅里写时默认 h3(认证靠 HTTP/3)。
        Assert.True(entry.Usable, entry.Unsupported);
        Assert.Equal("h3", entry.Node!.Alpn);
    }

    [Fact]
    public void Hysteria2UriNormalizesPinSHA256()
    {
        // 用户从浏览器/openssl 复制来的指纹常带冒号和大写 —— 不归一化就永远比不上。
        var colonized = string.Join(":", Enumerable.Repeat("AB", 32));
        var entry = Assert.Single(SubscriptionParser.Parse(
            $"hysteria2://pw@1.2.3.4:443/?insecure=1&pinSHA256={Uri.EscapeDataString(colonized)}#钉扎"));

        Assert.Equal(string.Concat(Enumerable.Repeat("ab", 32)), entry.Node!.PinSha256);
        Assert.True(entry.Usable, entry.Unsupported);
    }

    [Fact]
    public void ClashHysteria2ReadsPinSHA256()
    {
        var yaml = """
            proxies:
              - name: hy2-pin
                type: hysteria2
                server: h.example.com
                port: 443
                password: x
                skip-cert-verify: true
                pinSHA256: 0123:4567:89ab:cdef:0123:4567:89ab:cdef:0123:4567:89ab:cdef:0123:4567:89ab:cdef
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            entry.Node!.PinSha256);
        Assert.True(entry.Usable, entry.Unsupported);
    }

    [Fact]
    public void ClashHysteria2FingerprintIsTheSameValueAsPinSHA256()
    {
        // mihomo 的 fingerprint 就是叶子证书 DER 的 SHA-256,与 pinSHA256 同一个值。
        var yaml = """
            proxies:
              - name: hy2-fp
                type: hysteria2
                server: h.example.com
                port: 443
                password: x
                fingerprint: 0123:4567:89ab:cdef:0123:4567:89ab:cdef:0123:4567:89ab:cdef:0123:4567:89ab:cdef
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            entry.Node!.PinSha256);
        Assert.True(entry.Usable, entry.Unsupported);
    }

    [Fact]
    public void ClashHysteria2IgnoresAFingerprintThatIsNotACertificateHash()
    {
        // 不规范的订阅会把 fingerprint 当 uTLS 指纹写。那种值不能当 pin,
        // 但也不能因此把本来能用的节点判成不可用 —— 忽略它,回到原来的行为。
        var yaml = """
            proxies:
              - name: hy2-fp-name
                type: hysteria2
                server: h.example.com
                port: 443
                password: x
                fingerprint: chrome
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        Assert.Equal("", entry.Node!.PinSha256);
        Assert.True(entry.Usable, entry.Unsupported);
    }

    [Fact]
    public void ClashFlowStyleHysteria2KeepsSkipCertVerifyAndFingerprint()
    {
        // 真实订阅就把 hysteria2 写成一行 flow map。这里固定形状:
        // skip-cert-verify 与 fingerprint 两个字段少一个,自签节点就得多信任一次。
        var yaml = """
            proxies:
              - { name: 'hy2 flow', server: 1.2.3.4, port: 50000, ports: 50000-53000, udp: true, skip-cert-verify: true, sni: www.microsoft.com, type: hysteria2, password: x, fingerprint: 0011:2233:4455:6677:8899:aabb:ccdd:eeff:0011:2233:4455:6677:8899:aabb:ccdd:eeff }
            """;

        var entry = Assert.Single(SubscriptionParser.Parse(yaml));

        Assert.True(entry.Node!.AllowInsecure);
        Assert.Equal("00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff", entry.Node.PinSha256);
        Assert.True(entry.Usable, entry.Unsupported);
    }

    [Fact]
    public void BadPinSHA256IsReportedInsteadOfSilentlyIgnored()
    {
        var entry = Assert.Single(SubscriptionParser.Parse(
            "hysteria2://pw@1.2.3.4:443/?pinSHA256=deadbeef"));

        Assert.False(entry.Usable);
        Assert.Contains("pinSHA256", entry.Unsupported);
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
