using TalosDesk.Rdp;
using System.IO.Compression;

namespace RdpCheck;

/// <summary>
/// 直接打印帧缓冲里若干点的像素值,并和写出来的 PNG 文件里的像素比对。
///
/// 目的:排除「PNG 编码器有问题」和「我看图看错了」这两种可能。
/// </summary>
internal static class VerifyPng
{
    public static int Run(string path, int width, int height, string pngPath)
    {
        var raw = File.ReadAllBytes(path);
        var frame = new RdpFramebuffer(width, height);
        var pos = 0;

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

            foreach (var rect in RdpBitmapUpdate.Parse(msg))
            {
                try
                {
                    frame.Apply(rect);
                }
                catch
                {
                    // 忽略单块失败。
                }
            }
        }

        var px = frame.Pixels;
        Console.WriteLine("帧缓冲采样点(B,G,R,A):");
        foreach (var (sx, sy) in new[] { (0, 0), (100, 100), (300, 200), (320, 210), (512, 384), (400, 300) })
        {
            var i = (sy * width + sx) * 4;
            Console.WriteLine($"  ({sx},{sy}) = {px[i]},{px[i + 1]},{px[i + 2]},{px[i + 3]}");
        }

        // 读回 PNG,解 zlib,比对像素。
        Console.WriteLine();
        Console.WriteLine("PNG 回读比对:");
        var png = File.ReadAllBytes(pngPath);
        var idat = ExtractIdat(png);
        var inflated = Inflate(idat);
        var pw = ReadBe(png, 16);
        var ph = ReadBe(png, 20);
        Console.WriteLine($"  PNG 尺寸 {pw}x{ph},IDAT 解压后 {inflated.Length} 字节");

        var stride = pw * 4;
        foreach (var (sx, sy) in new[] { (0, 0), (100, 100), (300, 200), (320, 210), (512, 384), (400, 300) })
        {
            if (sx >= pw || sy >= ph)
                continue;

            var off = sy * (stride + 1) + 1 + sx * 4;
            var r = inflated[off];
            var g = inflated[off + 1];
            var b = inflated[off + 2];
            var a = inflated[off + 3];
            Console.WriteLine($"  ({sx},{sy}) PNG = R{r} G{g} B{b} A{a}");
        }

        return 0;
    }

    private static byte[] ExtractIdat(byte[] png)
    {
        var pos = 8;
        using var ms = new MemoryStream();
        while (pos + 8 <= png.Length)
        {
            var len = (int)ReadBe(png, pos);
            var type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            if (type == "IDAT")
                ms.Write(png, pos + 8, len);

            pos += 12 + len;
        }

        return ms.ToArray();
    }

    private static byte[] Inflate(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    private static uint ReadBe(byte[] buf, int offset) =>
        ((uint)buf[offset] << 24) | ((uint)buf[offset + 1] << 16) |
        ((uint)buf[offset + 2] << 8) | buf[offset + 3];
}
