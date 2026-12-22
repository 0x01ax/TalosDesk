using System.Diagnostics;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// RDP 6.0 平面位图(MS-RDPEGDI)的真机复验探针。
///
/// 强制关闭 GFX(只关本条连接),让服务端退回 RDPEGDI 慢路径,
/// 统计实际收到的 32bpp 压缩贴片的 FormatHeader:
///   CLL(颜色损失 0~7)、CS(色度二次采样)、RLE、NA(无 alpha 平面)分布,
/// 并对每个贴片独立跑一遍 RdpPlanarDecoder,记录成功/失败、消费字节数与失败原因。
/// CS、CLL&gt;1 与解码失败的贴片样本(原始码流 + 解出的像素 PNG)连同整屏截图一起落盘。
///
/// 用法:
///   rdpcheck --planarcheck &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;password|-&gt; [秒] [宽] [高] [输出目录] [performanceFlags十六进制]
///   密码给 "-" 时从设备清单取。
/// </summary>
internal static class PlanarCheck
{
    internal static int Run(string[] args)
    {
        if (args.Length < 5)
        {
            Console.Error.WriteLine("用法: rdpcheck --planarcheck <host> <port> <user> <password|-> [秒] [宽] [高] [输出目录] [performanceFlags十六进制]");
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

        var seconds = args.Length > 5 ? int.Parse(args[5]) : 15;
        var width = args.Length > 6 ? int.Parse(args[6]) : 1024;
        var height = args.Length > 7 ? int.Parse(args[7]) : 768;
        var outDir = args.Length > 8 ? args[8] : Path.Combine(Path.GetTempPath(), "planarcheck");
        var perfFlags = args.Length > 9 ? Convert.ToUInt32(args[9], 16) : 0u;
        Directory.CreateDirectory(outDir);
        BuildInfo.Warn();

        // 只影响本条连接:MCS 早期能力位与 DYNVC 通道接受两处都读 GfxOff,
        // 连接前置上,服务端就不走 GFX,而是发 RDPEGDI 位图。
        RdpDiagnostics.GfxDisabledOverride = true;
        Console.WriteLine($"目标={host}:{port} 用户={user} 尺寸={width}x{height} 时长={seconds}s " +
                          $"GfxOff={RdpDiagnostics.GfxOff} performanceFlags=0x{perfFlags:X} 输出={Path.GetFullPath(outDir)}");

        var gate = new object();
        var logLines = new List<string>();
        Action<string> log = line =>
        {
            lock (gate)
                logLines.Add(line);
            if (line.Contains("首帧") || line.Contains("丢弃 FastPath") || line.Contains("解码统计") ||
                line.Contains("GFX") || line.Contains("平面"))
                Console.WriteLine("  " + line);
        };

        RdpClient client;
        try
        {
            client = RdpClient.Connect(host, port, user, password, log,
                width: width, height: height, timeoutSeconds: 15, performanceFlags: perfFlags);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[连接失败] {ex.Message}");
            return 1;
        }

        // 统计全部在 gate 锁内更新;贴片解码在锁外做(回调本身只在接收线程上跑)。
        long totalRects = 0, compressedRects = 0, planarRects = 0, interleavedRleRects = 0, uncompressedRects = 0;
        var bppCounts = new Dictionary<int, int>();
        var headerCounts = new Dictionary<byte, int>();
        var planarSizes = new Dictionary<string, int>();
        var fieldCounts = new int[8];
        long csCount = 0, rleCount = 0, naCount = 0;
        long decodeOk = 0, decodeFail = 0;
        long exactConsumed = 0, paddedConsumed = 0, shortConsumed = 0;
        var failStops = new Dictionary<string, int>();
        var savedSamples = new HashSet<string>();
        var savedFiles = new List<string>();
        var sampleCounter = 0;

        var screenGate = new object();
        byte[]? screenshot = null;
        int screenW = width, screenH = height;
        var frames = 0;

        client.Status += text => Console.WriteLine($"  [状态] {text}");
        client.Closed += code => Console.WriteLine($"  [已关闭] code={code}");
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

                // 把脏矩形拷进自己的整屏快照(只拷可见范围)。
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

        client.TileReceived += rect =>
        {
            var planar = rect.IsPlanarCompressed;
            byte header = 0;
            var cll = 0;
            var cs = false;
            var rle = false;
            var na = false;
            var ok = false;
            var consumed = 0;
            var stop = "";
            byte[]? decoded = null;

            if (planar && rect.Data.Length > 0)
            {
                header = rect.Data[0];
                cll = header & 0x07;
                cs = (header & 0x08) != 0;
                rle = (header & 0x10) != 0;
                na = (header & 0x20) != 0;
                ok = RdpPlanarDecoder.TryDecompress(rect.Data, rect.Width, rect.Height, out decoded);
                consumed = RdpPlanarDecoder.LastBytesConsumed;
                stop = RdpPlanarDecoder.LastStop;
            }

            // 样本:CS / CLL>1 / 解码失败 各留一份,其余格式头也留第一个样本,
            // 同类 & 同尺寸 & 同格式头只存第一份。
            string? sampleTag = null;
            if (planar && rect.Data.Length > 0)
            {
                if (cs)
                    sampleTag = "cs";
                else if (cll > 1)
                    sampleTag = $"cll{cll}";
                else if (!ok)
                    sampleTag = "fail";
                else
                    sampleTag = "hdr";
            }

            var saveSample = false;
            if (sampleTag is not null)
            {
                lock (gate)
                    saveSample = savedSamples.Add($"{sampleTag}-{rect.Width}x{rect.Height}-0x{header:X2}");
            }

            if (saveSample && sampleTag is not null)
            {
                var index = Interlocked.Increment(ref sampleCounter);
                var stem = $"{index:D3}-{sampleTag}-{rect.Width}x{rect.Height}-0x{header:X2}";
                var binPath = Path.Combine(outDir, stem + ".bin");
                File.WriteAllBytes(binPath, rect.Data);
                lock (gate)
                    savedFiles.Add(binPath);

                if (ok && decoded is { Length: > 0 })
                {
                    // Combine 输出的是自下而上行序(贴图时再翻转),落 PNG 前翻回来才和屏幕一致。
                    var flipped = new byte[decoded.Length];
                    var rowBytes = rect.Width * 4;
                    for (var y = 0; y < rect.Height; y++)
                        Buffer.BlockCopy(decoded, (rect.Height - 1 - y) * rowBytes, flipped, y * rowBytes, rowBytes);
                    var pngPath = Path.Combine(outDir, stem + ".png");
                    RdpProbe.PngWriter.SaveBgra(pngPath, rect.Width, rect.Height, flipped);
                    lock (gate)
                        savedFiles.Add(pngPath);
                }
            }

            lock (gate)
            {
                totalRects++;
                bppCounts[rect.BitsPerPixel] = bppCounts.GetValueOrDefault(rect.BitsPerPixel) + 1;
                if (rect.IsCompressed)
                {
                    compressedRects++;
                    if (planar)
                        planarRects++;
                    else
                        interleavedRleRects++;
                }
                else
                {
                    uncompressedRects++;
                }

                if (planar)
                {
                    headerCounts[header] = headerCounts.GetValueOrDefault(header) + 1;
                    fieldCounts[cll]++;
                    if (cs)
                        csCount++;
                    if (rle)
                        rleCount++;
                    if (na)
                        naCount++;
                    var sizeKey = $"{rect.Width}x{rect.Height}";
                    planarSizes[sizeKey] = planarSizes.GetValueOrDefault(sizeKey) + 1;

                    if (ok)
                    {
                        decodeOk++;
                        if (consumed == rect.Data.Length)
                            exactConsumed++;
                        else if (consumed < rect.Data.Length)
                            paddedConsumed++;
                        else
                            shortConsumed++;
                    }
                    else
                    {
                        decodeFail++;
                        var key = string.IsNullOrEmpty(stop) ? "(未给出原因)" : stop;
                        failStops[key] = failStops.GetValueOrDefault(key) + 1;
                    }
                }
            }
        };

        var clock = Stopwatch.StartNew();

        // 桌面完全静止时服务端只发首屏,贴片样本太少;前几秒在桌面空白处按住左键来回拖,
        // 服务端会持续重绘选择框区域(和 FrameRate 同一套手法)。
        var input = new Thread(() =>
        {
            var t = 0.0;
            while (clock.Elapsed.TotalSeconds < Math.Min(seconds, 5))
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

        while (clock.Elapsed.TotalSeconds < seconds)
            Thread.Sleep(100);

        Console.WriteLine();
        Console.WriteLine($"=== RDP 6.0 平面位图复验({seconds}s, 请求尺寸 {width}x{height}, GFX 关闭) ===");
        Console.WriteLine($"帧={frames} 画面路径: {client.FramePath}");
        Console.WriteLine($"位图贴片合计 {totalRects} 块(压缩 {compressedRects}: 平面 {planarRects} / 交错RLE {interleavedRleRects}; 未压缩 {uncompressedRects})");
        Console.WriteLine("位深分布: " + string.Join(" ", bppCounts.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}bpp={kv.Value}")));

        if (planarRects > 0)
        {
            Console.WriteLine("平面贴片 FormatHeader 分布: " + string.Join(" ",
                headerCounts.OrderBy(kv => kv.Key).Select(kv => $"0x{kv.Key:X2}={kv.Value}")));
            Console.WriteLine("  CLL 分布: " + string.Join(" ", Enumerable.Range(0, 8).Select(i => $"{i}:{fieldCounts[i]}")));
            Console.WriteLine($"  CS(色度二次采样)={csCount}  RLE={rleCount}  NA(无 alpha)={naCount}");
            Console.WriteLine("  尺寸分布: " + string.Join(" ",
                planarSizes.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}×{kv.Value}")));
            Console.WriteLine($"  独立解码: 成功 {decodeOk} / 失败 {decodeFail}; " +
                              $"消费字节==码流长度 {exactConsumed}, 末尾多字节 {paddedConsumed}, 消费超长 {shortConsumed}");
            if (failStops.Count > 0)
                Console.WriteLine("  失败原因: " + string.Join(" | ",
                    failStops.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}×{kv.Value}")));
            Console.WriteLine(csCount > 0
                ? "  判定: 真机观测到色度二次采样(CS)贴片。"
                : "  判定: 本次会话未观测到 CS 贴片(服务端未下发)。");
        }
        else
        {
            Console.WriteLine("判定: 未收到任何 RDP 6.0 平面压缩贴片。");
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

        lock (gate)
        {
            if (savedFiles.Count > 0)
            {
                Console.WriteLine($"样本文件({savedFiles.Count} 个):");
                foreach (var file in savedFiles)
                    Console.WriteLine("  " + file);
            }

            var interesting = logLines.Where(line =>
                line.Contains("RDP 位图") || line.Contains("解码统计") || line.Contains("丢弃 FastPath") ||
                line.Contains("不协商") || line.Contains("首帧")).ToList();
            if (interesting.Count > 0)
            {
                Console.WriteLine($"关键日志({interesting.Count} 条,最多列 20 条):");
                foreach (var line in interesting.Take(20))
                    Console.WriteLine("  " + line);
            }
        }

        return 0;
    }
}
