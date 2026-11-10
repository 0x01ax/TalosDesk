using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 复现「画面下半部分变噪点」。
///
/// UI 那条路和探针不一样:窗格先按当前尺寸连,布局定下来后再 resize 一次,
/// 服务端走 Deactivate/Reactivate 换分辨率。这一轮里如果新旧两种尺寸的帧
/// 撞在一起,而 UI 又按其中一种重建了位图,另一种的帧就会被写错位置 ——
/// 表现就是画面一半正常一半是噪点。
///
/// 这里模拟:按 A 尺寸连 → 等画面稳 → resize 到 B 尺寸 → 等画面稳 →
/// 每个阶段都存一张 PNG,看是哪一步开始花的。
/// </summary>
internal static class ResizeRepro
{
    public static int Run(string host, int port, string user, string password,
        int w1, int h1, int w2, int h2, string outDir)
    {
        var canvas = new FrameCanvas();
        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: w1, height: h1);

        client.Frame += canvas.Apply;

        Console.WriteLine($"阶段一:连 {w1}x{h1}");
        client.TraceBitmaps = true;
        WaitForFrame(canvas, 20);
        if (canvas.Width == 0)
        {
            Console.WriteLine("✗ 没等到首帧");
            return 1;
        }

        var shot1 = Path.Combine(outDir, "resize-1-initial.png");
        Save(canvas, shot1);
        Console.WriteLine($"阶段一画面 {canvas.Width}x{canvas.Height} → {shot1}");

        // 量一下这块画面有多少噪点:相邻像素差得离谱的算噪点。
        Console.WriteLine($"阶段一噪点率 {NoiseRatio(canvas):P1}");

        Console.WriteLine($"阶段二:resize 到 {w2}x{h2}");
        client.Resize(w2, h2);

        // 切换期间每 300ms 存一张,抓中间态 —— 乱码往往是瞬态的。
        for (var i = 1; i <= 12; i++)
        {
            Thread.Sleep(300);
            var shot = Path.Combine(outDir, $"resize-2-step{i:00}.png");
            Save(canvas, shot);
            Console.WriteLine($"  步骤{i}:画面 {canvas.Width}x{canvas.Height} 噪点率 {NoiseRatio(canvas):P1} → {Path.GetFileName(shot)}");
        }

        Thread.Sleep(3000);
        var final = Path.Combine(outDir, "resize-3-final.png");
        Save(canvas, final);
        Console.WriteLine($"最终画面 {canvas.Width}x{canvas.Height} 噪点率 {NoiseRatio(canvas):P1} → {final}");

        return 0;
    }

    private static void WaitForFrame(FrameCanvas canvas, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (canvas.Width == 0 && DateTime.UtcNow < deadline)
            Thread.Sleep(200);
    }

    private static void Save(FrameCanvas canvas, string path)
    {
        try
        {
            RdpProbe.PngWriter.SaveBgra(path, canvas.Width, canvas.Height, canvas.Pixels);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  存 {Path.GetFileName(path)} 失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 噪点率:相邻像素亮度差超过 90 的比例。
    /// 正常画面(桌面、图标、文字)相邻像素不会差这么多;噪点会。
    /// </summary>
    private static double NoiseRatio(FrameCanvas canvas)
    {
        var pixels = canvas.Pixels;
        var width = canvas.Width;
        if (width == 0)
            return 0;

        var noisy = 0;
        var total = 0;
        for (var y = 0; y < canvas.Height; y += 2)
        {
            for (var x = 1; x < width; x += 2)
            {
                var i = (y * width + x) * 4;
                var j = i - 4;
                var d = Math.Abs(pixels[i] - pixels[j]) + Math.Abs(pixels[i + 1] - pixels[j + 1]) + Math.Abs(pixels[i + 2] - pixels[j + 2]);
                total++;
                if (d > 90)
                    noisy++;
            }
        }

        return total == 0 ? 0 : (double)noisy / total;
    }

    private sealed class FrameCanvas
    {
        private byte[] _pixels = [];
        public int Width { get; private set; }
        public int Height { get; private set; }
        public byte[] Pixels => _pixels;

        public void Apply(TalosDesk.Remote.RemoteFrame frame)
        {
            if (frame.Resized || frame.ScreenWidth != Width || frame.ScreenHeight != Height)
            {
                Width = frame.ScreenWidth;
                Height = frame.ScreenHeight;
                _pixels = new byte[Width * Height * 4];
            }

            // 像素可能来自会话的整幅帧缓冲(零拷贝),也可能是脏块本身 —— 口径收在 RemoteFrame 里。
            var source = frame.PixelSource;
            if (source.Length == 0 || frame.Width == 0 || frame.Height == 0)
                return;

            var stride = frame.PixelStride;
            if (source.Length < stride * frame.Height)
                return;

            for (var row = 0; row < frame.Height; row++)
            {
                var dstY = frame.Y + row;
                if (dstY < 0 || dstY >= Height)
                    continue;

                var dst = dstY * Width * 4 + frame.X * 4;
                var src = frame.PixelOffset + row * stride;
                var copy = Math.Min(frame.Width * 4, Width * 4 - frame.X * 4);
                if (copy <= 0)
                    continue;

                Buffer.BlockCopy(source, src, _pixels, dst, copy);
            }
        }
    }
}
