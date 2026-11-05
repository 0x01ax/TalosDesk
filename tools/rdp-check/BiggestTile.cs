using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 把「码流最长」的那块贴片单独解出来存 PNG。
///
/// 服务端发的贴片有大小两种:重复的 505 字节小块(解码只有 4025/4096,少 71 个像素),
/// 和几 KB 的大块。小的那些解不全是常态,大块才带真正的画面内容。
/// 拿大块的解码结果一看就知道解码器对不对。
/// </summary>
internal static class BiggestTile
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);

        RdpBitmapRect? biggest = null;

        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.TileReceived = rect =>
        {
            if (biggest is null || rect.Data.Length > biggest.Data.Length)
            {
                biggest = rect;
                Console.WriteLine($"  新最大贴片: {rect} 数据 {rect.Data.Length} 字节");
            }
        };

        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline && biggest is null)
            Thread.Sleep(200);

        if (biggest is null)
        {
            Console.WriteLine("没收到贴片");
            return 1;
        }

        var rect = biggest;
        Console.WriteLine();
        Console.WriteLine($"最大贴片: {rect}");
        Console.WriteLine($"原始 payload {rect.RawPayload.Length} 字节: " +
            Convert.ToHexString(rect.RawPayload.AsSpan(0, Math.Min(48, rect.RawPayload.Length))));

        // 两种解法各存一张。
        foreach (var skip in new[] { 0, 8 })
        {
            var data = rect.RawPayload.Length > skip ? rect.RawPayload[skip..] : rect.RawPayload;
            var pixels = RdpRleDecoder.Decompress(data, 4, rect.Width, rect.Height);
            var png = Path.Combine(outDir, $"big-off{skip}.png");
            RdpProbe.PngWriter.SaveBgra(png, rect.Width, rect.Height, pixels);
            Console.WriteLine($"偏移 {skip}: 像素 {RdpRleDecoder.LastPixelsWritten}/{rect.Width * rect.Height} " +
                $"消费 {RdpRleDecoder.LastBytesConsumed}/{data.Length} 停止={RdpRleDecoder.LastStop} → {Path.GetFileName(png)}");
        }

        return 0;
    }
}
