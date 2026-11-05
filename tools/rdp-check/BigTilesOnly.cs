using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 决定性实验:把屏幕**只**用「大贴片」(真实内容,几 KB)拼出来,跳过小贴片。
///
/// 背景:服务端发的小贴片全是同一个 505 字节的码流(md5 相同),解出来是彩色噪点。
/// 如果只用大贴片拼出来的屏幕是干净的,就证明问题出在小贴片的解码上;
/// 如果照样花,问题在合成或大贴片上。
/// </summary>
internal static class BigTilesOnly
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var big = new byte[width * height * 4];
        var all = new byte[width * height * 4];
        var smallCount = 0;
        var bigCount = 0;

        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.TileReceived = rect =>
        {
            var data = rect.RawPayload.Length >= 8 ? rect.RawPayload[8..] : rect.RawPayload;
            var pixels = RdpRleDecoder.Decompress(data, 4, rect.Width, rect.Height);

            Blit(all, width, height, rect.DestLeft, rect.DestTop, rect.Width, rect.Height, pixels, RdpRleDecoder.LastPixelsWritten);

            if (rect.Data.Length > 1000)
            {
                bigCount++;
                Blit(big, width, height, rect.DestLeft, rect.DestTop, rect.Width, rect.Height, pixels, RdpRleDecoder.LastPixelsWritten);
            }
            else
            {
                smallCount++;
            }
        };

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && bigCount < 100)
            Thread.Sleep(200);

        RdpProbe.PngWriter.SaveBgra(Path.Combine(outDir, "all-tiles.png"), width, height, all);
        RdpProbe.PngWriter.SaveBgra(Path.Combine(outDir, "big-tiles-only.png"), width, height, big);

        Console.WriteLine($"小贴片 {smallCount} 块,大贴片 {bigCount} 块");
        Console.WriteLine($"全部贴片 → all-tiles.png");
        Console.WriteLine($"只用大贴片 → big-tiles-only.png");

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
