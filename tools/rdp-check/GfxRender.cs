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

        foreach (var file in files)
        {
            var plain = File.ReadAllBytes(file);
            var name = Path.GetFileNameWithoutExtension(file);

            if (!renderer.Process(plain, out var dirty, out var ack))
                continue;

            rendered++;
            var png = $"gfx-{name}.png";
            RdpProbe.PngWriter.SaveBgra(Path.Combine(outputDirectory, png), width, height, canvas);
            Console.WriteLine(
                $"  {name}: 帧 {ack} 脏区 {dirty} 覆盖 {Coverage(canvas, width, height)}% " +
                $"统计 {renderer.Stats} → {png}");
        }

        if (rendered > 0)
            RdpProbe.PngWriter.SaveBgra(Path.Combine(outputDirectory, "gfx-final.png"), width, height, canvas);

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
}
