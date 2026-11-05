using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 打印每个颜色平面的统计(最小/最大/非零个数/前若干字节的十六进制),
/// 用数据判断平面到底装了什么,而不是靠肉眼看点阵。
/// </summary>
internal static class PlanarDump
{
    public static int Run(string path, int wantIndex)
    {
        var raw = File.ReadAllBytes(path);
        var pos = 0;
        var index = 0;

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

            var rects = RdpBitmapUpdate.Parse(msg);
            foreach (var rect in rects)
            {
                index++;
                if (index != wantIndex)
                    continue;

                Console.WriteLine($"贴片{index} ({rect.DestLeft},{rect.DestTop}) {rect.Width}x{rect.Height} " +
                    $"len={rect.Data.Length} 头字节=0x{rect.Data[0]:X2}");

                if (!RdpPlanarDecoder.TryDecompress(rect.Data, rect.Width, rect.Height, out var px))
                {
                    Console.WriteLine($"解码失败:{RdpPlanarDecoder.LastStop}");
                    return 1;
                }

                Console.WriteLine($"消费 {RdpPlanarDecoder.LastBytesConsumed}/{rect.Data.Length} 字节");
                Console.WriteLine();

                var names = new[] { "R/亮度", "G", "B", "Alpha" };
                for (var ch = 0; ch < 4; ch++)
                {
                    var plane = RdpPlanarDecoder.LastPlanes[ch];
                    var min = 255;
                    var max = 0;
                    var nonzero = 0;
                    foreach (var v in plane)
                    {
                        if (v < min)
                            min = v;
                        if (v > max)
                            max = v;
                        if (v != 0)
                            nonzero++;
                    }

                    var head = Convert.ToHexString(plane.AsSpan(0, Math.Min(48, plane.Length)));
                    Console.WriteLine($"平面{ch}({names[ch]}) 长度={plane.Length} min={min} max={max} " +
                        $"非零={nonzero}({100.0 * nonzero / Math.Max(1, plane.Length):P1})");
                    Console.WriteLine($"  前 48 字节: {head}");
                }

                // 单独把每个通道存成灰度 PNG,一眼就能看出对错。
                for (var ch = 0; ch < 4; ch++)
                {
                    var plane = RdpPlanarDecoder.LastPlanes[ch];
                    var gray = new byte[rect.Width * rect.Height * 4];
                    for (var i = 0; i < rect.Width * rect.Height; i++)
                    {
                        var v = plane[i];
                        gray[i * 4] = v;
                        gray[i * 4 + 1] = v;
                        gray[i * 4 + 2] = v;
                        gray[i * 4 + 3] = 0xFF;
                    }

                    var dir = Path.Combine("artifacts", "tilestats");
                    Directory.CreateDirectory(dir);
                    RdpProbe.PngWriter.SaveBgra(
                        Path.Combine(dir, $"tile{wantIndex}-plane{ch}.png"), rect.Width, rect.Height, gray);
                }

                // 合成后的彩色图也存一份。
                RdpProbe.PngWriter.SaveBgra(
                    Path.Combine("artifacts", "tilestats", $"tile{wantIndex}-color.png"),
                    rect.Width, rect.Height, px);

                Console.WriteLine();
                Console.WriteLine("→ artifacts\\tilestats\\");
                return 0;
            }
        }

        Console.WriteLine($"没找到贴片 {wantIndex}");
        return 1;
    }
}
