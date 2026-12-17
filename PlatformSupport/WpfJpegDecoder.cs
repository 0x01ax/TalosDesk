using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TalosDesk.Platform;
using TalosDesk.Vnc;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// VNC Tight JPEG 矩形的解码:用 WPF 内置解码器(零新依赖)。
/// 解出来统一转 Bgra32 再按目标步长拷,解码器自己的行对齐不用操心。
/// </summary>
internal sealed class WpfJpegDecoder : IJpegDecoder
{
    public byte[] DecodeToBgra(byte[] jpeg, int width, int height)
    {
        BitmapFrame frame;
        try
        {
            var decoder = BitmapDecoder.Create(new MemoryStream(jpeg),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            frame = decoder.Frames[0];
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException)
        {
            throw new VncException($"Tight JPEG 数据解不开: {ex.Message}");
        }

        if (frame.PixelWidth != width || frame.PixelHeight != height)
            throw new VncException($"Tight JPEG 尺寸与矩形不符: {frame.PixelWidth}x{frame.PixelHeight} != {width}x{height}");

        BitmapSource source = frame.Format == PixelFormats.Bgra32
            ? frame
            : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var bgra = new byte[width * height * 4];
        source.CopyPixels(bgra, width * 4, 0);
        return bgra;
    }
}
