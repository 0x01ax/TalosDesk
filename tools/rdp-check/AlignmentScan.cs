using System.Text;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 排查「贴片解码出来是噪点」:把一段原始码流按每个可能的偏移量各解一次,
/// 看哪个偏移能解出「刚好 width*height 个像素」且把码流正好消费完。
///
/// 服务端的贴片数据是自描述的偏移敏感的 —— 头部少读/多读一个字节,
/// 后面整条码流就全错位,解出来是彩色噪点而不是画面。
/// 偏移扫一遍就能定位到底是错了几字节。
/// </summary>
internal static class AlignmentScan
{
    public static int Run(string path, int width, int height)
    {
        var raw = File.ReadAllBytes(path);
        Console.WriteLine($"码流 {raw.Length} 字节: {Convert.ToHexString(raw.AsSpan(0, Math.Min(48, raw.Length)))}");

        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", "align");
        Directory.CreateDirectory(dir);

        for (var skip = 0; skip < Math.Min(24, raw.Length); skip++)
        {
            var slice = raw[skip..];
            var pixels = RdpRleDecoder.Decompress(slice, 4, width, height);
            var written = RdpRleDecoder.LastPixelsWritten;
            var consumed = RdpRleDecoder.LastBytesConsumed;
            var exact = written == width * height && consumed == slice.Length;

            var png = Path.Combine(dir, $"off-{skip:00}.png");
            RdpProbe.PngWriter.SaveBgra(png, width, height, pixels);

            Console.WriteLine(
                $"偏移 {skip,3}: 像素 {written,6}/{width * height,6} " +
                $"消费 {consumed,6}/{slice.Length,6} 停止={RdpRleDecoder.LastStop,-22}" +
                (exact ? "   <== 完全解出" : "") + $"  → {Path.GetFileName(png)}");
        }

        return 0;
    }
}
