using System.Security.Cryptography;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 决定性实验:**同一块贴片的同一段码流**,在两种「解码参数」下解,看结果差在哪。
///
/// 贴片的码流是自描述的(里面带着它自己的绝对边界编码),所以理论上
/// 「码流 + 宽高」就能唯一确定像素 —— 不该依赖外部的桌面尺寸。
///
/// 如果同一段码流按 width=64 解是干净的、按别的参数解是花的,
/// 那问题就在「用哪个宽高去解」上,而不是码流本身。
/// </summary>
internal static class CrossDecode
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);

        // 收若干块贴片的码流(按位置存),同一段码流稍后再用不同参数解一遍。
        var streams = new Dictionary<string, byte[]>();

        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.TileReceived = rect =>
        {
            if (streams.Count < 6)
                streams[$"{rect.DestLeft},{rect.DestTop}"] = rect.RawPayload;
        };

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && streams.Count < 6)
            Thread.Sleep(200);

        if (streams.Count == 0)
        {
            Console.WriteLine("没收到贴片");
            return 1;
        }

        foreach (var (pos, payload) in streams)
        {
            Console.WriteLine();
            Console.WriteLine($"=== 位置 {pos},payload {payload.Length} 字节 ===");

            // 试几种宽高组合,看同一段码流解出来的像素是否一致。
            var combos = new[]
            {
                (w: 64, h: 64),
                (w: 64, h: 32),
                (w: 32, h: 64),
                (w: 128, h: 64),
                (w: 64, h: 128),
            };

            var digests = new List<string>();
            foreach (var (w, h) in combos)
            {
                var pixels = RdpRleDecoder.Decompress(payload, 4, w, h);
                var digest = Convert.ToHexString(MD5.HashData(pixels));
                digests.Add(digest);

                var png = Path.Combine(outDir, $"tile-{pos.Replace(',', '_')}-{w}x{h}.png");
                RdpProbe.PngWriter.SaveBgra(png, w, h, pixels);

                Console.WriteLine($"  按 {w,3}x{h,3} 解: 像素 {RdpRleDecoder.LastPixelsWritten,6}/{w * h,-6} " +
                    $"消费 {RdpRleDecoder.LastBytesConsumed,5}/{payload.Length,-5} " +
                    $"停止={RdpRleDecoder.LastStop,-18} md5={digest.Substring(0, 12)}");
            }

            var same = digests.Distinct().Count();
            Console.WriteLine($"  → {same} 种不同结果{(same == 1 ? "(完全一致)" : "(结果随宽高变化)")}");
        }

        return 0;
    }
}
