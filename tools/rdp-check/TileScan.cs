using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 批量扫描一个 dump 目录里的贴片 .bin(文件名自带 x/y/w/h),
/// 逐块用交错 RLE 解一遍,统计解码不完整(像素/字节对不上)的块和停止码分布。
/// </summary>
internal static class TileScan
{
    public static int Run(string dir, int pixelSize)
    {
        var stops = new Dictionary<string, int>();
        var total = 0;
        var bad = 0;

        foreach (var file in Directory.GetFiles(dir, "tile-*.bin").Order()
                     .Where(f => !f.EndsWith(".raw.bin")))
        {
            var name = Path.GetFileName(file);
            // tile-000-x64-y640-64x64.bin → x,y,w,h
            var parts = name.Split('-');
            if (parts.Length < 5 || !int.TryParse(parts[1], out _))
                continue;
            var wh = parts[^1][..^4].Split('x');
            if (wh.Length != 2 || !int.TryParse(wh[0], out var w) || !int.TryParse(wh[1], out var h))
                continue;

            var src = File.ReadAllBytes(file);
            total++;
            RdpRleDecoder.Decompress(src, pixelSize, w, h);
            var ok = RdpRleDecoder.LastPixelsWritten == w * h && RdpRleDecoder.LastBytesConsumed == src.Length;
            var key = ok ? "end(完整)" : RdpRleDecoder.LastStop;
            stops[key] = stops.GetValueOrDefault(key) + 1;
            if (!ok)
            {
                bad++;
                if (bad <= 25)
                    Console.WriteLine($"  {name}: 像素 {RdpRleDecoder.LastPixelsWritten}/{w * h} " +
                        $"消费 {RdpRleDecoder.LastBytesConsumed}/{src.Length} 停止={RdpRleDecoder.LastStop}");
            }
        }

        Console.WriteLine($"共 {total} 块, 不完整 {bad} 块");
        foreach (var kv in stops.OrderByDescending(kv => kv.Value))
            Console.WriteLine($"  {kv.Key,-28} x{kv.Value}");
        return 0;
    }
}
