using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 扫一遍全部 AVC444v2 块,列出每块的 NAL 类型和 SPS 细节。
///
/// 【要回答的问题】
/// 解码器「第 22 块才吐第一帧」,硬解软解完全一样 —— 这排除了「解码器慢」。
/// 那就只剩两种可能:
///   A) 前面 22 块里的帧是「孤儿 P 帧」(引用的参考帧我们没有)→ 解码器攒着不出;
///   B) IDR / SPS 出现在第 22 块,前面全是缺参数的 P 帧。
/// 看 NAL 类型分布(SPS=7 / PPS=8 / IDR=5 / SEI=6 / 非 IDR slice=1)就能分清。
///
/// 用法:
///   rdpcheck --avcnals &lt;目录&gt;
/// </summary>
internal static class AvcNals
{
    internal static int Run(string dir)
    {
        var files = Directory.GetFiles(dir, "*.bin").OrderBy(f => f).ToArray();
        Console.WriteLine($"共 {files.Length} 块");
        Console.WriteLine("块号  字节     LC  NAL 类型序列                       SPS");

        foreach (var file in files)
        {
            var data = File.ReadAllBytes(file);
            if (data.Length < 4)
                continue;

            var info = BinaryPrimitives.ReadUInt32LittleEndian(data);
            var len1 = (int)(info & 0x3FFFFFFF);
            var lc = (int)((info >> 30) & 0x03);
            var stream1 = data.AsSpan(4, Math.Min(len1, data.Length - 4));
            if (stream1.Length < 4)
                continue;

            var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(stream1);
            var metaLen = 4 + (int)numRegions * 10;
            if (metaLen >= stream1.Length)
                continue;

            var annexB = stream1[metaLen..].ToArray();
            var nals = MediaFoundationH264.SplitAnnexB(annexB);
            var types = string.Join(",", nals.Select(n => n.Type));
            var hasSps = nals.Any(n => n.Type == 7);

            var spsText = "";
            if (hasSps && H264Sps.TryParse(annexB, out var w, out var h))
                spsText = $"{w}x{h}";

            var name = Path.GetFileName(file).Replace("avc444v2-", "").Replace(".bin", "");
            Console.WriteLine($"{name,4}  {data.Length,7}  {lc}   {types,-36} {spsText}");
        }

        return 0;
    }
}
