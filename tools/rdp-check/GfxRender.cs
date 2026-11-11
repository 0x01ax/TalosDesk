using System;
using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 把 gfxdump 里落盘的 GFX 明文报文按顺序喂给 <see cref="RdpGfxRenderer"/> ——
/// 也就是产品上屏走的那条路径 —— 每成一帧存一张 PNG。
///
/// 这是 GFX 整链路的终检:图看着像桌面,链路就是对的;不像,就说明某一层的口径还差一点。
/// 只解 CA_PROGRESSIVE 的 FIRST 遍;UPGRADE 遍(Simplified-RL)还没实现,
/// 被精化过的 tile 会停在首遍清晰度,细节偏糊但位置正确。
/// </summary>
internal static class GfxRender
{

    public static int Run(string directory, string? outputDirectory)
    {
        if (!Directory.Exists(directory))
        {
            Console.Error.WriteLine($"目录不存在: {directory}");
            return 2;
        }

        outputDirectory ??= Path.Combine(directory, "render");
        Directory.CreateDirectory(outputDirectory);

        var files = Directory.GetFiles(directory, "msg-*.bin");
        Array.Sort(files, StringComparer.Ordinal);

        // 画布尺寸要等第一条 CREATE_SURFACE 才知道,先扫一遍再建渲染器。
        var (width, height) = FindSurface(files);
        if (width <= 0 || height <= 0)
        {
            Console.Error.WriteLine("抓包里没有 CREATE_SURFACE,读不出目标尺寸");
            return 1;
        }

        Console.WriteLine($"目标 {width}x{height},{files.Length} 条报文");

        var canvas = new byte[width * height * 4];
        var renderer = new RdpGfxRenderer(canvas, width, height);
        var rendered = 0;
        var timings = new System.Collections.Generic.List<double>();

        foreach (var file in files)
        {
            var plain = File.ReadAllBytes(file);
            var name = Path.GetFileNameWithoutExtension(file);

            // 只计解码本身，不含 PNG 落盘 —— 这才是上屏线程真实吃的时间。
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var ok = renderer.Process(plain, out var dirty, out var ack);
            var elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0
                / System.Diagnostics.Stopwatch.Frequency;

            if (!ok)
                continue;

            rendered++;
            timings.Add(elapsed);
            var png = $"gfx-{name}.png";
            RdpProbe.PngWriter.SaveBgra(Path.Combine(outputDirectory, png), width, height, canvas);

            // 逐帧清晰度 —— 抖动表现为「清晰度低谷」:画面周期性糊下去再清晰回来。
            // 每一帧都记下来,事后能直接看到低谷被填平了没有。
            Console.WriteLine($"SHARP {name} {Sharpness(canvas, width, height):F3}");

            // 没成帧的报文(只有 SOLID_FILL、没有 END_FRAME)不该回 ack ——
            // 这里照实标出来,别把「帧号」当成「该回 ack」显示。
            var ackText = renderer.ShouldAcknowledge ? $"帧 {ack}" : "不成帧(不回 ack)";
            Console.WriteLine(
                $"  {name}: {ackText} 脏区 {dirty} 覆盖 {Coverage(canvas, width, height)}% " +
                $"耗时 {elapsed:F1}ms 统计 {renderer.Stats} → {png}");
        }

        if (rendered > 0)
            RdpProbe.PngWriter.SaveBgra(Path.Combine(outputDirectory, "gfx-final.png"), width, height, canvas);

        // 【画质指标】相邻像素的平均梯度 —— 模糊的画梯度小,清晰的画梯度大。
        // 用它做 A/B:开/关「打回模糊跳过」各跑一遍,看这个数差多少。
        Console.WriteLine($"最终画质梯度: {Sharpness(canvas, width, height):F3}");

        if (timings.Count > 0)
        {
            timings.Sort();
            var sum = 0.0;
            foreach (var t in timings)
                sum += t;

            Console.WriteLine(
                $"解码耗时: 共 {timings.Count} 帧 合计 {sum:F0}ms 平均 {sum / timings.Count:F1}ms " +
                $"中位 {timings[timings.Count / 2]:F1}ms P90 {timings[(int)(timings.Count * 0.9)]:F1}ms " +
                $"最大 {timings[^1]:F1}ms");
        }

        Console.WriteLine($"渲染出 {rendered} 帧,PNG 在 {Path.GetFullPath(outputDirectory)}");
        return rendered > 0 ? 0 : 1;
    }

    private static (int Width, int Height) FindSurface(string[] files)
    {
        foreach (var file in files)
        {
            var plain = File.ReadAllBytes(file);
            var offset = 0;
            while (offset + RdpGfxWire.HeaderSize <= plain.Length)
            {
                var cmd = (ushort)(plain[offset] | (plain[offset + 1] << 8));
                var length = (int)BitConverter.ToUInt32(plain, offset + 4);
                if (length < RdpGfxWire.HeaderSize || offset + length > plain.Length)
                    break;

                if (cmd == RdpGfxWire.CmdCreateSurface && length >= 15)
                    return (
                        plain[offset + 10] | (plain[offset + 11] << 8),
                        plain[offset + 12] | (plain[offset + 13] << 8));

                offset += length;
            }
        }

        return (0, 0);
    }

    /// <summary>被 tile 覆盖过的像素占比(alpha=255 且不是初始黑)。用来看首帧有没有铺满。</summary>
    private static int Coverage(byte[] canvas, int width, int height)
    {
        var covered = 0;
        for (var i = 0; i < canvas.Length; i += 4)
        {
            if (canvas[i] != 0 || canvas[i + 1] != 0 || canvas[i + 2] != 0)
                covered++;
        }

        return covered * 100 / (width * height);
    }

    /// <summary>
    /// 画面的「清晰度」指标:相邻像素亮度差的平均���(亮度用 0.299R+0.587G+0.114B)。
    ///
    /// 【为什么用它做画质判据】渐进编码打回模糊时,画面是被低通滤波过的 ——
    /// 模糊的画相邻像素更接近,梯度更小。这个数越大越清晰。
    /// 拿它对比「开/关跳过打回模糊」两种行为,就能看出跳过之后画面是不是真的更清楚。
    ///
    /// 只取水平方向相邻像素(垂直方向同理,取一个方向就够判趋势)。
    /// </summary>
    private static double Sharpness(byte[] canvas, int width, int height)
    {
        double sum = 0;
        var count = 0;
        for (var y = 0; y < height; y += 2)
        {
            var row = y * width;
            for (var x = 1; x < width; x++)
            {
                var i = (row + x) * 4;
                var j = (row + x - 1) * 4;
                var l1 = 0.299 * canvas[i] + 0.587 * canvas[i + 1] + 0.114 * canvas[i + 2];
                var l2 = 0.299 * canvas[j] + 0.587 * canvas[j + 1] + 0.114 * canvas[j + 2];
                sum += Math.Abs(l1 - l2);
                count++;
            }
        }

        return count == 0 ? 0 : sum / count;
    }
}
