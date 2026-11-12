using System.Buffers.Binary;
using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 逐块 + 逐解码器地看**画面内容** —— 回答「解出来的是黑帧还是真画面」。
///
/// 【为什么需要】前面的实验出现一个说不通的现象:
///   解码「成功」,但 Y 平面**每个字节都是 0**、U/V 每个字节都是 128。
/// 而直方图显示这不是「画面是黑的」那么简单 ——
/// Y=0 / U=V=128 正好是「全范围黑帧」的数值,也可能压根是解码器
/// 交出来的填充值。两种情况的处理方式完全不同。
///
/// 本工具对每一块分别用硬解和软解跑一遍,报:
///   · 出没出帧
///   · Y 平面的均值 / 最大值 / 非零字节占比
///   · 直方图(前 8 档)
/// 并把第一块、最后一块的画面落成 PNG。
///
/// 用法: rdpcheck --avccontent &lt;码流目录&gt; [输出目录]
/// </summary>
internal static class AvcContent
{
    internal static int Run(string dir, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var files = Directory.GetFiles(dir, "*.bin").OrderBy(f => f).ToArray();
        if (files.Length == 0)
        {
            Console.WriteLine("目录里没有码流");
            return 1;
        }

        var streams = new List<byte[]>();
        foreach (var file in files)
        {
            var data = File.ReadAllBytes(file);
            var info = BinaryPrimitives.ReadUInt32LittleEndian(data);
            var len1 = (int)(info & 0x3FFFFFFF);
            var stream1 = data.AsSpan(4, Math.Min(len1, data.Length - 4));
            var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(stream1);
            var metaLen = 4 + (int)numRegions * 10;
            streams.Add(stream1[metaLen..].ToArray());
        }

        var w = 0;
        var h = 0;
        if (streams.Count > 0 && H264Sps.TryParse(streams[0], out var psw, out var psh))
        {
            w = (psw + 15) & ~15;
            h = (psh + 15) & ~15;
        }

        Console.WriteLine($"{streams.Count} 块,画幅 {w}x{h}");

        foreach (var hardware in new[] { true, false })
            RunOne(streams, w, h, hardware, outDir);

        return 0;
    }

    private static void RunOne(List<byte[]> streams, int w, int h, bool hardware, string outDir)
    {
        Console.WriteLine();
        Console.WriteLine($"=== {(hardware ? "硬解" : "软解")} ===");

        var transform = MediaFoundationH264.TryCreateSession(hardware, out var note);
        if (transform is null)
        {
            Console.WriteLine($"  开不了会话:{note}");
            return;
        }

        try
        {
            var frameNo = 0;
            for (var i = 0; i < streams.Count; i++)
            {
                foreach (var au in MediaFoundationH264.SplitAccessUnitsByAud(streams[i]))
                    MediaFoundationH264.Feed(transform, au, i * 100000L / 30, 10000000L / 30, out _);

                for (var k = 0; k < 8; k++)
                {
                    if (!MediaFoundationH264.TryTakeOutput(transform, w, h, out var frame, out _))
                        break;

                    frameNo++;
                    var yLen = w * h;
                    if (frame.Length < yLen)
                        continue;

                    var yMean = 0.0;
                    var yMax = 0;
                    var nonZero = 0;
                    for (var p = 0; p < yLen; p++)
                    {
                        yMean += frame[p];
                        if (frame[p] > yMax) yMax = frame[p];
                        if (frame[p] != 0) nonZero++;
                    }

                    yMean /= yLen;
                    var pct = 100.0 * nonZero / yLen;

                    if (i < 4 || i == streams.Count - 1)
                    {
                        Console.WriteLine($"  块 {i:D3} 帧 {frameNo}: Y 均值 {yMean:F1} 最大 {yMax} 非零 {pct:F1}%");
                        if (i == 0)
                            SaveRgb(Path.Combine(outDir, $"content-{(hardware ? "hw" : "sw")}-000.png"), frame, w, h);
                        if (i == streams.Count - 1)
                            SaveRgb(Path.Combine(outDir, $"content-{(hardware ? "hw" : "sw")}-last.png"), frame, w, h);
                    }
                }
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(transform);
        }
    }

    private static void SaveRgb(string path, byte[] nv12, int w, int h)
    {
        var count = w * h;
        if (nv12.Length < count * 3 / 2)
            return;

        var bgra = new byte[count * 4];
        for (var i = 0; i < count; i++)
        {
            var yy = nv12[i];
            var uu = nv12[count + (i / 4) * 2] - 128;
            var vv = nv12[count + (i / 4) * 2 + 1] - 128;
            bgra[i * 4] = Clamp(yy + 1.8556 * uu);
            bgra[i * 4 + 1] = Clamp(yy - 0.1873 * uu - 0.4681 * vv);
            bgra[i * 4 + 2] = Clamp(yy + 1.5748 * vv);
            bgra[i * 4 + 3] = 0xFF;
        }

        RdpProbe.PngWriter.SaveBgra(path, w, h, bgra);
        Console.WriteLine($"    已写 {Path.GetFileName(path)}");
    }

    private static byte Clamp(double value) =>
        value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;
}
