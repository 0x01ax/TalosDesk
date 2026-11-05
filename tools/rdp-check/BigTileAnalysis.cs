using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 从抓包文件里挑出最大的贴片,把它的原始字节打出来,并用几种假设试着解析 order 序列。
///
/// 大贴片(十几 KB)里有真实画面内容,它的字节结构会直接告诉我们编码方式 ——
/// 比在小贴片(505 字节纯重复)上猜要靠谱得多。
/// </summary>
internal static class BigTileAnalysis
{
    public static int Run(string path, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var raw = File.ReadAllBytes(path);
        var pos = 0;
        byte[]? best = null;
        var bestDesc = "";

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

            var count = msg[2] | (msg[3] << 8);
            var mpos = 4;

            for (var i = 0; i < count; i++)
            {
                if (mpos + 18 > msg.Length)
                    break;

                var w = msg[mpos + 8] | (msg[mpos + 9] << 8);
                var h = msg[mpos + 10] | (msg[mpos + 11] << 8);
                var dlen = msg[mpos + 16] | (msg[mpos + 17] << 8);
                var dl = msg[mpos] | (msg[mpos + 1] << 8);
                var dt = msg[mpos + 2] | (msg[mpos + 3] << 8);
                mpos += 18;

                if (mpos + dlen > msg.Length)
                    break;

                var payload = msg[mpos..(mpos + dlen)];
                mpos += dlen;

                if (best is null || dlen > best.Length)
                {
                    best = payload;
                    bestDesc = $"({dl},{dt}) {w}x{h} len={dlen}";
                }
            }
        }

        if (best is null)
        {
            Console.WriteLine("没找到贴片");
            return 1;
        }

        Console.WriteLine($"最大贴片 {bestDesc},{best.Length} 字节");
        Console.WriteLine();
        Console.WriteLine("前 256 字节:");
        for (var i = 0; i < Math.Min(256, best.Length); i += 16)
        {
            var n = Math.Min(16, best.Length - i);
            var hex = string.Join(' ', best.Skip(i).Take(n).Select(b => b.ToString("X2")));
            Console.WriteLine($"  {i:D4}: {hex}");
        }

        File.WriteAllBytes(Path.Combine(outDir, "bigtile.bin"), best);

        // 字节直方图:如果码流是「一串 order 头 + 数据」,头部字节会集中在少数几个值上。
        var hist = new Dictionary<byte, int>();
        foreach (var b in best)
            hist[b] = hist.GetValueOrDefault(b) + 1;

        Console.WriteLine();
        Console.WriteLine("出现最多的 12 个字节:");
        foreach (var kv in hist.OrderByDescending(k => k.Value).Take(12))
            Console.WriteLine($"  0x{kv.Key:X2} x{kv.Value,6}  ({100.0 * kv.Value / best.Length:P1}%)");

        return 0;
    }
}
