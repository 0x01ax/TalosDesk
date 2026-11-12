using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 决定性实验:解码器的输出延迟到底是**时间**的还是**块数**的。
///
/// 【背景】
/// 现象:43 块里前 22 块不出画面,第 22 块起才一帧一帧出;
/// 「只喂 1 块 IDR,等 3 秒」也不出画面。
/// 后者说明「等更久」没用 —— 那就一定是「喂得不够多」。
///
/// 【三个实验】
///   甲:喂前 22 块 → 停 3 秒 → 再取。  出画面 = 时间延迟;不出 = 块数延迟。
///   乙:喂前 22 块 → DRAIN → 取。      出多少 = 解码器攒了多少。
///   丙:喂前 22 块 → 停 3 秒 → DRAIN → 取。
/// 丙和乙的差 = 「DRAIN 之前后台线程已经解完但没吐出来的部分」。
///
/// 用法:
///   rdpcheck --avcdrain &lt;目录&gt;
/// </summary>
internal static class AvcDrain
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

        const int FeedCount = 22;

        // ---- 甲:喂 22 块,停 3 秒,再取 ----
        Console.WriteLine($"=== 甲:喂 {FeedCount} 块 → 停 3 秒 → 取 ===");
        var t = MediaFoundationH264.TryCreateSession(out var n1);
        if (t is null)
        {
            Console.WriteLine($"开不了会话:{n1}");
            return 1;
        }

        try
        {
            for (var i = 0; i < FeedCount; i++)
                Feed(t, streams[i], i);
            Console.WriteLine($"  喂完 {FeedCount} 块,立刻取:{Take(t, w, h)} 帧");

            Thread.Sleep(3000);
            Console.WriteLine($"  等 3 秒后再取:{Take(t, w, h)} 帧");

            Drain(t);
            Console.WriteLine($"  DRAIN 后取:{Take(t, w, h)} 帧");
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(t);
        }

        // ---- 乙:喂 22 块,直接 DRAIN ----
        Console.WriteLine();
        Console.WriteLine($"=== 乙:喂 {FeedCount} 块 → 直接 DRAIN ===");
        var t2 = MediaFoundationH264.TryCreateSession(out var n2);
        if (t2 is null)
        {
            Console.WriteLine($"开不了会话:{n2}");
            return 1;
        }

        try
        {
            for (var i = 0; i < FeedCount; i++)
                Feed(t2, streams[i], i);
            Drain(t2);
            Console.WriteLine($"  DRAIN 后取:{Take(t2, w, h)} 帧");
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(t2);
        }

        // ---- 丁:只喂块 000(IDR),然后 DRAIN ----
        Console.WriteLine();
        Console.WriteLine("=== 丁:只喂块 000(IDR) → 等 2 秒 → DRAIN ===");
        var t3 = MediaFoundationH264.TryCreateSession(out var n3);
        if (t3 is null)
        {
            Console.WriteLine($"开不了会话:{n3}");
            return 1;
        }

        try
        {
            Feed(t3, streams[0], 0);
            Thread.Sleep(2000);
            Console.WriteLine($"  等 2 秒后取:{Take(t3, w, h)} 帧");
            Drain(t3);
            Console.WriteLine($"  DRAIN 后取:{Take(t3, w, h)} 帧");
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(t3);
        }

        return 0;
    }

    private static void Feed(Windows.Win32.Media.MediaFoundation.IMFTransform transform, byte[] annexB, int index)
    {
        var i = 0;
        foreach (var au in MediaFoundationH264.SplitAccessUnitsByAud(annexB))
            MediaFoundationH264.Feed(transform, au, (index * 100000L / 30) + i++ * 1000L, 10000000L / 30, out _);
    }

    private static void Drain(Windows.Win32.Media.MediaFoundation.IMFTransform transform)
    {
        try
        {
            transform.ProcessMessage(
                Windows.Win32.Media.MediaFoundation.MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            transform.ProcessMessage(
                Windows.Win32.Media.MediaFoundation.MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_DRAIN, 0);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  DRAIN 失败:{ex.Message}");
        }
    }

    private static int Take(Windows.Win32.Media.MediaFoundation.IMFTransform transform, int w, int h)
    {
        var count = 0;
        for (var k = 0; k < 256; k++)
        {
            if (!MediaFoundationH264.TryTakeOutput(transform, w, h, out _, out _))
                break;
            count++;
        }

        return count;
    }
}
