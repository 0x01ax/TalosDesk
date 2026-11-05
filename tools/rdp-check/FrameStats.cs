using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 统计最终帧缓冲的颜色分布,以及「哪些区域还是初始填充色」。
/// 用来判断画面到底是「解错了」还是「真的是这样」。
/// </summary>
internal static class FrameStats
{
    public static int Run(string path, int width, int height)
    {
        var raw = File.ReadAllBytes(path);
        var frame = new RdpFramebuffer(width, height);
        var pos = 0;

        while (pos + 4 <= raw.Length)
        {
            var len = raw[pos] | (raw[pos + 1] << 8) | (raw[pos + 2] << 16) | (raw[pos + 3] << 24);
            pos += 4;
            if (len <= 0 || pos + len > raw.Length)
                break;

            var msg = raw[pos..(pos + len)];
            pos += len;

            if (msg.Length < 4)
                continue;

            foreach (var rect in RdpBitmapUpdate.Parse(msg))
            {
                try
                {
                    frame.Apply(rect);
                }
                catch
                {
                    // 忽略单块失败。
                }
            }
        }

        var px = frame.Pixels;
        var hist = new Dictionary<string, int>();
        var blackPixels = 0;
        var whitePixels = 0;
        var rSum = 0L;
        var gSum = 0L;
        var bSum = 0L;
        var n = width * height;

        for (var i = 0; i < n; i++)
        {
            var b = px[i * 4];
            var g = px[i * 4 + 1];
            var r = px[i * 4 + 2];
            rSum += r;
            gSum += g;
            bSum += b;

            if (r < 8 && g < 8 && b < 8)
                blackPixels++;
            if (r > 247 && g > 247 && b > 247)
                whitePixels++;

            var key = $"{r},{g},{b}";
            hist.TryGetValue(key, out var c);
            hist[key] = c + 1;
        }

        Console.WriteLine($"整屏 {width}x{height}");
        Console.WriteLine($"平均 RGB = ({rSum / n}, {gSum / n}, {bSum / n})");
        Console.WriteLine($"纯黑像素 {blackPixels} ({100.0 * blackPixels / n:P1})");
        Console.WriteLine($"纯白像素 {whitePixels} ({100.0 * whitePixels / n:P1})");
        Console.WriteLine($"不同颜色数 {hist.Count}");
        Console.WriteLine("出现最多的 10 个颜色:");
        foreach (var kv in hist.OrderByDescending(k => k.Value).Take(10))
            Console.WriteLine($"  RGB({kv.Key}) x{kv.Value} ({100.0 * kv.Value / n:P1})");

        // 逐 64x64 块统计一下,看哪些区域有真实内容、哪些还是空。
        Console.WriteLine();
        Console.WriteLine("按 64x64 分块统计非黑像素比例(>5% 视为有内容):");
        for (var by = 0; by < height; by += 64)
        {
            var line = new System.Text.StringBuilder();
            for (var bx = 0; bx < width; bx += 64)
            {
                var content = 0;
                var total = 0;
                for (var y = by; y < Math.Min(by + 64, height); y++)
                {
                    for (var x = bx; x < Math.Min(bx + 64, width); x++)
                    {
                        var i = (y * width + x) * 4;
                        if (px[i] < 8 && px[i + 1] < 8 && px[i + 2] < 8)
                            continue;

                        content++;
                    }

                    total += Math.Min(bx + 64, width) - bx;
                }

                var pct = total == 0 ? 0 : 100.0 * content / total;
                line.Append(pct > 5 ? " #" : " .");
            }

            Console.WriteLine($"  y={by,4} {line}");
        }

        return 0;
    }
}
