using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;

namespace RowMatch;

internal sealed class GrayImage
{
    public double[] G { get; }

    public int Width { get; }

    public int Height { get; }

    public GrayImage(double[] g, int w, int h)
    {
        G = g;
        Width = w;
        Height = h;
    }

    public GrayImage Resized(int w, int h)
    {
        using var bmp = new Bitmap(Width, Height);
        var rect = new Rectangle(0, 0, Width, Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        var bytes = new byte[data.Stride * Height];
        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
        bmp.UnlockBits(data);

        var src = new double[Width * Height];
        for (var y = 0; y < Height; y++)
        {
            var row = y * data.Stride;
            for (var x = 0; x < Width; x++)
            {
                var o = row + x * 3;
                src[y * Width + x] = 0.299 * bytes[o + 2] + 0.587 * bytes[o + 1] + 0.114 * bytes[o];
            }
        }

        var dst = new double[w * h];
        for (var y = 0; y < h; y++)
        {
            var sy = (int)((y + 0.5) * Height / h);
            if (sy >= Height) sy = Height - 1;
            for (var x = 0; x < w; x++)
            {
                var sx = (int)((x + 0.5) * Width / w);
                if (sx >= Width) sx = Width - 1;
                dst[y * w + x] = src[sy * Width + sx];
            }
        }

        return new GrayImage(dst, w, h);
    }
}

/// <summary>
/// 把一张图当模板,在另一张图里找最相似的子区域(暴力搜 + 粗到细)。
/// 用来判定「用户截图里的这块内容,到底是官方客户端画的,还是我的解码器画的」。
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: rowmatch <template.png> <target.png> [searchWidth]");
            return 2;
        }

        var template = Load(args[0]);
        var target = Load(args[1]);
        var searchWidth = args.Length > 2 ? int.Parse(args[2]) : template.Width;

        Console.WriteLine($"template = {args[0]}  {template.Width}x{template.Height}");
        Console.WriteLine($"target   = {args[1]}  {target.Width}x{target.Height}");

        // 模板缩放到和搜索带一样宽,保持比例
        var th = (int)Math.Round(template.Height * searchWidth / (double)template.Width);
        var t = template.Resized(searchWidth, th);
        Console.WriteLine($"template resized -> {t.Width}x{t.Height}");

        double best = double.MaxValue;
        var bestX = -1;
        var bestY = -1;

        // 粗搜:步长 8
        for (var y = 0; y + t.Height <= target.Height; y += 8)
        {
            for (var x = 0; x + t.Width <= target.Width; x += 8)
            {
                var d = Diff(t, target, x, y);
                if (d < best)
                {
                    best = d;
                    bestX = x;
                    bestY = y;
                }
            }
        }

        // 细搜:步长 1
        for (var y = Math.Max(0, bestY - 10); y + t.Height <= target.Height && y <= bestY + 10; y++)
        {
            for (var x = Math.Max(0, bestX - 10); x + t.Width <= target.Width && x <= bestX + 10; x++)
            {
                var d = Diff(t, target, x, y);
                if (d < best)
                {
                    best = d;
                    bestX = x;
                    bestY = y;
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"best match at ({bestX},{bestY})  rms={best:F2}");
        Console.WriteLine(best < 20 ? "RESULT: MATCH (内容一致)" : "RESULT: NO MATCH (内容不同)");
        return 0;
    }

    private static double Diff(GrayImage t, GrayImage target, int ox, int oy)
    {
        double sum = 0;
        var n = 0;
        for (var y = 0; y < t.Height; y += 2)
        {
            var oa = (oy + y) * target.Width + ox;
            var ob = y * t.Width;
            for (var x = 0; x < t.Width; x += 2)
            {
                var d = t.G[ob + x] - target.G[oa + x];
                sum += d * d;
                n++;
            }
        }

        return Math.Sqrt(sum / n);
    }

    private static GrayImage Load(string path)
    {
        using var bmp = new Bitmap(path);
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        var bytes = new byte[data.Stride * bmp.Height];
        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
        bmp.UnlockBits(data);

        var g = new double[bmp.Width * bmp.Height];
        for (var y = 0; y < bmp.Height; y++)
        {
            var row = y * data.Stride;
            for (var x = 0; x < bmp.Width; x++)
            {
                var o = row + x * 3;
                g[y * bmp.Width + x] = 0.299 * bytes[o + 2] + 0.587 * bytes[o + 1] + 0.114 * bytes[o];
            }
        }

        return new GrayImage(g, bmp.Width, bmp.Height);
    }
}
