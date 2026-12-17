using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// AVC 解码帧按 regionRects 逐块贴的语义(AVC420 / AVC444 共用一套规则)。
///
/// 【为什么要钉住】
/// 规范 2.2.2.1 / 2.2.4.4:codecId 是 AVC420/AVC444/AVC444V2 时,destRect 只是
/// 边界框,真正有效的内容由 regionRects 掩码裁出。之前 AVC444 路径把整个
/// destRect 整块贴上去,包围盒里「本次没变」的像素来自解码参考帧的陈旧内容 ——
/// 盖到桌面上后,半透明的输入框/菜单把它透出来,就是整段旧文字的「重影」。
/// 这里直接断言:区域外保留桌面原像素,只有区域内的像素被更新;
/// 并且源坐标是 surface 绝对坐标,不能按 destRect 原点平移。
/// </summary>
public class RdpGfxAvcRegionBlitTests
{
    /// <summary>桌面(解码帧)尺寸。</summary>
    private const int SurfW = 200;
    private const int SurfH = 160;

    /// <summary>destRect 包围盒起点与尺寸(故意不在原点)。</summary>
    private const int Left = 100;
    private const int Top = 50;
    private const int W = 32;
    private const int H = 32;

    /// <summary>造一帧整幅 surface 大小的解码结果:未刷新像素填陈旧值 0xAA,区域内填新内容。</summary>
    private static byte[] BuildFrame(GfxRect region)
    {
        var frame = new byte[SurfW * SurfH * 4];
        Array.Fill(frame, (byte)0xAA);

        for (var y = region.Y; y < region.Y + region.Height; y++)
            for (var x = region.X; x < region.X + region.Width; x++)
            {
                var o = (y * SurfW + x) * 4;
                frame[o] = 0x11;
                frame[o + 1] = 0x22;
                frame[o + 2] = 0x33;
                frame[o + 3] = 0xFF;
            }

        return frame;
    }

    private static void FillFrame(byte[] frame, GfxRect region, byte value)
    {
        for (var y = region.Y; y < region.Y + region.Height; y++)
            for (var x = region.X; x < region.X + region.Width; x++)
                frame[(y * SurfW + x) * 4] = value;
    }

    private static RdpGfxSurface BlankSurface()
    {
        var surface = new RdpGfxSurface(0, SurfW, SurfH);
        // 桌面上原本正确的内容:全 0x55。
        Array.Fill(surface.Pixels, (byte)0x55);
        return surface;
    }

    [Fact]
    public void AVC444_按区域贴不覆盖区域外像素()
    {
        var region = new GfxRect(Left + 8, Top + 10, 8, 6);
        var frame = BuildFrame(region);

        // 陷阱:destRect 相对坐标(region - destRect 原点)处放一个不同的值,
        // 若实现按「帧原点 = destRect 原点」去减,就会把这里的 0x99 贴上去。
        FillFrame(frame, new GfxRect(region.X - Left, region.Y - Top, 1, 1), 0x99);

        var surface = BlankSurface();

        RdpGfxRenderer.BlitDecodedRegions(
            surface, frame, SurfW, SurfW, SurfH, W, H, Left, Top, [region]);

        // 区域内:贴成新内容(来自 frame 的同一个绝对坐标)。
        var inside = (region.Y * SurfW + region.X) * 4;
        Assert.Equal(0x11, surface.Pixels[inside]);
        Assert.Equal(0x22, surface.Pixels[inside + 1]);
        Assert.Equal(0x33, surface.Pixels[inside + 2]);
        // 陷阱位置不能被贴上去。
        Assert.Equal(0x55, surface.Pixels[((region.Y - Top) * SurfW + (region.X - Left)) * 4]);

        // 包围盒内、区域外:保持桌面原样,不能被帧里的陈旧 0xAA 盖掉。
        Assert.Equal(0x55, surface.Pixels[(Top * SurfW + Left) * 4]);
        Assert.Equal(0x55, surface.Pixels[((Top + H - 1) * SurfW + Left + W - 1) * 4]);
        Assert.Equal(0x55, surface.Pixels[((region.Y + region.Height) * SurfW + region.X) * 4]);

        // 区域边界外一个像素也不能动。
        Assert.Equal(0x55, surface.Pixels[((region.Y - 1) * SurfW + region.X) * 4]);
        Assert.Equal(0x55, surface.Pixels[(region.Y * SurfW + region.X - 1) * 4]);
    }

    [Fact]
    public void AVC444_没有区域掩码时退回整块贴()
    {
        var frame = new byte[W * H * 4];
        Array.Fill(frame, (byte)0x77);

        var surface = BlankSurface();

        RdpGfxRenderer.BlitDecodedRegions(
            surface, frame, W, W, H, W, H, Left, Top, []);

        // 没有 regionRects:只能把 destRect 当包围盒整块贴。
        Assert.Equal(0x77, surface.Pixels[(Top * SurfW + Left) * 4]);
        Assert.Equal(0x77, surface.Pixels[((Top + H - 1) * SurfW + Left + W - 1) * 4]);
        // 包围盒之外仍然不动。
        Assert.Equal(0x55, surface.Pixels[(Top * SurfW + Left - 1) * 4]);
    }

    [Fact]
    public void 区域超出画幅时裁着贴不整块丢()
    {
        // 协议给来的矩形可能贴到画幅边缘(多出对齐边)。
        var region = new GfxRect(SurfW - 4, SurfH - 2, 8, 6);
        var frame = BuildFrame(new GfxRect(SurfW - 4, SurfH - 2, 4, 2));

        // surface 比解码画幅大一圈,才能看出越出画幅的部分没写。
        const int viewW = SurfW + 20;
        const int viewH = SurfH + 20;
        var surface = new RdpGfxSurface(0, viewW, viewH);
        Array.Fill(surface.Pixels, (byte)0x55);

        RdpGfxRenderer.BlitDecodedRegions(
            surface, frame, SurfW, SurfW, SurfH, W, H, Left, Top, [region]);

        // 落在画幅内的那条边(4×2)要贴上。
        var inside = ((SurfH - 2) * viewW + SurfW - 4) * 4;
        Assert.Equal(0x11, surface.Pixels[inside]);
        Assert.Equal(0x11, surface.Pixels[((SurfH - 1) * viewW + SurfW - 1) * 4]);
        // 越出画幅的 8×6 剩余部分不能写。
        Assert.Equal(0x55, surface.Pixels[((SurfH - 2) * viewW + SurfW) * 4]);
        Assert.Equal(0x55, surface.Pixels[(SurfH * viewW + SurfW - 4) * 4]);
    }
}
