using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 离线分析抓下来的 AVC444/AVC444v2 码流 —— 看清两个子流怎么切、LC 是什么、
/// 各自能不能单独解出来。
///
/// 【为什么需要】规范只给了 B1~B9 的插图,线格式细节(4 字节头怎么编码长度、
/// 两个子流各自的元数据布局)只能从真字节里读出来。
/// </summary>
internal static class AvcAnalyze
{
    internal static int Run(string dir)
    {
        var files = Directory.GetFiles(dir, "*.bin").OrderBy(f => f).ToArray();
        Console.WriteLine($"共 {files.Length} 个文件");

        foreach (var file in files.Take(12))
        {
            var data = File.ReadAllBytes(file);
            Console.WriteLine();
            Console.WriteLine($"--- {Path.GetFileName(file)} ({data.Length} 字节) ---");

            if (data.Length < 4)
            {
                Console.WriteLine("  太短");
                continue;
            }

            var info = BinaryPrimitives.ReadUInt32LittleEndian(data);
            var len1 = (int)(info & 0x3FFFFFFF);
            var lc = (int)((info >> 30) & 0x03);

            Console.WriteLine($"  头 = 0x{info:X8}  len1={len1}  LC={lc}");
            Console.WriteLine($"  头后剩余 = {data.Length - 4} 字节,len1 占 {len1},第二流 = {data.Length - 4 - len1}");

            // 第一个子流:元数据 + 码流
            DumpSubStream("  流1", data.AsSpan(4, Math.Min(len1, data.Length - 4)));

            // 第二个子流
            if (data.Length - 4 - len1 > 0)
                DumpSubStream("  流2", data.AsSpan(4 + len1, data.Length - 4 - len1));
        }

        return 0;
    }

    /// <summary>
    /// 打印一个 RFX_AVC420_BITMAP_STREAM 的结构:元数据 + 码流的 NAL 列表。
    /// </summary>
    private static void DumpSubStream(string label, ReadOnlySpan<byte> data)
    {
        if (data.Length < 4)
        {
            Console.WriteLine($"{label}: 太短({data.Length})");
            return;
        }

        var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var metaLen = 4L + numRegions * 10L;
        Console.WriteLine($"{label}: numRegionRects={numRegions} 元数据 {metaLen} 字节,码流 {data.Length - metaLen} 字节");

        for (uint i = 0; i < numRegions && i < 4; i++)
        {
            var off = 4 + (int)i * 8;
            if (off + 8 > data.Length)
                break;

            var l = BinaryPrimitives.ReadUInt16LittleEndian(data[off..]);
            var t = BinaryPrimitives.ReadUInt16LittleEndian(data[(off + 2)..]);
            var r = BinaryPrimitives.ReadUInt16LittleEndian(data[(off + 4)..]);
            var b = BinaryPrimitives.ReadUInt16LittleEndian(data[(off + 6)..]);
            Console.WriteLine($"    rect{i}: ({l},{t})-({r},{b}) = {r - l}x{b - t}");
        }

        if (numRegions > 4)
            Console.WriteLine($"    …… 还有 {numRegions - 4} 个");

        // 码流里的 NAL
        if (metaLen >= data.Length)
        {
            Console.WriteLine($"{label}: 没有码流");
            return;
        }

        var stream = data[(int)metaLen..].ToArray();
        var nals = MediaFoundationH264.SplitAnnexB(stream);
        Console.WriteLine($"{label}: {nals.Count} 个 NAL");
        foreach (var nal in nals.Take(10))
            Console.WriteLine($"    type={nal.Type} 长度={nal.Data.Length}");
    }
}
