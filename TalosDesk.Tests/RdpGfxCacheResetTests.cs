using System;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// RESET_GRAPHICS 与 GFX 缓存槽的生命周期。
///
/// 【背景:黑块 / 灰块的根因】
/// Linux 版没有 H264,能力协商落到 AVC_DISABLED,服务端走 ClearCodec + GFX 位图缓存路径。
/// 改分辨率时服务端发 DELETE_SURFACE + RESET_GRAPHICS + CREATE_SURFACE,RESET 之后仍用
/// CACHE_TO_SURFACE 引用改尺寸前 SURFACE_TO_CACHE 存下的槽(实测改尺寸后 350 条全是引用
/// 改尺寸前的 slot 2)。规范(MS-RDPEGFX Processing an RDPGFX_RESET_GRAPHICS_PDU)只要求
/// 客户端调整 Graphics Output Buffer 尺寸,参考实现 gdi_ResetGraphics 也保留缓存槽;
/// 渲染器曾在 RESET 里 _cache.Clear(),于是那些 CACHE_TO_SURFACE 整条缺槽被丢,
/// 屏幕上留下一片片 64 对齐的黑块 / 灰块。
/// </summary>
public class RdpGfxCacheResetTests
{
    [Fact]
    public void ResetGraphicsKeepsCacheSlots()
    {
        const int w = 64;
        const int h = 64;
        var canvas = new byte[w * h * 4];
        var renderer = new RdpGfxRenderer(canvas, w, h);

        // 第一轮:16×16 填成 0xFF203040(线上 0xAARRGGBB)存进 slot 7。
        Assert.True(renderer.Process(Concat(
            CreateSurface(0, w, h),
            MapToOutput(0, 0, 0),
            StartFrame(1),
            Fill(0, 0xFF203040, 0, 0, 16, 16),
            SurfaceToCache(0, 7, 0, 0, 16, 16),
            EndFrame(1)), out _, out _));

        Assert.Equal(1, renderer.Stats.CacheStores);

        // 服务端重启动画管线:DELETE_SURFACE + RESET_GRAPHICS(真实 340 字节 PDU) +
        // 同号 CREATE_SURFACE + MAP,然后引用 RESET 之前存下的 slot 7 贴到 (32,0)。
        Assert.True(renderer.Process(Concat(
            DeleteSurface(0),
            ResetGraphics(w, h),
            CreateSurface(0, w, h),
            MapToOutput(0, 0, 0),
            StartFrame(2),
            CacheToSurface(7, 0, (32, 0)),
            EndFrame(2)), out var dirty, out _));

        Assert.Equal(0, renderer.Stats.CacheMisses);
        Assert.Equal(1, renderer.Stats.CacheBlits);
        Assert.Equal(new GfxRect(32, 0, 16, 16), dirty);

        var at = (0 * w + 32) * 4;
        Assert.Equal(0x40, (int)canvas[at]);          // B
        Assert.Equal(0x30, (int)canvas[at + 1]);      // G
        Assert.Equal(0x20, (int)canvas[at + 2]);      // R
        Assert.Equal(0xFF, (int)canvas[at + 3]);      // A
    }

    /// <summary>
    /// 缓存槽的生命周期只归 EVICT_CACHE_ENTRY / 覆写管:RESET 之后显式 EVICT 的槽仍然要失效。
    /// </summary>
    [Fact]
    public void EvictAfterResetStillDropsSlot()
    {
        const int w = 32;
        const int h = 32;
        var canvas = new byte[w * h * 4];
        var renderer = new RdpGfxRenderer(canvas, w, h);

        renderer.Process(Concat(
            CreateSurface(0, w, h),
            MapToOutput(0, 0, 0),
            StartFrame(1),
            Fill(0, 0xFF203040, 0, 0, 8, 8),
            SurfaceToCache(0, 3, 0, 0, 8, 8),
            EndFrame(1)), out _, out _);

        renderer.Process(Concat(
            ResetGraphics(w, h),
            CreateSurface(0, w, h),
            MapToOutput(0, 0, 0),
            StartFrame(2),
            EvictCacheEntry(3),
            CacheToSurface(3, 0, (8, 8)),
            EndFrame(2)), out _, out _);

        Assert.Equal(1, renderer.Stats.CacheMisses);
        Assert.Equal(0, renderer.Stats.CacheBlits);

        var at = (8 * w + 8) * 4;
        Assert.Equal(0, canvas[at + 2]);
    }

    /// <summary>
    /// ConfirmActive 换帧缓冲(改分辨率)时只挂新画布:GFX 缓存槽必须跨尺寸变化保留,
    /// 不能像旧实现那样重建整个渲染器把缓存全丢掉。
    /// </summary>
    [Fact]
    public void AttachCanvasKeepsCacheSlots()
    {
        const int w = 64;
        const int h = 64;
        var canvas = new byte[w * h * 4];
        var renderer = new RdpGfxRenderer(canvas, w, h);

        Assert.True(renderer.Process(Concat(
            CreateSurface(0, w, h),
            MapToOutput(0, 0, 0),
            StartFrame(1),
            Fill(0, 0xFF203040, 0, 0, 16, 16),
            SurfaceToCache(0, 7, 0, 0, 16, 16),
            EndFrame(1)), out _, out _));

        // 帧缓冲换新数组(尺寸也变了),渲染器只换画布,不清缓存槽。
        const int w2 = 80;
        const int h2 = 48;
        var next = new byte[w2 * h2 * 4];
        renderer.AttachCanvas(next, w2, h2);

        Assert.True(renderer.Process(Concat(
            CreateSurface(0, w2, h2),
            MapToOutput(0, 0, 0),
            StartFrame(2),
            CacheToSurface(7, 0, (32, 0)),
            EndFrame(2)), out var dirty, out _));

        Assert.Equal(0, renderer.Stats.CacheMisses);
        Assert.Equal(1, renderer.Stats.CacheBlits);
        Assert.Equal(new GfxRect(32, 0, 16, 16), dirty);

        var at = (0 * w2 + 32) * 4;
        Assert.Equal(0x40, (int)next[at]);          // B
        Assert.Equal(0x30, (int)next[at + 1]);      // G
        Assert.Equal(0x20, (int)next[at + 2]);      // R
        Assert.Equal(0xFF, (int)next[at + 3]);      // A
    }

    /// <summary>没映射到输出的中间 surface 不该被 flush 到画布上。</summary>
    [Fact]
    public void FlushIgnoresUnmappedSurface()
    {
        const int w = 32;
        const int h = 32;
        var canvas = new byte[w * h * 4];
        var renderer = new RdpGfxRenderer(canvas, w, h);

        Assert.True(renderer.Process(Concat(
            CreateSurface(0, w, h),
            MapToOutput(0, 0, 0),
            CreateSurface(1, w, h),
            StartFrame(1),
            Fill(0, 0xFF0000FF, 0, 0, w, h), // 红(映射到输出)
            Fill(1, 0xFFFF0000, 0, 0, w, h), // 蓝(未映射的中间 surface)
            EndFrame(1)), out _, out _));

        Assert.Equal(0xFF, (int)canvas[0]);     // B
        Assert.Equal(0x00, (int)canvas[1]);     // G
        Assert.Equal(0x00, (int)canvas[2]);     // R
    }

    // ---- 报文拼装 ----

    private static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var part in parts)
            total += part.Length;

        var result = new byte[total];
        var offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }

        return result;
    }

    private static byte[] GfxCommand(ushort cmd, byte[] body) =>
        new RdpWriter()
            .UInt16(cmd)
            .UInt16(0)
            .UInt32((uint)(body.Length + 8))
            .Raw(body)
            .ToArray();

    private static byte[] CreateSurface(ushort id, int width, int height) =>
        GfxCommand(RdpGfxWire.CmdCreateSurface,
            new RdpWriter().UInt16(id).UInt16(width).UInt16(height).Byte(0x21).ToArray());

    private static byte[] DeleteSurface(ushort id) =>
        GfxCommand(RdpGfxWire.CmdDeleteSurface, new RdpWriter().UInt16(id).ToArray());

    private static byte[] MapToOutput(ushort id, int x, int y) =>
        GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
            new RdpWriter().UInt16(id).UInt16(0).UInt32((uint)x).UInt32((uint)y).ToArray());

    /// <summary>RDPGFX_RESET_GRAPHICS_PDU:width(4) height(4) monitorCount(4) + pad,总长 340。</summary>
    private static byte[] ResetGraphics(int width, int height) =>
        GfxCommand(RdpGfxWire.CmdResetGraphics,
            new RdpWriter()
                .UInt32((uint)width)
                .UInt32((uint)height)
                .UInt32(0)
                .Raw(new byte[320])
                .ToArray());

    private static byte[] StartFrame(uint frameId) =>
        GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(frameId).ToArray());

    private static byte[] EndFrame(uint frameId) =>
        GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(frameId).ToArray());

    private static byte[] Fill(ushort surfaceId, uint pixel, int left, int top, int right, int bottom) =>
        GfxCommand(RdpGfxWire.CmdSolidFill,
            new RdpWriter()
                .UInt16(surfaceId)
                .UInt32(pixel)
                .UInt16(1)
                .UInt16(left).UInt16(top).UInt16(right).UInt16(bottom)
                .ToArray());

    private static byte[] SurfaceToCache(
        ushort surfaceId, ushort slot, int left, int top, int right, int bottom) =>
        GfxCommand(RdpGfxWire.CmdSurfaceToCache,
            new RdpWriter()
                .UInt16(surfaceId)
                .UInt64(0x1122334455667788UL)
                .UInt16(slot)
                .UInt16(left).UInt16(top).UInt16(right).UInt16(bottom)
                .ToArray());

    private static byte[] EvictCacheEntry(ushort slot) =>
        GfxCommand(RdpGfxWire.CmdEvictCacheEntry, new RdpWriter().UInt16(slot).ToArray());

    private static byte[] CacheToSurface(ushort slot, ushort surfaceId, params (int X, int Y)[] points)
    {
        var writer = new RdpWriter().UInt16(slot).UInt16(surfaceId).UInt16(points.Length);
        foreach (var (x, y) in points)
            writer.UInt16(x).UInt16(y);

        return GfxCommand(RdpGfxWire.CmdCacheToSurface, writer.ToArray());
    }
}
