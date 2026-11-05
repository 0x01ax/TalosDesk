using System.Text;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 把服务端发来的位图贴片逐块 dump 出来,用来定位「画面是花的」到底出在哪一环。
///
/// 每块贴片:原始码流存 .bin,解码结果单独存一张 PNG。
/// 同一块贴片在「画面正常」和「画面是花的」两次会话里应该长得一模一样 ——
/// 如果码流一样而解码结果不同,是解码器的锅;如果码流本身就不一样,是服务端发了不同的东西。
/// </summary>
internal static class TileDump
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, string outDir)
    {
        return Run(host, port, user, password, width, height, outDir, 20, null, 8);
    }

    /// <param name="region">只 dump 与这片矩形(x,y,w,h)相交的贴片;null = 不限。</param>
    /// <param name="maxTiles">最多 dump 几块。</param>
    public static int Run(string host, int port, string user, string password,
        int width, int height, string outDir, int seconds, (int X, int Y, int W, int H)? region, int maxTiles)
    {
        Directory.CreateDirectory(outDir);

        var index = 0;
        var wanted = new HashSet<string>();   // 只要第一行(前 8 块)就够定位了
        var limit = maxTiles;
        var anomalyLines = new List<string>();

        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.TileReceived = rect =>
        {
            // 产品解码(Apply 刚跑完)统计有异常就单独收一份,不受 dump limit 影响。
            // Last* 是静态量,反映的就是刚才那块贴片的解码结果。
            var bad = rect.IsCompressed && !rect.IsPlanarCompressed &&
                (RdpRleDecoder.LastPixelsWritten != rect.Width * rect.Height
                || RdpRleDecoder.LastBytesConsumed != rect.Data.Length);
            if (bad)
            {
                var badDir = Path.Combine(outDir, "anomalous");
                Directory.CreateDirectory(badDir);
                File.WriteAllBytes(Path.Combine(badDir,
                    $"bad-x{rect.DestLeft}-y{rect.DestTop}-{rect.Width}x{rect.Height}-{rect.Data.Length}B.bin"), rect.Data);
                lock (anomalyLines)
                {
                    anomalyLines.Add($"x{rect.DestLeft} y{rect.DestTop} {rect.Width}x{rect.Height}@{rect.BitsPerPixel} " +
                        $"len={rect.Data.Length} 像素={RdpRleDecoder.LastPixelsWritten}/{rect.Width * rect.Height} " +
                        $"消费={RdpRleDecoder.LastBytesConsumed} 停止={RdpRleDecoder.LastStop}");
                }
            }

            if (index >= limit)
                return;

            if (region is { } r &&
                (rect.DestLeft >= r.X + r.W || rect.DestRight < r.X ||
                 rect.DestTop >= r.Y + r.H || rect.DestBottom < r.Y))
                return;

            var name = $"tile-{index:000}-x{rect.DestLeft}-y{rect.DestTop}-{rect.Width}x{rect.Height}";
            index++;

            var bin = Path.Combine(outDir, name + ".bin");
            File.WriteAllBytes(bin, rect.Data);

            // 原始 payload(含可能存在的 TS_CD_HEADER)另存一份,用来核对剥头剥对没有。
            var raw = Path.Combine(outDir, name + ".raw.bin");
            File.WriteAllBytes(raw, rect.RawPayload);

            Console.WriteLine($"  贴片{index}: {rect.Width}x{rect.Height}@{rect.BitsPerPixel} " +
                $"位置({rect.DestLeft},{rect.DestTop}) flags=0x{rect.Flags:X4} " +
                $"码流{rect.Data.Length}字节 原始{rect.RawPayload.Length}字节 " +
                $"头={Convert.ToHexString(rect.RawPayload.AsSpan(0, Math.Min(16, rect.RawPayload.Length)))}");

            // 单独解一次,存成 PNG,直接看解出来的像素对不对。
            var bytesPerPixel = rect.BitsPerPixel == 15 ? 2 : rect.BitsPerPixel / 8;
            byte[] pixels;
            if (rect.IsPlanarCompressed)
            {
                // 32bpp 走 RDP 6.0 平面编码,和交错 RLE 是两套格式,不能混用解码器。
                if (!RdpPlanarDecoder.TryDecompress(rect.Data, rect.Width, rect.Height, out pixels))
                {
                    Console.WriteLine($"    平面解码失败: {RdpPlanarDecoder.LastStop}");
                    pixels = [];
                }
            }
            else if (rect.IsCompressed)
                pixels = RdpRleDecoder.Decompress(rect.Data, bytesPerPixel, rect.Width, rect.Height);
            else
                pixels = rect.Data;

            Console.WriteLine($"    解码: 像素 {RdpRleDecoder.LastPixelsWritten}/{rect.Width * rect.Height} " +
                $"消费 {RdpRleDecoder.LastBytesConsumed}/{rect.Data.Length} 停止={RdpRleDecoder.LastStop}");

            // SaveBgra 按 4 字节/像素索引,16/24bpp 解出来的缓冲是每像素 2/3 字节,
            // 直接喂进去会越界(IndexOutOfRange 还会打断 RdpClient 读循环)——先升成 BGRA。
            var bgra = ToBgra(pixels, bytesPerPixel);
            if (bgra.Length >= rect.Width * rect.Height * 4)
            {
                var png = Path.Combine(outDir, name + ".png");
                RdpProbe.PngWriter.SaveBgra(png, rect.Width, rect.Height, bgra);
            }

            _ = wanted;
        };

        // 整条 TS_BITMAP_DATA 也存一份:贴片是从它里面按 length 切出来的,
        // 切错偏移的话单看贴片没法判断,得回到原始数据上核对。
        client.RawBitmapData = rawData =>
        {
            var path = Path.Combine(outDir, "raw-bitmap-data.bin");
            if (File.Exists(path))
                return;

            File.WriteAllBytes(path, rawData);
            Console.WriteLine($"  TS_BITMAP_DATA {rawData.Length} 字节: " +
                Convert.ToHexString(rawData.AsSpan(0, Math.Min(48, rawData.Length))));
        };

        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline && index < limit)
            Thread.Sleep(200);

        Console.WriteLine($"共 dump {index} 块贴片到 {outDir}");
        File.WriteAllLines(Path.Combine(outDir, "anomalies.txt"), anomalyLines);
        Console.WriteLine($"异常贴片 {anomalyLines.Count} 块(anomalous/)");
        return 0;
    }

    /// <summary>把每像素 2/3 字节的解码结果升成 SaveBgra 要的 4 字节/像素(RGB565/RGB888 → BGRA)。</summary>
    internal static byte[] ToBgra(byte[] src, int bytesPerPixel)
    {
        if (bytesPerPixel == 4)
            return src;

        var dst = new byte[src.Length / bytesPerPixel * 4];
        for (var i = 0; i + bytesPerPixel <= src.Length; i += bytesPerPixel)
        {
            var o = i / bytesPerPixel * 4;
            if (bytesPerPixel == 2)
            {
                ushort v = (ushort)(src[i] | (src[i + 1] << 8));
                dst[o] = (byte)(((v & 0x1F) << 3) | ((v & 0x1F) >> 2));   // B
                dst[o + 1] = (byte)(((v >> 5) & 0x3F) << 2 | ((v >> 5) & 0x3) << 1); // G
                dst[o + 2] = (byte)(((v >> 11) << 3) | ((v >> 11) >> 2)); // R
                dst[o + 3] = 0xFF;
            }
            else
            {
                dst[o] = src[i];
                dst[o + 1] = src[i + 1];
                dst[o + 2] = src[i + 2];
                dst[o + 3] = 0xFF;
            }
        }
        return dst;
    }
}
