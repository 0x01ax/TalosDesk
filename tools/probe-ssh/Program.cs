using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Ssh;

// SSH 协商探针:只做到 KEXINIT 交换就停,不认证、不建通道。
// 用途 —— 对一台不认识的公网机,先摸清它到底提供哪些 kex / hostkey / cipher / mac,
// 再决定要不要点亮 chacha20-poly1305 / umac / ETM / GCM。纯读,不依赖主工程密码实现。
//
//   原始协商 dump:      sshprobe <host> [port]
//   完整密码握手(真机验 GCM/ETM):sshprobe hs <host> [port] [cipher] [mac]
//
// 算法偏好表与 TalosDesk/Ssh/SshTransport.cs 保持一致(改那边记得改这里),
// 这样"预测协商结果"才和客户端真连时选出来的一致。

// 完整握手模式:链接真实 SshTransport,强制指定密码/MAC 后跑一次真 KEX + service 往返,
// 用一个加密轮次证明新分帧在真 OpenSSH 上字节正确。cipher/mac 走 TALOS_SSH_FORCE_* 机制。
// 协议层已移入 Core:设备清单解密(DPAPI)等能力需先注册 Windows 平台实现。
TalosDesk.PlatformSupport.WindowsPlatform.RegisterCoreServices();

if (args.Length >= 1 && args[0].Equals("hs", StringComparison.OrdinalIgnoreCase))
    return HandshakeMode(args);

// 登录模式:用真实 SshConnection 走完整登录 + 开 shell 跑一条命令(默认走经典路径,
// 可用 TALOS_SSH_FORCE_CIPHER/MAC 强制新算法验证完整会话)。读服务端 sshd 日志靠它。
if (args.Length >= 1 && args[0].Equals("login", StringComparison.OrdinalIgnoreCase))
    return LoginMode(args);

// loginstore <host> <port> [command...]:从本机设备清单取设备,DPAPI 进程内解密密码登录。
// 密码不上命令行、不进输出。配合产品代码的 [ssh-timing] 阶段日志量真机登录耗时。
if (args.Length >= 1 && args[0].Equals("loginstore", StringComparison.OrdinalIgnoreCase))
    return LoginStoreMode(args);

// 自检模式:用 RFC 8439 官方向量验证手写的 ChaCha20 / Poly1305 以及 OpenSSH chachapoly 分组封装,
// 本地全绿了才值得去公网真机重试(避免拿不稳定的链路去试错原始算法)。
if (args.Length >= 1 && args[0].Equals("selftest", StringComparison.OrdinalIgnoreCase))
    return SelfTest();

// ssh-agent 探针:连本地 agent,列举已加载密钥,并用第一把支持的密钥对一段测试数据签名,
// 只验证"agent 报文编解码 + 签名往返"是否通,不涉及远端服务器。
if (args.Length >= 1 && args[0].Equals("agent", StringComparison.OrdinalIgnoreCase))
    return AgentMode();

// mockagent <keypath> <sockpath>:起一个最小 ssh-agent 服务端(按真实线格式应答),供 SshAgentClient 连。
// 用作无管理员权限时验证 agent 协议编解码 + 真机端到端(签名用真实私钥,只是进程替代 OS agent)。
if (args.Length >= 1 && args[0].Equals("mockagent", StringComparison.OrdinalIgnoreCase))
    return MockAgentMode(args);

// agenttest <keypath>:进程内起 mock agent,SshAgentClient 列表 + 签名一次,验证报文往返结构。
if (args.Length >= 1 && args[0].Equals("agenttest", StringComparison.OrdinalIgnoreCase))
    return AgentTestMode(args);

// fwdl <host> <port> <user> <pass> <targetHost> <targetPort>:
// 真机验证 -L —— 本机监听一个临时端口,经 direct-tcpip 连到服务端视角的 targetHost:targetPort,
// 再从本地端口读目标 banner,证明数据确实过了 SSH 隧道。
if (args.Length >= 1 && args[0].Equals("fwdl", StringComparison.OrdinalIgnoreCase))
    return LocalForwardMode(args);

// fwdr <host> <port> <user> <pass>:
// 真机验证 -R —— 本地起一次性 echo 服务,让服务端 tcpip-forward 监听临时端口,
// 再另开会话连接在服务器上通过 /dev/tcp 打进去,校验回显,证明 forwarded-tcpip 通。
if (args.Length >= 1 && args[0].Equals("fwdr", StringComparison.OrdinalIgnoreCase))
    return RemoteForwardMode(args);

var host = args.Length >= 1 ? args[0] : null;
if (string.IsNullOrEmpty(host))
{
    Console.Error.WriteLine("用法: sshprobe <host> [port]  |  sshprobe hs <host> [port] [cipher] [mac]");
    return 2;
}
var port = args.Length >= 2 && int.TryParse(args[1], out var p) ? p : 22;

// ---- 与 SshTransport 同序的偏好表 ----
string[] kexAlgorithms =
{
    "curve25519-sha256", "curve25519-sha256@libssh.org",
    "ecdh-sha2-nistp256", "ecdh-sha2-nistp384", "ecdh-sha2-nistp521",
    "diffie-hellman-group14-sha256", "diffie-hellman-group14-sha1",
    "diffie-hellman-group-exchange-sha256", "diffie-hellman-group-exchange-sha1",
    "diffie-hellman-group1-sha1",
};
string[] hostKeyAlgorithms =
{
    "rsa-sha2-512", "rsa-sha2-256",
    "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521",
    "ssh-rsa", "ssh-dss", "ssh-ed25519",
};
string[] cipherAlgorithms =
{
    "aes128-ctr", "aes192-ctr", "aes256-ctr",
    "aes128-gcm@openssh.com", "aes256-gcm@openssh.com",
    "aes128-cbc", "aes192-cbc", "aes256-cbc", "3des-cbc",
    // 探针额外"想知道但不主动offer"的,chacha 单独在下面标记
};
string[] macAlgorithms =
{
    "hmac-sha2-256", "hmac-sha2-512",
    "hmac-sha2-256-etm@openssh.com", "hmac-sha2-512-etm@openssh.com",
    "hmac-sha1", "hmac-md5", "hmac-sha1-96", "hmac-md5-96",
};

using var client = new TcpClient { NoDelay = true };
var connect = client.ConnectAsync(host, port);
if (!connect.Wait(TimeSpan.FromSeconds(15)))
{
    Console.Error.WriteLine($"连接 {host}:{port} 超时");
    return 1;
}
var stream = client.GetStream();

// ---- 版本行 ----
var banner = Encoding.ASCII.GetBytes("SSH-2.0-TalosProbe_1.0\r\n");
stream.Write(banner, 0, banner.Length);
stream.Flush();

string? serverVersion = null;
for (var i = 0; i < 30; i++)
{
    var line = ReadLine(stream);
    if (line.StartsWith("SSH-", StringComparison.Ordinal))
    {
        serverVersion = line;
        break;
    }
    Console.WriteLine($"  (提示) {line}");
}
if (serverVersion is null)
{
    Console.Error.WriteLine("服务端没有版本行");
    return 1;
}
Console.WriteLine($"服务端版本: {serverVersion}");

// ---- 发我方 KEXINIT(明文) ----
WritePacket(stream, BuildKexInit(kexAlgorithms, hostKeyAlgorithms, cipherAlgorithms, macAlgorithms));

// ---- 收服务端 KEXINIT(明文) ----
var reply = ReadPacket(stream);
if (reply.Length == 0 || reply[0] != 20)
{
    Console.Error.WriteLine($"期望 KEXINIT(20),收到 {(reply.Length == 0 ? "空" : reply[0].ToString())}");
    return 1;
}

var r = new Reader(reply);
r.Skip(1);            // 消息类型
r.Skip(16);           // cookie
var srvKex = r.NameList();
var srvHostKey = r.NameList();
var srvCipherC2S = r.NameList();
var srvCipherS2C = r.NameList();
var srvMacC2S = r.NameList();
var srvMacS2C = r.NameList();
var srvCompC2S = r.NameList();
var srvCompS2C = r.NameList();
r.NameList();         // languages c2s
r.NameList();         // languages s2c
var firstFollows = r.Bool();

Console.WriteLine();
Console.WriteLine("== 服务端提供的算法 ==");
Dump("kex        ", srvKex);
Dump("hostkey    ", srvHostKey);
Dump("cipher c2s ", srvCipherC2S);
Dump("cipher s2c ", srvCipherS2C);
Dump("mac c2s    ", srvMacC2S);
Dump("mac s2c    ", srvMacS2C);
Dump("comp c2s   ", srvCompC2S);
Console.WriteLine($"  first_kex_packet_follows = {firstFollows}");

Console.WriteLine();
Console.WriteLine("== 我方默认偏好会选出的组合(预测) ==");
Console.WriteLine($"  kex     -> {Pick(kexAlgorithms, srvKex)}");
Console.WriteLine($"  hostkey -> {Pick(hostKeyAlgorithms, srvHostKey)}");
Console.WriteLine($"  cipher  -> {Pick(cipherAlgorithms, srvCipherS2C)} / {Pick(cipherAlgorithms, srvCipherC2S)} (s2c/c2s)");
Console.WriteLine($"  mac     -> {Pick(macAlgorithms, srvMacS2C)} / {Pick(macAlgorithms, srvMacC2S)} (s2c/c2s)");

Console.WriteLine();
Console.WriteLine("== 剩余缺口能力探测 ==");
Report("chacha20-poly1305@openssh.com", srvCipherS2C, srvCipherC2S);
Report("aes128-gcm@openssh.com", srvCipherS2C, srvCipherC2S);
Report("aes256-gcm@openssh.com", srvCipherS2C, srvCipherC2S);
Report("umac-64@openssh.com / umac-128...", srvMacS2C, srvMacC2S, "umac");
Report("*-etm@openssh.com", srvMacS2C, srvMacC2S, "-etm@openssh.com");
Report("curve25519-sha256", srvKex, srvKex);
Report("ecdh-sha2-nistp256", srvKex, srvKex);
Report("ssh-ed25519", srvHostKey, srvHostKey);

return 0;

// 完整握手模式实现:强制 cipher/mac → 真 KEX → 发 SERVICE_REQUEST 收 SERVICE_ACCEPT,
// 这一来一回都走新分帧,能过就说明 AEAD(GCM)或 ETM 的加解密/MAC 计算与真服务器一致。
static int HandshakeMode(string[] a)
{
    var host = a.Length >= 2 ? a[1] : null;
    if (string.IsNullOrEmpty(host))
    {
        Console.Error.WriteLine("用法: sshprobe hs <host> [port] [cipher] [mac]");
        return 2;
    }
    var port = a.Length >= 3 && int.TryParse(a[2], out var p) ? p : 22;
    var cipher = a.Length >= 4 ? a[3] : null;
    var mac = a.Length >= 5 ? a[4] : null;

    if (!string.IsNullOrEmpty(cipher)) Environment.SetEnvironmentVariable("TALOS_SSH_FORCE_CIPHER", cipher);
    if (!string.IsNullOrEmpty(mac)) Environment.SetEnvironmentVariable("TALOS_SSH_FORCE_MAC", mac);

    Console.WriteLine($"完整握手: {host}:{port}  强制 cipher={cipher ?? "(默认)"} mac={mac ?? "(默认)"}");

    using var client = new TcpClient { NoDelay = true, ReceiveTimeout = 8000 };
    try
    {
        var connect = client.ConnectAsync(host, port);
        if (!connect.Wait(TimeSpan.FromSeconds(15)))
        {
            Console.Error.WriteLine($"连接 {host}:{port} 超时");
            return 1;
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"连不上 {host}:{port} —— {ex.Message}");
        return 1;
    }

    using var transport = new SshTransport(client.GetStream()) { Log = line => Console.WriteLine("    " + line) };
    try
    {
        transport.Handshake();
        Console.WriteLine();
        Console.WriteLine($"  kex      = {transport.KexAlgorithm}");
        Console.WriteLine($"  hostkey  = {transport.HostKeyAlgorithm}  {transport.HostKey?.FingerprintSha256}");
        Console.WriteLine($"  cipher   s2c={transport.CipherServerToClient} c2s={transport.CipherClientToServer}");
        Console.WriteLine($"  mac      s2c={transport.MacServerToClient} c2s={transport.MacClientToServer}");

        // 走一个真实的加密轮次:请求 ssh-userauth 服务,期待 SERVICE_ACCEPT(6)。
        transport.WriteMessage(new SshWriter().Byte(5).String("ssh-userauth").ToArray());
        var reply = transport.ReadMessage();
        Console.WriteLine();
        if (reply.Length > 0 && reply[0] == 6)
            Console.WriteLine($"  [通过] 双向分帧正确(收到 SERVICE_ACCEPT)。cipher/mac 分帧在真机验证成功。");
        else
            Console.WriteLine($"  [注意] 收到消息类型 {(reply.Length == 0 ? "空" : reply[0].ToString())}(非 6),但握手与解密已过 —— 分帧大概率正确。");
        return 0;
    }
    catch (SshException ex)
    {
        Console.Error.WriteLine($"  [失败] {ex.Message}");
        return 1;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"  [异常] {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

// 登录模式实现:完整登录 → 开 shell → 跑命令 → 把回显打印出来。
// login <host> <port> <user> <password> <command...>   (TALOS_SSH_FORCE_CIPHER/MAC 可强制新算法)
static int LoginMode(string[] a)
{
    if (a.Length < 5)
    {
        Console.Error.WriteLine("用法: sshprobe login <host> <port> <user> <password> <command...>");
        return 2;
    }
    var host = a[1];
    var port = int.TryParse(a[2], out var pp) ? pp : 22;
    var user = a[3];
    var pass = a[4];
    var command = a.Length > 5 ? string.Join(' ', a.Skip(5)) : "";

    var options = new SshConnectOptions
    {
        Host = host,
        Port = port,
        User = user,
        Password = pass,
        VerifyHostKey = false,
        Cols = 200,
        Rows = 50,
    };
    return LoginCore(options, command);
}

static int LoginStoreMode(string[] a)
{
    if (a.Length < 3)
    {
        Console.Error.WriteLine("用法: sshprobe loginstore <host> <port> [command...]");
        return 2;
    }
    var host = a[1];
    var port = int.TryParse(a[2], out var pp) ? pp : 22;
    var command = a.Length > 3 ? string.Join(' ', a.Skip(3)) : "";

    DeviceStore.Instance.Load();
    var device = DeviceStore.Instance.Devices.FirstOrDefault(d => d.Host == host && d.Port == port);
    if (device is null)
    {
        Console.Error.WriteLine($"设备清单里没有 {host}:{port}");
        return 2;
    }

    var options = new SshConnectOptions
    {
        Host = host,
        Port = port,
        User = device.User,
        Password = DeviceStore.ReadPassword(device) ?? "",
        VerifyHostKey = false,
        Cols = 200,
        Rows = 50,
    };
    return LoginCore(options, command);
}

static int LoginCore(SshConnectOptions options, string command)
{
    var outbuf = new StringBuilder();
    var swFirst = Stopwatch.StartNew();
    var firstLogged = false;
    SshConnection? conn = null;
    try
    {
        conn = SshConnection.Open(options, bytes =>
        {
            if (!firstLogged)
            {
                firstLogged = true;
                Console.WriteLine($"    [probe-timing] first-output={swFirst.ElapsedMilliseconds}ms");
            }
            outbuf.Append(Encoding.UTF8.GetString(bytes));
        },
            line => Console.WriteLine("    " + line));
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"  [登录失败] {ex.GetType().Name}: {ex.Message}");
        return 1;
    }

    Console.WriteLine("  协商: " + conn.Negotiated);
    if (!string.IsNullOrEmpty(command))
        conn.Send(Encoding.UTF8.GetBytes(command + "\n"));
    Thread.Sleep(string.IsNullOrEmpty(command) ? 1500 : 9000);

    Console.WriteLine("==== 远端输出 ====");
    Console.WriteLine(outbuf.ToString());
    conn.Dispose();
    return 0;
}

// -L 真机验证:本地监听 → direct-tcpip → 目标。读目标 banner 判定隧道是否真的把字节带过去了。
static int LocalForwardMode(string[] a)
{
    if (a.Length < 7)
    {
        Console.Error.WriteLine("用法: sshprobe fwdl <host> <port> <user> <password> <targetHost> <targetPort>");
        return 2;
    }

    var options = new SshConnectOptions
    {
        Host = a[1],
        Port = int.TryParse(a[2], out var port) ? port : 22,
        User = a[3],
        Password = a[4],
        VerifyHostKey = false,
    };
    var targetHost = a[5];
    var targetPort = int.TryParse(a[6], out var tp) ? tp : 80;

    SshPortForwarder? forwarder = null;
    try
    {
        forwarder = SshPortForwarder.Open(options, line => Console.WriteLine("    " + line));
        Console.WriteLine("  协商: " + forwarder.Negotiated);

        var forward = forwarder.AddLocalForward("127.0.0.1", 0, targetHost, targetPort);
        Console.WriteLine($"  本地监听 127.0.0.1:{forward.ListenPort} → {targetHost}:{targetPort}");

        var banner = ReadBanner("127.0.0.1", forward.ListenPort, TimeSpan.FromSeconds(15));
        Console.WriteLine("  隧道内读到: " + banner.Replace("\r", "\\r").Replace("\n", "\\n"));

        if (!banner.StartsWith("SSH-", StringComparison.Ordinal))
        {
            Console.WriteLine("  [FAIL] 目标没有返回 SSH banner");
            return 1;
        }

        Console.WriteLine("LFORWARD_OK");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"  [失败] {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
    finally
    {
        forwarder?.Dispose();
    }
}

static string ReadBanner(string host, int port, TimeSpan timeout)
{
    using var client = new TcpClient { NoDelay = true, ReceiveTimeout = (int)timeout.TotalMilliseconds };
    client.Connect(host, port);
    using var stream = client.GetStream();

    var buffer = new byte[256];
    var text = new StringBuilder();
    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline)
    {
        var read = stream.Read(buffer, 0, buffer.Length);
        if (read <= 0)
            break;
        text.Append(Encoding.ASCII.GetString(buffer, 0, read));
        if (text.ToString().Contains('\n'))
            break;
    }

    return text.ToString().TrimEnd('\r', '\n');
}

// 判定"服务端输出里出现了独占一行的某个词"。
// 不能直接 Trim 后比较:交互式 shell 会往流里混 ANSI 控制序列(如 bracketed-paste 的
// \x1b[?2004l),它紧贴在词前面,Trim 去不掉,整行就永远比不上。先剥控制序列再比。
// 同时这行是"整行相等"而不是 Contains —— 命令行回显那一行里也含同样的词,不能用 Contains。
static bool HasLine(string text, string expected) =>
    text.Split('\n')
        .Select(line => AnsiEscapeClean(line))
        .Any(line => line == expected);

// 剥掉 ANSI 控制序列再 Trim:交互式 shell 会把这些码紧贴在输出词前面,Trim 去不掉。
static string AnsiEscapeClean(string line) =>
    System.Text.RegularExpressions.Regex.Replace(line, @"\x1B\[[0-9;?]*[a-zA-Z]|\x1B[^\[]", string.Empty).Trim();

// -R 真机验证:本地 echo 服务 ← forwarded-tcpip ← 服务端监听;再从服务器上用 /dev/tcp 打进去看回显。
static int RemoteForwardMode(string[] a)
{
    if (a.Length < 5)
    {
        Console.Error.WriteLine("用法: sshprobe fwdr <host> <port> <user> <password>");
        return 2;
    }

    var options = new SshConnectOptions
    {
        Host = a[1],
        Port = int.TryParse(a[2], out var port) ? port : 22,
        User = a[3],
        Password = a[4],
        VerifyHostKey = false,
    };

    // 一次性 echo 服务:收到什么就回 "ECHO:" + 原文,然后关连接让服务器上的 cat 收到 EOF。
    var echo = new TcpListener(IPAddress.Loopback, 0);
    echo.Start();
    var echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
    var receivedByLocal = new StringBuilder();

    var echoThread = new Thread(() =>
    {
        try
        {
            using var client = echo.AcceptTcpClient();
            using var stream = client.GetStream();
            var buffer = new byte[512];
            var read = stream.Read(buffer, 0, buffer.Length);
            var payload = Encoding.UTF8.GetString(buffer, 0, read);
            receivedByLocal.Append(payload);

            var reply = Encoding.UTF8.GetBytes("ECHO:" + payload);
            stream.Write(reply, 0, reply.Length);
            stream.Flush();
            client.Client.Shutdown(SocketShutdown.Send);
            Thread.Sleep(200);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("  [echo 服务端] " + ex.Message);
        }
    })
    { IsBackground = true };
    echoThread.Start();

    SshPortForwarder? forwarder = null;
    try
    {
        forwarder = SshPortForwarder.Open(options, line => Console.WriteLine("    " + line));
        Console.WriteLine("  协商: " + forwarder.Negotiated);

        // 先试动态端口;个别老 sshd 不支持,退回固定候选端口。
        SshPortForwarder.RemoteForward? forward = null;
        foreach (var candidate in new[] { 0, 19022, 19023, 19024 })
        {
            try
            {
                forward = forwarder.AddRemoteForward("127.0.0.1", candidate, "127.0.0.1", echoPort);
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  远端监听端口 {candidate} 被拒: {ex.Message}");
            }
        }

        if (forward is null)
            throw new SshException("服务端没有接受任何远端监听端口");

        Console.WriteLine($"  服务端监听 127.0.0.1:{forward.ListenPort} → 本地 127.0.0.1:{echoPort}");

        // 读线程会一直往 outbuf 追加,主线程同时在 ToString/Clear —— StringBuilder 不是线程安全的。
        // 这一点会让"撤销后是否还在监听"的判定随机失败(实测 1/3 波动),看起来像产品不稳。
        // 所以:追加/读取都加锁,并且用"记录起点、只看新增片段"代替 Clear。
        var outLock = new object();
        var outbuf = new StringBuilder();
        Action<byte[]> onOutput = bytes =>
        {
            lock (outLock)
                outbuf.Append(Encoding.UTF8.GetString(bytes));
        };
        string OutputSnapshot()
        {
            lock (outLock)
                return outbuf.ToString();
        }

        using var session = SshConnection.Open(options, onOutput,
            line => Console.WriteLine("    " + line));

        var command = $"exec 3<>/dev/tcp/127.0.0.1/{forward.ListenPort}; printf PING_R >&3; cat <&3; exec 3<&-";
        session.Send(Encoding.UTF8.GetBytes(command + "\n"));

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && !OutputSnapshot().Contains("ECHO:PING_R"))
            Thread.Sleep(200);

        Console.WriteLine("==== 服务器侧输出 ====");
        Console.WriteLine(OutputSnapshot());

        var ok = OutputSnapshot().Contains("ECHO:PING_R") && receivedByLocal.ToString().Contains("PING_R");
        if (!ok)
        {
            Console.WriteLine($"  [FAIL] 回显不匹配(本地 echo 服务收到: {receivedByLocal})");
            return 1;
        }

        Console.WriteLine("RFORWARD_OK");

        // 再验 cancel-tcpip-forward:撤掉监听后服务端那个端口必须连不上。
        forward.Dispose();
        Thread.Sleep(300);

        // 不能用 Clear:读线程随时可能在追加。记下当前长度,只看之后的新输出。
        var mark = OutputSnapshot().Length;
        session.Send(Encoding.UTF8.GetBytes(
            $"(exec 3<>/dev/tcp/127.0.0.1/{forward.ListenPort}) 2>/dev/null && echo STILL_LISTENING || echo CANCELED\n"));

        string AfterMark()
        {
            var text = OutputSnapshot();
            return mark < text.Length ? text.Substring(mark) : string.Empty;
        }

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && !HasLine(AfterMark(), "CANCELED") && !HasLine(AfterMark(), "STILL_LISTENING"))
            Thread.Sleep(200);

        Console.WriteLine("==== 撤销后服务器输出 ====");
        Console.WriteLine(AfterMark());

        if (!HasLine(AfterMark(), "CANCELED"))
        {
            // 终端渲染会把 \r 吃掉、把多行合并,所以判定失败时必须看原始行。
            var idx = 0;
            foreach (var line in AfterMark().Split('\n'))
                Console.WriteLine($"    [raw {idx++}] len={line.Length} <{line.Replace("\r", "\\r")}>");
            Console.WriteLine("  [FAIL] 撤销远端转发后服务端仍在监听");
            return 1;
        }

        Console.WriteLine("RFORWARD_CANCEL_OK");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"  [失败] {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
    finally
    {
        forwarder?.Dispose();
        echo.Stop();
    }
}

// 用 RFC 8439 官方向量 + OpenSSH chachapoly 分组往返自检。返回 0 表示全部通过。
static int SelfTest()
{
    static byte[] H(string s) => Convert.FromHexString(s.Replace(":", "").Replace(" ", ""));
    var fails = 0;

    // (1) ChaCha20 keystream —— RFC 8439 §2.4.2: key=00..1f, nonce=...4a..., counter=1, 前 64 字节
    var ck = H("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
    var cnonce = H("000000000000004a00000000");
    var ks = new byte[64];
    TalosDesk.Ssh.ChaCha20.KeyStream(ck, cnonce, 1, ks);
    var ksExp = H("224f51f3401bd9e12fde276fb8631ded8c131f823d2c06e27e4fcaec9ef3cf78" +
                  "8a3b0aa372600a92b57974cded2b9334794cba40c63e34cdea212c4cf07d41b7");
    if (ks.AsSpan(0, 64).SequenceEqual(ksExp)) Console.WriteLine("  [OK]   ChaCha20 keystream (RFC8439 2.4.2)");
    else { Console.WriteLine($"  [FAIL] ChaCha20 keystream: got {Convert.ToHexString(ks)}"); fails++; }

    // (1b) 三角定位:RFC 8439 §2.3.2 单块函数 state[13]=0x09000000, counter=1 → 期望 10f1e7e4...
    var nb = H("000000090000004a00000000");
    var kb = new byte[64];
    TalosDesk.Ssh.ChaCha20.KeyStream(ck, nb, 1, kb);
    var kbExp = H("10f1e7e4d13b5915500fdd1fa32071c4c7d1f4c733c068030422aa9ac3d46c4e" +
                  "d2826446079faa0914c2d705d98b02a2b5129cd1de164eb9cbd083e8a2503c4e");
    Console.WriteLine(kb.AsSpan(0, 64).SequenceEqual(kbExp) ? "  [OK]   ChaCha20 block (RFC8439 2.3.2)" : $"  [ref]  2.3.2 got {Convert.ToHexString(kb)}");

    // (2) Poly1305 —— RFC 8439 §2.5.2
    var pkey = H("85d6be7857556d337f4452fe42d506a80103808afb0db2fd4abff6af4149f51b");
    var pmsg = H("43727970746f6772617068696320466f72756d2052657365617263682047726f7570"); // "Cryptographic Forum Research Group"
    var ptag = TalosDesk.Ssh.Poly1305.ComputeTag(pkey, pmsg);
    var ptagExp = H("a8061dc1305136c6c22b8baf0c0127a9");
    if (ptag.SequenceEqual(ptagExp)) Console.WriteLine("  [OK]   Poly1305 tag (RFC8439 2.5.2)");
    else { Console.WriteLine($"  [FAIL] Poly1305 tag: got {Convert.ToHexString(ptag)}"); fails++; }

    // (3) OpenSSH chachapoly 分组往返:自造明文 → Seal → Open 原样还原,且篡改标签必须被检出
    var fullkey = new byte[64];
    RandomNumberGenerator.Fill(fullkey);
    var cipher = new TalosDesk.Ssh.ChaCha20Poly1305Cipher(fullkey);
    var body = new byte[41];
    body[0] = 8; // padding_length
    RandomNumberGenerator.Fill(body.AsSpan(1));
    const uint seq = 7;
    var wl = cipher.SealLength(seq, body.Length);
    var (ct, tag) = cipher.SealBody(seq, wl, body);
    var bodyOut = cipher.OpenBody(seq, wl, ct, tag);
    var roundtrip = bodyOut.SequenceEqual(body);
    bool tamperDetected;
    try
    {
        var bad = (byte[])tag.Clone();
        bad[0] ^= 0x01;
        cipher.OpenBody(seq, wl, ct, bad);   // chacha 无状态,同 seq 重放,仅标签被改
        tamperDetected = false;
    }
    catch (TalosDesk.Ssh.SshException) { tamperDetected = true; }
    if (roundtrip && tamperDetected) Console.WriteLine("  [OK]   chachapoly 分组 Seal/Open 往返 + 篡改检出");
    else { Console.WriteLine($"  [FAIL] chachapoly roundtrip={roundtrip} tamper={tamperDetected}"); fails++; }

    // (4) UMAC —— RFC 4418 Appendix 官方向量:K="abcdefghijklmnop", N="bcdefghi"。
    // 覆盖 32/64/96 位标签(=1/2/3 流,括号住生产用的 128 位/4 流)、空包、1KB 边界、
    // 32KB 与 'abc'*500 的多块多项式长路径。全绿了再连真机点 umac-128。
    var uk = Encoding.ASCII.GetBytes("abcdefghijklmnop");
    var un = Encoding.ASCII.GetBytes("bcdefghi");
    static byte[] Rep(byte b, int n) { var a = new byte[n]; Array.Fill(a, b); return a; }
    static byte[] RepStr(string s, int times)
    {
        var b = Encoding.ASCII.GetBytes(s);
        var a = new byte[b.Length * times];
        for (var i = 0; i < times; i++) Buffer.BlockCopy(b, 0, a, i * b.Length, b.Length);
        return a;
    }
    var umacCases = new (int tagLen, byte[] msg, string exp)[]
    {
        (4,  Array.Empty<byte>(),          "113145FB"),
        (8,  Array.Empty<byte>(),          "6E155FAD26900BE1"),
        (12, Array.Empty<byte>(),          "32FEDB100C79AD58F07FF764"),
        (8,  Rep((byte)'a', 3),            "44B5CB542F220104"),
        (8,  Rep((byte)'a', 1024),         "26BF2F5D60118BD9"),
        (8,  Rep((byte)'a', 32768),        "27F8EF643B0D118D"),
        (8,  RepStr("abc", 1),             "D4D7B9F6BD4FBFCF"),
        (8,  RepStr("abc", 500),           "D4CF26DDEFD5C01A"),
    };
    foreach (var (tagLen, msg, exp) in umacCases)
    {
        var gotu = Convert.ToHexString(new TalosDesk.Ssh.Umac(tagLen, uk).Compute(msg, un));
        if (gotu == exp)
            Console.WriteLine($"  [OK]   UMAC {tagLen * 8}-bit (len {msg.Length})");
        else { Console.WriteLine($"  [FAIL] UMAC {tagLen * 8}-bit len {msg.Length}: got {gotu} exp {exp}"); fails++; }
    }

    Console.WriteLine(fails == 0 ? "SELFTEST: 全部通过" : $"SELFTEST: {fails} 项失败");
    return fails == 0 ? 0 : 1;
}

// ssh-agent 探针:列举身份 + 用第一把支持的密钥签一段测试数据,打印签名类型与长度。
static int AgentMode()
{
    using var agent = SshAgentClient.TryOpen(Console.WriteLine);
    if (agent is null)
    {
        Console.Error.WriteLine("无法连接 ssh-agent(检查服务是否运行 / SSH_AUTH_SOCK)");
        return 1;
    }

    var ids = agent.ListIdentities();
    Console.WriteLine($"== ssh-agent 身份 {ids.Count} 把 ==");
    var data = Encoding.ASCII.GetBytes("talos-agent-selftest");
    var ok = 0;
    foreach (var (blob, comment) in ids)
    {
        var type = new SshReader(blob).Text();
        Console.WriteLine($"  {type}  {(string.IsNullOrEmpty(comment) ? "" : comment)}");
        if (!SshAgentKey.IsSupported(blob))
        {
            Console.WriteLine("    (跳过:尚不支持的类型)");
            continue;
        }

        var key = new SshAgentKey(agent, blob, comment);
        try
        {
            var sig = key.Sign(data);
            var sigType = new SshReader(sig).Text();
            Console.WriteLine($"    签名 OK: alg={key.Algorithm} 签名类型={sigType} 长度={sig.Length}");
            ok++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    签名失败:{ex.Message}");
        }
    }

    Console.WriteLine(ok > 0 ? "AGENT: 枚举 + 签名往返通过" : "AGENT: 没有可签名的密钥");
    return ok > 0 ? 0 : 1;
}

// 最小 ssh-agent 服务端:按真实线格式应答 REQUEST_IDENTITIES(11)/SIGN_REQUEST(13),
// 其余回 SSH_AGENT_FAILURE(5)。每条报文 = uint32 大端长度 ‖ 载荷,与 SshAgentClient 对称。
static void ServeOneAgentConnection(Stream s, ISshSigningKey key)
{
    var lenBuf = new byte[4];
    while (true)
    {
        int n;
        try { n = s.Read(lenBuf, 0, 4); } catch { return; }
        if (n < 4)
            return;
        var len = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
        var body = new byte[len];
        try { s.ReadExactly(body, 0, len); } catch { return; }

        var r = new SshReader(body);
        var type = r.Byte();
        byte[] resp;
        if (type == 11)
        {
            resp = new SshWriter().Byte(12).UInt32(1)
                .String(key.PublicBlob).String("mock-agent").ToArray();
        }
        else if (type == 13)
        {
            r.String();            // 选中哪把密钥(这里只有一把,忽略)
            var data = r.String(); // 待签数据
            r.UInt32();            // flags
            resp = new SshWriter().Byte(14).String(key.Sign(data)).ToArray();
        }
        else
        {
            resp = new[] { (byte)5 };
        }

        var hdr = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(hdr, (uint)resp.Length);
        try { s.Write(hdr, 0, 4); s.Write(resp, 0, resp.Length); s.Flush(); } catch { return; }
    }
}

static Socket ListenUnix(string path)
{
    if (File.Exists(path))
        File.Delete(path);
    var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    sock.Bind(new UnixDomainSocketEndPoint(path));
    sock.Listen(8);
    return sock;
}

// 后台把 mock agent 挂在 sockpath 上,供 SshAgentClient(SSH_AUTH_SOCK)连接。
void PumpAgent(Socket listener, ISshSigningKey key)
{
    while (true)
    {
        Socket c;
        try { c = listener.Accept(); } catch { return; }
        var stream = new NetworkStream(c, ownsSocket: true);
        var t = new Thread(() => { try { ServeOneAgentConnection(stream, key); } catch { } })
        { IsBackground = true };
        t.Start();
    }
}

int MockAgentMode(string[] a)
{
    if (a.Length < 3)
    {
        Console.Error.WriteLine("用法: sshprobe mockagent <keypath> <sockpath>");
        return 2;
    }
    var key = SshPrivateKey.Load(a[1], "");
    var listener = ListenUnix(a[2]);
    Console.WriteLine("MOCKAGENT_READY");
    Console.Out.Flush();
    PumpAgent(listener, key);
    return 0;
}

int AgentTestMode(string[] a)
{
    if (a.Length < 2)
    {
        Console.Error.WriteLine("用法: sshprobe agenttest <keypath>");
        return 2;
    }
    var key = SshPrivateKey.Load(a[1], "");
    var path = Path.Combine(Path.GetTempPath(), "talos_agent_" + Guid.NewGuid().ToString("N") + ".sock");
    var listener = ListenUnix(path);
    var pump = new Thread(() => PumpAgent(listener, key)) { IsBackground = true };
    pump.Start();

    Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", path);
    using var agent = SshAgentClient.TryOpen(Console.WriteLine);
    if (agent is null)
    {
        Console.Error.WriteLine("AGENTTEST: 连不上 mock agent");
        return 1;
    }

    var ids = agent.ListIdentities();
    Console.WriteLine($"  身份数={ids.Count}");
    var agentKey = new SshAgentKey(agent, ids[0].Blob, ids[0].Comment);
    var sig = agentKey.Sign(Encoding.ASCII.GetBytes("talos-agent-selftest"));

    var sr = new SshReader(sig);
    var sigType = sr.Text();
    var sigBytes = sr.String();
    var pass = ids.Count == 1 && sigType == "ssh-ed25519" && sigBytes.Length == 64;
    Console.WriteLine($"  算法={agentKey.Algorithm} 签名类型={sigType} 签名长度={sigBytes.Length}");
    Console.WriteLine(pass ? "AGENTTEST: 通过" : "AGENTTEST: 失败");

    try { listener.Dispose(); File.Delete(path); } catch { }
    return pass ? 0 : 1;
}

static void Dump(string label, string[] list) =>
    Console.WriteLine($"  {label}: {string.Join(", ", list)}");

static string Pick(string[] mine, string[] theirs)
{
    foreach (var m in mine)
        foreach (var t in theirs)
            if (string.Equals(m, t, StringComparison.Ordinal))
                return m;
    return "(无交集 → 会协商失败)";
}

static void Report(string algo, string[] listA, string[] listB, string? substring = null)
{
    bool Has(string[] l) => substring is null
        ? Array.IndexOf(l, algo) >= 0
        : Array.Exists(l, x => x.Contains(substring, StringComparison.Ordinal));
    var ok = Has(listA) && Has(listB);
    Console.WriteLine($"  [{(ok ? "支持" : "没有")}] {algo}");
}

static string ReadLine(Stream s)
{
    var bytes = new List<byte>();
    while (true)
    {
        var v = s.ReadByte();
        if (v < 0) throw new EndOfStreamException("版本交换阶段连接被关闭");
        if (v == '\n') break;
        if (v != '\r') bytes.Add((byte)v);
        if (bytes.Count > 8192) throw new InvalidOperationException("版本行过长");
    }
    return Encoding.UTF8.GetString(bytes.ToArray());
}

static byte[] BuildKexInit(string[] kex, string[] hostKey, string[] cipher, string[] mac)
{
    var w = new Writer();
    w.Byte(20);
    w.Raw(RandomNumberGenerator.GetBytes(16));   // cookie
    void List(string[] l) => w.Strings(string.Join(",", l));
    List(kex); List(hostKey); List(cipher); List(cipher);
    List(mac); List(mac);
    List(new[] { "none" }); List(new[] { "none" });
    List(Array.Empty<string>()); List(Array.Empty<string>());
    w.Byte(0);                                    // first_kex_packet_follows
    w.UInt32(0);                                  // reserved
    return w.ToArray();
}

// SSH 二进制包:长度(4,BE)=padding_length(1)+payload+padding;首包明文,块大小 8、填充>=4。
static void WritePacket(Stream s, byte[] payload)
{
    var padding = 8 - (payload.Length + 5) % 8;
    if (padding < 4) padding += 8;
    var packet = new byte[4 + 1 + payload.Length + padding];
    BinaryPrimitives_WriteUInt32BigEndian(packet, (uint)(1 + payload.Length + padding));
    packet[4] = (byte)padding;
    Buffer.BlockCopy(payload, 0, packet, 5, payload.Length);
    RandomNumberGenerator.Fill(packet.AsSpan(5 + payload.Length, padding));
    s.Write(packet, 0, packet.Length);
    s.Flush();
}

static byte[] ReadPacket(Stream s)
{
    var head = ReadExactly(s, 4);
    var packetLength = (int)BinaryPrimitives_ReadUInt32BigEndian(head);
    if (packetLength < 5 || packetLength > 256 * 1024)
        throw new InvalidOperationException($"非法包长度 {packetLength}");
    var body = ReadExactly(s, packetLength);
    var payloadLength = packetLength - 1 - body[0];   // 去掉 padding_length 与 padding
    var payload = new byte[payloadLength];
    Buffer.BlockCopy(body, 1, payload, 0, payloadLength);
    return payload;
}

static byte[] ReadExactly(Stream s, int count)
{
    var buf = new byte[count];
    var off = 0;
    while (off < count)
    {
        var n = s.Read(buf, off, count - off);
        if (n <= 0) throw new EndOfStreamException("连接被对端关闭");
        off += n;
    }
    return buf;
}

static void BinaryPrimitives_WriteUInt32BigEndian(byte[] b, uint v)
{
    b[0] = (byte)(v >> 24); b[1] = (byte)(v >> 16); b[2] = (byte)(v >> 8); b[3] = (byte)v;
}

static uint BinaryPrimitives_ReadUInt32BigEndian(byte[] b) =>
    ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];

// ---- 极简 SSH wire 写 ----
sealed class Writer
{
    private readonly List<byte> _b = new();
    public Writer Byte(int v) { _b.Add((byte)v); return this; }
    public Writer Raw(byte[] v) { _b.AddRange(v); return this; }
    public Writer UInt32(uint v) { WriteU32(_b, v); return this; }
    public Writer Strings(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        WriteU32(_b, (uint)bytes.Length);
        _b.AddRange(bytes);
        return this;
    }
    private static void WriteU32(List<byte> list, uint v)
    { list.Add((byte)(v >> 24)); list.Add((byte)(v >> 16)); list.Add((byte)(v >> 8)); list.Add((byte)v); }
    public byte[] ToArray() => _b.ToArray();
}

// ---- 极简 SSH wire 读 ----
sealed class Reader
{
    private readonly byte[] _d; private int _p;
    public Reader(byte[] d) { _d = d; }
    public void Skip(int n) => _p += n;
    public bool Bool() => _d[_p++] != 0;
    public byte[] String()
    {
        var len = (int)U32();
        var s = new byte[len];
        Buffer.BlockCopy(_d, _p, s, 0, len);
        _p += len;
        return s;
    }
    public string[] NameList()
    {
        var s = Encoding.UTF8.GetString(String());
        return s.Length == 0 ? Array.Empty<string>() : s.Split(',');
    }
    private uint U32()
    {
        var v = ((uint)_d[_p] << 24) | ((uint)_d[_p + 1] << 16) | ((uint)_d[_p + 2] << 8) | _d[_p + 3];
        _p += 4;
        return v;
    }
}
