using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using TalosDesk;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using TalosDesk.Tunnel;

// 订阅验收探针:拉一份真实订阅 → 解析统计 → 每种协议挑一条真的拨到公网。
// 用法:Powershell 里 $env:TALOS_SUB_URL='https://...'; dotnet run -c Release
//
// 【为什么不打印原始链接与节点】订阅地址里的 token 就是机场账号凭据,
// 节点行里也有口令。这里只输出协议 + 打码地址 + 连通性。

Console.OutputEncoding = Encoding.UTF8;

// 探针的日志也和产品隔离:不往用户真实日志里塞调试输出。
AppLog.Redirect(Path.Combine(Path.GetTempPath(), "talos-subprobe.log"));

var url = Environment.GetEnvironmentVariable("TALOS_SUB_URL");
if (string.IsNullOrWhiteSpace(url))
{
    Console.WriteLine("先设环境变量 TALOS_SUB_URL(订阅地址)");
    return 2;
}

List<SubscriptionEntry> entries;
try
{
    entries = await SubscriptionSync.FetchEntriesAsync(url, CancellationToken.None);
}
catch (Exception ex)
{
    Console.WriteLine($"拉取/解析失败: {ex.GetType().Name}: {ex.Message}");
    return 1;
}

var usable = entries.Where(e => e.Usable).ToList();
Console.WriteLine($"== 解析结果:共 {entries.Count} 条,可用 {usable.Count} 条 ==");
foreach (var group in entries.GroupBy(e => string.IsNullOrEmpty(e.RawType) ? "(未知)" : e.RawType).OrderByDescending(g => g.Count()))
    Console.WriteLine($"   {group.Key,-12} {group.Count(),3} 条,可用 {group.Count(e => e.Usable)}");

var blocked = entries.Where(e => !e.Usable).GroupBy(e => e.Unsupported ?? "").OrderByDescending(g => g.Count());
foreach (var group in blocked)
    Console.WriteLine($"   不可用 {group.Count(),3} 条 —— {group.Key}");

if (usable.Count == 0)
{
    Console.WriteLine("没有可用节点,跳过拨号。");
    return 1;
}

// 每种协议挑前三条(机场常混着坏节点),目标用 gstatic 的 443:能完成 TLS 握手
// 就说明隧道真的把字节送到了公网,而不是只把 TCP 连上。
const string Target = "www.gstatic.com";
var picked = usable.GroupBy(e => e.Node!.Protocol)
    .Select(g => g.Take(3).ToList())
    .ToList();

Console.WriteLine();
Console.WriteLine("== 直连对照(证明本机本身能上外网)==");
var direct = await ProbeAsync(null, Target);
Console.WriteLine($"   {(direct.Ok ? "OK  " : "失败")} 直连 {direct.Millis}ms  {direct.Detail}");

// 节点只说了 443,没说一定要哪个 TLS 版本。本机默认协商不出 1.3 时
// 1.3-only 的伪装站点会回 ProtocolVersion alert —— 先分清是环境还是我们的问题。
Console.WriteLine();
Console.WriteLine("== 本机 TLS 能力 / 节点接受的版本 ==");
var probeNode = picked[0][0].Node!;
var probeSni = probeNode.Sni.Length > 0 ? probeNode.Sni : probeNode.Server;
foreach (var (versionName, version) in new[] { ("TLS1.2", SslProtocols.Tls12), ("TLS1.3", SslProtocols.Tls13) })
{
    try
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(probeNode.Server, probeNode.Port);
        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = probeSni,
            EnabledSslProtocols = version,
        });
        Console.WriteLine($"   {versionName}: OK {ssl.SslProtocol}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"   {versionName}: FAIL {ex.GetType().Name}: {Chain(ex)}");
    }
}

// Schannel 给不出 TLS1.3 时,换成 BouncyCastle 自带实现再试一次同一个节点:
// 能过就说明「SslStream 失败 → BC 兜底」这个方案在产品里可行。
Console.WriteLine();
Console.WriteLine("== BouncyCastle TLS 直连同一节点(绕开 Schannel)==");
try
{
    var line = await Task.Run(() =>
    {
        using var tcp = new TcpClient();
        tcp.Connect(probeNode.Server, probeNode.Port);
        using var bc = SubProbe.BcTls.Connect(tcp.GetStream(), probeSni);
        var head = Encoding.ASCII.GetBytes($"HEAD /generate_204 HTTP/1.1\r\nHost: {Target}\r\nConnection: close\r\n\r\n");
        bc.Write(head, 0, head.Length);
        bc.Flush();
        var buffer = new byte[512];
        var read = bc.Read(buffer, 0, buffer.Length);
        return read > 0
            ? Encoding.ASCII.GetString(buffer, 0, read).Split('\r')[0]
            : "(握手成功但没读到状态行)";
    }).WaitAsync(TimeSpan.FromSeconds(30));
    Console.WriteLine($"   BC TLS: OK {line}");
}
catch (Exception ex)
{
    Console.WriteLine($"   BC TLS: FAIL {ex.GetType().Name}: {Chain(ex)}");
}

Console.WriteLine();
Console.WriteLine($"== 逐协议拨号 → {Target}:443 ==");
var pass = 0;
var total = 0;
foreach (var group in picked)
{
    var okCount = 0;
    foreach (var entry in group)
    {
        var proxy = new ProxyRecord
        {
            Name = entry.Name,
            Kind = ProxyKind.Tunnel,
            Node = entry.Node!.Clone(),
        };

        var label = $"{entry.Node.ProtocolName,-7} {entry.Endpoint,-24} {entry.Node.TransportName,-8}";
        var result = await ProbeAsync(proxy, Target);
        total++;
        if (result.Ok)
        {
            okCount++;
            pass++;
        }

        Console.WriteLine($"   {(result.Ok ? "OK  " : "失败")} {label} {result.Millis,5}ms  {result.Detail}");
        if (!result.Ok)
        {
            Console.WriteLine($"        节点参数: {Describe(entry.Node)}");
            Console.WriteLine($"        原始行(已打码): {entry.RawLine}");
        }
    }

    Console.WriteLine($"   -- {group[0].Node!.ProtocolName}: {okCount}/{group.Count} 条拨通");
}

Console.WriteLine();
Console.WriteLine($"== 汇总:{pass}/{total} 条节点拨通 ==");

// 产品的隧道层现在一律用内置 TLS:这一轮跑的就是最终形态。
Console.WriteLine();
Console.WriteLine("== 同一批节点走内置 TLS 再跑(WS/VLESS 是产品代码) ==");
var bcPass = 0;
var bcTotal = 0;
try
{
    foreach (var entry in picked.SelectMany(g => g))
    {
        var proxy = new ProxyRecord
        {
            Name = entry.Name,
            Kind = ProxyKind.Tunnel,
            Node = entry.Node!.Clone(),
        };

        var result = await ProbeAsync(proxy, Target);
        bcTotal++;
        if (result.Ok)
        {
            bcPass++;
        }

        Console.WriteLine($"   {(result.Ok ? "OK  " : "失败")} {entry.Node.ProtocolName,-7} {entry.Endpoint,-24} {result.Millis,5}ms  {result.Detail}");
    }
}
catch (Exception ex)
{
    Console.WriteLine($"   内置 TLS 轮失败: {ex.GetType().Name}: {Chain(ex)}");
}

Console.WriteLine($"   -- 内置 TLS 汇总:{bcPass}/{bcTotal} 条拨通");

// 上面那轮在隧道里又套了一层 SslStream(到 gstatic)。如果帧错乱,
// 分不清是隧道坏了还是「隧道里的 SslStream 读 BC 流」坏了。
// 跑到 80 端口发明文 HTTP:能读到状态行就证明 WS + VLESS 本身是通的。
Console.WriteLine();
Console.WriteLine("== 内置 TLS 之上发明文 HTTP(不套内层 TLS,验隧道本身) ==");
const string PlainHost = "example.com";
try
{
    var first = picked[0][0];
    var proxy = new ProxyRecord
    {
        Name = first.Name,
        Kind = ProxyKind.Tunnel,
        Node = first.Node!.Clone(),
    };

    var plain = await ProbePlainAsync(proxy, PlainHost, 80);
    Console.WriteLine($"   {(plain.Ok ? "OK  " : "失败")} {PlainHost}:80   {plain.Millis,5}ms  {plain.Detail}");

    // 80 能通只证明「有东西回了 HTTP」。再试另一个域名、以及向 443 乱发明文 ——
    // 三者回的东西不一样,就能看出到底是目标站回的、还是 CDN 自己回的。
    foreach (var (probeHost, probePort) in new[] { ("www.gstatic.com", 80), ("www.gstatic.com", 443) })
    {
        var another = await ProbePlainAsync(proxy, probeHost, probePort);
        Console.WriteLine($"   {(another.Ok ? "OK  " : "失败")} {probeHost}:{probePort,-4} {another.Millis,5}ms  {another.Detail}");
    }
}
catch (Exception ex)
{
    Console.WriteLine($"   明文探测失败: {ex.GetType().Name}: {Chain(ex)}");
}

// SslStream 报「帧长度非法」时,要么对方回的不是 TLS,要么我们拆帧拆坏了。
// 把 SslStream 从隧道里读到的前 64 字节原样打出来,两者一眼可分。
Console.WriteLine();
Console.WriteLine("== 隧道里套 SslStream:失败时把对方回的前 64 字节打出来 ==");
try
{
    var teeEntry = picked[0][0];
    var teeProxy = new ProxyRecord
    {
        Name = teeEntry.Name,
        Kind = ProxyKind.Tunnel,
        Node = teeEntry.Node!.Clone(),
    };

    using var teeLink = ProxyConnector.Connect("www.gstatic.com", 443, TimeSpan.FromSeconds(20), teeProxy);
    using var tee = new TeeStream(teeLink.Stream);
    using var teeSsl = new SslStream(tee, leaveInnerStreamOpen: true);
    try
    {
        await teeSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "www.gstatic.com" });
        Console.WriteLine($"   OK {teeSsl.SslProtocol}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"   握手失败: {ex.GetType().Name}: {Chain(ex)}");
        Console.WriteLine($"   对方回的前 64 字节: {tee.Seen}");
    }
}
catch (Exception ex)
{
    Console.WriteLine($"   对试失败: {ex.GetType().Name}: {Chain(ex)}");
}

// 同一份订阅,服务端按 UA 给两种格式:冒充 clash 拿到 Clash 配置,
// 不冒充拿到 base64 分享链接列表。URI 那条能通而 Clash 那条不通,
// 就说明问题在我们的 Clash 解析(字段漏了),而不是协议实现。
Console.WriteLine();
Console.WriteLine("== URI 形式的同一个节点重拨(对照 Clash 解析) ==");
try
{
    using var http = new HttpClient();
    http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
    var text = await http.GetStringAsync(url);
    var uriEntries = SubscriptionParser.Parse(text).Where(e => e.Usable).ToList();
    Console.WriteLine($"   URI 形式解析出 {uriEntries.Count} 条可用");

    // 两种来源（Clash 配置 / 分享链接）应当解析出完全相同的字段。
    // 不一致就是某一种解析漏了东西 —— 而不是服务端不认。
    var clashFirst = usable.First(e => e.Node!.Protocol == TunnelProtocol.Vless).Node!;
    var uriFirst = uriEntries.First(e => e.Node!.Protocol == TunnelProtocol.Vless).Node!;
    Console.WriteLine($"   uuid 一致={clashFirst.Uuid == uriFirst.Uuid} 「{Short(clashFirst.Uuid)}」/「{Short(uriFirst.Uuid)}」");
    Console.WriteLine($"   path 「{clashFirst.Path}」|「{uriFirst.Path}」  host 「{clashFirst.HostHeader}」|「{uriFirst.HostHeader}」");
    Console.WriteLine($"   tls={clashFirst.UseTls}/{uriFirst.UseTls}  传输={clashFirst.TransportName}/{uriFirst.TransportName}  flow=「{clashFirst.Method}」|「{uriFirst.Method}」");

    foreach (var entry in uriEntries.Take(3))
    {
        var proxy = new ProxyRecord
        {
            Name = entry.Name,
            Kind = ProxyKind.Tunnel,
            Node = entry.Node!.Clone(),
        };

        var r = await ProbeAsync(proxy, Target);
        Console.WriteLine($"   {(r.Ok ? "OK  " : "失败")} {entry.Node.ProtocolName,-7} {entry.Endpoint,-24} {r.Millis,5}ms  {r.Detail}");
    }
}
catch (Exception ex)
{
    Console.WriteLine($"   URI 对照失败: {ex.GetType().Name}: {Chain(ex)}");
}

// WS 101 之后先什么都不发:服务端自己关 → 与本机数据无关(CF/节点策略);
// 它安静地等 → 关闭是我们发的东西引起的(VLESS 头/帧)。
Console.WriteLine();
Console.WriteLine("== WS 升级后先不说话:服务端会不会自己关 ==");
var idleEntry = picked[0][0];
try
{
    using var tcp = new TcpClient();
    await tcp.ConnectAsync(idleEntry.Node!.Server, idleEntry.Node.Port);
    using var tls = SubProbe.BcTls.Connect(tcp.GetStream(), idleEntry.Node.Sni);
    using var ws = await WebSocketClientStream.ConnectAsync(tls, idleEntry.Node, CancellationToken.None);
    Console.WriteLine("   WS 101 成功,静默等 3 秒…");

    using var idle = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    try
    {
        var buf = new byte[64];
        var n = await ws.ReadAsync(buf.AsMemory(), idle.Token);
        Console.WriteLine(n == 0
            ? "   对端先关了(EOF):不是我们发错东西"
            : $"   读到 {n} 字节: {Convert.ToHexString(buf, 0, Math.Min(n, 32))}");
    }
    catch (OperationCanceledException) when (idle.IsCancellationRequested)
    {
        Console.WriteLine("   3 秒内没有任何字节 —— 它在等我们写数据");
    }
}
catch (Exception ex)
{
    Console.WriteLine($"   失败: {ex.GetType().Name}: {Chain(ex)}");
}

// 用一个公开的 WS echo 服务验证我们的帧编解码(不经过任何节点):
// 能收到回显,就说明“发 VLESS 头被服务端关闭”不是我们帧写错了。
Console.WriteLine();
Console.WriteLine("== 公开 WS echo 验证帧实现(直连,不经节点) ==");
try
{
    var echo = new TunnelNode
    {
        Server = "ws.postman-echo.com",
        Port = 443,
        UseTls = true,
        Sni = "ws.postman-echo.com",
        Transport = TunnelTransport.WebSocket,
        Path = "/raw",
    };

    using var tcp = new TcpClient();
    await tcp.ConnectAsync(echo.Server, echo.Port);
    using var ssl = new SslStream(tcp.GetStream());
    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = echo.Sni });
    using var ws = await WebSocketClientStream.ConnectAsync(ssl, echo, CancellationToken.None);

    var hello = Encoding.UTF8.GetBytes("hello-talos");
    await ws.WriteAsync(hello);
    var buf = new byte[256];
    using var echoCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var n = await ws.ReadAsync(buf.AsMemory(), echoCts.Token);
    var back = Encoding.UTF8.GetString(buf, 0, n);
    Console.WriteLine($"   {(back == "hello-talos" ? "OK  " : "异常")} 回显 {n} 字节: {back}");
}
catch (Exception ex)
{
    Console.WriteLine($"   失败: {ex.GetType().Name}: {Chain(ex)}");
}

// 最可靠的一步:本地自己当服务端,把收到的帧解出来再回显。
// 两端都是可控的,能精确定位究竟是掩码、长度还是 opcode 写错了。
Console.WriteLine();
Console.WriteLine("== 本地回环服务端:字节级验证 WS 帧 ==");
try
{
    var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    var loopPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

    var serverTask = Task.Run(async () =>
    {
        using var conn = await listener.AcceptTcpClientAsync();
        var s = conn.GetStream();

        var head = new List<byte>();
        var one = new byte[1];
        while (head.Count < 8192)
        {
            if (await s.ReadAsync(one.AsMemory()) == 0)
                return "服务端:请求头中途断开";
            head.Add(one[0]);
            if (head.Count >= 4 && head[^1] == (byte)'\n' && head[^2] == (byte)'\r'
                && head[^3] == (byte)'\n' && head[^4] == (byte)'\r')
                break;
        }

        var headText = Encoding.ASCII.GetString(head.ToArray());
        var keyLine = headText.Split("\r\n")
            .FirstOrDefault(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase));
        if (keyLine is null)
            return "服务端:没有 Sec-WebSocket-Key 头";
        var key = keyLine[(keyLine.IndexOf(':') + 1)..].Trim();

        var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(
            Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var reply = Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
        await s.WriteAsync(reply);
        await s.FlushAsync();

        var h = new byte[2];
        if (!await ReadExactAsync(s, h))
            return "服务端:帧头没读到";
        var op = h[0] & 0x0F;
        var masked = (h[1] & 0x80) != 0;
        var len = (long)(h[1] & 0x7F);
        if (len == 126)
        {
            var e2 = new byte[2];
            if (!await ReadExactAsync(s, e2)) return "服务端:长度没读到";
            len = (e2[0] << 8) | e2[1];
            len = (short)len;
        }

        var maskKey = new byte[4];
        if (masked && !await ReadExactAsync(s, maskKey))
            return "服务端:掩码没读到";

        var payload = new byte[len];
        if (len > 0 && !await ReadExactAsync(s, payload))
            return "服务端:载荷没读到";
        if (masked)
            for (var i = 0; i < payload.Length; i++)
                payload[i] ^= maskKey[i & 3];

        var text = Encoding.UTF8.GetString(payload);

        var outFrame = new byte[2 + payload.Length];
        outFrame[0] = (byte)(0x80 | op);
        outFrame[1] = (byte)payload.Length;
        payload.CopyTo(outFrame, 2);
        await s.WriteAsync(outFrame);
        await s.FlushAsync();

        return $"服务端:opcode=0x{op:X} masked={masked} len={payload.Length} 收到「{text}」";
    });

    var loopNode = new TunnelNode
    {
        Server = "127.0.0.1",
        Port = loopPort,
        Transport = TunnelTransport.WebSocket,
        Path = "/",
        UseTls = false,
    };

    using var loopTcp = new TcpClient();
    await loopTcp.ConnectAsync("127.0.0.1", loopPort);
    using (var loopWs = await WebSocketClientStream.ConnectAsync(loopTcp.GetStream(), loopNode, CancellationToken.None))
    {
        await loopWs.WriteAsync(Encoding.UTF8.GetBytes("hello-talos"));
        var back = new byte[64];
        using var rcts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var rn = await loopWs.ReadAsync(back.AsMemory(), rcts.Token);
        Console.WriteLine($"   客户端收到回显: {Encoding.UTF8.GetString(back, 0, rn)}");
    }

    Console.WriteLine("   " + await serverTask.WaitAsync(TimeSpan.FromSeconds(5)));
    listener.Stop();
}
catch (Exception ex)
{
    Console.WriteLine($"   失败: {ex.GetType().Name}: {Chain(ex)}");
}

// == 自研 HTTP 客户端验收 ==
// 这一段跑的是产品代码(BuiltInHttpHandler):隧道 → 内置 TLS → 自研 HTTP/1.1。
// 它证明的不只是「能连」,而是「目标站的 TLS 由我们自己的实现谈下来」——
// 系统栈只到 1.2 的机器上,这一步也能谈到 1.3。
Console.WriteLine();
Console.WriteLine("== 自研 HTTP 客户端(产品路径):真实 HTTPS 请求 ==");
var httpPass = 0;
var httpTotal = 0;
foreach (var entry in picked.SelectMany(g => g).Take(3))
{
    var proxyForHttp = new ProxyRecord
    {
        Name = entry.Name,
        Kind = ProxyKind.Tunnel,
        Node = entry.Node!.Clone(),
    };

    var watch = Stopwatch.StartNew();
    httpTotal++;
    try
    {
        using var handler = new BuiltInHttpHandler(proxyForHttp);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        using var response = await client.GetAsync("https://www.gstatic.com/generate_204");
        httpPass++;
        Console.WriteLine(
            $"   OK   {entry.Endpoint,-24} {(int)response.StatusCode} {response.ReasonPhrase} {watch.ElapsedMilliseconds}ms");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"   失败 {entry.Endpoint,-24} {ex.GetType().Name}: {Chain(ex)}");
    }
}

Console.WriteLine($"   -- 自研 HTTP 汇总:{httpPass}/{httpTotal} 条凭产品客户端拿到 HTTPS 响应");

AppLog.Flush();
Console.WriteLine();
Console.WriteLine("== 探针日志尾部(不包含凭据)==");
var logPath = Path.Combine(Path.GetTempPath(), "talos-subprobe.log");
if (File.Exists(logPath))
{
    // AppLog 手里握着写句柄,读时必须允许共享写入。
    using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    using var reader = new StreamReader(fs, Encoding.UTF8);
    var tail = new List<string>();
    while (reader.ReadLine() is { } logLine)
    {
        tail.Add(logLine);
        if (tail.Count > 30)
            tail.RemoveAt(0);
    }

    foreach (var logLine in tail)
        Console.WriteLine("   " + logLine);
}
else
{
    Console.WriteLine($"   (这次没有写日志: {logPath})");
}

return pass > 0 ? 0 : 1;

// ---- 一次拨号:建路 → TLS 握手 → 发一个 HEAD ----

static async Task<(bool Ok, long Millis, string Detail)> ProbeAsync(ProxyRecord? proxy, string host)
{
    var watch = Stopwatch.StartNew();
    try
    {
        using var link = ProxyConnector.Connect(host, 443, TimeSpan.FromSeconds(20), proxy);
        using var ssl = new SslStream(link.Stream, leaveInnerStreamOpen: true);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host });

        var head = Encoding.ASCII.GetBytes($"HEAD /generate_204 HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n");
        await ssl.WriteAsync(head);
        await ssl.FlushAsync();

        var buffer = new byte[512];
        var read = await ssl.ReadAsync(buffer);
        var status = read > 0
            ? Encoding.ASCII.GetString(buffer, 0, read).Split('\r')[0]
            : "(握手成功但没读到状态行)";

        return (true, watch.ElapsedMilliseconds, $"{ssl.SslProtocol} {status}");
    }
    catch (Exception ex)
    {
        var reason = ex is OperationCanceledException or TimeoutException
            ? "超时"
            : $"{ex.GetType().Name}: {Chain(ex)}";
        return (false, watch.ElapsedMilliseconds, reason);
    }
}

static async Task<bool> ReadExactAsync(Stream s, byte[] buffer)
{
    var read = 0;
    while (read < buffer.Length)
    {
        var n = await s.ReadAsync(buffer.AsMemory(read));
        if (n == 0)
            return false;
        read += n;
    }

    return true;
}

/// 凭据只露首尾四位,既能比对又不整条落到屏幕上。
static string Short(string s) => s.Length <= 8 ? "***" : $"{s[..4]}…{s[^4..]}";

/// 隧道里发一个明文 HTTP 请求(不套内层 TLS)。
static async Task<(bool Ok, long Millis, string Detail)> ProbePlainAsync(ProxyRecord? proxy, string host, int port)
{
    var watch = Stopwatch.StartNew();
    try
    {
        using var link = ProxyConnector.Connect(host, port, TimeSpan.FromSeconds(20), proxy);
        var req = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n");
        await link.Stream.WriteAsync(req);
        await link.Stream.FlushAsync();

        var buffer = new byte[512];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var read = await link.Stream.ReadAsync(buffer.AsMemory(), cts.Token);
        if (read == 0)
            return (false, watch.ElapsedMilliseconds, "(写成功但没读到应答)");

        var text = Encoding.UTF8.GetString(buffer, 0, read);
        var status = text.Split('\r')[0];
        // 把正文里的可打印字符也带出来:分不清「200 是目标站回的」还是
        // 「CDN 自己回的」时,这一小段一眼就能看出来。
        var peek = new string(text.Where(c => c is >= ' ' and < (char)127).Take(60).ToArray());

        return (status.StartsWith("HTTP/1.", StringComparison.Ordinal), watch.ElapsedMilliseconds, $"{status} | {peek}");
    }
    catch (Exception ex)
    {
        return (false, watch.ElapsedMilliseconds, $"{ex.GetType().Name}: {Chain(ex)}");
    }
}

/// 节点参数摘要(不含 UUID / 口令)。
static string Describe(TunnelNode node) =>
    $"传输={node.TransportName} tls={node.UseTls} sni='{node.Sni}' host='{node.HostHeader}' " +
    $"path='{node.Path}' service='{node.ServiceName}' alpn='{node.Alpn}' insecure={node.AllowInsecure} flow='{node.Method}'";

static string Chain(Exception ex)
{
    var text = ex.Message;
    for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
        text += " << " + inner.Message;
    return text;
}

/// <summary>
/// 只做一件事:把第一个读者看到的字节记下来。
/// 握手报「帧长度非法」时,这几十个字节能直接区分「对方回的不是 TLS」与「我们拆帧拆坏了」。
/// </summary>
sealed class TeeStream(Stream inner) : Stream
{
    private readonly MemoryStream _seen = new();

    public string Seen => Convert.ToHexString(_seen.ToArray().AsSpan(0, (int)Math.Min(_seen.Length, 64)));

    private void Track(ReadOnlySpan<byte> got)
    {
        var room = 64 - (int)_seen.Length;
        if (room > 0)
            _seen.Write(got[..Math.Min(room, got.Length)]);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, count);
        Track(buffer.AsSpan(offset, n));
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
        Track(buffer.Span[..n]);
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        inner.WriteAsync(buffer, ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
