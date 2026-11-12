using System.Buffers.Binary;
using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 验证「码流画幅」与「destRect 尺寸」不一致时会发生什么。
///
/// 【要验的假设】线上是 1460×850 的桌面,但抓下来的码流 SPS 是 2560×1440。
/// 如果拿「destRect 的尺寸」去决定解码输出的缓冲大小,或者反过来
/// 拿「码流画幅」去裁 destRect 那块,画面就会整幅错位 ——
///
/// 表现正是「满屏噪点」:每一行都从错误的位置开始取,
/// 于是看到的是被斜着切开的桌面图像,完全认不出来。
///
/// 本工具对同一块码流做两组对照:
///   A. 按 SPS 画幅解、按 SPS 画幅用
///   B. 按 destRect(1460×850)解、按 destRect 用
///   C. 按 SPS 解,但只用左上角 1460×850
/// 把三张 PNG 并排落盘,对着看就知道是不是错位。
///
/// 用法: rdpcheck --avcmis &lt;码流目录&gt; [输出目录] [块序号]
/// </summary>
internal static class AvcMis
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

        // 取最后一块(它是唯一解出真画面的那块)。
        var file = files[Math.Min(blockIndex, files.Length - 1)];
        var data = File.ReadAllBytes(file);

        // SPS 只在 IDR 帧里出现 —— 从第一块取画幅,解目标块。
        var spsW = 0;
        var spsH = 0;
        {
            var first = File.ReadAllBytes(files[0]);
            var fInfo = BinaryPrimitives.ReadUInt32LittleEndian(first);
            var fLen1 = (int)(fInfo & 0x3FFFFFFF);
            var fStream = first.AsSpan(4, Math.Min(fLen1, first.Length - 4));
            var fRegions = BinaryPrimitives.ReadUInt32LittleEndian(fStream);
            var fMeta = 4 + (int)fRegions * 10;
            H264Sps.TryParse(fStream[fMeta..].ToArray(), out spsW, out spsH);
        }

        var info = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var len1 = (int)(info & 0x3FFFFFFF);
        var stream1 = data.AsSpan(4, Math.Min(len1, data.Length - 4));
        var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(stream1);
        var metaLen = 4 + (int)numRegions * 10;
        var annexB = stream1[metaLen..].ToArray();

        Console.WriteLine($"块 {Path.GetFileName(file)}");
        Console.WriteLine($"  SPS 画幅(取自块 0){spsW}x{spsH}");

        // 用一次性会话解(IDR 自包含)。
        var aw = (spsW + 15) & ~15;
        var ah = (spsH + 15) & ~15;
        if (!MediaFoundationH264.TryDecodeAnnexB(annexB, aw, ah, out var nv12, out var note))
        {
            Console.WriteLine($"  解码失败:{note}");
            return 1;
        }

        Console.WriteLine($"  解出 NV12 {nv12.Length} 字节");

        // A. 整幅
        SaveRgb(Path.Combine(outDir, "mis-a-full.png"), nv12, aw, ah);

        // C. 只取左上角 1460×850(模拟「按 destRect 裁」)
        SaveRgb(Path.Combine(outDir, "mis-c-crop1460x850.png"), nv12, aw, ah, 1460, 850);

        // D. 逐行错位一格的样子 —— 如果噪点是「行距错了」,
        // 那把每行右移 1 像素后画面应该仍然是可辨认的桌面。
        SaveRgb(Path.Combine(outDir, "mis-d-shift1.png"), nv12, aw, ah, shift: 1);

        // E. 每行右移 4 像素(= 16 字节)
        SaveRgb(Path.Combine(outDir, "mis-e-shift4.png"), nv12, aw, ah, shift: 4);

        Console.WriteLine($"  已写 4 张图到 {outDir}");
        return 0;
    }

    private static void SaveRgb(
        string path, byte[] nv12, int w, int h,
        int cropW = 0, int cropH = 0, int shift = 0)
    {
        var count = w * h;
        if (nv12.Length < count * 3 / 2)
            return;

        if (cropW <= 0) cropW = w;
        if (cropH <= 0) cropH = h;

        var bgra = new byte[cropW * cropH * 4];
        for (var y = 0; y < cropH; y++)
        {
            for (var x = 0; x < cropW; x++)
            {
                // shift:整行右移多少像素(模拟行距算错)。
                var sx = x + shift;
                if (sx >= w) sx = w - 1;

                var i = y * w + sx;
                var yy = nv12[i];
                var uu = nv12[count + (i / 4) * 2] - 128;
                var vv = nv12[count + (i / 4) * 2 + 1] - 128;

                var o = (y * cropW + x) * 4;
                bgra[o] = Clamp(yy + 1.8556 * uu);
                bgra[o + 1] = Clamp(yy - 0.1873 * uu - 0.4681 * vv);
                bgra[o + 2] = Clamp(yy + 1.5748 * vv);
                bgra[o + 3] = 0xFF;
            }
        }

        RdpProbe.PngWriter.SaveBgra(path, cropW, cropH, bgra);
    }

    private static byte Clamp(double value) =>
        value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;
}
