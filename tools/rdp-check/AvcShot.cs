using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 实机连一次,把**最终画面**落成 PNG —— 这是验收「画面对不对」的唯一硬证据。
///
/// 【为什么需要】
/// 解码统计全是绿的(H264=85 失败 0),但统计证明不了「画面是干净的」。
/// 噪点这种 bug 的特征就是:数据全对、统计全绿、屏幕全是噪点。
/// 所以必须有能直接看的图。
///
/// 顺便算两个「噪点指纹」:
///   · 相邻像素平均差 —— 噪点会到 20 以上,正常桌面 < 2
///   · 最大同色块占比 —— 噪点图没有大色块,正常桌面能到 50% 以上
///
/// 用法: rdpcheck --avcshot &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;pass&gt; [秒] [输出目录] [宽] [高]
/// </summary>
internal static class AvcShot
{
    internal static int Run(
        string host, int port, string user, string password,
        int seconds, string outDir, int width, int height)
    {
        Directory.CreateDirectory(outDir);

        if (password == "-")
        {
            if (!StoredCredential.TryGet(host, out var storedUser, out var storedPassword))
            {
                Console.Error.WriteLine($"设备清单里没有 {host} 的账号密码。");
                return 2;
            }

            if (string.IsNullOrEmpty(user) || user == "-")
                user = storedUser;
            password = storedPassword;
        }

        // 报 10.4 + AVC_THINCLIENT,和线上一致。
        Environment.SetEnvironmentVariable("TALOS_CS_EARLY_FLAGS", "0143");
        RdpGfxProbe.CapsSetsOverride = new[]
        {
            (Version: 0x00080004u, Flags: 0u),
            (Version: 0x000A0400u, Flags: 0x00000040u),
        };

        // 【开关】环境变量 TALOS_NO_H264=1 → 不报 AVC_THINCLIENT,
        // 服务端于是改发 CA_PROGRESSIVE 位图(不��� H.264)。
        // 用来做「噪声到底来自 H.264 解码,还是来自 GFX 通道本身」的对照。
        var noH264 = Environment.GetEnvironmentVariable("TALOS_NO_H264") == "1";
        if (noH264)
        {
            RdpGfxProbe.CapsSetsOverride = new[]
            {
                (Version: 0x00080004u, Flags: 0u),
                (Version: 0x000A0400u, Flags: 0x00000020u),
            };
        }

        // 【诊断】把 AVC444v2 的码块原样截下来,离线分析。
        var dumpDir = Path.Combine(outDir, "blocks");
        Directory.CreateDirectory(dumpDir);
        var blockNo = 0;

        using var client = RdpClient.Connect(
            host, port, user, password,
            line => { if (line.Contains("统计")) Console.WriteLine($"  {line}"); },
            width: width, height: height);

        client.H264BlockReceived += (codec, bytes) =>
        {
            var name = codec switch
            {
                RdpGfxWire.CodecAvc444v2 => "avc444v2",
                RdpGfxWire.CodecAvc444 => "avc444",
                RdpGfxWire.CodecAvc420 => "avc420",
                _ => $"codec{codec:X4}",
            };

            File.WriteAllBytes(Path.Combine(dumpDir, $"{name}-{blockNo:D3}.bin"), bytes);
            blockNo++;
        };

        // 抓几帧,间隔开一点(让服务端多发几块)。
        var shots = new List<(string Name, byte[] Pixels, int W, int H)>();

        client.Frame += frame =>
        {
            var w = frame.Width;
            var h = frame.Height;

            // Source 是整幅帧缓冲,行距 = SourceStride;
            // Block 是脏矩形,行距 = Width*4。两种取法都得会。
            var pixels = new byte[w * h * 4];
            if (frame.Source is not null && frame.SourceStride == w * 4)
            {
                Array.Copy(frame.Source, pixels, Math.Min(pixels.Length, frame.Source.Length));
            }
            else if (frame.Source is not null)
            {
                for (var y = 0; y < h; y++)
                {
                    var src = y * frame.SourceStride;
                    var dst = y * w * 4;
                    if (src + w * 4 > frame.Source.Length)
                        break;

                    Array.Copy(frame.Source, src, pixels, dst, w * 4);
                }
            }

            shots.Add(($"shot-{shots.Count:D2}", pixels, w, h));
        };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            Thread.Sleep(700);
        }

        if (shots.Count == 0)
        {
            Console.WriteLine("没抓到画面");
            return 1;
        }

        // 取最后一帧(画面最完整)。
        var last = shots[^1];
        var path = Path.Combine(outDir, $"{last.Name}.png");
        RdpProbe.PngWriter.SaveBgra(path, last.W, last.H, last.Pixels);
        Console.WriteLine($"已写 {path}({last.W}x{last.H})");

        // 噪点指纹。
        var neighbor = NeighborDiff(last.Pixels, last.W, last.H);
        Console.WriteLine($"相邻像素平均差: {neighbor:F2}(正常桌面 < 2,噪点 > 20)");
        Console.WriteLine($"最大同色块占比: {LargestBlockRatio(last.Pixels, last.W, last.H):P1}" +
                          "(正常桌面 > 40%,噪点图接近 0)");

        Console.WriteLine($"共抓 {shots.Count} 帧");
        Console.WriteLine($"MF 报告的输出画幅: {MediaFoundationH264.LastOutputWidth}x{MediaFoundationH264.LastOutputHeight}" +
                          $",行距 {MediaFoundationH264.LastOutputStride}");
        return 0;    }

    private static double NeighborDiff(byte[] bgra, int w, int h)
    {
        long sum = 0;
        long count = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 1; x < w; x++)
            {
                var i = (y * w + x) * 4;
                var p = i - 4;
                sum += Math.Abs(bgra[i] - bgra[p]);
                sum += Math.Abs(bgra[i + 1] - bgra[p + 1]);
                sum += Math.Abs(bgra[i + 2] - bgra[p + 2]);
                count += 3;
            }
        }

        return count == 0 ? 0 : (double)sum / count;
    }

    /// <summary>最大同色块占比(按 16×16 的格子统计,近似)。</summary>
    private static double LargestBlockRatio(byte[] bgra, int w, int h)
    {
        var counts = new Dictionary<int, int>();
        const int cell = 16;
        for (var cy = 0; cy < h; cy += cell)
        {
            for (var cx = 0; cx < w; cx += cell)
            {
                // 取格子左上角那个像素当代表。
                var o = (cy * w + cx) * 4;
                var key = (bgra[o] << 16) | (bgra[o + 1] << 8) | bgra[o + 2];
                counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
            }
        }

        if (counts.Count == 0)
            return 0;

        var total = counts.Values.Sum();
        return (double)counts.Values.Max() / total;
    }
}
