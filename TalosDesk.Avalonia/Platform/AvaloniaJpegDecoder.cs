using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using TalosDesk.Platform;
using TalosDesk.Vnc;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// VNC Tight JPEG 矩形的解码:Avalonia 的 Bitmap(Skia)解码后按 Bgra8888 拷出像素。
///
/// 【为什么经 WriteableBitmap 中转】
/// Bitmap 自身不暴露像素缓冲,只有 CopyPixels(ILockedFramebuffer) 能拷出数据;
/// 给它一块 Bgra8888 的锁定缓冲,格式转换(无论源是 RGB24/YUV 还是带 alpha)
/// 都由 Avalonia 完成,和 WPF 版「统一转 Bgra32 再按目标步长拷」是同一思路。
/// </summary>
internal sealed class AvaloniaJpegDecoder : IJpegDecoder
{
    public byte[] DecodeToBgra(byte[] jpeg, int width, int height)
    {
        Bitmap decoded;
        try
        {
            using var stream = new MemoryStream(jpeg);
            decoded = new Bitmap(stream);
        }
        catch (Exception ex)
        {
            throw new VncException($"Tight JPEG 数据解不开: {ex.Message}");
        }

        using (decoded)
        {
            var size = decoded.PixelSize;
            if (size.Width != width || size.Height != height)
                throw new VncException($"Tight JPEG 尺寸与矩形不符: {size.Width}x{size.Height} != {width}x{height}");

            using var surface = new WriteableBitmap(
                new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using (var locked = surface.Lock())
                decoded.CopyPixels(locked);

            var bgra = new byte[width * height * 4];
            using (var locked = surface.Lock())
            {
                var rowBytes = width * 4;
                if (locked.RowBytes == rowBytes)
                {
                    Marshal.Copy(locked.Address, bgra, 0, bgra.Length);
                }
                else
                {
                    for (var y = 0; y < height; y++)
                        Marshal.Copy(locked.Address + y * locked.RowBytes, bgra, y * rowBytes, rowBytes);
                }
            }

            return bgra;
        }
    }
}
