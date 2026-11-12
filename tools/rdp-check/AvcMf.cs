using System.Buffers.Binary;
using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 隔离验证 MF 的 H.264 解码本身 —— 只解第一块(IDR,自包含),把 NV12 落盘。
///
/// 【为什么单独做这个】分层诊断显示 Y 平面全 0、U/V 全 128 —— 这是
/// 「解码器压根没吐出画面」的形态,不是「解错了」的形态。
/// 但整条链路上有太多环节(元数据切分 / AU 切分 / 会话流控 / 尺寸合成),
/// 必须先把「MF 单独能不能解出这一块」这一格确认下来。
///
/// 对照三组:
///   A. 一次性会话(END_OF_STREAM + DRAIN)—— 有 DRAIN,应该能出帧
///   B. 常驻会话(边喂边取,不做 DRAIN)   —— 和线上走同一条路
///   C. 同一段码流按 SPS 尺寸 vs 按 destRect 尺寸解 —— 看尺寸对不对有影响
///
/// 用法: rdpcheck --avcmf &lt;码流目录&gt; [输出目录]
/// </summary>
internal static class AvcMf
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

        var data = File.ReadAllBytes(files[0]);
        var info = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var len1 = (int)(info & 0x3FFFFFFF);
        var stream1 = data.AsSpan(4, Math.Min(len1, data.Length - 4));
        var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(stream1);
        var metaLen = 4 + (int)numRegions * 10;
        var annexB = stream1[metaLen..].ToArray();

        if (!H264Sps.TryParseDetails(annexB, out var sps))
        {
            Console.WriteLine("SPS 解析失败");
            return 1;
        }

        var spsAlignedW = (sps.Width + 15) & ~15;
        var spsAlignedH = (sps.Height + 15) & ~15;
        Console.WriteLine($"SPS {sps.Width}x{sps.Height} → 对齐 {spsAlignedW}x{spsAlignedH} " +
                          $"profile={sps.ProfileIdc} chroma={sps.ChromaFormatIdc}");

        // ---- A. 一次性会话(DRAIN) ----
        Console.WriteLine();
        Console.WriteLine("=== A. 一次性会话(END_OF_STREAM + DRAIN) ===");
        var okA = MediaFoundationH264.TryDecodeAnnexB(
            annexB, spsAlignedW, spsAlignedH, out var nv12A, out var noteA);
        Console.WriteLine($"  结果: {(okA ? "成功" : "失败 —— " + noteA)}");
        if (okA)
        {
            Console.WriteLine($"  NV12 {nv12A.Length} 字节(期望 {spsAlignedW * spsAlignedH * 3 / 2})");
            DumpNv12(nv12A, spsAlignedW, spsAlignedH, Path.Combine(outDir, "mf-a-"));
        }

        // ---- B. 常驻会话(边喂边取) ----
        Console.WriteLine();
        Console.WriteLine("=== B. 常驻会话(边喂边取,无 DRAIN) ===");
        var session = MediaFoundationH264Session.TryOpen(out var openNote);
        if (session is null)
        {
            Console.WriteLine($"  开会话失败:{openNote}");
        }
        else
        {
            try
            {
                session.SetSize(spsAlignedW, spsAlignedH);
                session.Push(annexB);

                // 再等一会儿,让后台解码线程把帧吐出来。
                for (var i = 0; i < 20 && !session.TryTakeFrame(out _); i++)
                    Thread.Sleep(50);

                if (session.TryTakeFrame(out var nv12B))
                {
                    Console.WriteLine($"  NV12 {nv12B.Length} 字节");
                    DumpNv12(nv12B, spsAlignedW, spsAlignedH, Path.Combine(outDir, "mf-b-"));
                }
                else
                {
                    Console.WriteLine("  没拿到画面");
                }
            }
            finally
            {
                session.Dispose();
            }
        }

        // ---- C. 按 destRect 尺寸解(模拟线上用错尺寸的情况) ----
        Console.WriteLine();
        Console.WriteLine("=== C. 按 destRect 尺寸解(1460x850,线上那组) ===");
        var okC = MediaFoundationH264.TryDecodeAnnexB(
            annexB, 1472, 864, out var nv12C, out var noteC);
        Console.WriteLine($"  结果: {(okC ? "成功" : "失败 —— " + noteC)}");
        if (okC)
        {
            Console.WriteLine($"  NV12 {nv12C.Length} 字节(期望 {1472 * 864 * 3 / 2})");
            DumpNv12(nv12C, 1472, 864, Path.Combine(outDir, "mf-c-"));
        }

        return 0;
    }

    /// <summary>把 NV12 的三个平面分别统计并落盘。</summary>
    private static void DumpNv12(byte[] nv12, int w, int h, string prefix)
    {
        var yLen = w * h;
        var cLen = w * h / 4;

        Console.WriteLine($"  Y 平面: 均值 {Avg(nv12.AsSpan(0, yLen)):F1} " +
                          $"min {Min(nv12.AsSpan(0, yLen))} max {Max(nv12.AsSpan(0, yLen))}");
        Console.WriteLine($"  U 平面: 均值 {Avg(nv12.AsSpan(yLen, cLen)):F1} " +
                          $"min {Min(nv12.AsSpan(yLen, cLen))} max {Max(nv12.AsSpan(yLen, cLen))}");
        Console.WriteLine($"  V 平面: 均值 {Avg(nv12.AsSpan(yLen + cLen, cLen)):F1} " +
                          $"min {Min(nv12.AsSpan(yLen + cLen, cLen))} max {Max(nv12.AsSpan(yLen + cLen, cLen))}");

        SaveGray(prefix + "y.png", nv12.AsSpan(0, yLen).ToArray(), w, h);
        SaveGray(prefix + "u.png", nv12.AsSpan(yLen, cLen).ToArray(), w / 2, h / 2);
        SaveGray(prefix + "v.png", nv12.AsSpan(yLen + cLen, cLen).ToArray(), w / 2, h / 2);
        Console.WriteLine($"  已写到 {prefix}y.png / u.png / v.png");
    }

    private static double Avg(ReadOnlySpan<byte> data)
    {
        long sum = 0;
        foreach (var b in data) sum += b;
        return (double)sum / Math.Max(1, data.Length);
    }

    private static int Min(ReadOnlySpan<byte> data)
    {
        var min = 255;
        foreach (var b in data) if (b < min) min = b;
        return min;
    }

    private static int Max(ReadOnlySpan<byte> data)
    {
        var max = 0;
        foreach (var b in data) if (b > max) max = b;
        return max;
    }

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
