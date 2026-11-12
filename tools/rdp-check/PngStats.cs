using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 给任意一张 PNG 算「噪点指纹」,用来做 A/B 对比。
///
/// 【为什么需要】判断「画面是不是噪点」不能靠肉眼(截图缩小后
/// 噪点图和正常图看着都像花屏)。必须用**可量化的指标**。
///
/// 三个指标:
///   · 相邻像素平均差 —— 噪点图 20+,正常桌面 1~3
///   · 最大同色块占比 —— 噪点图接近 0,正常桌面 30%+
///   · 局部梯度分布 —— 噪点图里「高梯度像素」占比很高
///
/// 用法: rdpcheck --pngstats &lt;png...&gt;
/// </summary>
internal static class PngStats
{
    internal static int Run(string[] paths)
    {
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                Console.WriteLine($"{path}: 不存在");
                continue;
            }

            var bgra = LoadBgra(path, out var w, out var h);
            Console.WriteLine();
            Console.WriteLine($"{Path.GetFileName(path)}  {w}x{h}");
            Console.WriteLine($"  相邻像素平均差: {NeighborDiff(bgra, w, h):F2}");
            Console.WriteLine($"  最大同色块占比: {LargestBlockRatio(bgra, w, h):P1}");
            Console.WriteLine($"  高梯度像素占比: {HighGradientRatio(bgra, w, h):P1}");
            Console.WriteLine($"  标准差: {StdDev(bgra):F1}");
            PrintRowProfile(bgra, w, h);
        }

        return 0;
    }

    /// <summary>
    /// 逐行的「横向变化量」—— 用来定位**横向条纹**。
    ///
    /// 【为什么】条纹的本质是:某些行的内容被错位了。
    /// 正常桌面每行的横向变化量应该差不多;如果有条纹,
    /// 就会出现「每隔 16 行(一个宏块)就有一行特别高」的锯齿。
    /// </summary>
    private static void PrintRowProfile(byte[] bgra, int w, int h)
    {
        var rowDiff = new double[h];
        for (var y = 0; y < h; y++)
        {
            long sum = 0;
            for (var x = 1; x < w; x++)
            {
                var i = (y * w + x) * 4;
                var p = i - 4;
                sum += Math.Abs(bgra[i] - bgra[p]) +
                       Math.Abs(bgra[i + 1] - bgra[p + 1]) +
                       Math.Abs(bgra[i + 2] - bgra[p + 2]);
            }

            rowDiff[y] = sum / (w - 1);
        }

        // 每 16 行一组,看有没有「周期性尖峰」。
        Console.WriteLine("  逐行横向变化量(每 16 行取平均,按宏块对齐):");
        var max = rowDiff.Max();
        for (var grp = 0; grp + 16 <= h; grp += 16 * 8)
        {
            var parts = new List<string>();
            for (var g = 0; g < 8 && grp + g * 16 < h; g++)
            {
                var avg = 0.0;
                var n = 0;
                for (var y = grp + g * 16; y < Math.Min(h, grp + g * 16 + 16); y++)
                {
                    avg += rowDiff[y];
                    n++;
                }

                avg = n == 0 ? 0 : avg / n;
                var bar = new string('#', (int)Math.Min(40, avg / (max / 40 + 0.001)));
                parts.Add($"{grp + g * 16,4}:{avg,6:F2} {bar}");
            }

            Console.WriteLine("    " + string.Join(" | ", parts));
        }

        PrintHeatMap(bgra, w, h);
    }
    /// <summary>
    /// 空间热力图 —— 判断「噪点是**全局**的,还是只在局部」。
    ///
    /// 【为什么需要】整幅图算一个平均差,只能回答「有没有噪点」,
    /// 回答不了「噪点长什么样、占多大范围」。
    ///
    /// 全局性是关键判据:
    ///   · 噪点**铺满全屏** → 整条解码/传输链路出了问题(我们能改);
    ///   · 噪点只在**某个区域** → 那一块的内容本身特殊
    ///     (比如高动态的壁纸、渐变过渡),可能根本不是 bug。
    ///
    /// 每 16×16 的格子算一个「高梯度像素占比」,用字符画出来。
    /// </summary>
    private static void PrintHeatMap(byte[] bgra, int w, int h)
    {
        const int cell = 16;
        var cols = w / cell;
        var rows = h / cell;
        if (cols <= 0 || rows <= 0)
            return;

        // 字符梯度:空格(平滑)→ . → : → + → * → # (噪声最重)。
        const string ramp = " .:+*#";

        Console.WriteLine($"  噪点热力图(每格 {cell}x{cell},'#'=噪点最重,' '=平滑):");
        for (var cy = 0; cy < rows; cy++)
        {
            var line = new System.Text.StringBuilder();
            for (var cx = 0; cx < cols; cx++)
            {
                long high = 0, count = 0;
                for (var y = cy * cell; y < (cy + 1) * cell && y < h; y++)
                {
                    for (var x = cx * cell; x < (cx + 1) * cell && x < w; x++)
                    {
                        var i = (y * w + x) * 4;
                        if (x > 0)
                        {
                            var p = i - 4;
                            var g = Math.Abs(bgra[i] - bgra[p]) +
                                    Math.Abs(bgra[i + 1] - bgra[p + 1]) +
                                    Math.Abs(bgra[i + 2] - bgra[p + 2]);
                            if (g > 40)
                                high++;
                        }

                        count++;
                    }
                }

                var ratio = count == 0 ? 0 : (double)high / count;
                var idx = (int)Math.Min(ramp.Length - 1, ratio * ramp.Length);
                line.Append(ramp[idx]);
            }

            Console.WriteLine($"    {cy * cell,4}| {line}");
        }
    }

    /// <summary>读 PNG 并转成 BGRA。</summary>
    private static byte[] LoadBgra(string path, out int w, out int h)
    {
        w = 0;
        h = 0;

        using var bitmap = new System.Drawing.Bitmap(path);
        w = bitmap.Width;
        h = bitmap.Height;

        var bgra = new byte[w * h * 4];
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bitmap.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);

        try
        {
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bgra, 0, w * h * 4);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return bgra;
    }

    private static double NeighborDiff(byte[] bgra, int w, int h)
    {
        long sum = 0;
        long count = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 1; x < w; x++)
            {
                var i = (y * w + x) * 4;
                var p = i - 4;
                sum += Math.Abs(bgra[i] - bgra[p]);
                sum += Math.Abs(bgra[i + 1] - bgra[p + 1]);
                sum += Math.Abs(bgra[i + 2] - bgra[p + 2]);
                count += 3;
            }
        }

        return count == 0 ? 0 : (double)sum / count;
    }

    private static double LargestBlockRatio(byte[] bgra, int w, int h)
    {
        var counts = new Dictionary<int, int>();
        const int cell = 16;
        for (var cy = 0; cy < h; cy += cell)
        {
            for (var cx = 0; cx < w; cx += cell)
            {
                var o = (cy * w + cx) * 4;
                var key = (bgra[o] << 16) | (bgra[o + 1] << 8) | bgra[o + 2];
                counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
            }
        }

        if (counts.Count == 0)
            return 0;

        return (double)counts.Values.Max() / counts.Values.Sum();
    }

    /// <summary>梯度超过 40 的像素占比 —— 噪点图会很高。</summary>
    private static double HighGradientRatio(byte[] bgra, int w, int h)
    {
        long high = 0;
        long count = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 1; x < w; x++)
            {
                var i = (y * w + x) * 4;
                var p = i - 4;
                var g = Math.Abs(bgra[i] - bgra[p]) + Math.Abs(bgra[i + 1] - bgra[p + 1]) +
                        Math.Abs(bgra[i + 2] - bgra[p + 2]);
                if (g > 40)
                    high++;
                count++;
            }
        }

        return count == 0 ? 0 : (double)high / count;
    }

    private static double StdDev(byte[] bgra)
    {
        long sum = 0;
        long sumSq = 0;
        var n = bgra.Length / 4;
        for (var i = 0; i < n; i++)
        {
            var v = (bgra[i * 4] + bgra[i * 4 + 1] + bgra[i * 4 + 2]) / 3.0;
            sum += (long)v;
            sumSq += (long)(v * v);
        }

        if (n == 0)
            return 0;

        var mean = (double)sum / n;
        return Math.Sqrt(Math.Max(0, (double)sumSq / n - mean * mean));
    }
}
