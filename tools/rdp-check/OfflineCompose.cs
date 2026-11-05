using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 离线把一整条 TS_BITMAP_DATA 的所有条目解出来,拼成整屏 PNG。
///
/// 不连服务器 —— 直接吃之前 dump 下来的原始报文。这样可以对同一份数据反复试各种
/// 解码参数,不用一次次去连 .59(连太勤会被限流)。
/// </summary>
internal static class OfflineCompose
{
    public static int Run(string path, int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var raw = File.ReadAllBytes(path);
        Console.WriteLine($"报文 {raw.Length} 字节");

        var count = raw[2] | (raw[3] << 8);
        Console.WriteLine($"条目数 {count}");

        var screen = new byte[width * height * 4];
        var pos = 4;
        var index = 0;

        for (; index < count; index++)
        {
            if (pos + 18 > raw.Length)
                break;

            var dl = raw[pos] | (raw[pos + 1] << 8);
            var dt = raw[pos + 2] | (raw[pos + 3] << 8);
            var w = raw[pos + 8] | (raw[pos + 9] << 8);
            var h = raw[pos + 10] | (raw[pos + 11] << 8);
            var bpp = raw[pos + 12] | (raw[pos + 13] << 8);
            var flags = raw[pos + 14] | (raw[pos + 15] << 8);
            var len = raw[pos + 16] | (raw[pos + 17] << 8);
            pos += 18;

            if (pos + len > raw.Length)
                break;

            var payload = raw[pos..(pos + len)];
            pos += len;

            var hasCdHeader = (flags & 0x0001) != 0 && (flags & 0x0400) == 0;
            var stream = hasCdHeader && payload.Length >= 8 ? payload[8..] : payload;

            var bytesPerPixel = bpp == 15 ? 2 : bpp / 8;
            var pixels = RdpRleDecoder.Decompress(stream, bytesPerPixel, w, h);

            // Blit 按 4 字节/像素搬行,16/24bpp 的解码结果先升成 BGRA,不然整屏是白的。
            pixels = TileDump.ToBgra(pixels, bytesPerPixel);

            var written = RdpRleDecoder.LastPixelsWritten;
            var consumed = RdpRleDecoder.LastBytesConsumed;
            var stop = RdpRleDecoder.LastStop;

            Console.WriteLine($"  条目 {index,2}: ({dl,4},{dt,4}) {w,3}x{h,3}@{bpp} flags=0x{flags:X4} len={len,6} " +
                $"剥头={hasCdHeader} → 像素 {written,6}/{w * h,-6} 消费 {consumed,6}/{stream.Length,-6} 停止={stop}");

            Blit(screen, width, height, dl, dt, w, h, pixels, written);
        }

        Console.WriteLine($"切分后剩 {raw.Length - pos} 字节(应为 0)");

        var png = Path.Combine(outDir, $"offline-{width}x{height}.png");
        RdpProbe.PngWriter.SaveBgra(png, width, height, screen);
        Console.WriteLine($"→ {png}");

        return 0;
    }

    private static void Blit(byte[] screen, int sw, int sh, int x, int y, int w, int h, byte[] pixels, int written)
    {
        if (x + w > sw || written <= 0)
            return;

        var rows = Math.Min(h, written / w);
        var stride = w * 4;
        for (var row = 0; row < rows; row++)
        {
            var dstY = y + row;
            if (dstY < 0 || dstY >= sh)
                continue;

            var srcRow = (h - 1 - row) * stride;
            if (srcRow + stride > pixels.Length)
                continue;

            Buffer.BlockCopy(pixels, srcRow, screen, dstY * sw * 4 + x * 4, stride);
        }
    }
}
