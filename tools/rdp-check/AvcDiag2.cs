using System.Buffers.Binary;
using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 把 AVC444v2 一帧拆成**四张图**落盘 —— 回答「噪点是哪一层带进来的」。
///
/// 【为什么需要】屏幕上全是噪点,可能来自三个完全不同的地方:
///   1. MF 解码本身解错了      → Y 平面就是花的
///   2. YUV444 展开写错了      → Y 平面正常,U/V 平面是花的
///   3. YUV444→BGRA 转错了     → Y/U/V 都正常,只有 RGB 是花的
/// 只看最终画面分不出来 —— 必须把中间平面逐张落盘,对着看。
///
/// 落盘四张:
///   diag-00-y.png   Y 平面(灰度)
///   diag-01-u.png   U 平面(灰度)
///   diag-02-v.png   V 平面(灰度)
///   diag-03-rgb.png 最终 BGRA
///
/// 用法: rdpcheck --avcdiag2 &lt;码流目录&gt; [输出目录] [块序号]
/// </summary>
internal static class AvcDiag2
{
    internal static int Run(string dir, string outDir, int blockIndex)
    {
        Directory.CreateDirectory(outDir);

        var files = Directory.GetFiles(dir, "*.bin").OrderBy(f => f).ToArray();
        if (files.Length == 0)
        {
            Console.WriteLine("目录里没有码流");
            return 1;
        }

        var file = files[Math.Min(blockIndex, files.Length - 1)];
        var data = File.ReadAllBytes(file);
        Console.WriteLine($"分析 {Path.GetFileName(file)}({data.Length} 字节)");

        // ---- 拆 AVC444 头 ----
        var info = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var len1 = (int)(info & 0x3FFFFFFF);
        var lc = (int)((info >> 30) & 0x03);
        Console.WriteLine($"LC={lc} len1={len1}");

        var stream1 = data.AsSpan(4, Math.Min(len1, data.Length - 4));

        // ---- 拆子流元数据 ----
        var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(stream1);
        var metaLen = 4 + (int)numRegions * 10;
        Console.WriteLine($"numRegionRects={numRegions} 元数据 {metaLen} 字节");

        var annexB = stream1[metaLen..].ToArray();

        // ---- SPS ----
        if (H264Sps.TryParseDetails(annexB, out var sps))
            Console.WriteLine($"SPS: {sps.Width}x{sps.Height} profile={sps.ProfileIdc} " +
                              $"level={sps.LevelIdc} chroma={sps.ChromaFormatIdc} " +
                              $"refs={sps.MaxNumRefFrames} poc={sps.PicOrderCntType} " +
                              $"log2fn={sps.Log2MaxFrameNum}");
        else
            Console.WriteLine("SPS 解析失败");

        // ---- 用会话解(和线上走同一条路) ----
        var session = RdpAvc444Session.TryOpen(v2Mode: true, out var openNote);
        if (session is null)
        {
            Console.WriteLine($"开会话失败:{openNote}");
            return 1;
        }

        try
        {
            byte[] bgra = [];

            // 逐块喂(和线上完全一样的路径),这样 P 帧的参考帧链才建立得起来。
            var ok = false;
            for (var i = 0; i < Math.Min(blockIndex + 1, files.Length); i++)
            {
                var block = File.ReadAllBytes(files[i]);
                ok = session.TryDecode(block, 2560, 1440, out var frame, out _);
                if (!ok && i == Math.Min(blockIndex, files.Length - 1))
                    Console.WriteLine($"  第 {i} 块失败:{session.LastStop}");
            }

            if (!ok)
            {
                Console.WriteLine("TryDecode: 失败");
                return 1;
            }

            Console.WriteLine($"TryDecode: 成功(第 {Math.Min(blockIndex, files.Length - 1)} 块)");
            bgra = session.LastFrame;
            if (bgra.Length == 0)
            {
                Console.WriteLine("拿不到画面");
                return 1;
            }

            // ---- 取中间平面 ----
            var planes = session.DumpPlanes();
            if (planes is null)
            {
                Console.WriteLine("取不到平面");
                return 1;
            }

            var (y, u, v, w, h) = planes.Value;
            Console.WriteLine($"平面尺寸 {w}x{h}");
            Console.WriteLine($"Y 平面统计: 均值 {Avg(y):F1} 最小 {Min(y)} 最大 {Max(y)}");
            Console.WriteLine($"U 平面统计: 均值 {Avg(u):F1} 最小 {Min(u)} 最大 {Max(v)}");
            Console.WriteLine($"V 平面统计: 均值 {Avg(v):F1} 最小 {Min(v)} 最大 {Max(v)}");

            SaveGray(Path.Combine(outDir, "diag-00-y.png"), y, w, h);
            SaveGray(Path.Combine(outDir, "diag-01-u.png"), u, w, h);
            SaveGray(Path.Combine(outDir, "diag-02-v.png"), v, w, h);
            RdpProbe.PngWriter.SaveBgra(Path.Combine(outDir, "diag-03-rgb.png"), w, h, bgra);
            Console.WriteLine($"四张图已写到 {outDir}");

            // 顺便算一下「相邻像素平均差」—— 噪点图的这个值会很大,
            // 正常桌面画面(大片纯色)会很小。
            Console.WriteLine($"Y 平面相邻像素平均差: {NeighborDiff(y, w, h):F2}(噪点会到 30 以上)");
            Console.WriteLine($"最终 RGB 相邻像素平均差: {NeighborDiffBgra(bgra, w, h):F2}");
        }
        finally
        {
            session.Dispose();
        }

        return 0;
    }

    private static double Avg(byte[] data)
    {
        long sum = 0;
        foreach (var b in data) sum += b;
        return (double)sum / Math.Max(1, data.Length);
    }

    private static int Min(byte[] data)
    {
        var min = 255;
        foreach (var b in data) if (b < min) min = b;
        return min;
    }

    private static int Max(byte[] data)
    {
        var max = 0;
        foreach (var b in data) if (b > max) max = b;
        return max;
    }

    private static double NeighborDiff(byte[] data, int w, int h)
    {
        long sum = 0;
        long count = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 1; x < w; x++)
            {
                var i = y * w + x;
                sum += Math.Abs(data[i] - data[i - 1]);
                count++;
            }
        }
        return count == 0 ? 0 : (double)sum / count;
    }

    private static double NeighborDiffBgra(byte[] bgra, int w, int h)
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

    /// <summary>把单通道平面存成灰度 PNG。</summary>
    private static void SaveGray(string path, byte[] plane, int w, int h)
    {
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            bgra[i * 4] = plane[i];
            bgra[i * 4 + 1] = plane[i];
            bgra[i * 4 + 2] = plane[i];
            bgra[i * 4 + 3] = 0xFF;
        }

        RdpProbe.PngWriter.SaveBgra(path, w, h, bgra);
    }
}
