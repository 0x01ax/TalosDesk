using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 抓「高度不是 64 整数倍」时服务端发的半行贴片(64x32),单独解码存 PNG。
///
/// 背景:1024x768 / 1280x768 画面干净,1024x800 / 1280x800 / 1444x810 全花。
/// 唯一的结构差异:高度不是 64 的整数倍时,服务端会多发一行 64x32 的半行贴片。
/// 如果半行贴片解错,那一行就该是花的 —— 但实际是**整屏**都花,所以还要看
/// 是不是半行贴片把解码器的状态带歪了。
/// </summary>
internal static class PartialTileDump
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var seen = 0;

        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.TileReceived = rect =>
        {
            if (rect.Height == 64 || seen >= 4)
                return;

            seen++;
            var name = $"partial-{seen}-y{rect.DestTop}-{rect.Width}x{rect.Height}";
            Console.WriteLine($"  半行贴片: {rect} 数据 {rect.Data.Length} 字节");
            Console.WriteLine($"    原始头: {Convert.ToHexString(rect.RawPayload.AsSpan(0, Math.Min(24, rect.RawPayload.Length)))}");

            // 分别按 rect.Height 和 64 解,看看哪个对。
            foreach (var h in new[] { rect.Height, 64 })
            {
                var data = rect.RawPayload.Length >= 8 ? rect.RawPayload[8..] : rect.RawPayload;
                var pixels = RdpRleDecoder.Decompress(data, 4, rect.Width, h);

                // 统一按 4 字节像素转 RGBA 缓冲。
                var rgba = new byte[rect.Width * h * 4];
                var copy = Math.Min(pixels.Length, rgba.Length);
                Buffer.BlockCopy(pixels, 0, rgba, 0, copy);

                var png = Path.Combine(outDir, $"{name}-h{h}.png");
                RdpProbe.PngWriter.SaveBgra(png, rect.Width, h, rgba);
                Console.WriteLine($"    按高 {h} 解: 像素 {RdpRleDecoder.LastPixelsWritten}/{rect.Width * h} " +
                    $"消费 {RdpRleDecoder.LastBytesConsumed}/{data.Length} 停止={RdpRleDecoder.LastStop} → {Path.GetFileName(png)}");
            }
        };

        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline && seen < 4)
            Thread.Sleep(200);

        Console.WriteLine($"抓到 {seen} 块半行贴片");
        return 0;
    }
}
