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
        // 【必须开 trace】解码耗时只在 trace 打开时才计(免得正常跑多一次取时钟),
        // 而「帧率是实时指标、瓶颈在谁身上」这个判定恰恰依赖它。
        // 这里显式打开,而不是指望调用方记得设环境变量。
        Environment.SetEnvironmentVariable("TALOS_GFX_TRACE", "1");

        var requested = RdpProtocol.Tls | RdpProtocol.CredSsp | RdpProtocol.HybridEx;

        // 密码传 "-" 时从设备清单取(和主探针同一条路)。
        if (password == "-")
        {
            if (!StoredCredential.TryGet(host, out var storedUser, out var storedPassword))
            {
                Console.Error.WriteLine($"设备清单里没有 {host} 的账号密码。");
                return 2;
            }

            if (string.IsNullOrEmpty(user))
                user = storedUser;
            password = storedPassword;
        }

        // 【★ 先确认构建配置】Debug 下 JIT 不优化,解码耗时是 Release 的 3~5 倍,
        // 「管线占用 77%」这种结论会被凭空造出来。必须用 -c Release 测。
        BuildInfo.Warn();

        // 三种能力集口径,用来做单变量对照:
        //   default —— 8.0 + 10.4(10.4 档默认置 AVC_THINCLIENT=0x40 优先 H.264/AVC444v2;
        //              环境变量 TALOS_GFX_NO_AVC=1 时置 AVC_DISABLED=0x20 走 CA_PROGRESSIVE 兜底)
        //   avc     —— 仅 8.1,flags=AVC420_ENABLED(明说支持 H.264)
        //   avc0    —— 仅 8.1,flags=0(同版本档位、只去掉 AVC 声明)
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
        var pduPerSecond = new long[seconds];
        var verbose = Environment.GetEnvironmentVariable("TALOS_FR_VERBOSE") == "1";
        var collectTimes = Environment.GetEnvironmentVariable("TALOS_FR_TIMES") == "1";
        var frameTimes = new List<double>();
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
            // trace 打开了,每条 GFX 报文都会打一行 —— 全打出来能把屏幕刷爆,
            // 这里只留「成帧」和「能力集」两类,其余的丢回。
            line =>
            {
                if (verbose || line.Contains("成帧") || line.Contains("能力集已确认"))
                    Console.WriteLine($"  {line}");
            },
            width: width, height: height,
            requestedProtocols: requested);

        var clock = Stopwatch.StartNew();
        client.Frame += _ =>
        {
            var index = (int)clock.Elapsed.TotalSeconds;
            if (index >= 0 && index < perSecond.Length)
                perSecond[index]++;
            frameCount++;
            if (collectTimes)
            {
                lock (frameTimes)
                    frameTimes.Add(clock.Elapsed.TotalMilliseconds);
            }
        };
        client.Status += text =>
        {
            if (verbose)
                Console.WriteLine($"  [状态] {text}");
        };
        client.Closed += code => Console.WriteLine($"  [已关闭] {code}");

        // 【必须持续产生输入】静止的远端桌面本来就不发帧,
        // 只量「没人动的时候的帧率」量的是屏幕静止,不是交互手感。
        //
        // 【为什么是「按住左键拖选」而不是「只移动光标」】
        // 光标本身走的是指针形状流(FASTPATH/POINTER_POSITION),
        // 不产生 GFX 帧 —— 只挪光标时服务端认为画面没变,一帧都不重发。
        // 按住左键在桌面空白处拖,Windows 会画一个跟随光标的选择矩形,
        // 那一块像素每时每刻都在变,服务端才会持续重绘。
        // 这才是「操作时」的帧率,也是 H.264 帧间编码真正的主场。
        // TALOS_FR_MOTION=click:换成「在左侧报告分类之间来回点」的激励。
        // 远端的报告页(保密检查系统的检查结果)全是自绘卡片,拖选不产生重绘;
        // 切分类会整块换掉右侧列表 —— 这才是用户翻报告时服务端真正在编的帧。
        // 两个坐标是左侧「文件内容」与「关键词命中」两项(1460x850 布局),
        // 只切视图,不碰「立即检查」之类的动作按钮。
        var motion = Environment.GetEnvironmentVariable("TALOS_FR_MOTION") ?? "";
        var input = new Thread(() =>
        {
            if (motion == "click")
            {
                // 可选的点击点列表:TALOS_FR_CLICK="x1,y1;x2,y2"(缺省为侧栏两行)。
                var points = new List<(int X, int Y)>();
                var rawPoints = Environment.GetEnvironmentVariable("TALOS_FR_CLICK");
                if (!string.IsNullOrEmpty(rawPoints))
                {
                    foreach (var item in rawPoints.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var xy = item.Split(',');
                        if (xy.Length == 2 && int.TryParse(xy[0], out var px) && int.TryParse(xy[1], out var py))
                            points.Add((px, py));
                    }
                }
                if (points.Count == 0)
                    points.AddRange([(105, 245), (105, 285)]);

                // 等首帧落地、远端应用稳住再开始点。
                Thread.Sleep(2500);
                var turn = 0;
                while (clock.Elapsed.TotalSeconds < seconds)
                {
                    var (cx, cy) = points[turn % points.Count];
                    turn++;
                    try
                    {
                        client.SendPointer(cx, cy, 0);
                        Thread.Sleep(16);
                        client.SendPointer(cx, cy, 1);
                        Thread.Sleep(16);
                        client.SendPointer(cx, cy, 0);
                    }
                    catch { }
                    Thread.Sleep(180);
                }
                return;
            }

            if (motion == "wheel")
            {
                // TALOS_FR_MOTION=wheel:在指定坐标连续滚轮,激励「翻页/滚动」这类
                // 持续内容变化。TALOS_FR_CLICK="x,y" 指定滚动点(缺省 700,400);
                // TALOS_FR_WHEEL_DELTA 一格增量(缺省 -120 向下);TALOS_FR_WHEEL_MS 间隔。
                var wx = 700;
                var wy = 400;
                var rawWheelPoint = Environment.GetEnvironmentVariable("TALOS_FR_CLICK");
                if (!string.IsNullOrEmpty(rawWheelPoint))
                {
                    var xy = rawWheelPoint.Split(';')[0].Split(',');
                    if (xy.Length == 2 && int.TryParse(xy[0], out var x0) && int.TryParse(xy[1], out var y0))
                    {
                        wx = x0;
                        wy = y0;
                    }
                }
                var wdelta = -120;
                if (int.TryParse(Environment.GetEnvironmentVariable("TALOS_FR_WHEEL_DELTA"), out var wd) && wd != 0)
                    wdelta = wd;
                var wgap = 16;
                if (int.TryParse(Environment.GetEnvironmentVariable("TALOS_FR_WHEEL_MS"), out var wm) && wm > 0)
                    wgap = wm;

                Thread.Sleep(2500);
                try { client.SendPointer(wx, wy, 0); } catch { }
                Thread.Sleep(100);
                while (clock.Elapsed.TotalSeconds < seconds)
                {
                    try { client.SendWheel(wx, wy, 0, wdelta); } catch { }
                    Thread.Sleep(wgap);
                }
                return;
            }

            if (motion == "none")
            {
                // TALOS_FR_MOTION=none:远端已经有持续动画源(比如 --desk 起的无限 echo
                // 控制台在滚动),这里只观察、不注入任何输入,免得干扰那个动画源。
                return;
            }

            if (motion == "wind")
            {
                // TALOS_FR_MOTION=wind:循环按 Win+D(显示桌面/恢复窗口),
                // 每次切换都会触发 DWM 的窗口最小化/还原动画 —— 整屏变化的突发动画,
                // 用来复现「开关/最小化窗口」这种大面积更新场景。
                // TALOS_FR_WIN_MS 两次按键的间隔(缺省 900ms)。
                var winGap = 900;
                if (int.TryParse(Environment.GetEnvironmentVariable("TALOS_FR_WIN_MS"), out var wgm) && wgm > 0)
                    winGap = wgm;

                Thread.Sleep(2500);
                while (clock.Elapsed.TotalSeconds < seconds)
                {
                    try
                    {
                        client.SendKey(true, 0xFFEB);   // Super_L 按下
                        Thread.Sleep(30);
                        client.SendKey(true, 'd');       // D 按下
                        Thread.Sleep(30);
                        client.SendKey(false, 'd');      // D 松开
                        Thread.Sleep(30);
                        client.SendKey(false, 0xFFEB);   // Super_L 松开
                    }
                    catch { }
                    Thread.Sleep(winGap);
                }
                return;
            }

            var t = 0.0;
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                // 一个来回约 1.1 秒,中间每 16ms 报一次位置。
                t += 0.016;
                var phase = (t % 2.2) / 2.2;              // 0→1→0 的三角波
                var x = (int)(150 + 700 * phase);
                var y = (int)(150 + 400 * phase);
                try { client.SendPointer(x, y, 1); } catch { }   // 1 = 左键按住
                Thread.Sleep(16);
            }
            try { client.SendPointer(400, 300, 0); } catch { }   // 松开
        })
        { IsBackground = true };
        input.Start();

        // 固定窗口:只看时间,不看「有没有新帧」。顺带每秒记一次收到的 RDP 帧 PDU 数 ——
        // 它和 Frame 事件的差能分清「服务端没发字节」还是「发了但没解成帧」。
        var sampleAt = 0;
        var lastPdus = 0L;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            Thread.Sleep(100);
            var second = (int)clock.Elapsed.TotalSeconds;
            while (sampleAt < seconds && sampleAt <= second)
            {
                var pdus = client.FramesReceived;
                pduPerSecond[sampleAt] = pdus - lastPdus;
                lastPdus = pdus;
                sampleAt++;
            }
        }

        Console.WriteLine();
        Console.WriteLine($"=== {mode switch
        {
            "avc" => "gfxavc (8.1+10.2, AVC420_ENABLED)",
            "avc0" => "gfxavc0 (8.1+10.2, flags=0)",
            _ when mode.StartsWith("caps:", StringComparison.Ordinal) => $"gfx {mode}",
            _ => "gfx (8.0+10.4, AVC_THINCLIENT)",
        }} ===");
        Console.WriteLine($"固定窗口 {seconds}s,共 {frameCount} 帧,平均 {frameCount / (double)seconds:F1} fps");

        var sb = new System.Text.StringBuilder("逐秒帧数: ");
        for (var i = 0; i < perSecond.Length; i++)
            sb.Append($"{perSecond[i]} ");
        Console.WriteLine(sb.ToString());

        var psb = new System.Text.StringBuilder("逐秒收包: ");
        for (var i = 0; i < pduPerSecond.Length; i++)
            psb.Append($"{pduPerSecond[i]} ");
        Console.WriteLine(psb.ToString());
        Console.WriteLine($"会话存活: {client.IsAlive} 累计收包: {client.FramesReceived}");

        // 【帧率是实时指标,不能只看一个数】
        // 服务端按「画面有没有变」决定发不发帧,画面一动帧率就飙、屏幕一静就掉到个位数。
        // 所以判定「管线有没有成为瓶颈」不能看 fps,要看得解码耗时占掉了多少时间:
        //
        //   解码占用 < 50%  → 我们还有一倍以上的余裕,帧率低是服务端没发帧;
        //   解码占用 ≈ 100% → 是我们解得慢,再怎么优化服务端也救不了。
        //
        // 逐秒帧数要一起看:它天然是波动的,某个低谷说明那一刻服务端没发帧而已。
        if (client.GfxStats is { DecodeMilliseconds: > 0 } stats)
        {
            var windowMs = seconds * 1000.0;
            var busy = stats.DecodeMilliseconds / windowMs;
            var peakFps = perSecond.Length == 0 ? 0 : perSecond.Max();
            var meanMs = stats.FramesDecoded > 0
                ? stats.DecodeMilliseconds / stats.FramesDecoded
                : 0;
            var ceiling = meanMs > 0 ? 1000.0 / meanMs : 0;

            Console.WriteLine($"解码耗时: 累计 {stats.DecodeMilliseconds:F0}ms / 窗口 {windowMs:F0}ms " +
                              $"= 占用 {busy:P0}(平均 {meanMs:F1}ms/帧,峰值 {stats.DecodeMillisecondsMax:F1}ms)");
            Console.WriteLine($"客户端侧上限: {ceiling:F0} fps(按平均解码耗时算)· 窗口内峰值 {peakFps} fps");
            Console.WriteLine(busy < 0.5
                ? "判定: 管线有余裕 —— 帧率受限于服务端发帧节奏,不是我们解得慢。"
                : "判定: 管线占用偏高 —— 帧率受限于我们的解码速度,需要继续优化。");
        }

        if (collectTimes)
        {
            // TALOS_FR_TIMES=1:把每一帧到达时刻的间隔打出来 ——
            // 只看「每秒帧数」分不清「动画 250ms 内 60fps 跑完」还是「一秒内均匀 10fps 卡着走」。
            double[] times;
            lock (frameTimes)
                times = frameTimes.ToArray();
            var buckets = new int[4];                  // <20ms / 20~40 / 40~80 / >=80
            var gaps = new List<string>();
            for (var i = 1; i < times.Length; i++)
            {
                var gap = times[i] - times[i - 1];
                if (gap < 20) buckets[0]++;
                else if (gap < 40) buckets[1]++;
                else if (gap < 80) buckets[2]++;
                else buckets[3]++;
                if (i <= 80)
                    gaps.Add($"{times[i]:F0}ms(+{gap:F0})");
            }
            Console.WriteLine($"帧间隔分布: <20ms {buckets[0]} / 20~40 {buckets[1]} / 40~80 {buckets[2]} / >=80 {buckets[3]} (共 {Math.Max(0, times.Length - 1)} 个间隔)");
            Console.WriteLine("前 80 帧到达时刻: " + string.Join(' ', gaps));
        }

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
