using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TalosDesk.Platform;
using TalosDesk.PlatformSupport;
using TalosDesk.Vnc;

namespace TalosDesk.Tests;

/// <summary>
/// 测试程序集加载时显式注册 Windows 平台实现(DPAPI / Media Foundation / JPEG),
/// 保证测试直调 Core(SecretProtector、VncTightDecoder JPEG、RdpAvc*)时不依赖主工程
/// 模块初始化器的加载顺序。
/// </summary>
internal static class PlatformTestBootstrap
{
    [ModuleInitializer]
    internal static void Register()
    {
        PlatformBootstrap.Register();

        // Avalonia 版的 JPEG 解码走 Bitmap / WriteableBitmap,需要先初始化渲染平台;
        // 单元测试进程没有渲染平台,所以这里换成 WPF 的 BitmapDecoder(只依赖成像库)。
        PlatformServices.Jpeg = new WpfBitmapJpegDecoder();
    }
}

/// <summary>测试用的 JPEG 解码器:WPF 内置 BitmapDecoder,不依赖 Avalonia 渲染平台。</summary>
internal sealed class WpfBitmapJpegDecoder : IJpegDecoder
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
