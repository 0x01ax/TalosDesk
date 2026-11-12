using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 打印 AVC444v2 的 SPS 细节 + slice 头 —— 定位「IDR 单独喂也解不出」的原因。
///
/// 【要回答的问题】
/// 只喂块 000(带 SPS/PPS/IDR),等 3 秒,解码器一个画面都不吐。
/// 这说明**不是攒批,也不是时间延迟** —— 这块 IDR 本身就没被解出来。
/// 可能的��因:
///   A) SPS 里 chroma_format_idc = 4(4:4:4)—— 但 MF 的 H.264 解码器
///      只支持到 4:2:0,4:4:4 的 profile 会直接拒收。
///   B) 码流是「AVC444 的主视图」,但主视图本身是按 4:2:0 编码的 Y 平面,
///      尺寸是全画幅的一半之类。
///   C) 分辨率/level 超限。
///
/// 【为什么怀疑 A】AVC444 的 SPS 里 chroma_format_idc = 4,
/// profile_idc = 244(High 4:4:4 Predictive)。
/// Media Foundation 自带的 MSH264Decoder **不支持 4:4:4** —— 它最高到
/// High profile(4:2:0)。所以真正的解法是:AVC444 的码流不能整个喂给
/// 通用 H.264 解码器,得先把它当成 4:2:0 处理,或者改用别的解码路径。
///
/// 用法:
///   rdpcheck --avcsps &lt;目录&gt;
/// </summary>
internal static class AvcSps
{
    internal static int Run(string dir)
    {
        var files = Directory.GetFiles(dir, "*.bin").OrderBy(f => f).ToArray();
        Console.WriteLine($"共 {files.Length} 块");

        foreach (var file in files)
        {
            var data = File.ReadAllBytes(file);
            if (data.Length < 8)
                continue;

            var info = BinaryPrimitives.ReadUInt32LittleEndian(data);
            var len1 = (int)(info & 0x3FFFFFFF);
            var stream1 = data.AsSpan(4, Math.Min(len1, data.Length - 4));
            var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(stream1);
            var metaLen = 4 + (int)numRegions * 10;
            if (metaLen >= stream1.Length)
                continue;

            var annexB = stream1[metaLen..].ToArray();

            var name = Path.GetFileName(file).Replace("avc444v2-", "").Replace(".bin", "");

            if (H264Sps.TryParseDetails(annexB, out var d))
            {
                Console.WriteLine($"块 {name}: profile={d.ProfileIdc} level={d.LevelIdc} " +
                    $"chromaFormatIdc={d.ChromaFormatIdc} maxNumRefFrames={d.MaxNumRefFrames} " +
                    $"pocType={d.PicOrderCntType} log2MaxFrameNum={d.Log2MaxFrameNum} " +
                    $"尺寸={d.Width}x{d.Height}");

                if (d.ChromaFormatIdc == 4)
                    Console.WriteLine("  ★ chroma_format_idc = 4 —— 这是 4:4:4," +
                        "MF 自带解码器只支持到 4:2:0,会直接拒收!");
            }
            else
            {
                Console.WriteLine($"块 {name}: 没有 SPS");
            }
        }

        return 0;
    }
}
