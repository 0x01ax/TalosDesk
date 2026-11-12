using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 测 AVC444v2 每一块的**本端处理耗时** —— 回答「2.6 fps 是服务端慢还是我们慢」。
///
/// 【为什么必须单独测】
/// 线上跑只能看到「20 秒 52 帧」,分不清是服务端发得慢、
/// 还是我们处理得慢导致服务端被反压。两者的修法完全不同:
///   · 服务端慢 → 降分辨率 / 换编码档位
///   · 我们慢   → 优化转换和分配
///
/// 这里把三个环节分开计时:
///   1) MF 解码(H.264 → NV12)
///   2) NV12 → YUV444 展开(主视图)
///   3) YUV444 → BGRA
/// 外加整条 <see cref="RdpAvc444Session.TryDecode"/> 的总耗时。
///
/// 用法:
///   rdpcheck --avcbench &lt;目录&gt;
/// </summary>
internal static class AvcBench
{
    internal static int Run(string dir)
    {
        BuildInfo.Warn();

        var files = Directory.GetFiles(dir, "*.bin").OrderBy(f => f).ToArray();
        Console.WriteLine($"共 {files.Length} 块");

        // ---- 1) 只测 MF 解码 ----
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
        Console.WriteLine($"画幅 {w}x{h}(SPS 对齐后)");

        var clock = Stopwatch.StartNew();
        var transform = MediaFoundationH264.TryCreateSession(out var note);
        if (transform is null)
        {
            Console.WriteLine($"开不了会话:{note}");
            return 1;
        }

        var decoded = 0;
        try
        {
            for (var i = 0; i < streams.Count; i++)
            {
                foreach (var au in MediaFoundationH264.SplitAccessUnitsByAud(streams[i]))
                    MediaFoundationH264.Feed(transform, au, i * 100000L / 30, 10000000L / 30, out _);

                for (var k = 0; k < 16; k++)
                {
                    if (!MediaFoundationH264.TryTakeOutput(transform, w, h, out _, out _))
                        break;
                    decoded++;
                }
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(transform);
        }
        clock.Stop();
        Console.WriteLine($"① MF 解码:{streams.Count} 块喂完 + 边喂边取,出 {decoded} 帧,耗时 {clock.ElapsedMilliseconds}ms " +
            $"({clock.Elapsed.TotalMilliseconds / Math.Max(1, streams.Count):F1}ms/块)");

        // ---- 2) NV12 → YUV444 展开 ----
        clock.Restart();
        var nv12 = new byte[w * h * 3 / 2];
        var y = new byte[w * h];
        var u = new byte[w * h];
        var v = new byte[w * h];
        for (var i = 0; i < 20; i++)
            RdpAvc444Decoder.LumaToYuv444(nv12, y, u, v, w, h);
        clock.Stop();
        Console.WriteLine($"② NV12→YUV444:{clock.Elapsed.TotalMilliseconds / 20:F1}ms/次(20 次平均)");

        // ---- 3) YUV444 → BGRA ----
        clock.Restart();
        for (var i = 0; i < 20; i++)
            RdpAvc444Decoder.Yuv444ToBgra(y, u, v, w, h);
        clock.Stop();
        Console.WriteLine($"③ YUV444→BGRA:{clock.Elapsed.TotalMilliseconds / 20:F1}ms/次(20 次平均)");

        // ---- 4) 整条链 ----
        var session = RdpAvc444Session.TryOpen(v2Mode: true, out var openNote);
        if (session is null)
        {
            Console.WriteLine($"开不了 AVC444 会话:{openNote}");
            return 1;
        }

        try
        {
            clock.Restart();
            var ok = 0;
            var fail = 0;
            for (var i = 0; i < files.Length; i++)
            {
                var data = File.ReadAllBytes(files[i]);
                if (session.TryDecode(data, 2560, 1440, out _, out _))
                    ok++;
                else
                    fail++;
            }
            clock.Stop();
            Console.WriteLine($"④ 整条 TryDecode:成功 {ok} 失败 {fail},耗时 {clock.ElapsedMilliseconds}ms " +
                $"({clock.Elapsed.TotalMilliseconds / Math.Max(1, files.Length):F1}ms/块)");
            Console.WriteLine($"   → 理论上限 {1000.0 / Math.Max(0.001, clock.Elapsed.TotalMilliseconds / Math.Max(1, files.Length)):F1} fps");
        }
        finally
        {
            session.Dispose();
        }

        return 0;
    }
}
