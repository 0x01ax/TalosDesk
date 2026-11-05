using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 用字符画把整屏打印出来(按亮度分档),并给出若干采样点的真实 RGB。
///
/// 目的:数值上确认解出来的到底是不是一张「有结构的桌面」,
/// 而不是靠看 PNG(渲染器可能压缩显示,肉眼会骗人)。
/// </summary>
internal static class AsciiView
{
    private static readonly char[] Ramp = " .:-=+*#%@".ToCharArray();

    public static int Run(string path, int width, int height)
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

        // 采样点。
        Console.WriteLine("采样点 RGB:");
        foreach (var (sx, sy) in new[] { (0, 0), (100, 100), (512, 384), (900, 700), (1023, 767) })
        {
            var i = (sy * width + sx) * 4;
            Console.WriteLine($"  ({sx},{sy}) = B{px[i]} G{px[i + 1]} R{px[i + 2]} A{px[i + 3]}");
        }

        Console.WriteLine();
        Console.WriteLine("整屏字符画(每 8x8 像素取一个点):");
        var cols = width / 8;
        var rows = height / 8;
        for (var ry = 0; ry < rows; ry++)
        {
            var sb = new System.Text.StringBuilder();
            for (var rx = 0; rx < cols; rx++)
            {
                // 取这一格的平均亮度。
                long sum = 0;
                var count = 0;
                for (var y = ry * 8; y < Math.Min((ry + 1) * 8, height); y++)
                {
                    for (var x = rx * 8; x < Math.Min((rx + 1) * 8, width); x++)
                    {
                        var i = (y * width + x) * 4;
                        sum += (px[i] + px[i + 1] + px[i + 2]) / 3;
                        count++;
                    }
                }

                var lum = count == 0 ? 0 : sum / count;
                var level = (int)(lum * (Ramp.Length - 1) / 255);
                sb.Append(Ramp[Math.Clamp(level, 0, Ramp.Length - 1)]);
            }

            Console.WriteLine(sb.ToString());
        }

        return 0;
    }
}
