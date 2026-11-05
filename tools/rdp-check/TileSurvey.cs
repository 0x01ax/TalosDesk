using System.Security.Cryptography;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 收下服务端发的每一块位图贴片,给每块记一份指纹:
/// 位置/大小/码流 MD5/解出的像素数/消费字节数。
///
/// 用途:对比「画面正常」和「画面是花的」两次会话,找出第一块「解得干净」的贴片。
/// 只要有一块解得干净,拿它的码流和一块解不干净的逐字节比,立刻看出差在哪。
/// </summary>
internal static class TileSurvey
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var logPath = Path.Combine(outDir, "survey.txt");
        var rows = new List<string>();
        var index = 0;
        var savedGood = 0;
        var savedBad = 0;

        using var writer = new StreamWriter(logPath, append: false) { AutoFlush = true };

        RdpClient? client = null;
        try
        {
            client = RdpClient.Connect(host, port, user, password,
                line => Console.WriteLine($"  {line}"), width: width, height: height);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"连接失败: {ex.Message}");
            return 1;
        }

        using (client)
        {
            client.TileReceived = rect =>
            {
                index++;

                var bytesPerPixel = rect.BitsPerPixel == 15 ? 2 : rect.BitsPerPixel / 8;
                if (rect.IsCompressed)
                    _ = RdpRleDecoder.Decompress(rect.Data, bytesPerPixel, rect.Width, rect.Height);

                var written = RdpRleDecoder.LastPixelsWritten;
                var consumed = RdpRleDecoder.LastBytesConsumed;
                var expected = rect.Width * rect.Height;
                var exact = written == expected && consumed == rect.Data.Length;

                var md5 = Convert.ToHexString(MD5.HashData(rect.Data));

                var row = $"{index}|{rect.DestLeft},{rect.DestTop}|{rect.Width}x{rect.Height}@{rect.BitsPerPixel}|" +
                    $"flags=0x{rect.Flags:X4}|len={rect.Data.Length}|md5={md5}|" +
                    $"px={written}/{expected}|used={consumed}|stop={RdpRleDecoder.LastStop}";
                rows.Add(row);
                writer.WriteLine(row);

                if (exact && savedGood < 3)
                {
                    File.WriteAllBytes(Path.Combine(outDir, $"GOOD-{index:000}-{rect.DestLeft}x{rect.DestTop}.bin"), rect.Data);
                    savedGood++;
                }
                else if (!exact && savedBad < 3)
                {
                    File.WriteAllBytes(Path.Combine(outDir, $"BAD-{index:000}-{rect.DestLeft}x{rect.DestTop}.bin"), rect.Data);
                    savedBad++;
                }
            };

            var deadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < deadline && index < 500)
                Thread.Sleep(200);
        }

        var distinct = rows.Select(r => r.Split('|')[5]).Distinct().Count();
        var clean = rows.Count(r => r.Split('|')[6].Split('/')[0] == r.Split('|')[6].Split('/')[1]);

        Console.WriteLine($"共 {index} 块贴片,不同码流 {distinct} 种,像素数解满的 {clean} 块");
        Console.WriteLine("前 12 块:");
        foreach (var r in rows.Take(12))
            Console.WriteLine("  " + r);

        return 0;
    }
}
