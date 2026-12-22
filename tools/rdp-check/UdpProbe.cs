using System.Diagnostics;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// RDP-UDP 传输与串口重定向的真机复验探针:直接调产品代码 RdpClient.Connect,
/// 把 udpTransport / serialPort 两个选项打开连真机服务端,原样打印全部日志。
///
/// 用法:
///   rdpcheck --udpcheck &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;password|-&gt; [秒] [串口名] [udp|noudp] [resize]
///   密码给 "-" 时从设备清单取已存的那份。
///   串口名给 "-" 或省略表示不开串口重定向。
///   resize 开启后在等待期间做两次改尺寸(900x600 → 1024x768),观察 Soft-Sync 后 drdynvc 是否仍正常。
/// </summary>
internal static class UdpProbe
{
    public static int Run(string[] args)
    {
        if (args.Length < 5)
        {
            Console.Error.WriteLine("用法: rdpcheck --udpcheck <host> <port> <user> <password|-> [秒] [串口名] [udp|noudp] [resize]");
            return 2;
        }

        var host = args[1];
        var port = int.Parse(args[2]);
        var user = args[3];
        var password = args[4];

        if (password == "-")
        {
            if (!StoredCredential.TryGet(host, out var storedUser, out var storedPassword))
            {
                Console.Error.WriteLine($"设备清单里没有 {host} 的账号密码,请直接给出密码。");
                return 2;
            }

            if (string.IsNullOrEmpty(user))
                user = storedUser;

            password = storedPassword;
            Console.WriteLine($"已从设备清单取到 {host} 的账号 {user}");
        }

        var seconds = args.Length > 5 ? int.Parse(args[5]) : 12;
        var serial = args.Length > 6 && args[6] != "-" ? args[6] : null;
        var udp = !(args.Length > 7 && (args[7] == "noudp" || args[7] == "0"));
        var resize = args.Length > 8 && (args[8] == "resize" || args[8] == "1");

        Console.WriteLine($"目标={host}:{port} 用户={user} udp={udp} 串口={serial ?? "(无)"} 时长={seconds}s resize={resize}");

        var gate = new object();
        var lines = new List<string>();
        Action<string> log = line =>
        {
            lock (gate)
                lines.Add(line);
            Console.WriteLine("  " + line);
        };

        var frameCount = 0;
        var closed = false;
        RdpClient client;
        var sw = Stopwatch.StartNew();
        try
        {
            client = RdpClient.Connect(host, port, user, password, log,
                width: 1024, height: 768, timeoutSeconds: 15,
                udpTransport: udp, serialPort: serial);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[连接失败] {ex.Message}");
            return 1;
        }

        using (client)
        {
            client.Frame += _ => Interlocked.Increment(ref frameCount);
            client.Status += text => Console.WriteLine($"  [状态] {text}");
            client.Closed += code =>
            {
                closed = true;
                Console.WriteLine($"  [已关闭] code={code}");
            };

            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            var resizedToSmall = false;
            var resizedBack = false;
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(200);
                if (!resize)
                    continue;

                var elapsed = sw.Elapsed.TotalSeconds;
                if (!resizedToSmall && elapsed >= 3)
                {
                    resizedToSmall = true;
                    Console.WriteLine("  >>> Resize(900, 600)");
                    client.Resize(900, 600);
                }
                else if (!resizedBack && elapsed >= 6)
                {
                    resizedBack = true;
                    Console.WriteLine("  >>> Resize(1024, 768)");
                    client.Resize(1024, 768);
                }
            }

            Console.WriteLine();
            Console.WriteLine($"秒={sw.Elapsed.TotalSeconds:F1} 帧={frameCount} 已关闭={closed}");
            int Count(string needle)
            {
                lock (gate)
                    return lines.Count(line => line.Contains(needle, StringComparison.Ordinal));
            }

            Console.WriteLine("判定线索:");
            Console.WriteLine($"  MCS 已建立={Count("RDP MCS 已建立")}");
            Console.WriteLine($"  Server Initiate Multitransport={Count("收到 Server Initiate Multitransport Request")}");
            Console.WriteLine($"  RDP-UDP SYN={Count("RDP-UDP 发送 SYN")}");
            Console.WriteLine($"  RDP-UDP 已建立={Count("RDP-UDP 已建立")}");
            Console.WriteLine($"  RDP-UDP 连接失败={Count("RDP-UDP 连接失败")}");
            Console.WriteLine($"  隧道 TLS={Count("RDP-UDP 隧道 TLS 已建立")}");
            Console.WriteLine($"  隧道已就绪={Count("RDP-UDP 隧道已就绪")}");
            Console.WriteLine($"  Client Multitransport Response={Count("已回 Client Initiate Multitransport Response")}");
            Console.WriteLine($"  隧道就绪 S_OK={Count("RDP-UDP 隧道就绪,已回 S_OK")}");
            Console.WriteLine($"  拒绝 multitransport={Count("拒绝 multitransport 请求")}");
            Console.WriteLine($"  隧道建立失败回退 E_ABORT={Count("RDP-UDP 隧道建立失败,回 E_ABORT")}");
            Console.WriteLine($"  隧道中断结束会话={Count("RDP-UDP 隧道中断,结束会话")}");
            Console.WriteLine($"  Soft-Sync Request={Count("收到 Soft-Sync Request")}");
            Console.WriteLine($"  Soft-Sync 完成切隧道={Count("Soft-Sync 完成,drdynvc 出站切到 RDP-UDP 隧道")}");
            Console.WriteLine($"  rdpdr 服务端宣告={Count("RDP rdpdr 服务端宣告")}");
            Console.WriteLine($"  rdpdr 设备清单={Count("RDP rdpdr 本端已宣告设备清单")}");
            Console.WriteLine($"  rdpdr 服务端接收设备={Count("RDP rdpdr 服务端已接收设备")}");
            Console.WriteLine($"  rdpdr 服务端拒绝设备={Count("RDP rdpdr 服务端拒绝设备")}");
            Console.WriteLine($"  串口已打开={Count("已打开(设备 id")}");
            Console.WriteLine($"  串口已关闭={Count("已关闭(设备 id")}");
            Console.WriteLine($"  串口打开失败={Count("打开失败:")}");
            lock (gate)
            {
                foreach (var line in lines)
                {
                    if (line.Contains("RDP 串口 ", StringComparison.Ordinal) ||
                        line.Contains("RDP-UDP ", StringComparison.Ordinal) && line.Contains("失败", StringComparison.Ordinal))
                        Console.WriteLine("  [关键] " + line);
                }
            }
        }

        return 0;
    }
}
