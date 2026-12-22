using System.Runtime.CompilerServices;
using SkiaSharp;
using TalosDesk.Platform;
using TalosDesk.PlatformSupport;
using TalosDesk.Vnc;

namespace TalosDesk.Tests;

/// <summary>
/// 测试程序集加载时显式注册平台实现(按目标平台:Windows 走 DPAPI / Media Foundation,
/// Linux 走 AES-GCM / FFmpeg),保证测试直调 Core(SecretProtector、VncTightDecoder JPEG、
/// RdpAvc*)时不依赖主工程模块初始化器的加载顺序。
/// </summary>
internal static class PlatformTestBootstrap
{
    [ModuleInitializer]
    internal static void Register()
    {
        PlatformBootstrap.Register();

        // Avalonia 版的 JPEG 解码走 Bitmap / WriteableBitmap,需要先初始化渲染平台;
        // 单元测试进程没必要为 JPEG 起 headless 渲染,所以这里换成 SkiaSharp 解码器。
        PlatformServices.Jpeg = new SkiaJpegDecoder();
    }
}

/// <summary>测试用的 JPEG 解码器:SkiaSharp 内置编解码,不依赖 Avalonia 渲染平台。</summary>
internal sealed class SkiaJpegDecoder : IJpegDecoder
{
    public byte[] DecodeToBgra(byte[] jpeg, int width, int height)
    {
        using var data = SKData.CreateCopy(jpeg);
        using var codec = SKCodec.Create(data);
        if (codec is null)
            throw new VncException("Tight JPEG 数据解不开: 不是有效的 JPEG 码流");

        var info = codec.Info;
        if (info.Width != width || info.Height != height)
            throw new VncException($"Tight JPEG 尺寸与矩形不符: {info.Width}x{info.Height} != {width}x{height}");

        var bgra = new byte[width * height * 4];
        var target = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var result = DecodeInto(codec, target, bgra);
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            throw new VncException($"Tight JPEG 数据解不开: {result}");

        // 解码器对不透明画幅可能不写 alpha 字节,这里统一补成不透明。
        for (var i = 3; i < bgra.Length; i += 4)
            bgra[i] = 0xFF;
        return bgra;
    }

    private static SKCodecResult DecodeInto(SKCodec codec, SKImageInfo target, byte[] bgra)
    {
        unsafe
        {
            fixed (byte* pixels = bgra)
                return codec.GetPixels(target, (IntPtr)pixels);
        }
    }
}
