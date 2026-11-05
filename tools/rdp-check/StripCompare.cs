using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 决定性对照:同一批贴片,「剥那 8 字节」和「不剥」各解一次,各贴一张整屏。
///
/// 贴图方向照抄 RdpBitmapUpdate.Blit(自下而上),解不满的块按解出来的部分贴
/// (不满就整块丢掉会误导判断 —— 服务端有不少块本来就只解出 4025/4096 个像素)。
/// </summary>
internal static class StripCompare
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var screenA = new byte[width * height * 4];
        var screenB = new byte[width * height * 4];
        var tilesA = 0;
        var tilesB = 0;

        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.TileReceived = rect =>
        {
            if (rect.RawPayload.Length == 0)
                return;

            // A: 原样(不剥)
            var a = RdpRleDecoder.Decompress(rect.RawPayload, 4, rect.Width, rect.Height);
            Blit(screenA, width, height, rect.DestLeft, rect.DestTop, rect.Width, rect.Height, a, RdpRleDecoder.LastPixelsWritten);
            tilesA++;

            // B: 剥掉前 8 字节
            var payload = rect.RawPayload.Length >= 8 ? rect.RawPayload[8..] : rect.RawPayload;
            var b = RdpRleDecoder.Decompress(payload, 4, rect.Width, rect.Height);
            Blit(screenB, width, height, rect.DestLeft, rect.DestTop, rect.Width, rect.Height, b, RdpRleDecoder.LastPixelsWritten);
            tilesB++;
        };

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && tilesA < 100)
            Thread.Sleep(200);

        var pngA = Path.Combine(outDir, "A-nostrip.png");
        var pngB = Path.Combine(outDir, "B-strip8.png");
        RdpProbe.PngWriter.SaveBgra(pngA, width, height, screenA);
        RdpProbe.PngWriter.SaveBgra(pngB, width, height, screenB);

        Console.WriteLine($"A 不剥头: {tilesA} 块, 噪点率 {Noise(screenA, width, height):P2} → A-nostrip.png");
        Console.WriteLine($"B 剥 8 字节: {tilesB} 块, 噪点率 {Noise(screenB, width, height):P2} → B-strip8.png");

        return 0;
    }

    /// <summary>贴图,方向照抄 RdpBitmapUpdate.Blit:压缩位图是自下而上的。</summary>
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

            // 解码输出的第一扫描行是图像的最底行,所以要反过来贴。
            var srcRow = (h - 1 - row) * stride;
            if (srcRow + stride > pixels.Length)
                continue;

            var dst = dstY * sw * 4 + x * 4;
            Buffer.BlockCopy(pixels, srcRow, screen, dst, stride);
        }
    }

    /// <summary>噪点率:相邻像素亮度差超过 90 的比例。</summary>
    private static double Noise(byte[] pixels, int w, int h)
    {
        var noisy = 0;
        var total = 0;
        for (var y = 0; y < h; y += 2)
        {
            for (var x = 1; x < w; x += 2)
            {
                var i = (y * w + x) * 4;
                var j = i - 4;
                var d = Math.Abs(pixels[i] - pixels[j]) + Math.Abs(pixels[i + 1] - pixels[j + 1]) + Math.Abs(pixels[i + 2] - pixels[j + 2]);
                total++;
                if (d > 90)
                    noisy++;
            }
        }

        return total == 0 ? 0 : (double)noisy / total;
    }
}
