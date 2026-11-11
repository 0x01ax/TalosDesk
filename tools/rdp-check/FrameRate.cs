using System;
using System.Collections.Generic;
using System.Diagnostics;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 逐秒统计帧率 —— 用来做「GFX 渐进路径 vs 旧位图路径」的严格对照。
///
/// 【为什么必须逐秒】之前那两次对照不可靠:探针的退出条件是
/// 「连续 3 秒没有新帧就退出」。GFX 路径的帧是**成串**来的(一次爆发),
/// 爆发之间可能静默好几秒,于是它早早退出、只记到 18 帧;
/// 旧位图路径一直有零散更新,能跑满整个窗口,记到 636 帧。
/// 拿这两个数直接比,比的是「谁先触发退出」,不是「谁帧率高」。
///
/// 这里改成**固定窗口**(默认 20 秒),逐秒打一行,退出条件只看时间。
/// </summary>
internal static class FrameRate
{
    internal static int Run(string host, int port, string user, string password, int seconds, string mode)
    {
        var requested = RdpProtocol.Tls | RdpProtocol.CredSsp | RdpProtocol.HybridEx;

        // 口令传 "-" 时从设备清单取(和主探针同一条路)。
        if (password == "-")
        {
            if (!StoredCredential.TryGet(host, out var storedUser, out var storedPassword))
            {
                Console.Error.WriteLine($"设备清单里没有 {host} 的账号口令。");
                return 2;
            }

            if (string.IsNullOrEmpty(user))
                user = storedUser;
            password = storedPassword;
        }

        // 三种能力集口径,用来做单变量对照:
        //   default —— 8.0 + 10.3,flags=0(产品默认)
        //   avc     —— 8.1 + 10.2,flags=AVC420_ENABLED(明说支持 H.264)
        //   avc0    —— 8.1 + 10.2,flags=0(同版本档位、只去掉 AVC 声明)
        // avc0 是关键那一格:它和 avc 只差一个 flags 位,
        // 两者都跟 default 比,才能分清「回退是版本档位引起的还是 AVC 声明引起的」。
        //
        // 另外还支持直接给能力集清单(见 RdpGfxProbe.CapsSetsOverride),
        // 用来试「AVC420_ENABLED 只报在 8.1 档」这类组合。
        var avc = mode == "avc";
        var avc0 = mode == "avc0";
        if (avc || avc0)
        {
            // 必须在任何 RdpDiagnostics 访问之前设置(见 Program.cs 的说明)。
            Environment.SetEnvironmentVariable("TALOS_CS_EARLY_FLAGS", "0143");
            RdpGfxProbe.AdvertiseAvc = true;
            if (avc0)
                RdpGfxProbe.AvcFlags = 0;
        }
        else if (mode.StartsWith("caps:", StringComparison.Ordinal))
        {
            // caps:<version>:<flags>[,<version>:<flags>...]
            // 形如 caps:8.1:16,10.2:0 —— 精确指定每一档的版本和 flags。
            Environment.SetEnvironmentVariable("TALOS_CS_EARLY_FLAGS", "0143");
            RdpGfxProbe.AdvertiseAvc = true;
            var sets = new List<(uint, uint)>();
            foreach (var part in mode[5..].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split(':');
                if (kv.Length != 2)
                    throw new ArgumentException($"caps 档位格式应为 版本:flags,收到 {part}");
                sets.Add((ParseVersion(kv[0]), Convert.ToUInt32(kv[1], 16)));
            }
            RdpGfxProbe.CapsSetsOverride = sets.ToArray();
        }

        var frameCount = 0;
        var perSecond = new int[seconds];
        var started = DateTime.UtcNow;

        // 桌面尺寸:默认 1460x850,能用 TALOS_FRSIZE=宽x高 覆盖。
        //
        // 【为什么能改尺寸】要分清「服务端编码算力不够」和「协议本身慢」:
        // 若是前者,帧率应当随面积明显上升(面积减半 → 帧率翻倍)。
        var size = Environment.GetEnvironmentVariable("TALOS_FRSIZE");
        var width = 1460;
        var height = 850;
        if (!string.IsNullOrEmpty(size))
        {
            var parts = size.Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
            {
                width = w;
                height = h;
            }
        }

        using var client = RdpClient.Connect(
            host, port, user, password,
            line => { if (line.Contains("gfx") || line.Contains("Graphics") || line.Contains("通道") ||
                         line.Contains("能力") || line.Contains("解码统计"))
                        Console.WriteLine($"  {line}"); },
            width: width, height: height,
            requestedProtocols: requested);

        var clock = Stopwatch.StartNew();
        client.Frame += _ =>
        {
            var index = (int)clock.Elapsed.TotalSeconds;
            if (index >= 0 && index < perSecond.Length)
                perSecond[index]++;
            frameCount++;
        };

        // 【必须持续产生输入】静止的远端桌面本来就不发帧,
        // 只量「没人动的时候的帧率」量的是屏幕静止,不是交互手感。
        // 这里让鼠标一直在画,服务端才持续重绘 —— 这才是「操作时」的帧率。
        var input = new Thread(() =>
        {
            var x = 400;
            var y = 300;
            var buttons = 0;
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                x = 400 + (int)(300 * Math.Sin(clock.Elapsed.TotalSeconds * 2));
                y = 300 + (int)(200 * Math.Cos(clock.Elapsed.TotalSeconds * 3));
                try { client.SendPointer(x, y, buttons); } catch { }
                Thread.Sleep(16);
            }
        })
        { IsBackground = true };
        input.Start();

        // 固定窗口:只看时间,不看「有没有新帧」。
        while (clock.Elapsed.TotalSeconds < seconds)
            Thread.Sleep(100);

        Console.WriteLine();
        Console.WriteLine($"=== {mode switch
        {
            "avc" => "gfxavc (8.1+10.2, AVC420_ENABLED)",
            "avc0" => "gfxavc0 (8.1+10.2, flags=0)",
            _ when mode.StartsWith("caps:", StringComparison.Ordinal) => $"gfx {mode}",
            _ => "gfx (8.0+10.3)",
        }} ===");
        Console.WriteLine($"固定窗口 {seconds}s,共 {frameCount} 帧,平均 {frameCount / (double)seconds:F1} fps");

        var sb = new System.Text.StringBuilder("逐秒帧数: ");
        for (var i = 0; i < perSecond.Length; i++)
            sb.Append($"{perSecond[i]} ");
        Console.WriteLine(sb.ToString());

        Console.WriteLine($"画面路径: {client.FramePath}");
        Console.WriteLine($"位图路径: PDU {client.DecodePduCount} 批 / {client.DecodeBlockCount} 块");
        if (client.GfxStats is { } gfx)
            Console.WriteLine($"GFX 统计: {gfx}");
        return 0;
    }

    /// <summary>
    /// 把 "8.1" / "10.2" 这样的版本号翻成 CAPSET 里那个 32 位常量。
    ///
    /// 版本号不是随便编的:高位是主版本,低位有各自的语义(8.0 是 0x04、
    /// 8.1 是 0x05、10.3 是 0x01),照抄规范表。
    /// </summary>
    private static uint ParseVersion(string text) => text switch
    {
        "8.0" => 0x00080004,
        "8.1" => 0x00080105,
        "10.0" => 0x000A0002,
        "10.1" => 0x000A0100,
        "10.2" => 0x000A0200,
        "10.3" => 0x000A0301,
        "10.4" => 0x000A0400,
        "10.5" => 0x000A0502,
        "10.6" => 0x000A0600,
        "10.7" => 0x000A0701,
        _ => throw new ArgumentException($"看不懂的版本号 {text}"),
    };
}
