using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 判定「解码器前 22 块不出画面」到底是**输入队列深度**还是**后台线程没被唤醒**。
///
/// 【两种解释,修法完全不同】
///   甲) 输入队列深度:解码器要攒够 N 个输入样本才启动。
///       → 无解,只能接受这个延迟,或者换个解码器。
///   乙) 后台线程没被唤醒:喂完不再喂,后台线程就不动了,
///       所以「只喂 1 块等 3 秒」什么都不出。
///       → 有解:喂完继续轮询 ProcessOutput / 泵事件,让它把已解的帧吐出来。
///
/// 【判据】
///   喂 22 块 → **不再喂** → 猛轮询 ProcessOutput 5 秒:
///     · 吐帧 = 乙(后台需要被 ProcessOutput 驱动)
///     · 不吐 = 甲(纯队列深度)
///
/// 用法:
///   rdpcheck --avcpump &lt;目录&gt;
/// </summary>
internal static class AvcPump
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

        // ---- 实验:喂 22 块,然后只轮询不喂 ----
        Console.WriteLine("=== 喂 22 块,然后只轮询 ProcessOutput(不再喂) ===");
        var t = MediaFoundationH264.TryCreateSession(out var note);
        if (t is null)
        {
            Console.WriteLine($"开不了会话:{note}");
            return 1;
        }

        try
        {
            for (var i = 0; i < 22; i++)
                Feed(t, streams[i], i);

            var clock = Stopwatch.StartNew();
            var got = 0;
            var polls = 0;
            while (clock.ElapsedMilliseconds < 5000)
            {
                polls++;
                if (!MediaFoundationH264.TryTakeOutput(t, w, h, out _, out _))
                {
                    Thread.Sleep(1);
                    continue;
                }

                got++;
                Console.WriteLine($"  第 {clock.ElapsedMilliseconds}ms 轮询第 {polls} 次时出画面(共 {got})");
                if (got >= 5)
                    break;
            }

            Console.WriteLine($"  → 5 秒内轮询 {polls} 次,出 {got} 帧");
            Console.WriteLine(got > 0
                ? "  → 结论:后台线程需要被 ProcessOutput 驱动 —— 属于「可修」"
                : "  → 结论:输入队列深度导致 —— 属于「不可修,只能接受延迟」");
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(t);
        }

        // ---- 对照:喂 22 块,轮询 5 秒,然后再喂 1 块,看会不会突然爆一堆 ----
        Console.WriteLine();
        Console.WriteLine("=== 喂 22 块 → 轮询 5 秒 → 再喂 1 块 → 立刻轮询 ===");
        var t2 = MediaFoundationH264.TryCreateSession(out var note2);
        if (t2 is null)
        {
            Console.WriteLine($"开不了会话:{note2}");
            return 1;
        }

        try
        {
            for (var i = 0; i < 22; i++)
                Feed(t2, streams[i], i);

            var clock = Stopwatch.StartNew();
            var got = 0;
            while (clock.ElapsedMilliseconds < 3000)
            {
                if (!MediaFoundationH264.TryTakeOutput(t2, w, h, out _, out _))
                {
                    Thread.Sleep(1);
                    continue;
                }

                got++;
            }

            Console.WriteLine($"  3 秒轮询出 {got} 帧");

            Feed(t2, streams[22], 22);
            var clock2 = Stopwatch.StartNew();
            var got2 = 0;
            while (clock2.ElapsedMilliseconds < 2000)
            {
                if (!MediaFoundationH264.TryTakeOutput(t2, w, h, out _, out _))
                {
                    Thread.Sleep(1);
                    continue;
                }

                got2++;
                Console.WriteLine($"  再喂 1 块后,第 {clock2.ElapsedMilliseconds}ms 出 1 帧(累计 {got2})");
                if (got2 >= 5)
                    break;
            }

            Console.WriteLine($"  → 再喂 1 块后 2 秒内出 {got2} 帧");
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(t2);
        }

        return 0;
    }

    private static void Feed(Windows.Win32.Media.MediaFoundation.IMFTransform transform, byte[] annexB, int index)
    {
        var i = 0;
        foreach (var au in MediaFoundationH264.SplitAccessUnitsByAud(annexB))
            MediaFoundationH264.Feed(transform, au, (index * 100000L / 30) + i++ * 1000L, 10000000L / 30, out _);
    }
}
