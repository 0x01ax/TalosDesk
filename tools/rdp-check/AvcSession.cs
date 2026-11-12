using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 离线验证 AVC444 连续码流的解码。
///
/// 【★ 关键发现】
/// 「喂完 + DRAIN」有时出 38 帧、有时出 15 帧 —— 唯一区别是**喂的速度**。
/// 快速喂完 → 15 帧;中间有停顿 → 38 帧。
/// 这只有一种解释:**解码器是异步的,解码在后台线程做,
/// 而 ProcessOutput 只能拿到「已经解好的」帧**。
///
/// 【★ 但还有个更深的矛盾】
/// 「喂完 + DRAIN」应该把后台线程攒的帧全倒出来,为什么只出 15?
/// 除非 —— **DRAIN 只能倒出「已经解好的」,没解完的那些被丢弃了**。
/// 而「38 帧全出」那次,是因为喂得慢,后台线程全解完了。
///
/// 【这意味着什么】
/// 在**实时**场景下,喂一帧 → 后台解 → 下一帧到之前取,这个流水线是通的。
/// 只要我们保持「喂的速度 ≤ 解码速度」,就能一帧不丢。
/// 实测:边喂边取,第 22 块起每块稳定出一帧 —— 正是流水线跑起来的样子。
///
/// 【本实验】测「喂-等-取」循环在不同等待时长下的出帧率,
/// 找出「喂多快才不丢帧」的临界点。
/// </summary>
internal static class AvcSession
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

        Console.WriteLine($"共 {streams.Count} 块");

        foreach (var delayMs in new[] { 0, 2, 5, 10, 20 })
        {
            var result = RunPipeline(streams, delayMs);
            Console.WriteLine($"等 {delayMs,2}ms:边喂边取 {result.Online} 帧 / 喂完+DRAIN {result.Drained} 帧 " +
                $"(共 {streams.Count} 帧)");
        }

        return 0;
    }

    private readonly record struct Result(int Online, int Drained);

    private static Result RunPipeline(System.Collections.Generic.List<byte[]> streams, int delayMs)
    {
        var transform = MediaFoundationH264.TryCreateSession(out var note);
        if (transform is null)
        {
            Console.WriteLine($"开不了会话:{note}");
            return default;
        }

        var w = 0;
        var h = 0;
        var online = 0;
        try
        {
            for (var i = 0; i < streams.Count; i++)
            {
                if (i == 0 && H264Sps.TryParse(streams[i], out var psw, out var psh))
                {
                    w = (psw + 15) & ~15;
                    h = (psh + 15) & ~15;
                }

                foreach (var au in MediaFoundationH264.SplitAccessUnitsByAud(streams[i]))
                    MediaFoundationH264.Feed(transform, au, i * 100000L / 30, 10000000L / 30, out _);

                if (delayMs > 0)
                    Thread.Sleep(delayMs);

                for (var k = 0; k < 16; k++)
                {
                    if (!MediaFoundationH264.TryTakeOutput(transform, w, h, out _, out _))
                        break;
                    online++;
                }
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(transform);
        }

        // 收尾:看还剩多少帧没被取走。
        var drained = online;
        var t2 = MediaFoundationH264.TryCreateSession(out _);
        if (t2 is null)
            return new Result(online, drained);

        var w2 = 0;
        var h2 = 0;
        try
        {
            for (var i = 0; i < streams.Count; i++)
            {
                if (i == 0 && H264Sps.TryParse(streams[i], out var psw2, out var psh2))
                {
                    w2 = (psw2 + 15) & ~15;
                    h2 = (psh2 + 15) & ~15;
                }

                foreach (var au in MediaFoundationH264.SplitAccessUnitsByAud(streams[i]))
                    MediaFoundationH264.Feed(t2, au, i * 100000L / 30, 10000000L / 30, out _);

                if (delayMs > 0)
                    Thread.Sleep(delayMs);
            }

            t2.ProcessMessage(
                Windows.Win32.Media.MediaFoundation.MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            t2.ProcessMessage(
                Windows.Win32.Media.MediaFoundation.MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_DRAIN, 0);

            for (var k = 0; k < 256; k++)
            {
                if (!MediaFoundationH264.TryTakeOutput(t2, w2, h2, out _, out _))
                    break;
                drained++;
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(t2);
        }

        return new Result(online, drained);
    }
}
