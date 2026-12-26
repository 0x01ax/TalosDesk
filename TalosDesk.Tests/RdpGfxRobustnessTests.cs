using System;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// GFX 解码器的**健壮性**用例:服务端发来的坏数据不许把会话带崩。
///
/// 【为什么这一组要紧】RdpClient 里的兜底 catch 会把整条 GFX 报文丢掉 ——
/// 也就是说,一个没被挡住的异常 = 这一帧画面完全不更新。
/// 而 GFX 的输入全部来自服务端:尺寸、索引、编码都是服务端说了算的。
/// 所以「服务端发来一个越界的 tile 索引」这种再平常不过的事,必须由解码器自己消化掉。
///
/// 这几组用例都是先写成临时测试复现出真实的崩溃/错误行为,再钉成回归用例的。
/// </summary>
public class RdpGfxRobustnessTests
{
    [Fact]
    public void RenderPerformanceRecordsProcessingCommandsAndFlush()
    {
        var performance = new RenderPerformance("GFX测试", enabled: true);
        var renderer = new RdpGfxRenderer(new byte[64 * 64 * 4], 64, 64) { Performance = performance };
        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(64).UInt16(64).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdSolidFill,
                new RdpWriter().UInt16(0).UInt32(0x00FF0000).UInt16(1)
                    .UInt16(0).UInt16(0).UInt16(64).UInt16(64).ToArray()));
        Assert.True(renderer.Process(message, out var dirty, out _));
        Assert.False(dirty.IsEmpty);
        Assert.Equal(1, performance.Snapshot(RenderStage.GfxProcess).Count);
        Assert.Equal(message.Length, performance.Snapshot(RenderStage.GfxProcess).Bytes);
        Assert.Equal(3, performance.Snapshot(RenderStage.OtherCommands).Count);
        Assert.Equal(1, performance.Snapshot(RenderStage.SurfaceFlush).Count);
        Assert.Equal(0, performance.Snapshot(RenderStage.AvcCommands).Count);
    }

    [Theory]
    [InlineData(RdpGfxWire.CodecAvc420, true)]
    [InlineData(RdpGfxWire.CodecAvc444, true)]
    [InlineData(RdpGfxWire.CodecAvc444v2, true)]
    [InlineData(RdpGfxWire.CodecProgressive, false)]
    [InlineData(RdpGfxWire.CodecProgressiveV2, false)]
    public void RenderPerformanceClassifiesBothWireCommandFormats(ushort codec, bool avc)
    {
        var performance = new RenderPerformance("GFX测试", enabled: true);
        var renderer = new RdpGfxRenderer(new byte[64 * 64 * 4], 64, 64) { Performance = performance };
        // 短正文会被安全拒绝,但尝试处理的命令仍须按 codec 计入对应层级。
        var body = new RdpWriter().UInt16(0).UInt16(codec).ToArray();
        renderer.Process(Concat(GfxCommand(RdpGfxWire.CmdWireToSurface1, body),
            GfxCommand(RdpGfxWire.CmdWireToSurface2, body)), out _, out _);
        var stage = avc ? RenderStage.AvcCommands : RenderStage.ProgressiveCommands;
        Assert.Equal(2, performance.Snapshot(stage).Count);
        Assert.Equal(8, performance.Snapshot(stage).Bytes);
        Assert.Equal(2, renderer.Stats.BrokenMessages);
    }

    // ---- P0:越界 tile 索引 ----

    /// <summary>
    /// tile 头里的 xIdx/yIdx 超出网格时,必须被挡下来而不是抛 IndexOutOfRangeException。
    ///
    /// 以前 <c>Coeffs</c> 直接拿 <c>(yIdx*GridWidth+xIdx)*3</c> 当数组下标用,
    /// 越界就抛异常 —— 而异常会一路冒到 RdpClient 的兜底 catch,
    /// **整条 GFX 报文被丢掉**,一帧画面完全不更新。
    /// </summary>
    [Theory]
    [InlineData(2, 0)]   // 网格 2×1,xIdx=2 越界
    [InlineData(0, 3)]   // 网格 1×1,yIdx=3 越界
    [InlineData(99, 99)]
    public void OutOfRangeTileIndexIsRejectedWithoutThrowing(int xIdx, int yIdx)
    {
        var (canvasWidth, canvasHeight) = (128, 64);   // 网格 2×1
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        var region = RegionWithTileIndex(xIdx, yIdx);
        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdWireToSurface1, WireToSurface1(
                surface: 0, codec: RdpGfxWire.CodecProgressive, 0, 0,
                right: (ushort)canvasWidth, bottom: (ushort)canvasHeight,
                data: region)),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        var ex = Record.Exception(() => renderer.Process(message, out _, out _));
        Assert.Null(ex);

        // 关键:它算「越界」,不算「解码失败」—— 这是服务端发了坏索引,不是我们的熵解码坏了。
        Assert.Equal(0, renderer.Stats.TileFailures);
        Assert.Equal(1, renderer.Stats.TileOutOfRange);
    }

    /// <summary>
    /// 越界的 tile 不能碰到画布上的任何像素 —— 它压根没地方落,得原样丢掉。
    /// </summary>
    [Fact]
    public void OutOfRangeTileDoesNotTouchCanvas()
    {
        const int canvasWidth = 128;
        const int canvasHeight = 64;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        var region = RegionWithTileIndex(5, 5);
        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdWireToSurface1, WireToSurface1(
                surface: 0, codec: RdpGfxWire.CodecProgressive, 0, 0,
                right: (ushort)canvasWidth, bottom: (ushort)canvasHeight,
                data: region)),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        renderer.Process(message, out var dirty, out _);

        Assert.True(dirty.IsEmpty);
        Assert.All(canvas, b => Assert.Equal(0, b));
    }

    // ---- P1:surface 尺寸无上限 ----

    /// <summary>
    /// CREATE_SURFACE 的宽高是 UInt16,服务端发个 65535×65535 就会让
    /// RdpGfxSurface 去分配 17GB;再大一点的尺寸连 int 乘法都溢,直接抛 OverflowException。
    ///
    /// 以前这里没有任何上限,异常一路冒到 RdpClient 的兜底 catch,
    /// 整条 GFX 报文被丢 —— 而 CREATE_SURFACE 丢了,后面所有绘制命令全都找不到 surface。
    /// </summary>
    [Fact]
    public void OversizedSurfaceIsRejectedWithoutThrowing()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);

        var message = new RdpWriter()
            .UInt16(RdpGfxWire.CmdCreateSurface)
            .UInt16(0)
            .UInt32(15)                    // body 7 字节 + 8 字节命令头
            .UInt16(0)
            .UInt16(65535)
            .UInt16(65535)
            .Byte(0x21)
            .ToArray();

        var ex = Record.Exception(() => renderer.Process(message, out _, out _));
        Assert.Null(ex);

        // 记成坏报文 —— 服务端发了我们建不出来的 surface,这不是「画错了」。
        Assert.Equal(1, renderer.Stats.BrokenMessages);
    }

    /// <summary>
    /// 超大 surface 被拒之后,后面指向它的绘制命令只能记「找不到 surface」,
    /// 绝不能再抛一次(否则前面拒了也白拒)。
    /// </summary>
    [Fact]
    public void CommandsForRejectedSurfaceCountAsMissNotCrash()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);

        var message = Concat(
            new RdpWriter()
                .UInt16(RdpGfxWire.CmdCreateSurface).UInt16(0).UInt32(15)
                .UInt16(0).UInt16(65535).UInt16(65535).Byte(0x21).ToArray(),
            GfxCommand(RdpGfxWire.CmdSolidFill,
                new RdpWriter().UInt16(0).UInt32(0x00FF0000).UInt16(1)
                    .UInt16(0).UInt16(0).UInt16(64).UInt16(64).ToArray()));

        var ex = Record.Exception(() => renderer.Process(message, out _, out _));
        Assert.Null(ex);
        Assert.Equal(1, renderer.Stats.SurfaceMisses);
    }

    // ---- P2:没成帧就不该回 ack ----

    /// <summary>
    /// 只有绘图命令、没有 END_FRAME 的报文**不该回 FRAME_ACKNOWLEDGE**。
    ///
    /// 以前这里回的是 <c>_frameId</c> —— 上一次 START_FRAME 的帧号,是个**陈旧帧号**。
    /// 服务端收到后会以为那一帧还没确认,待确认窗口越跑越偏。
    /// 真机上确实有这种报文(只有 SOLID_FILL、没有 END_FRAME)。
    ///
    /// 帧号 0 本身是合法的,所以不能拿 0 当「不该回」的哨兵 ——
    /// 渲染器用 <see cref="RdpGfxRenderer.ShouldAcknowledge"/> 单独标记。
    /// </summary>
    [Fact]
    public void DrawingWithoutEndFrameDoesNotRequestAcknowledge()
    {
        const int canvasWidth = 64;
        const int canvasHeight = 64;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            // 注意:这里**没有** START_FRAME,也没有 END_FRAME —— 服务端就是会这么发。
            GfxCommand(RdpGfxWire.CmdSolidFill,
                new RdpWriter().UInt16(0).UInt32(0x00FF0000).UInt16(1)
                    .UInt16(0).UInt16(0).UInt16(64).UInt16(64).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out _));

        // 画面确实该推上去(脏区有内容)。
        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);

        // 但不该回 ack。
        Assert.False(renderer.ShouldAcknowledge);
    }

    /// <summary>
    /// 收到 END_FRAME 就必须回 ack —— 包括帧号 0 那种(服务端的第一个帧)。
    /// 这就是为什么不能拿帧号 0 当「不该回」的哨兵。
    /// </summary>
    [Fact]
    public void EndFrameRequestsAcknowledgeEvenForFrameZero()
    {
        const int canvasWidth = 64;
        const int canvasHeight = 64;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdSolidFill,
                new RdpWriter().UInt16(0).UInt32(0x00FF0000).UInt16(1)
                    .UInt16(0).UInt16(0).UInt16(64).UInt16(64).ToArray()),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(0).ToArray()));

        Assert.True(renderer.Process(message, out _, out var ack));

        Assert.True(renderer.ShouldAcknowledge);
        Assert.Equal(0u, ack);      // 帧号 0 也是要 ack 的
    }

    [Fact]
    public void CompletedFrameDoesNotExposeFollowingPartialFrame()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);

        Assert.True(renderer.Process(Concat(
            CreateMappedSurface(), StartFrame(1), Fill(0x00FF0000, 0, 0, 64, 64), EndFrame(1),
            StartFrame(2), Fill(0x000000FF, 0, 0, 32, 32)), out var dirty, out var ack));

        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);
        Assert.True(renderer.ShouldAcknowledge);
        Assert.Equal(1u, ack);
        AssertPixel(canvas, 0, 0, 0xFF, 0, 0);
        Assert.True(renderer.LastFlushChanged);

        // 下一帧还没结束:surface 可以继续写,已提交画布不能混入动画中间态。
        Assert.False(renderer.Process(Fill(0x0000FF00, 32, 32, 64, 64), out dirty, out _));
        Assert.True(dirty.IsEmpty);
        Assert.False(renderer.ShouldAcknowledge);
        Assert.False(renderer.LastFlushChanged);
        AssertPixel(canvas, 0, 0, 0xFF, 0, 0);
        AssertPixel(canvas, 40, 40, 0xFF, 0, 0);

        Assert.True(renderer.Process(EndFrame(2), out dirty, out ack));
        Assert.Equal(2u, ack);
        Assert.Equal(2, renderer.FramesDecoded);
        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);
        AssertPixel(canvas, 0, 0, 0, 0, 0xFF);
        AssertPixel(canvas, 40, 40, 0, 0xFF, 0);
        AssertPixel(canvas, 40, 0, 0xFF, 0, 0);
    }

    [Fact]
    public void MultipleEndFramesAreCountedAndAcknowledgeTheLastFrame()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);

        Assert.True(renderer.Process(Concat(
            CreateMappedSurface(),
            StartFrame(0), Fill(0x00FF0000, 0, 0, 32, 32), EndFrame(0),
            StartFrame(1), Fill(0x000000FF, 32, 32, 64, 64), EndFrame(1),
            StartFrame(2), EndFrame(2)), out var dirty, out var ack));

        Assert.Equal(3, renderer.FramesDecoded);
        Assert.Equal(3, renderer.Frames);
        Assert.True(renderer.ShouldAcknowledge);
        Assert.Equal(2u, ack);
        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);
        Assert.True(renderer.LastFlushChanged);
        AssertPixel(canvas, 0, 0, 0xFF, 0, 0);
        AssertPixel(canvas, 40, 40, 0, 0, 0xFF);
    }

    [Fact]
    public void CompletedFrameIsFlushedBeforeSurfaceDeletion()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);

        Assert.True(renderer.Process(Concat(
            CreateMappedSurface(), StartFrame(1), Fill(0x00FF0000, 0, 0, 64, 64), EndFrame(1),
            GfxCommand(RdpGfxWire.CmdDeleteSurface, new RdpWriter().UInt16(0).ToArray())),
            out var dirty, out var ack));

        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);
        Assert.Equal(1u, ack);
        AssertPixel(canvas, 0, 0, 0xFF, 0, 0);
    }

    [Fact]
    public void PartialFrameDoesNotReusePreviousChangedFlag()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);
        renderer.Process(Concat(CreateMappedSurface(), StartFrame(1),
            Fill(0x00FF0000, 0, 0, 64, 64), EndFrame(1)), out _, out _);
        Assert.True(renderer.LastFlushChanged);

        Assert.False(renderer.Process(Concat(StartFrame(2), Fill(0x000000FF, 0, 0, 32, 32)),
            out _, out _));
        Assert.False(renderer.LastFlushChanged);
        AssertPixel(canvas, 0, 0, 0xFF, 0, 0);
    }

    [Fact]
    public void UnchangedLastFrameDoesNotHideEarlierCommittedChanges()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);
        renderer.Process(Concat(CreateMappedSurface(), StartFrame(1),
            Fill(0x00FF0000, 0, 0, 64, 64), EndFrame(1)), out _, out _);

        Assert.True(renderer.Process(Concat(
            StartFrame(2), Fill(0x000000FF, 0, 0, 16, 16), EndFrame(2),
            StartFrame(3), Fill(0x000000FF, 0, 0, 16, 16), EndFrame(3)), out var dirty, out var ack));

        Assert.Equal(new GfxRect(0, 0, 16, 16), dirty);
        Assert.Equal(3u, ack);
        Assert.True(renderer.LastFlushChanged);
        AssertPixel(canvas, 0, 0, 0, 0, 0xFF);
    }

    [Fact]
    public void UnframedDrawingAfterEndFrameStillUpdatesCanvas()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);

        Assert.True(renderer.Process(Concat(
            CreateMappedSurface(), StartFrame(1), Fill(0x00FF0000, 0, 0, 64, 64), EndFrame(1),
            Fill(0x000000FF, 0, 0, 16, 16)), out var dirty, out var ack));

        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);
        Assert.Equal(1u, ack);
        Assert.Equal(1, renderer.FramesDecoded);
        Assert.True(renderer.LastFlushChanged);
        AssertPixel(canvas, 0, 0, 0, 0, 0xFF);
        AssertPixel(canvas, 20, 20, 0xFF, 0, 0);
    }

    [Theory]
    [InlineData(7u)]
    [InlineData(16u)]
    [InlineData(0x7FFFFFFFu)]
    [InlineData(0xFFFFFFFFu)]
    public void InvalidCommandLengthKeepsEarlierCompletedFrame(uint length)
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);
        var invalid = new RdpWriter().UInt16(RdpGfxWire.CmdEndFrame).UInt16(0)
            .UInt32(length).ToArray();

        // 后续命令长度溢出也不能把前面已完成的帧和 ACK 一并丢掉。
        Assert.True(renderer.Process(Concat(CreateMappedSurface(), StartFrame(1),
            Fill(0x00FF0000, 0, 0, 64, 64), EndFrame(1), invalid), out var dirty, out var ack));

        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);
        Assert.Equal(1u, ack);
        Assert.True(renderer.ShouldAcknowledge);
        Assert.Equal(1, renderer.FramesDecoded);
        Assert.Equal(1, renderer.Stats.BrokenMessages);
        Assert.True(renderer.LastFlushChanged);
        AssertPixel(canvas, 0, 0, 0xFF, 0, 0);

        // 下一条合法报文仍能更新,坏长度不能污染成帧状态。
        Assert.True(renderer.Process(Concat(StartFrame(2), Fill(0x000000FF, 0, 0, 16, 16),
            EndFrame(2)), out dirty, out ack));
        Assert.Equal(2u, ack);
        Assert.Equal(2, renderer.FramesDecoded);
        Assert.Equal(new GfxRect(0, 0, 16, 16), dirty);
        AssertPixel(canvas, 0, 0, 0, 0, 0xFF);
    }

    [Theory]
    [InlineData(false, 1u)]
    [InlineData(true, 1u)]
    [InlineData(false, 0x7FFFFFFFu)]
    [InlineData(true, 0x7FFFFFFFu)]
    [InlineData(false, 0xFFFFFFFFu)]
    [InlineData(true, 0xFFFFFFFFu)]
    public void InvalidWirePayloadLengthDoesNotDropFollowingCommands(bool pdu2, uint length)
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);
        var writer = new RdpWriter().UInt16(0).UInt16(RdpGfxWire.CodecClearCodec);
        if (pdu2)
            writer.UInt32(0).Byte(0x20);
        else
            writer.Byte(0x20).UInt16(0).UInt16(0).UInt16(16).UInt16(16);
        var invalid = GfxCommand(pdu2 ? RdpGfxWire.CmdWireToSurface2 : RdpGfxWire.CmdWireToSurface1,
            writer.UInt32(length).ToArray());

        Assert.True(renderer.Process(Concat(CreateMappedSurface(), StartFrame(1), invalid,
            Fill(0x00FF0000, 0, 0, 64, 64), EndFrame(1)), out var dirty, out var ack));

        Assert.Equal(1, renderer.Stats.BrokenMessages);
        Assert.Equal(0, renderer.Stats.OtherCodecs);
        Assert.Equal(0, renderer.Stats.ClearFailures);
        Assert.Equal(1u, ack);
        Assert.True(renderer.ShouldAcknowledge);
        Assert.Equal(1, renderer.FramesDecoded);
        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);
        Assert.True(renderer.LastFlushChanged);
        AssertPixel(canvas, 0, 0, 0xFF, 0, 0);
    }

    private static byte[] CreateMappedSurface() => Concat(
        GfxCommand(RdpGfxWire.CmdCreateSurface,
            new RdpWriter().UInt16(0).UInt16(64).UInt16(64).Byte(0x21).ToArray()),
        GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
            new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()));

    private static byte[] StartFrame(uint id) =>
        GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(id).ToArray());

    private static byte[] EndFrame(uint id) =>
        GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(id).ToArray());

    private static byte[] Fill(uint color, ushort left, ushort top, ushort right, ushort bottom) =>
        GfxCommand(RdpGfxWire.CmdSolidFill, new RdpWriter().UInt16(0).UInt32(color).UInt16(1)
            .UInt16(left).UInt16(top).UInt16(right).UInt16(bottom).ToArray());

    private static void AssertPixel(byte[] canvas, int x, int y, byte red, byte green, byte blue)
    {
        var offset = (y * 64 + x) * 4;
        Assert.Equal(blue, canvas[offset]);
        Assert.Equal(green, canvas[offset + 1]);
        Assert.Equal(red, canvas[offset + 2]);
        Assert.Equal((byte)0xFF, canvas[offset + 3]);
    }

    // ---- P3:UNCOMPRESSED(裸像素) ----

    /// <summary>
    /// UNCOMPRESSED(0x0000)是一块裸 BGRX 像素:小端 B、G、R、X,X 不参与运算。
    ///
    /// 以前它落在「其它编码」里被跳过 —— 那一小块就永远停在旧画面上,
    /// 表现为「打开某个程序,右下角一小块旧内容抹不掉」。
    ///
    /// 关键:**X 字节要当不透明处理**。XRGB 的第四字节「不用」,照抄下来就是 alpha=0,
    /// 上屏时透过 WPF 的 alpha 合成露出底色(黑)—— 表现为「贴上去还是一块黑」。
    /// </summary>
    [Fact]
    public void UncompressedBlockIsBlittedWithOpaqueAlpha()
    {
        const int canvasWidth = 64;
        const int canvasHeight = 64;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        // 4×4 的一小块,B=0x11 G=0x22 R=0x33 X=0x44(X 是「不用」的字节)。
        var pixels = new byte[4 * 4 * 4];
        for (var i = 0; i < 4 * 4; i++)
        {
            pixels[i * 4] = 0x11;
            pixels[i * 4 + 1] = 0x22;
            pixels[i * 4 + 2] = 0x33;
            pixels[i * 4 + 3] = 0x44;
        }

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdWireToSurface1, WireToSurface1(
                surface: 0, codec: RdpGfxWire.CodecUncompressed, 8, 8, 12, 12,
                data: pixels)),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out _));

        Assert.Equal(1, renderer.Stats.RawBlocks);
        Assert.Equal(0, renderer.Stats.RawFailures);
        Assert.Equal(0, renderer.Stats.OtherCodecs);   // 不再算「未解编码」
        Assert.Equal(new GfxRect(8, 8, 4, 4), dirty);

        var at = (10 * canvasWidth + 9) * 4;
        Assert.Equal(0x11, (int)canvas[at]);      // B
        Assert.Equal(0x22, (int)canvas[at + 1]);  // G
        Assert.Equal(0x33, (int)canvas[at + 2]);  // R
        Assert.Equal(0xFF, (int)canvas[at + 3]);  // A:X 必须被改成不透明
    }

    /// <summary>数据长度不够一张图时不能贴 —— 半张图比不贴更糟。</summary>
    [Fact]
    public void UncompressedBlockWithShortDataIsRejected()
    {
        const int canvasWidth = 64;
        const int canvasHeight = 64;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        // 声明 4×4(需要 64 字节),只给 32 字节。
        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdWireToSurface1, WireToSurface1(
                surface: 0, codec: RdpGfxWire.CodecUncompressed, 0, 0, 4, 4,
                data: new byte[32])),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        renderer.Process(message, out var dirty, out _);

        Assert.Equal(0, renderer.Stats.RawBlocks);
        Assert.Equal(1, renderer.Stats.RawFailures);
        Assert.True(dirty.IsEmpty);
    }

    // ---- 报文拼装 ----

    /// <summary>一段只含一个 CA_PROGRESSIVE FIRST tile 的 bitmapData(零系数 → 中灰)。</summary>
    private static byte[] RegionWithTileIndex(int xIdx, int yIdx)
    {
        var zero = new byte[] { 0x00, 0x00, 0x08, 0x08, 0x00 };

        var tile = new RdpWriter()
            .UInt16(RdpGfxProgressive.WbtTileFirst)
            .UInt32((uint)(RdpGfxProgressive.TileFirstHeaderSize + (zero.Length * 3)))
            .Byte(0).Byte(0).Byte(0)
            .UInt16((ushort)xIdx).UInt16((ushort)yIdx)
            .Byte(0)
            .Byte(0xFF)
            .UInt16((ushort)zero.Length).UInt16((ushort)zero.Length)
            .UInt16((ushort)zero.Length).UInt16(0)
            .Raw(zero).Raw(zero).Raw(zero)
            .ToArray();

        var body = new RdpWriter()
            .Byte(64).UInt16(1).Byte(1).Byte(0).Byte(0)
            .UInt16(1).UInt32((uint)tile.Length)
            .UInt16(0).UInt16(0).UInt16(64).UInt16(64)
            .Raw(new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11 })
            .Raw(tile)
            .ToArray();

        return new RdpWriter()
            .UInt16(RdpGfxProgressive.WbtRegion)
            .UInt32((uint)(6 + body.Length))
            .Raw(body)
            .ToArray();
    }

    /// <summary>WIRE_TO_SURFACE_PDU_1:surfaceId(2) codecId(2) pixelFormat(1) destRect(8) len(4)。</summary>
    private static byte[] WireToSurface1(
        ushort surface, ushort codec, ushort left, ushort top, ushort right, ushort bottom, byte[] data) =>
        new RdpWriter()
            .UInt16(surface)
            .UInt16(codec)
            .Byte(0x20)                          // PIXEL_FORMAT_XRGB_8888
            .UInt16(left).UInt16(top).UInt16(right).UInt16(bottom)
            .UInt32((uint)data.Length)
            .Raw(data)
            .ToArray();

    private static byte[] GfxCommand(ushort cmd, byte[] body) =>
        new RdpWriter()
            .UInt16(cmd)
            .UInt16(0)
            .UInt32((uint)(body.Length + 8))
            .Raw(body)
            .ToArray();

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
}
