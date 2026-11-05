using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 把抓包里所有贴片按几种「平面顺序 / alpha 处理」假设分别渲染成整屏 PNG,肉眼对比。
///
/// 已知:4 个平面的字节数是确定的(1 + 4×每平面字节),但 alpha 平面解出来全 0,
/// 所以要试:
///   A. Alpha 在前(规范顺序),alpha 强制当不透明
///   B. Alpha 在后,alpha 强制当不透明
///   C. 前 3 个平面是 R,G,B,第 4 个是 alpha
/// </summary>
internal static class OrderVariants
{
    public static int Run(string path, int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var raw = File.ReadAllBytes(path);
        var screens = new Dictionary<string, byte[]>
        {
            ["A_alpha先_自上而下"] = new byte[width * height * 4],
            ["B_alpha后_自上而下"] = new byte[width * height * 4],
            ["A_alpha先_上下翻转"] = new byte[width * height * 4],
            ["B_alpha后_上下翻转"] = new byte[width * height * 4],
        };

        var pos = 0;
        var tiles = 0;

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
                if (!RdpPlanarDecoder.TryDecompress(rect.Data, rect.Width, rect.Height, out _))
                    continue;

                var p = RdpPlanarDecoder.LastPlanes;
                tiles++;

                // p 是按「流里的先后顺序」排的 4 个平面。
                // A: p0=Alpha, p1=R, p2=G, p3=B
                Blit(screens["A_alpha先_自上而下"], width, height, rect, p[1], p[2], p[3], false);
                // B: p0=R, p1=G, p2=B, p3=Alpha
                Blit(screens["B_alpha后_自上而下"], width, height, rect, p[0], p[1], p[2], false);
                // 同样两种,但上下翻转
                Blit(screens["A_alpha先_上下翻转"], width, height, rect, p[1], p[2], p[3], true);
                Blit(screens["B_alpha后_上下翻转"], width, height, rect, p[0], p[1], p[2], true);
            }
        }

        Console.WriteLine($"处理 {tiles} 块贴片");

        foreach (var kv in screens)
        {
            var png = Path.Combine(outDir, $"{kv.Key}.png");
            RdpProbe.PngWriter.SaveBgra(png, width, height, kv.Value);
            Console.WriteLine($"→ {png}");
        }

        return 0;
    }

    private static void Blit(byte[] screen, int sw, int sh, RdpBitmapRect rect, byte[] r, byte[] g, byte[] b, bool flip)
    {
        var w = rect.Width;
        var h = rect.Height;
        if (r.Length < w * h || g.Length < w * h || b.Length < w * h)
            return;

        for (var y = 0; y < h; y++)
        {
            var dstY = rect.DestTop + (flip ? h - 1 - y : y);
            if (dstY < 0 || dstY >= sh)
                continue;

            for (var x = 0; x < w; x++)
            {
                var dstX = rect.DestLeft + x;
                if (dstX < 0 || dstX >= sw)
                    continue;

                var src = y * w + x;
                var dst = (dstY * sw + dstX) * 4;
                screen[dst] = b[src];
                screen[dst + 1] = g[src];
                screen[dst + 2] = r[src];
                screen[dst + 3] = 0xFF;
            }
        }
    }
}
