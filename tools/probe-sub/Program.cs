using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TalosDesk;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using TalosDesk.Tunnel;

// 订阅验收探针:拉一份真实订阅 → 解析统计 → 每种协议挑一条真的拨到公网。
// 用法:Powershell 里 $env:TALOS_SUB_URL='https://...'; dotnet run -c Release
// 或者把订阅正文存成文件用 $env:TALOS_SUB_FILE 指过来 —— 订阅地址里的 token 是
// 机场账号凭据,离线文件既能少一次外发,也方便对着同一份内容反复跑。
//
// 【为什么不打印原始链接与节点】订阅地址里的 token 就是机场账号凭据,
// 节点行里也有口令。这里只输出协议 + 打码地址 + 连通性。

Console.OutputEncoding = Encoding.UTF8;

// 探针的日志也和产品隔离:不往用户真实日志里塞调试输出。
AppLog.Redirect(Path.Combine(Path.GetTempPath(), "talos-subprobe.log"));

// 协议层已移入 Core:凭据保护(DPAPI)、路径等能力需先注册 Windows 平台实现(幂等)。
TalosDesk.PlatformSupport.WindowsPlatform.RegisterCoreServices();

// ---- ClientHello 体检:把「我们自己拼出来的 ClientHello」直接发给真实站点 ----
// 设 TALOS_HELLO_SNI=<伪装域名>(可加 TALOS_HELLO_FP=ios、TALOS_HELLO_PORT=443)。
//
// 【为什么要这一档】REALITY 服务端自己从不报警,它只是把 ClientHello 原样转给伪装站点;
// 我们看到的 alert 是站点那头传回来的。所以「illegal_parameter」到底怨谁、怨哪一位,
// 绕开 REALITY 直接问站点才分得清 —— 站点回 ServerHello 就说明 ClientHello 本身合法,
// 剩下的失败才轮到认证材料(session id / AuthKey)。
var helloSni = Environment.GetEnvironmentVariable("TALOS_HELLO_SNI");
if (!string.IsNullOrWhiteSpace(helloSni))
{
    var helloFingerprint = Environment.GetEnvironmentVariable("TALOS_HELLO_FP") ?? "";
    var helloPort = int.TryParse(Environment.GetEnvironmentVariable("TALOS_HELLO_PORT"), out var parsedPort) ? parsedPort : 443;

    var helloNode = new TunnelNode
    {
        Name = "hello-probe",
        Protocol = TunnelProtocol.Vless,
        Server = helloSni,
        Port = helloPort,
        Uuid = "11111111-2222-3333-4444-555555555555",
        UseTls = true,
        Sni = helloSni,
        ClientFingerprint = helloFingerprint,
    };

    using var hello = RealityClientHello.Build(
        helloNode, RandomNumberGenerator.GetBytes(32), RealityClientHello.ParseShortId("0123456789abcdef"));

    Console.WriteLine($"ClientHello {hello.Raw.Length} 字节(模板 {Tls13Fingerprint.For(helloFingerprint).Name}),发给 {helloSni}:{helloPort}");
    if (Environment.GetEnvironmentVariable("TALOS_HELLO_DUMP") == "1")
        Console.WriteLine($"   报文 {Convert.ToHexString(hello.Raw)}");

    try
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(helloSni, helloPort).WaitAsync(TimeSpan.FromSeconds(12));
        tcp.ReceiveTimeout = 8000;

        var wire = tcp.GetStream();
        RealityTls.WriteRecord(wire, 22, hello.Raw);

        var (contentType, _, payload) = RealityTls.ReadRecord(wire);
        if (contentType == 21)
        {
            Console.WriteLine($"   <-- alert {RealityTls.AlertName(payload)}  ← ClientHello 被站点拒了");
            return 1;
        }

        if (contentType != 22 || payload.Length < 4 || payload[0] != 2)
        {
            Console.WriteLine($"   <-- 不是 ServerHello(记录类型 {contentType},握手类型 {(payload.Length > 0 ? payload[0] : -1)})");
            return 1;
        }

        // 只挑三件要紧的:是不是 HRR、选了哪个套件、key_share 用了哪个组。
        var at = 4 + 2 + 32;                                    // 头 + legacy_version + random
        at += 1 + payload[at];                                  // legacy_session_id
        var suite = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(at));
        at += 2 + 1;                                            // 套件 + 压缩方法

        var retry = payload.AsSpan(6, 8).SequenceEqual(new byte[] { 0xCF, 0x21, 0xAD, 0x74, 0xE5, 0x9A, 0x61, 0x11 });

        var extensionsEnd = at + 2 + BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(at));
        at += 2;
        ushort group = 0;
        var serverShare = Array.Empty<byte>();
        while (at + 4 <= extensionsEnd)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(at));
            var size = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(at + 2));
            if (type == 0x0033 && size >= 4 && at + 8 <= extensionsEnd)
            {
                group = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(at + 4));
                var shareLength = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(at + 6));
                serverShare = payload[(at + 8)..(at + 8 + shareLength)];
            }

            at += 4 + size;
        }

        Console.WriteLine($"   <-- 套件 0x{suite:X4},key_share 组 0x{group:X4} 长度 {serverShare.Length}"
            + (retry ? "  [HelloRetryRequest:站点不认我们报的密钥组]" : "  ← ClientHello 合法"));

        if (retry)
            return 1;

        // ---- 走完整条握手 ----
        // 只看到 ServerHello 只能说明「报文格式合法」;要证明 ML-KEM 解封装、密钥派生、
        // 转录哈希、Finished 全对,必须真把服务端的加密飞行解开并回一条 Finished。
        // 拿本地 Go TLS 服务端当对象时,这几步一旦不对,对面立刻断连。
        var messageLength = 4 + ((payload[1] << 16) | (payload[2] << 8) | payload[3]);
        var serverHello = payload[..messageLength];

        var hash = suite == 0x1302 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        var hashLength = Tls13Hash.Size(hash);
        var keyLength = Tls13TrafficKeys.KeyLengthOf(suite);

        var transcript = new Tls13Transcript(hash);
        transcript.Add(hello.Raw);
        transcript.Add(serverHello);

        var shared = hello.Agreement(group, serverShare);

        // 对面的 Go 服务端会把自己的握手交通密钥写进 keylog。同一个 ClientHello 各算一遍
        // 对上去,就能分清剩下的差异在「共享密钥顺序」「转录哈希」还是「key/iv 展开」——
        // 这三类错误在 AES 那头都是一个「解不开」。
        var oracleKeyLog = Environment.GetEnvironmentVariable("TALOS_ORACLE_KEYLOG");
        var goServerSecret = ReadOracleSecret(oracleKeyLog, hello.Random, "SERVER_HANDSHAKE_TRAFFIC_SECRET");

        (byte[] Handshake, byte[] Client, byte[] Server) Derive(byte[] secret)
        {
            var early = Tls13Hash.Extract(hash, new byte[hashLength], new byte[hashLength]);
            var derived = Tls13Hash.DeriveSecret(hash, early, "derived", ReadOnlySpan<byte>.Empty, hashLength);
            var handshake = Tls13Hash.Extract(hash, derived, secret);
            var transcriptHash = transcript.Current();
            return (handshake,
                Tls13Hash.ExpandLabel(hash, handshake, "c hs traffic", transcriptHash, hashLength),
                Tls13Hash.ExpandLabel(hash, handshake, "s hs traffic", transcriptHash, hashLength));
        }

        var chosen = Derive(shared);
        if (goServerSecret is not null)
        {
            var matches = CryptographicOperations.FixedTimeEquals(goServerSecret, chosen.Server);
            if (!matches && group == 0x11EC)
            {
                // 混合组的共享密钥是「ML-KEM ‖ X25519」。顺序只能靠对账定,不能靠猜。
                var reversed = Derive([.. shared[32..], .. shared[..32]]);
                if (CryptographicOperations.FixedTimeEquals(goServerSecret, reversed.Server))
                {
                    chosen = reversed;
                    matches = true;
                    Console.WriteLine("   ==> 共享密钥顺序反了:实际是 x25519‖mlkem");
                }
            }

            Console.WriteLine(matches
                ? "   ==> 共享密钥与转录哈希都和 Go 对上了"
                : $"   ==> s hs traffic 仍与 Go 不同(Go {Convert.ToHexString(goServerSecret)[..16]}… 我方 {Convert.ToHexString(chosen.Server)[..16]}…):转录内容有差异");
        }

        var handshakeSecret = chosen.Handshake;
        var clientHandshakeSecret = chosen.Client;
        var serverHandshakeSecret = chosen.Server;

        using var clientKeys = new Tls13TrafficKeys(hash, clientHandshakeSecret, keyLength);
        using var serverKeys = new Tls13TrafficKeys(hash, serverHandshakeSecret, keyLength);

        var pending = new List<byte>();
        while (true)
        {
            var (kind, header, body) = RealityTls.ReadRecord(wire);
            if (kind == 20)
                continue;                                       // 兼容模式的空 CCS

            if (kind == 21)
            {
                Console.WriteLine($"   <-- 加密飞行里收到 alert {RealityTls.AlertName(body)}");
                return 1;
            }

            if (kind != 23)
            {
                Console.WriteLine($"   <-- 加密飞行里出现记录类型 {kind}");
                return 1;
            }

            var plaintext = serverKeys.Open(body, header);
            if (plaintext is null)
            {
                Console.WriteLine("   ==> 服务端握手记录解不开(共享密钥或转录哈希不对)");
                return 1;
            }

            var (inner, content) = RealityTls.SplitInner(plaintext);
            if (inner != 22)
                continue;

            pending.AddRange(content);
            while (pending.Count >= 4)
            {
                var length = (pending[1] << 16) | (pending[2] << 8) | pending[3];
                if (pending.Count < 4 + length)
                    break;

                var message = pending.GetRange(0, 4 + length).ToArray();
                pending.RemoveRange(0, message.Length);
                Console.WriteLine($"       握手消息 {message[0]}({message.Length} 字节)");

                if (message[0] != 20)
                {
                    transcript.Add(message);
                    continue;
                }

                var finishedKey = Tls13Hash.ExpandLabel(hash, serverHandshakeSecret, "finished", ReadOnlySpan<byte>.Empty, hashLength);
                var expected = Tls13Hash.Hmac(hash, finishedKey, transcript.Current());
                if (!CryptographicOperations.FixedTimeEquals(expected, message.AsSpan(4)))
                {
                    Console.WriteLine("   ==> Finished 校验失败:密钥派生不对");
                    return 1;
                }

                transcript.Add(message);

                // 回客户端 Finished:服务端验过才算整条链通。
                var clientFinishedKey = Tls13Hash.ExpandLabel(hash, clientHandshakeSecret, "finished", ReadOnlySpan<byte>.Empty, hashLength);
                var verifyData = Tls13Hash.Hmac(hash, clientFinishedKey, transcript.Current());

                var inner2 = new byte[verifyData.Length + 1];
                verifyData.CopyTo(inner2, 0);
                inner2[^1] = 22;

                var recordHeader = new byte[5];
                recordHeader[0] = 23;
                recordHeader[1] = 0x03;
                recordHeader[2] = 0x03;
                BinaryPrimitives.WriteUInt16BigEndian(recordHeader.AsSpan(3), (ushort)(inner2.Length + 16));

                var sealedRecord = clientKeys.Seal(inner2, recordHeader);
                wire.Write(recordHeader, 0, recordHeader.Length);
                wire.Write(sealedRecord, 0, sealedRecord.Length);
                wire.Flush();

                Console.WriteLine("   ==> 完整握手通过:ML-KEM 解封装、密钥派生、转录哈希、Finished 全对");
                return 0;
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"   拨号/读回失败: {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

// ---- ML-KEM 交叉验算:让 Go 标准库用我们发的公钥封装,再拿我们的解封装对比 ----
// 设 TALOS_MLKEM_CHECK=<mlkem-check.exe 路径>。
//
// 【为什么必须两套实现对着算】FIPS 203 的「隐式拒绝」把「密文不合法」伪装成
// 「解出了一个值」:任何一位不一致都不会抛异常,只会得到一份错误的共享密钥。
// 唯一能分辨的办法就是同一个 ek 各算一遍。
var mlkemHelper = Environment.GetEnvironmentVariable("TALOS_MLKEM_CHECK");
if (!string.IsNullOrWhiteSpace(mlkemHelper))
{
    var checkNode = new TunnelNode
    {
        Name = "mlkem-check",
        Protocol = TunnelProtocol.Vless,
        Server = "example.com",
        Port = 443,
        Uuid = "11111111-2222-3333-4444-555555555555",
        UseTls = true,
        Sni = "example.com",
        ClientFingerprint = "ios",
    };

    using var checkHello = RealityClientHello.Build(
        checkNode, RandomNumberGenerator.GetBytes(32), RealityClientHello.ParseShortId("0123456789abcdef"));

    var (encapsulationKey, hybridPublic) = HybridShare(checkHello.Raw);
    Console.WriteLine($"封装公钥 {encapsulationKey.Length} 字节,混合组里的 X25519 公钥 {hybridPublic.Length} 字节");

    var helper = new Process
    {
        StartInfo = new ProcessStartInfo(mlkemHelper)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        },
    };
    helper.StartInfo.ArgumentList.Add(Convert.ToHexString(encapsulationKey));
    helper.Start();
    var ctHex = helper.StandardOutput.ReadLine() ?? "";
    var ssHex = helper.StandardOutput.ReadLine() ?? "";
    var helperError = helper.StandardError.ReadToEnd();
    helper.WaitForExit();

    if (helper.ExitCode != 0 || string.IsNullOrWhiteSpace(ctHex) || string.IsNullOrWhiteSpace(ssHex))
    {
        Console.WriteLine($"   ==> Go 侧封装失败({helper.ExitCode}):{helperError.Trim()}");
        return 1;
    }

    var ciphertext = Convert.FromHexString(ctHex);
    var goSecret = Convert.FromHexString(ssHex);
    Console.WriteLine($"   Go 密文 {ciphertext.Length} 字节(hex {ctHex.Length} 字符),共享密钥 {goSecret.Length} 字节");

    var ourShared = checkHello.Agreement(0x11EC, [.. ciphertext, .. hybridPublic]);
    var ourSecret = ourShared.AsSpan(0, 32).ToArray();

    Console.WriteLine($"   Go 密文 {ciphertext.Length} 字节,Go 共享密钥 {Convert.ToHexString(goSecret)[..16]}…");
    Console.WriteLine($"   我方共享密钥 {Convert.ToHexString(ourSecret)[..16]}…");
    Console.WriteLine(CryptographicOperations.FixedTimeEquals(goSecret, ourSecret)
        ? "   ==> ML-KEM 解封装与 Go 完全一致"
        : "   ==> ML-KEM 解封装与 Go 不一致:这就是记录解不开的根因");
    return CryptographicOperations.FixedTimeEquals(goSecret, ourSecret) ? 0 : 1;
}

// ---- 已导入节点的直连体检 ----
// 设 TALOS_PROXIES_FILE=<proxies.json 路径>:读本机代理设置清单,把每条隧道节点
// 按「测延迟」的直连口径拨一遍。用来分清「节点参数不对」与「跑的是旧版/套了系统代理」。
var proxiesFile = Environment.GetEnvironmentVariable("TALOS_PROXIES_FILE");
if (!string.IsNullOrWhiteSpace(proxiesFile))
{
    List<ProxyRecord> records;
    try
    {
        records = JsonSerializer.Deserialize<List<ProxyRecord>>(File.ReadAllText(proxiesFile)) ?? new();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"读代理设置失败: {ex.GetType().Name}: {ex.Message}");
        return 1;
    }

    var tunnels = records.Where(r => r.Kind == ProxyKind.Tunnel && r.Node is not null).ToList();
    // 设 TALOS_PROBE_TARGET=host:port:对每条节点连这个目标并读首行(比如 SSH 的 banner),
    // 用来分清「节点不转发这个端口」与「目标服务器/SSH 层的问题」。
    var probeTarget = Environment.GetEnvironmentVariable("TALOS_PROBE_TARGET");
    var targetParts = probeTarget?.Split(':', 2);
    var probeHost = targetParts is { Length: 2 } ? targetParts[0] : "www.gstatic.com";
    var probePort = targetParts is { Length: 2 } && int.TryParse(targetParts[1], out var parsedPort)
        ? parsedPort
        : 443;

    Console.WriteLine($"== 代理设置:{records.Count} 条,隧道节点 {tunnels.Count} 条 → {probeHost}:{probePort} ==");
    var reachable = 0;
    foreach (var record in tunnels)
    {
        var node = record.Node!;
        var dialRecord = new ProxyRecord { Kind = ProxyKind.Tunnel, Node = node };
        var result = targetParts is { Length: 2 }
            ? await ProbeBannerAsync(dialRecord, probeHost, probePort)
            : await ProbeAsync(dialRecord, probeHost);
        Console.WriteLine(
            $"   {(result.Ok ? "OK  " : "FAIL")} {node.ProtocolName,-9} {node.Endpoint,-46} " +
            $"reality={node.Reality} — {result.Detail}");
        if (result.Ok)
            reachable++;
    }

    Console.WriteLine($"== 汇总:{reachable}/{tunnels.Count} 条直连拨通 ==");
    return reachable > 0 ? 0 : 1;
}

var url = Environment.GetEnvironmentVariable("TALOS_SUB_URL");
var file = Environment.GetEnvironmentVariable("TALOS_SUB_FILE");
if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(file))
{
    Console.WriteLine("先设环境变量 TALOS_SUB_URL(订阅地址)或 TALOS_SUB_FILE(订阅正文文件)");
    return 2;
}

List<SubscriptionEntry> entries;
try
{
    entries = string.IsNullOrWhiteSpace(file)
        ? await SubscriptionSync.FetchEntriesAsync(url!, CancellationToken.None)
        : SubscriptionParser.Parse(await File.ReadAllTextAsync(file));

    if (entries.Count == 0)
        throw new InvalidOperationException("订阅内容里没认出任何节点(既不是代理配置,也不是分享链接列表)");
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
//
// 【为什么跳开 Hysteria2】它跑在 UDP 上,拿 TCP 去连那个端口只会一直等到 SYN 超时,
// 而这一段要看的是「一条真 TCP 链路上本机能谈哪个版本」,拿 QUIC 节点当样本是错的。
Console.WriteLine();
Console.WriteLine("== 本机 TLS 能力 / 节点接受的版本 ==");
var probeEntry = picked.SelectMany(g => g).FirstOrDefault(e => e.Node!.Protocol != TunnelProtocol.Hysteria2);
var probeNode = probeEntry?.Node;
var probeSni = probeNode is null ? "" : probeNode.Sni.Length > 0 ? probeNode.Sni : probeNode.Server;
if (probeNode is null)
{
    Console.WriteLine("   这份订阅里没有 TCP 系节点,跳过。");
}
foreach (var (versionName, version) in probeNode is null
    ? Array.Empty<(string, SslProtocols)>()
    : new[] { ("TLS1.2", SslProtocols.Tls12), ("TLS1.3", SslProtocols.Tls13) })
{
    try
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(probeNode!.Server, probeNode.Port).WaitAsync(TimeSpan.FromSeconds(12));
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
        tcp.Connect(probeNode!.Server, probeNode.Port);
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

// REALITY 节点单拎出来全量拨一遍:按协议分组时它们会被混在 vless 里,
// 三条一抽就可能一条都没抽到 —— 而那正是这一轮要验的东西。
var reality = usable.Where(e => e.Node!.Reality).ToList();
// 设 TALOS_VIA_SYSTEM_PROXY=1:按「经系统代理拨号」这个旧口径拨一遍 ——
// 产品里的测延迟已改为一律直连(经代理量的是两跳,REALITY 会被代理链改写目的地),
// 这个开关只用来复现/验证那个误报。
// 直连能通而经系统代理不通时,差异只可能出在那一跳。
// 设 TALOS_REALITY_RELAY=1:改走一个进程内的「直连 CONNECT 中转」——
// 与系统代理同样是 HTTP CONNECT 管道,但出口不会有第二层代理链。
var viaSystemProxy = Environment.GetEnvironmentVariable("TALOS_VIA_SYSTEM_PROXY") == "1";
var viaRelay = Environment.GetEnvironmentVariable("TALOS_REALITY_RELAY") == "1";
var relay = viaRelay ? LocalConnectRelay.Start() : null;
Console.WriteLine();
Console.WriteLine($"== REALITY 节点逐个拨号({reality.Count} 条){(relay is null ? viaSystemProxy ? " · 经系统代理" : "" : " · 经本地 CONNECT 中转")} ==");
if (reality.Count == 0)
{
    Console.WriteLine("   这份订阅里没有 REALITY 节点。");
}
foreach (var entry in reality)
{
    var dialNode = entry.Node!.Clone();
    dialNode.ViaSystemProxy = viaSystemProxy;
    var proxy = relay is { } r
        ? new ProxyRecord { Name = entry.Name, Kind = ProxyKind.Http, Host = "127.0.0.1", Port = r.Port }
        : new ProxyRecord { Name = entry.Name, Kind = ProxyKind.Tunnel, Node = dialNode };

    var result = await ProbeAsync(proxy, Target);
    Console.WriteLine($"   {(result.Ok ? "OK  " : "失败")} {entry.Endpoint,-28} {result.Millis,5}ms  {result.Detail}");
    if (!result.Ok)
        Console.WriteLine($"        节点参数: {Describe(entry.Node)}");
}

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

// 同一份订阅,服务端按 UA 给两种格式:冒充代理 UA 拿到代理配置,
// 不冒充拿到 base64 分享链接列表。URI 那条能通而代理配置那条不通,
// 就说明问题在我们的代理配置解析(字段漏了),而不是协议实现。
Console.WriteLine();
Console.WriteLine("== URI 形式的同一个节点重拨(对照代理配置解析) ==");
try
{
    using var http = new HttpClient();
    http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
    var text = await http.GetStringAsync(url);
    var uriEntries = SubscriptionParser.Parse(text).Where(e => e.Usable).ToList();
    Console.WriteLine($"   URI 形式解析出 {uriEntries.Count} 条可用");

    // 两种来源（代理配置 / 分享链接）应当解析出完全相同的字段。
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

/// 读一个明文服务(如 SSH)的首行。用来验证「节点到底有没有把连接送到这个目标端口」。
static async Task<(bool Ok, long Millis, string Detail)> ProbeBannerAsync(ProxyRecord? proxy, string host, int port)
{
    var watch = Stopwatch.StartNew();
    try
    {
        using var link = ProxyConnector.Connect(host, port, TimeSpan.FromSeconds(20), proxy);
        var buffer = new byte[512];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var read = await link.Stream.ReadAsync(buffer.AsMemory(), cts.Token);
        if (read == 0)
            return (false, watch.ElapsedMilliseconds, "(连上了,但对方一个字节都没发就关了)");

        var text = Encoding.ASCII.GetString(buffer, 0, read);
        var first = text.Split('\n')[0].TrimEnd('\r');
        // 不要求首行是 SSH:443 这类目标回的是 TLS 字节,只要读到东西就说明
        // 「节点确实把连接送到了目标端口」。
        var peek = new string(text.Where(c => c is >= ' ' and < (char)127).Take(48).ToArray());
        return (true, watch.ElapsedMilliseconds,
            first.StartsWith("SSH-", StringComparison.Ordinal) ? first : $"{read}B | {peek}");
    }
    catch (Exception ex)
    {
        var reason = ex is OperationCanceledException or TimeoutException
            ? "超时"
            : $"{ex.GetType().Name}: {Chain(ex)}";
        return (false, watch.ElapsedMilliseconds, reason);
    }
}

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
    $"path='{node.Path}' service='{node.ServiceName}' alpn='{node.Alpn}' insecure={node.AllowInsecure} pin='{Pin(node)}' flow='{node.Method}' " +
    $"reality={node.Reality} fp='{node.ClientFingerprint}' sid='{node.RealityShortId}' " +
    $"pbk='{Pbk(node)}' obfs='{node.Obfs}' obfsPw='{node.ReadObfsPassword()?.Length ?? 0}B'";

/// 证书钉扎指纹只露前 8 位:够分辨两条节点,不必把 64 位全打到日志里。
static string Pin(TunnelNode node) =>
    node.PinSha256.Length >= 8 ? $"{node.PinSha256[..8]}…" : node.PinSha256;

/// REALITY 公钥只露首尾:它本身不是凭据,但也别整条落到屏幕上。
static string Pbk(TunnelNode node)
{
    if (node.RealityPublicKey is not { Length: 32 } key)
        return "";
    var b64 = Convert.ToBase64String(key);
    return $"{b64[..6]}…{b64[^6..]}";
}

/// 从 Go 服务端写的 keylog 里挑出「和我这次 ClientHello 对应」的那条交通密钥。
/// 日志被服务端开着句柄写,所以必须以共享方式打开。
static byte[]? ReadOracleSecret(string? path, byte[] clientRandom, string label)
{
    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        return null;

    var randomHex = Convert.ToHexString(clientRandom);
    try
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split(' ');
            if (parts.Length == 3 && parts[0] == label && parts[1].Equals(randomHex, StringComparison.OrdinalIgnoreCase))
                return Convert.FromHexString(parts[2]);
        }
    }
    catch (IOException)
    {
        // 读不到就当没有对照 —— 探针不该因为日志被占用而失败。
    }

    return null;
}

static string Chain(Exception ex)
{
    var text = ex.Message;
    for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
        text += " << " + inner.Message;
    return text;
}

/// 从 ClientHello 里取出混合组(0x11EC)的封装公钥与 X25519 公钥。
/// 前 1184 字节是 ML-KEM 的 ek,后 32 字节是 X25519 公钥 —— 这也是服务端拆的分界。
static (byte[] EncapsulationKey, byte[] HybridPublic) HybridShare(byte[] clientHello)
{
    var at = 4 + 2 + 32;                                                    // 头 + legacy_version + random
    at += 1 + clientHello[at];                                              // legacy_session_id
    at += 2 + BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at));  // 套件
    at += 1 + clientHello[at];                                              // 压缩方法

    var extensionsEnd = at + 2 + BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at));
    at += 2;
    while (at + 4 <= extensionsEnd)
    {
        var type = BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at));
        var size = BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(at + 2));
        if (type == 0x0033)
        {
            var cursor = at + 4 + 2;                                        // 跳过 client_shares 的总长度
            var sharesEnd = at + 4 + size;
            while (cursor + 4 <= sharesEnd)
            {
                var group = BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(cursor));
                var length = BinaryPrimitives.ReadUInt16BigEndian(clientHello.AsSpan(cursor + 2));
                if (group == 0x11EC)
                {
                    var share = clientHello.AsSpan(cursor + 4, length).ToArray();
                    return (share[..1184], share[1184..]);
                }

                cursor += 4 + length;
            }
        }

        at += 4 + size;
    }

    throw new InvalidOperationException("ClientHello 里没有混合组的密钥份额");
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

/// <summary>
/// 进程内的 HTTP CONNECT 中转:只搬字节,出口永远直连。
/// 用来分辨「经代理流」与「经代理链」——两者都是 CONNECT,但前者没有第二层跳。
/// </summary>
sealed class LocalConnectRelay
{
    private readonly TcpListener _listener;

    private LocalConnectRelay(TcpListener listener) => _listener = listener;

    public int Port => ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;

    public static LocalConnectRelay Start()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var relay = new LocalConnectRelay(listener);
        _ = Task.Run(relay.AcceptLoopAsync);
        return relay;
    }

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (Exception) when (!_listener.Server.IsBound)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private static async Task ServeAsync(TcpClient client)
    {
        TcpClient? upstream = null;
        try
        {
            var stream = client.GetStream();
            var head = new MemoryStream();
            var one = new byte[1];
            while (head.Length < 8192)
            {
                if (await stream.ReadAsync(one).ConfigureAwait(false) == 0)
                    return;
                head.WriteByte(one[0]);
                var seen = head.GetBuffer();
                var n = (int)head.Length;
                if (n >= 4 && seen[n - 1] == (byte)'\n' && seen[n - 2] == (byte)'\r' && seen[n - 3] == (byte)'\n' && seen[n - 4] == (byte)'\r')
                    break;
            }

            var firstLine = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n", 2)[0];
            var parts = firstLine.Split(' ');
            var authority = parts.Length >= 2 ? parts[1] : "";
            var colon = authority.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(authority[(colon + 1)..], out var port))
                return;

            upstream = new TcpClient { NoDelay = true };
            await upstream.ConnectAsync(authority[..colon], port).ConfigureAwait(false);
            var up = upstream.GetStream();

            var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n");
            await stream.WriteAsync(reply).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);

            var up1 = PumpAsync(stream, up);
            var down1 = PumpAsync(up, stream);
            await Task.WhenAny(up1, down1).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 探针的中转只负责搬运,失败就让对端看到断流。
        }
        finally
        {
            try { client.Dispose(); } catch (Exception) { }
            try { upstream?.Dispose(); } catch (Exception) { }
        }
    }

    private static async Task PumpAsync(Stream from, Stream to)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buffer).ConfigureAwait(false);
                if (n == 0)
                    return;
                await to.WriteAsync(buffer.AsMemory(0, n)).ConfigureAwait(false);
                await to.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 任一侧断开就结束。
        }
    }
}
