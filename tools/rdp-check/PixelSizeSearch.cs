using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 穷举「这段码流该按几个字节一个像素来解」。
///
/// 贴片头写的是 32bpp,但码流里第一个字节是 0x10(按 32bpp 解是「16 像素的背景 run」),
/// 后面跟着 0xF2。0xF2 是 MEGA_MEGA_FGBG_IMAGE,按规范它后面跟 2 字节长度 ——
/// 但这里那 2 字节解出来的长度是 61969,明显不对。
///
/// 唯一的解释是:这段码流的**起点**不对,或者**每像素的字节数**不对。
/// 这里把两者都穷举一遍,谁解出来的图是对的,就是它。
/// </summary>
internal static class PixelSizeSearch
{
    public static int Run(string path)
    {
        var raw = File.ReadAllBytes(path);
        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", "pxsize");
        Directory.CreateDirectory(dir);

        Console.WriteLine($"码流 {raw.Length} 字节: {Convert.ToHexString(raw.AsSpan(0, Math.Min(32, raw.Length)))}");

        foreach (var pixelSize in new[] { 2, 3, 4 })
        {
            foreach (var skip in new[] { 0, 4, 8 })
            {
                if (raw.Length <= skip)
                    continue;

                var slice = raw[skip..];
                var pixels = RdpRleDecoder.Decompress(slice, pixelSize, 64, 64);

                // 每像素字节数不同,PNG 统一按 4 字节写,不够的补零。
                var rgba = new byte[64 * 64 * 4];
                var copy = Math.Min(pixels.Length, rgba.Length);
                Buffer.BlockCopy(pixels, 0, rgba, 0, copy);

                var png = Path.Combine(dir, $"px{pixelSize}-off{skip}.png");
                RdpProbe.PngWriter.SaveBgra(png, 64, 64, rgba);

                Console.WriteLine($"  每像素 {pixelSize} 字节 偏移 {skip}: 像素 {RdpRleDecoder.LastPixelsWritten,6}/4096 " +
                    $"消费 {RdpRleDecoder.LastBytesConsumed,5}/{slice.Length,-5} " +
                    $"停止={RdpRleDecoder.LastStop,-20} → {Path.GetFileName(png)}");
            }
        }

        return 0;
    }
}
