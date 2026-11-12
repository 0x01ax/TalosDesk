using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 量「喂一帧之后,解码器多久才吐出这一帧」—— 分清是**时间**延迟还是**块数**延迟。
///
/// 【为什么必须分开量】
/// 现象:AVC444v2 的 43 块里,前 22 块完全不出画面,第 22 块起才一帧一帧出。
/// 这有两种完全不同的解释,修法也完全不同:
///   A) **时间延迟**:解码在后台线程做,2560×1440 一帧要几十毫秒,
///      于是前 22 块的时间还不够解完第一帧。→ 换软解 / 降分辨率 / 提前取。
///   B) **块数延迟**:解码器要攒够 N 个输入样本才吐第一帧(硬件流水线的常见行为)。
///      → 必须保证输入队列里有东西,流控要按「队列深度」来。
///
/// 判据:
///   · 喂 1 块然后等 1 秒 → 出画面 = A(时间)
///   · 喂 1 块然后等 1 秒 → 不出;喂到第 N 块才出 = B(块数)
///
/// 用法:
///   rdpcheck --avclat &lt;目录&gt;
/// </summary>
internal static class AvcLat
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
            Probe(hardware, streams, w, h);

        return 0;
    }

    private static void Probe(bool hardware, System.Collections.Generic.List<byte[]> streams, int w, int h)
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
            // ---- 实验 1:只喂第 0 块(IDR),然后纯等时间 ----
            Feed(transform, streams[0]);
            var clock = Stopwatch.StartNew();
            var got = 0;
            while (clock.ElapsedMilliseconds < 3000)
            {
                if (!MediaFoundationH264.TryTakeOutput(transform, w, h, out _, out _))
                {
                    Thread.Sleep(5);
                    continue;
                }

                got++;
                Console.WriteLine($"  只喂 1 块(IDR):第 {clock.ElapsedMilliseconds}ms 出画面");
                break;
            }

            if (got == 0)
                Console.WriteLine("  只喂 1 块(IDR):3 秒内没出画面 —— 说明不是时间延迟");

            // ---- 实验 2:持续喂,记录每块的出帧时刻 ----
            var transform2 = MediaFoundationH264.TryCreateSession(hardware, out _);
            if (transform2 is null)
                return;

            try
            {
                var clock2 = Stopwatch.StartNew();
                var total = 0;
                var firstAt = -1;
                for (var i = 0; i < streams.Count; i++)
                {
                    Feed(transform2, streams[i]);
                    for (var k = 0; k < 16; k++)
                    {
                        if (!MediaFoundationH264.TryTakeOutput(transform2, w, h, out _, out _))
                            break;
                        total++;
                        if (firstAt < 0)
                            firstAt = i;
                    }
                }

                Console.WriteLine($"  持续喂:第一帧在第 {firstAt} 块,共 {total} 帧,耗时 {clock2.ElapsedMilliseconds}ms");
                Console.WriteLine($"  → 平均每块 {clock2.Elapsed.TotalMilliseconds / streams.Count:F1}ms");

                // 收尾:等 3 秒看后台还能不能再吐出更多
                var clock3 = Stopwatch.StartNew();
                while (clock3.ElapsedMilliseconds < 3000)
                {
                    if (!MediaFoundationH264.TryTakeOutput(transform2, w, h, out _, out _))
                    {
                        Thread.Sleep(5);
                        continue;
                    }

                    total++;
                }

                Console.WriteLine($"  再等 3 秒:累计 {total} 帧 / {streams.Count} 块");
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.ReleaseComObject(transform2);
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(transform);
        }
    }

    private static void Feed(Windows.Win32.Media.MediaFoundation.IMFTransform transform, byte[] annexB)
    {
        var i = 0;
        foreach (var au in MediaFoundationH264.SplitAccessUnitsByAud(annexB))
            MediaFoundationH264.Feed(transform, au, i++ * 100000L / 30, 10000000L / 30, out _);
    }
}
