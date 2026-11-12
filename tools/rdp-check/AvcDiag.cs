using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 逐块诊断 AVC444v2 的解码流水线 —— 找出「哪一块开始出画面」和「丢在哪一步」。
///
/// 【要回答的问题】
/// 线上跑出来是「H264=52(失败 23)」,离线整条链是「成功 21 失败 22」。
/// 失败原因统一是「解码器暂时没有可用的画面」—— 也就是
/// ProcessOutput 还没吐出帧。这有两��可能:
///   A) 硬件解码器的流水线很深(要攒够 N 帧才吐第一帧),前面那些块天然出不来;
///   B) 喂的节奏太快,解码器跟不上,输入队列被堵。
/// 这两者的修法完全不同(A:换软解或改流水线;B:加流控),必须分开量。
///
/// 【本工具量四件事】
///   1) 硬解 vs 软解:第一帧出现在第几块
///   2) 每块「喂→等 N ms→取」的出帧情况
///   3) ProcessInput / ProcessOutput 的 HRESULT
///   4) 加上「允许延迟出帧」之后能不能把失败全救回来
///
/// 用法:
///   rdpcheck --avcdiag &lt;目录&gt;
/// </summary>
internal static class AvcDiag
{
    internal static int Run(string dir)
    {
        var files = Directory.GetFiles(dir, "*.bin").OrderBy(f => f).ToArray();
        var streams = new System.Collections.Generic.List<byte[]>();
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
        Console.WriteLine();

        foreach (var hardware in new[] { true, false })
        {
            RunOne(streams, w, h, hardware);
            Console.WriteLine();
        }

        // ---- 整条链:允许「延迟一帧」 ----
        Console.WriteLine("=== 整条 RdpAvc444Session,允许延迟出帧 ===");
        var session = RdpAvc444Session.TryOpen(v2Mode: true, out var openNote);
        if (session is null)
        {
            Console.WriteLine($"开不了会话:{openNote}");
            return 1;
        }

        try
        {
            for (var i = 0; i < files.Length; i++)
            {
                var data = File.ReadAllBytes(files[i]);
                var ok = session.TryDecode(data, 2560, 1440, out _, out _);
                Console.WriteLine($"  块 {i:D3}({new FileInfo(files[i]).Length,7} 字节): {(ok ? "出画面" : $"失败 —— {session.LastStop}")}");
            }
        }
        finally
        {
            session.Dispose();
        }

        return 0;
    }

    private static void RunOne(System.Collections.Generic.List<byte[]> streams, int w, int h, bool hardware)
    {
        Console.WriteLine($"=== {(hardware ? "硬解" : "软解")} ===");

        var transform = MediaFoundationH264.TryCreateSession(hardware, out var note);
        if (transform is null)
        {
            Console.WriteLine($"  开不了会话:{note}");
            return;
        }

        try
        {
            var firstFrameAt = -1;
            var total = 0;
            var feedFails = 0;
            var outErrs = new System.Collections.Generic.Dictionary<int, int>();

            for (var i = 0; i < streams.Count; i++)
            {
                foreach (var au in MediaFoundationH264.SplitAccessUnitsByAud(streams[i]))
                {
                    if (!MediaFoundationH264.Feed(transform, au, i * 100000L / 30, 10000000L / 30, out var feedNote))
                    {
                        feedFails++;
                        Console.WriteLine($"  块 {i:D3}: 喂失败 —— {feedNote} (in=0x{MediaFoundationH264.LastInputHResult:X8})");
                    }
                }

                var got = 0;
                for (var k = 0; k < 16; k++)
                {
                    if (!MediaFoundationH264.TryTakeOutput(transform, w, h, out _, out var takeNote))
                    {
                        var hr = MediaFoundationH264.LastOutputHResult;
                        if (hr != 0 && hr != unchecked((int)0xC00D6D72))
                        {
                            outErrs[hr] = outErrs.TryGetValue(hr, out var c) ? c + 1 : 1;
                        }

                        if (takeNote.Length > 0)
                            Console.WriteLine($"  块 {i:D3}: 取输出失败 —— {takeNote} (out=0x{hr:X8})");
                        break;
                    }

                    got++;
                }

                total += got;
                if (got > 0 && firstFrameAt < 0)
                    firstFrameAt = i;

                if (i < 6 || got > 0)
                    Console.WriteLine($"  块 {i:D3}: 出 {got} 帧");
            }

            Console.WriteLine($"  → 第一帧出现在第 {firstFrameAt} 块,共出 {total} 帧 / {streams.Count} 块");
            Console.WriteLine($"  → 喂失败 {feedFails} 次");
            foreach (var (hr, count) in outErrs)
                Console.WriteLine($"  → 输出 HRESULT 0x{hr:X8} 出现 {count} 次");
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(transform);
        }
    }
}
