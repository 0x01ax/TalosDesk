using System.Diagnostics;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 多显示器扩展(MS-RDPBCGR CS_MONITOR + MS-RDPEDISP)的真机复验探针。
///
/// 直调产品 RdpClient.Connect(multiMonitor: true):把总桌面并排切成两台显示器,
/// 打印协商与布局相关日志,连接后做两次 Resize 观察是否按多显示器发布局 PDU,
/// 并保存整屏截图核对画面。
///
/// 用法:
///   rdpcheck --multimoncheck &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;password|-&gt; [秒] [宽] [高] [输出目录]
///   密码给 "-" 时从设备清单取。
/// </summary>
internal static class MultiMonCheck
{
    internal static int Run(string[] args)
    {
        if (args.Length < 5)
        {
            Console.Error.WriteLine("用法: rdpcheck --multimoncheck <host> <port> <user> <password|-> [秒] [宽] [高] [输出目录]");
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

            if (string.IsNullOrEmpty(user) || user == "-")
                user = storedUser;
            password = storedPassword;
            Console.WriteLine($"已从设备清单取到 {host} 的账号 {user}");
        }

        var seconds = args.Length > 5 ? int.Parse(args[5]) : 10;
        var width = args.Length > 6 ? int.Parse(args[6]) : 1024;
        var height = args.Length > 7 ? int.Parse(args[7]) : 768;
        var outDir = args.Length > 8 ? args[8] : Path.Combine(Path.GetTempPath(), "multimoncheck");
        Directory.CreateDirectory(outDir);
        BuildInfo.Warn();

        Console.WriteLine($"目标={host}:{port} 用户={user} 请求尺寸={width}x{height} 时长={seconds}s 输出={Path.GetFullPath(outDir)}");

        var gate = new object();
        var lines = new List<string>();
        Action<string> log = line =>
        {
            lock (gate)
                lines.Add(line);
            if (line.Contains("多显示器") || line.Contains("显示器布局") || line.Contains("请求远端桌面改成") ||
                line.Contains("还没开显示器布局通道") || line.Contains("重发布局") || line.Contains("不确认") ||
                line.Contains("MCS 已建立") || line.Contains("首帧") || line.Contains("连接断开"))
                Console.WriteLine("  " + line);
        };

        RdpClient client;
        try
        {
            client = RdpClient.Connect(host, port, user, password, log,
                width: width, height: height, timeoutSeconds: 15, multiMonitor: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[连接失败] {ex.Message}");
            return 1;
        }

        var screenGate = new object();
        byte[]? screenshot = null;
        int screenW = width, screenH = height;
        var frames = 0;

        client.Frame += frame =>
        {
            Interlocked.Increment(ref frames);
            lock (screenGate)
            {
                if (screenshot is null || screenW != frame.ScreenWidth || screenH != frame.ScreenHeight)
                {
                    screenW = frame.ScreenWidth;
                    screenH = frame.ScreenHeight;
                    screenshot = new byte[screenW * screenH * 4];
                }

                var x0 = Math.Clamp(frame.X, 0, screenW);
                var y0 = Math.Clamp(frame.Y, 0, screenH);
                var x1 = Math.Clamp(frame.X + frame.Width, 0, screenW);
                var y1 = Math.Clamp(frame.Y + frame.Height, 0, screenH);
                // Source 非空时是全屏帧缓冲(按 SourceStride),否则 Block 只含本矩形(从 0 起)。
                var pixels = frame.PixelSource;
                var srcStride = frame.PixelStride;
                var baseX = frame.Source is not null ? 0 : frame.X;
                var baseY = frame.Source is not null ? 0 : frame.Y;
                for (var y = y0; y < y1 && x1 > x0; y++)
                {
                    var src = (y - baseY) * srcStride + (x0 - baseX) * 4;
                    var dst = (y * screenW + x0) * 4;
                    Buffer.BlockCopy(pixels, src, screenshot, dst, (x1 - x0) * 4);
                }
            }
        };
        client.Status += text => Console.WriteLine($"  [状态] {text}");
        client.Closed += code => Console.WriteLine($"  [已关闭] code={code}");

        var clock = Stopwatch.StartNew();
        var resizedSmall = false;
        var resizedBack = false;
        var sizeLog = new List<string>();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            Thread.Sleep(100);
            var elapsed = clock.Elapsed.TotalSeconds;
            if (!resizedSmall && elapsed >= 1)
            {
                resizedSmall = true;
                sizeLog.Add($"t=1.0s Resize(900,600): 当前帧尺寸 {screenW}x{screenH}");
                Console.WriteLine("  >>> Resize(900, 600)");
                client.Resize(900, 600);
            }
            else if (!resizedBack && elapsed >= 3)
            {
                resizedBack = true;
                sizeLog.Add($"t=3.0s Resize(1024,768): 当前帧尺寸 {screenW}x{screenH}");
                Console.WriteLine("  >>> Resize(1024, 768)");
                client.Resize(1024, 768);
            }
        }

        Console.WriteLine();
        Console.WriteLine($"=== 多显示器扩展真机复验({seconds}s, 初始 {width}x{height}) ===");
        Console.WriteLine($"帧={frames} 最终帧尺寸={screenW}x{screenH} 画面路径: {client.FramePath}");
        foreach (var line in sizeLog)
            Console.WriteLine("  " + line);

        lock (gate)
        {
            var announce = lines.FirstOrDefault(l => l.Contains("多显示器:宣告"));
            var fallback = lines.FirstOrDefault(l => l.Contains("退回单显示器"));
            var align = lines.FirstOrDefault(l => l.Contains("桌面尺寸对齐到"));
            var caps = lines.Where(l => l.Contains("显示器布局 服务端能力集")).ToList();
            Console.WriteLine($"CS_MONITOR 宣告: {(announce is not null ? "是" : "否")}" +
                              (fallback is not null ? $" ({fallback})" : ""));
            if (align is not null)
                Console.WriteLine("  " + align);
            if (announce is not null)
                Console.WriteLine("  " + announce);
            foreach (var cap in caps)
                Console.WriteLine("  " + cap);

            var layoutRequests = lines.Where(l => l.Contains("请求远端桌面改成")).ToList();
            var multiLayouts = layoutRequests.Count(l => l.Contains("多显示器并排"));
            Console.WriteLine($"布局请求 {layoutRequests.Count} 条(其中多显示器并排 {multiLayouts} 条):");
            foreach (var line in layoutRequests)
                Console.WriteLine("  " + line);

            var singleFallback = lines.FirstOrDefault(l => l.Contains("只支持") && l.Contains("后续改尺寸按单显示器发"));
            if (singleFallback is not null)
                Console.WriteLine("  " + singleFallback);
        }

        lock (screenGate)
        {
            if (screenshot is not null)
            {
                var shotPath = Path.Combine(outDir, "screenshot.png");
                RdpProbe.PngWriter.SaveBgra(shotPath, screenW, screenH, screenshot);
                Console.WriteLine($"整屏截图: {shotPath}");
            }
        }

        return 0;
    }
}
