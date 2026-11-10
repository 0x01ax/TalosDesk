using TalosDesk.Remote;

namespace RdpCheck;

/// <summary>
/// 探针共用的画面缓冲:把服务端推来的脏矩形贴成整屏,顺手能存 PNG、能和上一刻比。
/// 从 InputLoop / ResizeRepro 里那份抄出来的,那两个文件还留着自己的,不改它们。
/// </summary>
internal sealed class ProbeCanvas
{
    private byte[] _pixels = [];
    public int Width { get; private set; }
    public int Height { get; private set; }
    public byte[] Pixels => _pixels;

    public void Apply(RemoteFrame frame)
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

    /// <summary>把当前画面写成 PNG。写失败不算事,探针的结论以通道日志为准。</summary>
    public void Save(string path)
    {
        if (Width == 0)
        {
            Console.WriteLine($"  (还没有画面,跳过 {path})");
            return;
        }

        try
        {
            RdpProbe.PngWriter.SaveBgra(path, Width, Height, _pixels);
            Console.WriteLine($"  画面已存:{path}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  写 PNG 失败:{ex.Message}");
        }
    }
}
