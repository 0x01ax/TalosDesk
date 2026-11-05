using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;

class ImgDiff
{
    static void Main(string[] args)
    {
        string path = args[0];
        using var b = new Bitmap(path);
        Console.WriteLine($"== {Path.GetFileName(path)} {b.Width}x{b.Height}");
        // per-row mean RGB + "colorfulness" (max-min channel spread) + dark-pixel count
        Console.WriteLine("row  R     G     B    spread  dark%  sat%");
        for (int y = 0; y < b.Height; y += 4)
        {
            double r = 0, g = 0, bl = 0; int dark = 0, sat = 0;
            for (int x = 0; x < b.Width; x++)
            {
                var c = b.GetPixel(x, y);
                r += c.R; g += c.G; bl += c.B;
                int mx = Math.Max(c.R, Math.Max(c.G, c.B)), mn = Math.Min(c.R, Math.Min(c.G, c.B));
                if (mx - mn > 60) sat++;
                if (mx < 60) dark++;
            }
            r /= b.Width; g /= b.Width; bl /= b.Width;
            Console.WriteLine($"{y,4} {r,5:F0} {g,5:F0} {bl,5:F0}  {r - bl,6:F0}  {dark * 100.0 / b.Width,5:F1} {sat * 100.0 / b.Width,5:F1}");
        }
    }
}
