using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TalosDesk.Tunnel;

// 单个 Hysteria2 节点拨号:建隧道 → 向目标发明文 HTTP → 打印状态行。
// 目的是把「混淆这一层到底通没通」与 QUIC/H3/认证分层看出来:
// 认证不过会报 HTTP 状态,QUIC 不过会报握手失败,混淆不对则表现为握手超时。
//
// 参数全走环境变量,免得口令落进命令行历史或日志。
Console.OutputEncoding = Encoding.UTF8;

// 协议层已移入 Core:平台相关能力需先注册 Windows 平台实现(幂等)。
TalosDesk.PlatformSupport.WindowsPlatform.RegisterCoreServices();

var server = Require("HY2_SERVER");
var port = int.Parse(Require("HY2_PORT"));
var auth = Require("HY2_AUTH");
var sni = Environment.GetEnvironmentVariable("HY2_SNI") ?? server;
var insecure = (Environment.GetEnvironmentVariable("HY2_INSECURE") ?? "1") == "1";
var obfs = Environment.GetEnvironmentVariable("HY2_OBFS") ?? "";
var obfsPassword = Environment.GetEnvironmentVariable("HY2_OBFS_PASS") ?? "";
// 归一化规则照搬参考实现的 normalizeCertHash:去掉 ":" 与 "-"、转小写。
var pin = (Environment.GetEnvironmentVariable("HY2_PIN") ?? "")
    .Replace(":", "").Replace("-", "").Trim().ToLowerInvariant();
var target = Environment.GetEnvironmentVariable("HY2_TARGET") ?? "www.gstatic.com";
var targetPort = int.Parse(Environment.GetEnvironmentVariable("HY2_TARGET_PORT") ?? "80");
// GET 用于看「多条 STREAM 包一起发」时的表现:HEAD 只有一个包,
// 测不到在途窗口与丢包重传;GET 一个大页面能跑出几十个包。
var method = Environment.GetEnvironmentVariable("HY2_METHOD") ?? "HEAD";
var path = Environment.GetEnvironmentVariable("HY2_PATH") ?? "/";

var node = new TunnelNode
{
    Name = "probe",
    Protocol = TunnelProtocol.Hysteria2,
    Server = server,
    Port = port,
    Sni = sni,
    AllowInsecure = insecure,
    Obfs = obfs,
    PinSha256 = pin,
};
node.WritePassword(auth);
if (obfsPassword.Length > 0)
    node.WriteObfsPassword(obfsPassword);

var problem = TunnelRules.Unusable(node);
if (problem is not null)
{
    Console.WriteLine($"节点不可用: {problem}");
    return 2;
}

Console.WriteLine($"节点: {server}:{port} sni={sni} insecure={insecure} pin={(pin.Length == 0 ? "(无)" : pin)} obfs={obfs} 目标={target}:{targetPort}");

var watch = Stopwatch.StartNew();
try
{
    var tunnel = new Hysteria2Tunnel(node);
    await using var stream = (Stream)await tunnel.OpenAsync(target, targetPort, CancellationToken.None);
    var handshake = watch.ElapsedMilliseconds;

    var request = Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: {target}\r\nConnection: close\r\n\r\n");
    await stream.WriteAsync(request);
    await stream.FlushAsync();

    var buffer = new byte[16 * 1024];
    var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
    var line = read > 0
        ? Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0]
        : "(隧道通了,但没读到状态行)";

    Console.WriteLine($"OK   QUIC+认证+TCP {handshake}ms,回程 {watch.ElapsedMilliseconds - handshake}ms");
    Console.WriteLine($"     目标站回: {line}");

    if (method == "GET")
    {
        // 读到 EOF 或封顶:确认「上百个包连发」不会把连接拖死或丢字节。
        long total = read;
        const long Cap = 512 * 1024;
        while (total < Cap)
        {
            var n = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            if (n == 0)
                break;
            total += n;
        }

        Console.WriteLine($"     正文: {total}B({(total >= Cap ? "已截断" : "读到 EOF")})");
    }

    // 把服务端证书的指纹也打出来:自签服务器要写 pinSHA256 时,这个值可以直接用。
    if (tunnel.ServerCertificate is { } certificate)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
        Console.WriteLine($"     服务端证书 SHA-256: {fingerprint}");
        // 公钥类型决定走哪条签名校验分支;自签证书是 ECDSA/RSA/Ed25519 时排障要知道是哪一种。
        Console.WriteLine($"     证书主体: {certificate.Subject} 公钥={certificate.PublicKey.Oid.FriendlyName} 签名={certificate.SignatureAlgorithm.FriendlyName}");
    }

    return 0;
}
catch (Exception ex)
{
    Console.WriteLine($"FAIL {ex.GetType().Name}: {ex.Message}");
    return 1;
}

static string Require(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"缺环境变量 {name}");
