using System.Text;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 把服务端发的**每一条** TS_BITMAP_DATA 的全部条目结构打出来。
///
/// 目的:验证解析有没有错位。判据是「所有条目的 length 之和 + 头部 = 整条数据长度」——
/// 对得上就说明切分正确;对不上就是某处错位了。
///
/// 顺带把每个条目的 (位置, 宽高, flags, length) 列出来,肉眼就能看出哪一条开始不对劲。
/// </summary>
internal static class EntryDump
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var log = new StringBuilder();
        var frameIndex = 0;

        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.RawBitmapData = rawData =>
        {
            frameIndex++;
            log.AppendLine($"=== 第 {frameIndex} 条 TS_BITMAP_DATA,共 {rawData.Length} 字节 ===");

            if (rawData.Length < 4)
            {
                log.AppendLine("  太短");
                return;
            }

            var updateType = rawData[0] | (rawData[1] << 8);
            var count = rawData[2] | (rawData[3] << 8);
            log.AppendLine($"  updateType={updateType} count={count}");

            var pos = 4;
            var sum = 0;
            for (var i = 0; i < count; i++)
            {
                if (pos + 18 > rawData.Length)
                {
                    log.AppendLine($"  条目 {i}: 头部不够了(剩 {rawData.Length - pos} 字节)");
                    break;
                }

                var dl = rawData[pos] | (rawData[pos + 1] << 8);
                var dt = rawData[pos + 2] | (rawData[pos + 3] << 8);
                var dr = rawData[pos + 4] | (rawData[pos + 5] << 8);
                var db = rawData[pos + 6] | (rawData[pos + 7] << 8);
                var w = rawData[pos + 8] | (rawData[pos + 9] << 8);
                var h = rawData[pos + 10] | (rawData[pos + 11] << 8);
                var bpp = rawData[pos + 12] | (rawData[pos + 13] << 8);
                var flags = rawData[pos + 14] | (rawData[pos + 15] << 8);
                var len = rawData[pos + 16] | (rawData[pos + 17] << 8);
                pos += 18;

                if (pos + len > rawData.Length)
                {
                    log.AppendLine($"  条目 {i}: ({dl},{dt})-({dr},{db}) {w}x{h}@{bpp} flags=0x{flags:X4} " +
                        $"len={len} 但只剩 {rawData.Length - pos} 字节 —— 越界!");
                    break;
                }

                // 目标矩形和位图尺寸对不上就是可疑信号。
                var destW = dr - dl + 1;
                var destH = db - dt + 1;
                var suspect = destW != w || destH != h ? "  <== 尺寸对不上" : "";

                log.AppendLine($"  条目 {i,2}: ({dl,4},{dt,4})-({dr,4},{db,4}) 位图 {w,4}x{h,4}@{bpp} " +
                    $"flags=0x{flags:X4} len={len,6}{suspect}");

                pos += len;
                sum += len;
            }

            log.AppendLine($"  切分后剩 {rawData.Length - pos} 字节(应为 0);条目 length 之和={sum}");
        };

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && frameIndex < 12)
            Thread.Sleep(200);

        var path = Path.Combine(outDir, "entries.txt");
        File.WriteAllText(path, log.ToString());

        Console.WriteLine($"抓到 {frameIndex} 条 TS_BITMAP_DATA,写入 {path}");
        var lines = log.ToString().Split('\n');
        foreach (var l in lines.Take(40))
            Console.WriteLine(l);

        return 0;
    }
}
