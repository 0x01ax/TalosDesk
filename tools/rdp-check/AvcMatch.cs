using System;
using System.Drawing;
using System.IO;
using System.Linq;

/// <summary>
/// 像素级相关性对比 —— 回答「我们的解码结果和系统自带远程桌面渲染的是不是同一幅画面」。
///
/// 【为什么需要】光看「噪点指纹」只能说明「都有噪点」,
/// 不能说明「是同一个噪点」。
/// 如果我们的解码是错的,那两边的噪点**图案**会不一样
/// (我们错在色度平面,mscsc 错不了 —— 它是官方实现)。
/// 反过来,只要两边的噪点图案**逐像素对得上**,
/// 就说明我们的解码是忠实的,噪点是远端内容本身自带的。
///
/// 用法: rdpcheck --avcmatch &lt;图A&gt; &lt;图B&gt; [缩放宽度]
/// </summary>
internal static class AvcMatch
{
    internal static int Run(string pathA, string pathB, int width)
    {
        var a = Load(pathA, width, out var ha);
        var b = Load(pathB, width, out var hb);

        var h = Math.Min(ha, hb);
        Console.WriteLine($"A: {Path.GetFileName(pathA)}  {width}x{ha}");
        Console.WriteLine($"B: {Path.GetFileName(pathB)}  {width}x{hb}");
        Console.WriteLine($"比较区域 {width}x{h}");

        // 逐像素算 Pearson 相关。
        double sa = 0, sb = 0;
        var n = (long)width * h;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                sa += a[i] + a[i + 1] + a[i + 2];
                sb += b[i] + b[i + 1] + b[i + 2];
            }
        }

        var ma = sa / (n * 3.0);
        var mb = sb / (n * 3.0);

        double num = 0, da = 0, db = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                for (var c = 0; c < 3; c++)
                {
                    var va = a[i + c] - ma;
                    var vb = b[i + c] - mb;
                    num += va * vb;
                    da += va * va;
                    db += vb * vb;
                }
            }
        }

        var r = num / Math.Sqrt(da * db);
        Console.WriteLine($"逐像素 Pearson 相关: {r:F4}");
        Console.WriteLine(r > 0.9 ? "  → 高度一致(同一幅画面)"
            : r > 0.5 ? "  → 中等相关(可能是同一画面,分辨率/缩放不同)"
            : "  → 基本无关(两幅不同的画面)");

        // 再算「噪声图案」的相关:对每张图做 3x3 均值滤波(压掉画面内容),
        // 剩下的高频残差就是噪点图案。两张图的残差相关性高 → 同一个噪点。
        var ra = HighResidual(a, width, h);
        var rb = HighResidual(b, width, h);
        var nr = Corr(ra, rb);
        Console.WriteLine($"噪点图案(高频残差)相关: {nr:F4}");
        Console.WriteLine(nr > 0.5 ? "  → 噪点图案一致 —— 噪点来自远端内容本身"
            : "  → 噪点图案不一致 —— 各自的噪声,解码路径有问题");

        return 0;
    }

    private static byte[] Load(string path, int width, out int height)
    {
        using var bmp = new System.Drawing.Bitmap(path);
        var scale = (double)width / bmp.Width;
        var h = Math.Max(1, (int)(bmp.Height * scale));

        // 【★ height 必须是**缩放后**的高度】
        // 返回缩放后的行数,而不是原图行数 —— 否则调用方按原图高度
        // 去索引缩放后的缓冲,直接越界。
        height = h;

        var outBgra = new byte[width * h * 4];

        using var scaled = new System.Drawing.Bitmap(width, h);
        using var gg = System.Drawing.Graphics.FromImage(scaled);
        gg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
        gg.DrawImage(bmp, 0, 0, width, h);

        var data = scaled.LockBits(
            new System.Drawing.Rectangle(0, 0, width, h),
            System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, outBgra, 0, outBgra.Length);
        }
        finally
        {
            scaled.UnlockBits(data);
        }

        return outBgra;
    }

    /// <summary>3×3 均值滤波后与原图的差 —— 高频残差。</summary>
    private static double[] HighResidual(byte[] bgra, int w, int h)
    {
        var res = new double[w * h];
        for (var y = 1; y < h - 1; y++)
        {
            for (var x = 1; x < w - 1; x++)
            {
                var i = (y * w + x) * 4;
                var sum = 0;
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var j = ((y + dy) * w + (x + dx)) * 4;
                        sum += bgra[j] + bgra[j + 1] + bgra[j + 2];
                    }
                }

                var avg = sum / 9.0;
                var cur = (bgra[i] + bgra[i + 1] + bgra[i + 2]) / 3.0;
                res[y * w + x] = cur - avg;
            }
        }

        return res;
    }

    private static double Corr(double[] a, double[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        double sa = 0, sb = 0;
        for (var i = 0; i < n; i++)
        {
            sa += a[i];
            sb += b[i];
        }

        var ma = sa / n;
        var mb = sb / n;

        double num = 0, da = 0, db = 0;
        for (var i = 0; i < n; i++)
        {
            var va = a[i] - ma;
            var vb = b[i] - mb;
            num += va * vb;
            da += va * va;
            db += vb * vb;
        }

        return num / Math.Sqrt(da * db);
    }
}
