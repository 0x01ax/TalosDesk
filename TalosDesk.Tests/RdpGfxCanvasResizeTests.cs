using System;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// GFX 模式下改分辨率的画布对齐。
///
/// 【背景:这个 bug 的形状】
/// 服务端接受 MONITOR_LAYOUT 之后,在用了图形管线扩展(RDPEGFX)时**不会**重发
/// Demand Active —— 它按 [MS-RDPEDISP] 1.3 走「重启动画管线」:
/// RESET_GRAPHICS + 新的 CREATE_SURFACE + MAP_SURFACE_TO_OUTPUT。
///
/// 而换帧缓冲原来只挂在 ConfirmActive 上(服务端重激活时会发的那条),
/// GFX 模式下那条路根本不会走。结果就是:
///   - 画布停在老尺寸(1460x850),新 surface(1092x850)被塞进画布左上角;
///   - 右边 368 列留着老帧的脏像素;
///   - 窗格还按老尺寸算缩放比,把「清楚的左边 + 花掉的右边」一起缩小 —— 看着像糊了。
///
/// 现在画布尺寸跟着输出尺寸走,换的时候先换后 flush,像素直接落进新画布。
/// </summary>
public class RdpGfxCanvasResizeTests
{
    /// <summary>
    /// 服务端改了分辨率(重建了 surface)之后,画布要跟着换成新尺寸。
    /// </summary>
    [Fact]
    public void CanvasFollowsOutputSizeAfterSurfaceRecreate()
    {
        var canvas = new byte[1460 * 850 * 4];
        var renderer = new RdpGfxRenderer(canvas, 1460, 850);

        byte[]? resizedCanvas = null;
        var resizedTo = (0, 0);
        renderer.CanvasResize = (w, h) =>
        {
            resizedTo = (w, h);
            resizedCanvas = new byte[w * h * 4];
            return resizedCanvas;
        };

        // 第一轮:老尺寸的 surface,映射到输出。
        Assert.True(renderer.Process(
            Frame(
                CreateSurface(1, 1460, 850),
                MapToOutput(1, 0, 0),
                StartFrame(1),
                Fill(1, 1460, 850),
                EndFrame(1)),
            out _, out _));

        Assert.Equal(1460, renderer.OutputWidth);
        Assert.Equal(850, renderer.OutputHeight);
        Assert.False(renderer.TakeCanvasResized());

        // 服务端改分辨率:RESET_GRAPHICS + 新 surface(1092x850)+ 重新映射。
        Assert.True(renderer.Process(
            Frame(
                ResetGraphics(),
                CreateSurface(2, 1092, 850),
                MapToOutput(2, 0, 0),
                StartFrame(2),
                Fill(2, 1092, 850),
                EndFrame(2)),
            out var dirty, out _));

        // 画布换到新尺寸了。
        Assert.Equal((1092, 850), resizedTo);
        Assert.True(renderer.TakeCanvasResized());
        Assert.Equal(1092, renderer.Width);
        Assert.Equal(850, renderer.Height);
        Assert.Same(resizedCanvas, renderer.Canvas);

        // 脏区是新画布上的坐标 —— 不能还按老画布算,否则右边会溢出。
        Assert.Equal(new GfxRect(0, 0, 1092, 850), dirty);

        // 新画布上真的有像素(不是全零)。
        var hit = (10 * 1092 + 100) * 4;
        Assert.Equal(0xFF, (int)resizedCanvas![hit + 2]);
        Assert.Equal(0xFF, (int)resizedCanvas[hit + 3]);
    }

    /// <summary>
    /// 画布换小之后,老画布右边多出来的那条不能跟着过去 ——
    /// 新画布是全新的,只有服务端新画的那部分有像素。
    /// </summary>
    [Fact]
    public void ShrunkCanvasHasNoStalePixelsOnTheRight()
    {
        var canvas = new byte[1460 * 850 * 4];
        var renderer = new RdpGfxRenderer(canvas, 1460, 850);

        byte[]? resizedCanvas = null;
        renderer.CanvasResize = (w, h) =>
        {
            resizedCanvas = new byte[w * h * 4];
            return resizedCanvas;
        };

        renderer.Process(
            Frame(
                CreateSurface(1, 1460, 850),
                MapToOutput(1, 0, 0),
                StartFrame(1),
                Fill(1, 1460, 850),
                EndFrame(1)),
            out _, out _);

        renderer.Process(
            Frame(
                ResetGraphics(),
                CreateSurface(2, 1092, 850),
                MapToOutput(2, 0, 0),
                StartFrame(2),
                Fill(2, 1092, 850),
                EndFrame(2)),
            out _, out _);

        Assert.NotNull(resizedCanvas);
        Assert.Equal(1092 * 850 * 4, resizedCanvas!.Length);

        // 新画布上每一列都得有像素 —— 不能有「没画过」的空洞。
        for (var x = 0; x < 1092; x++)
        {
            var i = (10 * 1092 + x) * 4;
            Assert.Equal(0xFF, (int)resizedCanvas[i + 2]);
            Assert.Equal(0xFF, (int)resizedCanvas[i + 3]);
        }
    }

    /// <summary>
    /// RESET_GRAPHICS 会把输出尺寸清零 —— 不清的话新 surface 来了也不触发换画布,
    /// 「画面停在老分辨率」的老毛病会回来。
    /// </summary>
    [Fact]
    public void ResetGraphicsClearsOutputSize()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);

        renderer.Process(
            Frame(CreateSurface(1, 64, 64), MapToOutput(1, 0, 0), StartFrame(1), EndFrame(1)),
            out _, out _);

        Assert.Equal(64, renderer.OutputWidth);

        renderer.Process(Frame(ResetGraphics()), out _, out _);

        Assert.Equal(0, renderer.OutputWidth);
        Assert.Equal(0, renderer.OutputHeight);
    }

    /// <summary>
    /// 调用方拒绝换尺寸(返回 null)时,老画布留着,画面照旧按老尺寸上屏 ——
    /// 不能因为换不了就把画布搞成半截状态。
    /// </summary>
    [Fact]
    public void RefusedResizeKeepsOldCanvas()
    {
        var canvas = new byte[1460 * 850 * 4];
        var renderer = new RdpGfxRenderer(canvas, 1460, 850);
        renderer.CanvasResize = (_, _) => null;

        renderer.Process(
            Frame(
                ResetGraphics(),
                CreateSurface(2, 1092, 850),
                MapToOutput(2, 0, 0),
                StartFrame(2),
                Fill(2, 1092, 850),
                EndFrame(2)),
            out _, out _);

        Assert.Equal(1460, renderer.Width);
        Assert.Equal(850, renderer.Height);
        Assert.Same(canvas, renderer.Canvas);
        Assert.False(renderer.TakeCanvasResized());
    }

    /// <summary>
    /// 没被映射到输出的 surface 不算输出尺寸 —— 服务端拿它当中间缓冲,
    /// 尺寸比桌面还大,算进去输出尺寸就错了。
    /// </summary>
    [Fact]
    public void UnmappedSurfaceDoesNotAffectOutputSize()
    {
        var canvas = new byte[1024 * 768 * 4];
        var renderer = new RdpGfxRenderer(canvas, 1024, 768);

        renderer.Process(
            Frame(
                CreateSurface(1, 800, 600),
                MapToOutput(1, 0, 0),
                CreateSurface(2, 4096, 4096),      // 没映射
                StartFrame(1),
                EndFrame(1)),
            out _, out _);

        Assert.Equal(800, renderer.OutputWidth);
        Assert.Equal(600, renderer.OutputHeight);
    }

    [Fact]
    public void CompletedFrameKeepsCanvasUntilFollowingResizedFrameEnds()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64)
        {
            CanvasResize = (w, h) => new byte[w * h * 4],
        };

        Assert.True(renderer.Process(Frame(
            CreateSurface(1, 64, 64), MapToOutput(1, 0, 0), StartFrame(1), Fill(1, 64, 64), EndFrame(1),
            ResetGraphics(), CreateSurface(2, 32, 32), MapToOutput(2, 0, 0), StartFrame(2), Fill(2, 32, 32)),
            out var dirty, out var ack));

        Assert.Equal(1u, ack);
        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);
        Assert.Same(canvas, renderer.Canvas);
        Assert.False(renderer.TakeCanvasResized());
        Assert.Equal((byte)0xFF, canvas[2]);

        // 后续仍是半帧,不能因尺寸变化把上一完整画面换成空画布。
        Assert.False(renderer.Process(Fill(2, 32, 32), out _, out _));
        Assert.Same(canvas, renderer.Canvas);

        Assert.True(renderer.Process(EndFrame(2), out dirty, out ack));
        Assert.Equal(2u, ack);
        Assert.Equal(new GfxRect(0, 0, 32, 32), dirty);
        Assert.Equal(32, renderer.Width);
        Assert.True(renderer.TakeCanvasResized());
        Assert.Equal((byte)0xFF, renderer.Canvas[2]);
    }

    [Fact]
    public void MultipleCompletedFramesWithResizeReturnOnlyNewCanvasDirty()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64)
        {
            CanvasResize = (w, h) => new byte[w * h * 4],
        };

        Assert.True(renderer.Process(Frame(
            CreateSurface(1, 64, 64), MapToOutput(1, 0, 0), StartFrame(1), Fill(1, 64, 64), EndFrame(1),
            ResetGraphics(), CreateSurface(2, 32, 32), MapToOutput(2, 0, 0),
            StartFrame(2), Fill(2, 32, 32), EndFrame(2)), out var dirty, out var ack));

        Assert.Equal(2u, ack);
        Assert.Equal(2, renderer.FramesDecoded);
        Assert.Equal(new GfxRect(0, 0, 32, 32), dirty);
        Assert.True(renderer.LastFlushChanged);
        Assert.Equal((byte)0xFF, renderer.Canvas[2]);
    }

    [Fact]
    public void CompleteImageRequiresCommittedPixelsAndResetsWithNewGraphics()
    {
        var renderer = new RdpGfxRenderer(new byte[64 * 64 * 4], 64, 64)
        { CanvasResize = (w, h) => new byte[w * h * 4] };
        byte[] Part(int x, int y, int width, int height) => GfxCommand(RdpGfxWire.CmdSolidFill,
            new RdpWriter().UInt16(1).UInt32(x == 0 ? 0xff0000u : 0x0000ffu).UInt16(1)
                .UInt16((ushort)x).UInt16((ushort)y).UInt16((ushort)(x + width)).UInt16((ushort)(y + height)).ToArray());
        Assert.False(renderer.Process(Frame(CreateSurface(1, 64, 64), MapToOutput(1, 0, 0),
            StartFrame(1), Part(0, 0, 32, 64)), out _, out _));
        Assert.False(renderer.CompleteImage);
        Assert.True(renderer.Process(EndFrame(1), out _, out _));
        Assert.False(renderer.CompleteImage);
        Assert.False(renderer.Process(Frame(StartFrame(2), Part(32, 0, 32, 64)), out _, out _));
        Assert.False(renderer.CompleteImage);
        Assert.True(renderer.Process(EndFrame(2), out _, out _));
        Assert.True(renderer.CompleteImage);
        Assert.True(renderer.Process(Frame(ResetGraphics(), CreateSurface(1, 64, 64), MapToOutput(1, 0, 0),
            StartFrame(3), Part(0, 0, 32, 64), EndFrame(3)), out _, out _));
        Assert.False(renderer.CompleteImage);
    }

    [Fact]
    public void PlaceholderPassDoesNotFillHolesInTheFollowingContentPass()
    {
        var renderer = new RdpGfxRenderer(new byte[64 * 64 * 4], 64, 64);
        byte[] Part(int x, int width, uint color) => GfxCommand(RdpGfxWire.CmdSolidFill,
            new RdpWriter().UInt16(1).UInt32(color).UInt16(1)
                .UInt16((ushort)x).UInt16(0).UInt16((ushort)(x + width)).UInt16(64).ToArray());
        renderer.Process(Frame(CreateSurface(1, 64, 64), MapToOutput(1, 0, 0),
            StartFrame(1), Fill(1, 64, 64), EndFrame(1)), out _, out _);
        Assert.False(renderer.CompleteImage); // 完整纯色仍是占位屏。
        renderer.Process(Frame(StartFrame(2), Part(0, 32, 0x0000ff), EndFrame(2)), out _, out _);
        Assert.False(renderer.CompleteImage); // 左半已有真实内容，右半只有上一轮占位色。
        renderer.Process(Frame(StartFrame(3), Part(32, 32, 0xff0000), EndFrame(3)), out _, out _);
        Assert.True(renderer.CompleteImage); // 右半像素未变，覆盖确认仍必须传递。
    }

    [Theory]
    [InlineData(0x000000u)]
    [InlineData(0xffffffu)]
    [InlineData(0x0078d7u)]
    public void SolidDesktopNeedsFreshCoverageAndCommittedFrameAfterRefresh(uint color)
    {
        var renderer = new RdpGfxRenderer(new byte[64 * 64 * 4], 64, 64);
        byte[] Part(int x, int width) => GfxCommand(RdpGfxWire.CmdSolidFill,
            new RdpWriter().UInt16(1).UInt32(color).UInt16(1)
                .UInt16(x).UInt16(0).UInt16(x + width).UInt16(64).ToArray());
        renderer.Process(Frame(CreateSurface(1, 64, 64), MapToOutput(1, 0, 0),
            StartFrame(1), Part(0, 64), EndFrame(1)), out _, out _);
        Assert.False(renderer.CompleteImage);
        renderer.Process(Frame(StartFrame(2), Part(0, 64), EndFrame(2)), out _, out _);
        Assert.False(renderer.CompleteImage); // 没有主动请求，重复纯色帧不能自行解锁。
        renderer.BeginFirstImageRefresh();
        renderer.Process(Frame(StartFrame(3), EndFrame(3)), out _, out _);
        Assert.False(renderer.CompleteImage); // 空 END_FRAME 不算重绘。
        renderer.Process(Frame(StartFrame(4), Part(0, 32), EndFrame(4)), out _, out _);
        Assert.False(renderer.CompleteImage);
        renderer.Process(Frame(StartFrame(5), Part(32, 32)), out _, out _);
        Assert.False(renderer.CompleteImage); // 新的完整像素仍需等待帧提交。
        renderer.Process(EndFrame(5), out var dirty, out _);
        Assert.False(dirty.IsEmpty);
        Assert.True(renderer.CompleteImage);
        Assert.False(renderer.LastFlushChanged); // 纯色未变化，也必须发布新的完成确认。

        renderer.Process(Frame(ResetGraphics(), CreateSurface(1, 64, 64), MapToOutput(1, 0, 0),
            StartFrame(6), Part(0, 64), EndFrame(6)), out _, out _);
        Assert.False(renderer.CompleteImage); // 重置画布使之前的复核失效。
    }

    [Fact]
    public void CachedPlaceholderCannotConfirmRefreshWithoutNewPixels()
    {
        var renderer = new RdpGfxRenderer(new byte[64 * 64 * 4], 64, 64);
        var store = GfxCommand(RdpGfxWire.CmdSurfaceToCache,
            new RdpWriter().UInt16(1).UInt64(0).UInt16(7)
                .UInt16(0).UInt16(0).UInt16(64).UInt16(64).ToArray());
        var replay = GfxCommand(RdpGfxWire.CmdCacheToSurface,
            new RdpWriter().UInt16(7).UInt16(1).UInt16(1).UInt16(0).UInt16(0).ToArray());
        renderer.Process(Frame(CreateSurface(1, 64, 64), MapToOutput(1, 0, 0),
            StartFrame(1), Fill(1, 64, 64), store, EndFrame(1)), out _, out _);
        Assert.False(renderer.CompleteImage);
        renderer.BeginFirstImageRefresh();
        renderer.Process(Frame(StartFrame(2), replay, EndFrame(2)), out _, out _);
        Assert.False(renderer.CompleteImage);
        renderer.Process(Frame(StartFrame(3), Fill(1, 64, 64), EndFrame(3)), out _, out _);
        Assert.True(renderer.CompleteImage);
    }

    // ---- 报文拼装 ----

    private static byte[] Frame(params byte[][] parts)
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
            new RdpWriter().UInt16(id).UInt16((ushort)width).UInt16((ushort)height).Byte(0x21).ToArray());

    private static byte[] MapToOutput(ushort id, int x, int y) =>
        GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
            new RdpWriter().UInt16(id).UInt16(0).UInt32((uint)x).UInt32((uint)y).ToArray());

    private static byte[] ResetGraphics() =>
        GfxCommand(RdpGfxWire.CmdResetGraphics, []);

    private static byte[] StartFrame(uint frameId) =>
        GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(frameId).ToArray());

    private static byte[] EndFrame(uint frameId) =>
        GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(frameId).ToArray());

    private static byte[] Fill(ushort surfaceId, int width, int height) =>
        GfxCommand(RdpGfxWire.CmdSolidFill,
            new RdpWriter()
                .UInt16(surfaceId)
                .UInt32(0x00FF0000)
                .UInt16(1)
                .UInt16(0).UInt16(0).UInt16((ushort)width).UInt16((ushort)height)
                .ToArray());
}
