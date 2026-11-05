using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 离线重放抓包文件:把每条 TS_BITMAP_DATA 的所有条目按顺序解出来,拼成整屏。
///
/// 走的是和产品完全一样的解码路径(RdpBitmapUpdate.Parse + RdpFramebuffer.Apply),
/// 所以这里出来的画面就等于产品会显示的画面。
///
/// 抓包文件格式:[4 字节长度][原始字节],顺序拼接。
/// </summary>
internal static class OfflineCapture
{
    public static int Run(string path, int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var raw = File.ReadAllBytes(path);
        Console.WriteLine($"抓包 {raw.Length} 字节");

        var frame = new RdpFramebuffer(width, height);
        var msgIndex = 0;
        var pos = 0;
        var tileCount = 0;
        var stats = new Dictionary<string, int>();

        while (pos + 4 <= raw.Length)
        {
            var len = raw[pos] | (raw[pos + 1] << 8) | (raw[pos + 2] << 16) | (raw[pos + 3] << 24);
            pos += 4;
            if (len <= 0 || pos + len > raw.Length)
                break;

            var msg = raw[pos..(pos + len)];
            pos += len;
            msgIndex++;

            if (msg.Length < 4)
                continue;

            var count = msg[2] | (msg[3] << 8);
            var mpos = 4;

            for (var i = 0; i < count; i++)
            {
                if (mpos + 18 > msg.Length)
                    break;

                var dlen = msg[mpos + 16] | (msg[mpos + 17] << 8);
                mpos += 18;

                if (mpos + dlen > msg.Length)
                    break;

                mpos += dlen;
                tileCount++;
            }

            // 用产品代码解析这一条报文。
            var rects = RdpBitmapUpdate.Parse(msg);
            foreach (var rect in rects)
            {
                var key = $"{rect.Width}x{rect.Height}@{rect.BitsPerPixel}|len={rect.Data.Length}";
                stats.TryGetValue(key, out var c);
                stats[key] = c + 1;

                try
                {
                    frame.Apply(rect);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  应用贴片失败: {ex.Message}");
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"共 {msgIndex} 条报文,{tileCount} 块贴片,已应用 {frame.RectCount} 块");
        Console.WriteLine($"解码异常 {frame.DecodeAnomalies} 块");
        Console.WriteLine("贴片规格分布:");
        foreach (var kv in stats.OrderByDescending(k => k.Value).Take(10))
            Console.WriteLine($"  {kv.Key,-28} x{kv.Value}");

        var png = Path.Combine(outDir, $"capture-{width}x{height}.png");
        RdpProbe.PngWriter.SaveBgra(png, width, height, frame.Pixels);
        Console.WriteLine($"→ {png}");

        return 0;
    }
}
