using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 把一段贴片码流的 order 轨迹打出来:每条 order 的码值、run 长度、源偏移。
///
/// 用途:码流错位时,看第一条 order 就不对(比如本该是 0x02 绝对边界编码,
/// 却读成了 0xF2 MEGA_MEGA),一眼就知道偏了几字节。
/// </summary>
internal static class OrderTrace
{
    public static int Run(string path, int width, int height)
    {
        var raw = File.ReadAllBytes(path);
        Console.WriteLine($"码流 {raw.Length} 字节,前 48: {Convert.ToHexString(raw.AsSpan(0, Math.Min(48, raw.Length)))}");

        RdpRleDecoder.TraceOrders = true;

        foreach (var skip in new[] { 0, 8 })
        {
            var slice = raw[skip..];
            Console.WriteLine();
            Console.WriteLine($"--- 偏移 {skip} ---");

            var pixels = RdpRleDecoder.Decompress(slice, 4, width, height);
            Console.WriteLine($"像素 {RdpRleDecoder.LastPixelsWritten}/{width * height},消费 {RdpRleDecoder.LastBytesConsumed}/{slice.Length},停止 {RdpRleDecoder.LastStop}");

            var trace = RdpRleDecoder.Trace;
            Console.WriteLine($"order 数 {trace.Count},前 15 条:");
            foreach (var t in trace.Take(15))
                Console.WriteLine("  " + t);

            var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", "trace");
            Directory.CreateDirectory(dir);
            RdpProbe.PngWriter.SaveBgra(Path.Combine(dir, $"trace-off{skip}.png"), width, height, pixels);
        }

        RdpRleDecoder.TraceOrders = false;
        return 0;
    }
}
