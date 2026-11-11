using System.Text;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 抓服务端发来的指针更新原始字节,确认 FastPath 扩展码(0x5~0xC)的真实载荷格式。
///
/// 日志已证明这台服务端在 FastPath 里发 NewPointer/CachedPointer/PointerHidden,
/// 但载荷布局不能照抄慢路径 TS_POINTER_* 的结构 —— 先把字节钉下来再写解码器。
/// 连接后会主动拖鼠标到几个位置,逼服务端回 PointerPosition,顺便看坐标是否跟手。
/// </summary>
internal static class PointerDump
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, string outDir, int holdSeconds)
    {
        Directory.CreateDirectory(outDir);

        var logPath = Path.Combine(outDir, "pointers.log");
        var logSb = new StringBuilder();
        var counts = new Dictionary<int, int>();
        var savedShapes = 0;
        var gate = new object();

        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.FastPathUpdates = updates =>
        {
            foreach (var update in updates)
            {
                // 0x7 没名字但日志里可能露头,一并抓;位图和已知类型跳过。
                if (update.UpdateCode is < 5 or > 0xC)
                    continue;

                lock (gate)
                {
                    counts.TryGetValue(update.UpdateCode, out var n);
                    counts[update.UpdateCode] = n + 1;

                    var head = string.Join(' ',
                        update.Data.Take(48).Select(b => b.ToString("X2")));
                    logSb.AppendLine($"#{counts[update.UpdateCode]} code=0x{update.UpdateCode:X} " +
                        $"size={update.Data.Length} frag={update.Fragment} head=[{head}]");

                    // 形状类更新每种存两份全量字节,离线对着十六进制推布局。
                    if (update.UpdateCode is 9 or 0xB or 0xC && savedShapes < 6)
                    {
                        var file = Path.Combine(outDir,
                            $"ptr_{update.UpdateCode:X}_{counts[update.UpdateCode]}.bin");
                        File.WriteAllBytes(file, update.Data);
                        savedShapes++;
                        logSb.AppendLine($"    saved {file}");
                    }
                }
            }
        };

        // 拖出一串位置,让远端光标动起来(指针形状常随悬停区域变,顺带触发 NewPointer)。
        var path = new (int X, int Y)[]
        {
            (width / 4, height / 4), (width / 2, height / 2), (width * 3 / 4, height / 3),
            (width / 3, height * 2 / 3), (width / 2, height / 2),
        };
        var deadline = DateTime.UtcNow.AddSeconds(holdSeconds);
        var i = 0;
        while (DateTime.UtcNow < deadline)
        {
            var (x, y) = path[i++ % path.Length];
            client.SendPointer(x, y, 0);
            Thread.Sleep(400);
        }

        lock (gate)
        {
            File.WriteAllText(logPath, logSb.ToString());
            Console.WriteLine($"共 {counts.Values.Sum()} 条指针更新 → {logPath}");
            foreach (var (code, n) in counts.OrderBy(kv => kv.Key))
                Console.WriteLine($"  code=0x{code:X}: {n} 条");
        }

        return counts.Count > 0 ? 0 : 1;
    }

    /// <summary>离线验证解码器:把 --ptrdump 存的形状 .bin 解回 PNG,肉眼看形状/朝向/透明。</summary>
    public static int Decode(string binPath, string pngPath)
    {
        var data = File.ReadAllBytes(binPath);
        // .bin 只存了 updateData、没存 updateCode,三种头长都试一遍。
        var codes = new[] { RdpFastPath.UpdateTypeNewPointer, RdpFastPath.UpdateTypeColorPointer, RdpFastPath.UpdateTypeLargePointer };
        foreach (var code in codes)
        {
            if (!RdpPointerCodec.TryParseShape(data, code, out var shape, out var cacheIndex))
                continue;
            Console.WriteLine($"shape={shape.Width}x{shape.Height} hotspot=({shape.HotspotX},{shape.HotspotY}) cacheIndex={cacheIndex} code=0x{code:X}");
            RdpProbe.PngWriter.SaveBgra(pngPath, shape.Width, shape.Height, shape.Bgra);
            Console.WriteLine($"→ {pngPath}");
            return 0;
        }

        Console.Error.WriteLine("载荷解不开(头部不自洽或位深不认识)");
        return 1;
    }
}
