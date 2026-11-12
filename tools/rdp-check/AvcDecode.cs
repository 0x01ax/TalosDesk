using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 离线解一个抓下来的 AVC444 码流 —— 回答「主视图单独能不能解出来」。
///
/// 【为什么需要】线上跑只能看到一句「解码器没有输出任何画面」,
/// 分不清是码流本身解不了、还是尺寸算错了、还是 AU 切分不对。
/// 离线逐个子流试,能把问题定位到具体哪一步。
/// </summary>
internal static class AvcDecode
{
    internal static int Run(string dir, string pattern)
    {
        var files = Directory.GetFiles(dir, "*.bin")
            .Where(f => Path.GetFileName(f).Contains(pattern, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f)
            .ToArray();

        Console.WriteLine($"匹配 {files.Length} 个文件");

        foreach (var file in files.Take(6))
        {
            Console.WriteLine();
            Console.WriteLine($"--- {Path.GetFileName(file)} ({new FileInfo(file).Length} 字节) ---");

            var data = File.ReadAllBytes(file);
            var info = BinaryPrimitives.ReadUInt32LittleEndian(data);
            var len1 = (int)(info & 0x3FFFFFFF);
            var lc = (int)((info >> 30) & 0x03);
            Console.WriteLine($"  LC={lc} len1={len1}");

            var stream1 = data.AsSpan(4, Math.Min(len1, data.Length - 4));

            // 第一个子流的元数据
            var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(stream1);
            var metaLen = 4 + (int)numRegions * 10;
            Console.WriteLine($"  numRegionRects={numRegions} 码流 {stream1.Length - metaLen} 字节");

            var annexB = stream1[metaLen..].ToArray();

            // SPS 里的真实尺寸
            if (H264Sps.TryParse(annexB, out var w, out var h))
                Console.WriteLine($"  SPS 尺寸 = {w}x{h}  对齐后 = {((w + 15) & ~15)}x{((h + 15) & ~15)}");
            else
                Console.WriteLine("  SPS 解析失败");

            // 按不同的对齐假设各解一次,看哪个能出画面
            foreach (var (aw, ah, label) in new[]
            {
                (2560, 1440, "2560x1440"),
                (((w + 15) & ~15), ((h + 15) & ~15), "SPS对齐"),
                ((((w + 31) & ~31)), (((h + 15) & ~15)), "32对齐"),
            })
            {
                if (aw <= 0 || ah <= 0)
                    continue;

                var ok = MediaFoundationH264.TryDecodeAnnexB(annexB, aw, ah, out var nv12, out var note);
                Console.WriteLine($"  解 {label}({aw}x{ah}): {(ok ? $"成功 {nv12.Length} 字节" : $"失败 —— {note}")}");
            }
        }

        return 0;
    }
}
