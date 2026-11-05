using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 裁一块区域另存 PNG,用来近距离确认画面细节。
/// </summary>
internal static class Crop
{
    public static int Run(string path, int width, int height, int x, int y, int w, int h, string outPath)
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
        var out_ = new byte[w * h * 4];
        for (var yy = 0; yy < h; yy++)
        {
            for (var xx = 0; xx < w; xx++)
            {
                var sx = Math.Clamp(x + xx, 0, width - 1);
                var sy = Math.Clamp(y + yy, 0, height - 1);
                var s = (sy * width + sx) * 4;
                var d = (yy * w + xx) * 4;
                out_[d] = px[s];
                out_[d + 1] = px[s + 1];
                out_[d + 2] = px[s + 2];
                out_[d + 3] = 0xFF;
            }
        }

        RdpProbe.PngWriter.SaveBgra(outPath, w, h, out_);
        Console.WriteLine($"→ {outPath} ({w}x{h}, 起点 {x},{y})");
        return 0;
    }
}
