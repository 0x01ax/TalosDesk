using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 离线逐 order 追踪一块交错 RLE 贴片:开 TraceOrders 解一次,
/// 把每条 order 的码/偏移打全,再在停止点附近 dump 码流字节。
/// 用来定位「解到中途错位」到底是哪一条 order 的长/宽算错了。
/// </summary>
internal static class TileTrace
{
    public static int Run(string binPath, int width, int height, int pixelSize)
    {
        var src = File.ReadAllBytes(binPath);
        RdpRleDecoder.TraceOrders = true;
        RdpRleDecoder.Decompress(src, pixelSize, width, height);
        RdpRleDecoder.TraceOrders = false;

        Console.WriteLine($"{Path.GetFileName(binPath)} {width}x{height}@{pixelSize * 8}bpp: " +
            $"像素 {RdpRleDecoder.LastPixelsWritten}/{width * height} " +
            $"消费 {RdpRleDecoder.LastBytesConsumed}/{src.Length} 停止={RdpRleDecoder.LastStop}");

        foreach (var t in RdpRleDecoder.Trace)
            Console.WriteLine("  " + t);

        var stop = RdpRleDecoder.LastBytesConsumed;
        Console.WriteLine($"停止点附近码流:");
        var from = Math.Max(0, stop - 48);
        var to = Math.Min(src.Length, stop + 32);
        for (var i = from; i < to; i += 16)
        {
            var len = Math.Min(16, to - i);
            var marker = stop >= i && stop < i + len ? "  <--停止" : "";
            Console.WriteLine($"  {i,5}: {Convert.ToHexString(src[i..(i + len)])}{marker}");
        }
        return 0;
    }
}
