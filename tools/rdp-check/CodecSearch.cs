using System.IO.Compression;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 穷举「这段码流到底该用什么格式解」。
///
/// 背景:服务端发来的 64x64 贴片是 513 字节,按 MS-RDPBCGR 的交错 RLE 解不满
/// (4025/4096 像素),而且解出来是彩色噪点。说明我们对这个码流的**格式判断**有问题。
///
/// 这里穷举一批候选格式,每个都解一遍,按「解出多少字节 / 像素」打分。
/// 能解出 64*64*4 = 16384 字节的,就是对的。
/// </summary>
internal static class CodecSearch
{
    public static int Run(string path)
    {
        var raw = File.ReadAllBytes(path);
        Console.WriteLine($"码流 {raw.Length} 字节");
        Console.WriteLine($"  前 24: {Convert.ToHexString(raw.AsSpan(0, Math.Min(24, raw.Length)))}");
        Console.WriteLine();

        var expected = 64 * 64 * 4;

        // ---- 1. zlib / deflate ----
        Console.WriteLine("--- zlib / deflate ---");
        for (var skip = 0; skip < Math.Min(24, raw.Length); skip++)
        {
            foreach (var (name, mode) in new[] { ("zlib", 0), ("raw-deflate", 1), ("gzip", 2) })
            {
                try
                {
                    using var input = new MemoryStream(raw, skip, raw.Length - skip);
                    using Stream decompressor = mode switch
                    {
                        0 => new ZLibStream(input, CompressionMode.Decompress),
                        1 => new DeflateStream(input, CompressionMode.Decompress),
                        _ => new GZipStream(input, CompressionMode.Decompress),
                    };

                    using var output = new MemoryStream();
                    decompressor.CopyTo(output);
                    var bytes = output.ToArray();
                    Console.WriteLine($"  偏移 {skip,2} {name,-12}: 解出 {bytes.Length} 字节" +
                        (bytes.Length == expected ? "   <== 正好 64x64x4!" : ""));
                }
                catch
                {
                    // 不是这个格式,跳过。
                }
            }
        }

        // ---- 2. 各种 RLE 变体 ----
        Console.WriteLine();
        Console.WriteLine("--- RLE 变体(看谁能解满 4096 像素且消费完码流) ---");

        foreach (var skip in new[] { 0, 8 })
        {
            var slice = raw[skip..];
            var pixels = RdpRleDecoder.Decompress(slice, 4, 64, 64);
            Console.WriteLine($"  现有解码器 偏移{skip}: 像素 {RdpRleDecoder.LastPixelsWritten}/4096 " +
                $"消费 {RdpRleDecoder.LastBytesConsumed}/{slice.Length} 停止 {RdpRleDecoder.LastStop}");
        }

        // ---- 3. 逐字节看码流里有哪些字节 ----
        Console.WriteLine();
        Console.WriteLine("--- 字节分布 ---");
        var hist = new Dictionary<byte, int>();
        foreach (var b in raw)
            hist[b] = hist.GetValueOrDefault(b) + 1;
        foreach (var kv in hist.OrderByDescending(k => k.Value))
            Console.WriteLine($"  0x{kv.Key:X2} x{kv.Value}");

        return 0;
    }
}
