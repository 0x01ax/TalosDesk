using System.Diagnostics;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 带宽与首屏耗时对照探针:GFX 开(默认) vs GFX 关(退回 RDPEGDI 位图慢路径)。
///
/// 同一台真机、同一尺寸、同样按住左键来回拖产生画面变化,测:
///   · 握手耗时与首帧耗时(从发起 Connect 到第一帧回调);
///   · 帧数、画面路径(GFX / RDPEGDI)、解码耗时;
///   · 慢路径位图更新(RawBitmapData)的批数与总字节、贴片构成(未压缩/交错 RLE/平面);
///   · 可选的 TLS 记录旁路 RDP_TAP=1 入站/出站字节总量(加密后,含开销);
///   · 服务端无视不压缩声明仍发 FastPath 压缩更新而被丢弃的累计条数。
///
/// 用法:
///   rdpcheck --bwcheck &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;password|-&gt; [gfx|gfxoff] [秒] [宽] [高] [tap]
///   密码给 "-" 时从设备清单取。
/// </summary>
internal static class BwCheck
{
    internal static int Run(string[] args)
    {
        if (args.Length < 5)
        {
            Console.Error.WriteLine("用法: rdpcheck --bwcheck <host> <port> <user> <password|-> [gfx|gfxoff] [秒] [宽] [高] [tap]");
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

        var mode = args.Length > 5 ? args[5] : "gfx";
        var gfxOff = mode is "gfxoff" or "off" or "bitmap";
        var seconds = args.Length > 6 ? int.Parse(args[6]) : 12;
        var width = args.Length > 7 ? int.Parse(args[7]) : 1024;
        var height = args.Length > 8 ? int.Parse(args[8]) : 768;
        var tap = args.Length > 9 && args[9] is "tap" or "1";
        BuildInfo.Warn();

        // null 会沿用静态 GfxDisabled(TALOS_GFX_OFF);这里显式二选一,保证两种模式互不串。
        RdpDiagnostics.GfxDisabledOverride = gfxOff;
        if (tap)
            Environment.SetEnvironmentVariable("RDP_TAP", "1");

        Console.WriteLine($"目标={host}:{port} 用户={user} 模式={(gfxOff ? "GFX 关(RDPEGDI 位图)" : "GFX 开")} " +
                          $"尺寸={width}x{height} 时长={seconds}s GfxOff={RdpDiagnostics.GfxOff} tap={tap}");

        var gate = new object();
        var logLines = new List<string>();
        long rxTapBytes = 0, txTapBytes = 0, rxTapRecords = 0, txTapRecords = 0;
        Action<string> log = line =>
        {
            if (tap && line.Contains(" len=") && (line.Contains("] RX ") || line.Contains("] TX ")))
            {
                // tap 行形如 "[123ms] RX APP-DATA len=1234 AABB...":只记长度,不落原文。
                var len = ExtractLen(line);
                if (len >= 0)
                {
                    lock (gate)
                    {
                        if (line.Contains("] RX "))
                        {
                            rxTapBytes += len;
                            rxTapRecords++;
                        }
                        else
                        {
                            txTapBytes += len;
                            txTapRecords++;
                        }
                    }
                }
                return;
            }

            lock (gate)
            {
                if (logLines.Count < 4000)
                    logLines.Add(line);
            }
        };

        var connectSw = Stopwatch.StartNew();
        RdpClient client;
        try
        {
            client = RdpClient.Connect(host, port, user, password, log,
                width: width, height: height, timeoutSeconds: 15);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[连接失败] {ex.Message}");
            return 1;
        }

        var handshakeMs = connectSw.ElapsedMilliseconds;

        long rawBitmapPdus = 0, rawBitmapBytes = 0;
        long tiles = 0, tilesCompressed = 0, tilesPlanar = 0, tilesRle = 0, tilesRaw = 0;
        long frames = 0;
        long firstFrameMs = -1;

        client.RawBitmapData += data =>
        {
            lock (gate)
            {
                rawBitmapPdus++;
                rawBitmapBytes += data.Length;
            }
        };
        client.TileReceived += rect =>
        {
            lock (gate)
            {
                tiles++;
                if (rect.IsCompressed)
                {
                    tilesCompressed++;
                    if (rect.IsPlanarCompressed)
                        tilesPlanar++;
                    else
                        tilesRle++;
                }
                else
                {
                    tilesRaw++;
                }
            }
        };
        client.Frame += _ =>
        {
            Interlocked.Increment(ref frames);
            if (Interlocked.Read(ref firstFrameMs) < 0)
                Interlocked.CompareExchange(ref firstFrameMs, connectSw.ElapsedMilliseconds, -1);
        };
        client.Status += text => Console.WriteLine($"  [状态] {text}");
        client.Closed += code => Console.WriteLine($"  [已关闭] code={code}");

        // 与 FrameRate 同一套手法:按住左键来回拖产生持续的局部重绘,避免桌面静止没流量。
        var input = new Thread(() =>
        {
            var t = 0.0;
            while (connectSw.Elapsed.TotalSeconds < seconds)
            {
                t += 0.016;
                var phase = (t % 2.2) / 2.2;
                var x = (int)(width * 0.15 + width * 0.6 * phase);
                var y = (int)(height * 0.2 + height * 0.5 * phase);
                try { client.SendPointer(x, y, 1); } catch { }
                Thread.Sleep(16);
            }
            try { client.SendPointer(width / 2, height / 2, 0); } catch { }
        })
        { IsBackground = true };
        input.Start();

        while (connectSw.Elapsed.TotalSeconds < seconds)
            Thread.Sleep(100);

        var elapsed = connectSw.Elapsed.TotalSeconds;
        long droppedFastPath = 0;
        long rxBytes, txBytes, rxRecords, txRecords;
        lock (gate)
        {
            rxBytes = rxTapBytes;
            txBytes = txTapBytes;
            rxRecords = rxTapRecords;
            txRecords = txTapRecords;

            foreach (var line in logLines)
            {
                if (!line.Contains("RDP 丢弃 FastPath 压缩更新"))
                    continue;
                var at = line.IndexOf("累计 ", StringComparison.Ordinal);
                if (at < 0)
                    continue;
                at += 3;
                var end = line.IndexOf(' ', at);
                if (end < 0)
                    end = line.Length;
                if (long.TryParse(line.AsSpan(at, end - at), out var n))
                    droppedFastPath = n;
            }
        }

        Console.WriteLine();
        Console.WriteLine($"=== 带宽/首屏对照({(gfxOff ? "GFX 关(RDPEGDI 位图)" : "GFX 开")},{seconds}s,{width}x{height}) ===");
        Console.WriteLine($"会话时长={elapsed:F1}s 握手={handshakeMs}ms 首帧={firstFrameMs}ms(从发 Connect 算起) 帧={frames}");
        Console.WriteLine($"画面路径: {client.FramePath}");
        Console.WriteLine($"RDPEGDI 位图: 更新 {rawBitmapPdus} 批 / 载荷合计 {rawBitmapBytes} 字节({rawBitmapBytes / 1024.0 / 1024.0:F2} MB); " +
                          $"贴片 {tiles} 块(未压缩 {tilesRaw} / 压缩 {tilesCompressed}:平面 {tilesPlanar} + 交错RLE {tilesRle})");
        Console.WriteLine($"解码统计: DecodePduCount={client.DecodePduCount} DecodeBlockCount={client.DecodeBlockCount}");
        if (client.GfxStats is { } gfx)
            Console.WriteLine($"GFX 统计: {gfx}");
        if (tap)
            Console.WriteLine($"TLS 旁路: RX {rxBytes} 字节 / {rxRecords} 条记录({rxBytes / 1024.0:F1} KB); " +
                              $"TX {txBytes} 字节 / {txRecords} 条记录; RX 吞吐 {rxBytes / Math.Max(elapsed, 0.001) / 1024.0:F1} KB/s");
        if (droppedFastPath > 0)
            Console.WriteLine($"FastPath 压缩更新被丢弃累计: {droppedFastPath} 条");
        else
            Console.WriteLine("FastPath 压缩更新被丢弃累计: 0 条(服务端遵守不压缩协商)");

        return 0;
    }

    /// <summary>从 tap 日志行里取 " len=" 后面的整数长度。</summary>
    private static int ExtractLen(string line)
    {
        var at = line.IndexOf(" len=", StringComparison.Ordinal);
        if (at < 0)
            return -1;
        at += 5;
        var start = at;
        while (at < line.Length && char.IsDigit(line[at]))
            at++;
        return at > start && int.TryParse(line.AsSpan(start, at - start), out var len) ? len : -1;
    }
}
