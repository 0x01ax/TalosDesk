using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 检查每块贴片解出来的像素统计,定位「全白」的来源:
/// 是 alpha 全 0 导致 PNG 透明,还是颜色平面本身解错了。
/// </summary>
internal static class PixelStats
{
    public static int Run(string path, int width, int height)
    {
        var raw = File.ReadAllBytes(path);
        var pos = 0;
        var msgIndex = 0;
        var seen = 0;

        while (pos + 4 <= raw.Length)
        {
            var len = raw[pos] | (raw[pos + 1] << 8) | (raw[pos + 2] << 16) | (raw[pos + 3] << 24);
            pos += 4;
            if (len <= 0 || pos + len > raw.Length)
                break;

            var msg = raw[pos..(pos + len)];
            pos += len;
            msgIndex++;

            if (msg.Length < 4)
                continue;

            var rects = RdpBitmapUpdate.Parse(msg);
            foreach (var rect in rects)
            {
                seen++;
                if (seen > 4 && seen % 40 != 0)
                    continue;

                if (!RdpPlanarDecoder.TryDecompress(rect.Data, rect.Width, rect.Height, out var px))
                {
                    Console.WriteLine($"贴片{seen} ({rect.DestLeft},{rect.DestTop}) {rect.Width}x{rect.Height} " +
                        $"解码失败:{RdpPlanarDecoder.LastStop}");
                    continue;
                }

                // 统计 alpha 和 RGB 分布。
                var alphaZero = 0;
                var alphaFF = 0;
                var rSum = 0L;
                var gSum = 0L;
                var bSum = 0L;
                var n = rect.Width * rect.Height;
                for (var i = 0; i < n; i++)
                {
                    var a = px[i * 4 + 3];
                    if (a == 0)
                        alphaZero++;
                    else if (a == 0xFF)
                        alphaFF++;

                    rSum += px[i * 4 + 2];
                    gSum += px[i * 4 + 1];
                    bSum += px[i * 4];
                }

                Console.WriteLine($"贴片{seen} ({rect.DestLeft},{rect.DestTop}) {rect.Width}x{rect.Height} " +
                    $"len={rect.Data.Length} 消费={RdpPlanarDecoder.LastBytesConsumed} " +
                    $"alpha0={alphaZero} alphaFF={alphaFF} " +
                    $"平均RGB=({rSum / n},{gSum / n},{bSum / n})");

                // 把每种长度的贴片各存一张 PNG,肉眼确认。
                if (seen == 1 || seen == 2 || (rect.Data.Length > 1000 && seen < 200))
                {
                    var name = $"tile{seen}-{rect.DestLeft}x{rect.DestTop}.png";
                    RdpProbe.PngWriter.SaveBgra(Path.Combine("artifacts", "tilestats", name), rect.Width, rect.Height, px);
                }
            }
        }

        return 0;
    }
}
