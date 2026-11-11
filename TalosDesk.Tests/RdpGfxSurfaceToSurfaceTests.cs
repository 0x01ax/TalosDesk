using System;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// SURFACE_TO_SURFACE(0x0005)的像素搬运。
///
/// 这条命令以前既没在 <c>Handle</c> 里,也不在任何统计里露头:它落在 default 分支,
/// 只给「未知命令」加一,而那个计数从不进日志。服务端拖窗口/滚列表就靠它省重传,
/// 所以丢掉它 = 目标位置永远画不出来,屏幕上那块画面停在旧帧上(半透明残影)。
/// </summary>
public class RdpGfxSurfaceToSurfaceTests
{
    /// <summary>两块 surface 之间搬:源矩形按 destPts 落点贴到目标 surface 上。</summary>
    [Fact]
    public void MovesPixelsBetweenSurfaces()
    {
        const int canvasWidth = 128;
        const int canvasHeight = 64;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        var fill = new RdpWriter()
            .UInt16(0)                             // surfaceId
            .UInt32(0x00FF0000)                    // fillPixel:不透明红(BGRA,高字节不用)
            .UInt16(1)                             // rectCount
            .UInt16(0).UInt16(0).UInt16(64).UInt16(64)
            .ToArray();

        // surfaceIdSrc(2) surfaceIdDest(2) rectSrc(8) destPtsCount(2) destPts[](x,y)
        var move = new RdpWriter()
            .UInt16(0).UInt16(1)
            .UInt16(0).UInt16(0).UInt16(64).UInt16(64)
            .UInt16(1)
            .UInt16(0).UInt16(0)
            .ToArray();

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(64).UInt16(64).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(1).UInt16(64).UInt16(64).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(1).UInt16(0).UInt32(64).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdSolidFill, fill),
            GfxCommand(RdpGfxWire.CmdSurfaceToSurface, move),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out var ack));
        Assert.Equal(1u, ack);

        var stats = renderer.Stats;
        Assert.Equal(0, stats.UnknownCommands);   // 关键:它不再是「未知命令」
        Assert.Equal(1, stats.SurfaceBlits);
        Assert.Equal(0, stats.SurfaceMisses);
        Assert.Equal(0, stats.BrokenMessages);

        // 两块都必须进脏区:源 surface 是填充出来的,目标 surface 是搬过去的。
        Assert.Equal(new GfxRect(0, 0, 128, 64), dirty);

        // 目标 surface 落在画布 x=64..127,像素必须是那个红。
        var dst = (10 * canvasWidth + 100) * 4;
        Assert.Equal(0x00, (int)canvas[dst]);     // B
        Assert.Equal(0x00, (int)canvas[dst + 1]); // G
        Assert.Equal(0xFF, (int)canvas[dst + 2]); // R
        Assert.Equal(0xFF, (int)canvas[dst + 3]); // A
    }

    /// <summary>
    /// 同一块 surface 内部往右下搬 —— 服务端拖窗口就是这么干的。
    /// 重叠时必须先拷最后一行,否则刚写下去的行会把还没读的行覆盖,屏幕上就是拖影。
    /// </summary>
    [Fact]
    public void OverlappingSelfCopyDoesNotSmear()
    {
        const int size = 8;
        var surface = new RdpGfxSurface(0, size, size);

        // 每行写一个可辨认的值:第 r 行的 B 分量 = r+1。
        for (var row = 0; row < size; row++)
            for (var x = 0; x < size; x++)
            {
                var i = (row * size + x) * 4;
                surface.Pixels[i] = (byte)(row + 1);
            }

        // 把 0..3 行往下搬 2 行(落到 2..5)—— 与源区间重叠。
        Assert.True(surface.BlitFrom(surface, new GfxRect(0, 0, size, 4), 0, 2));

        for (var row = 0; row < 4; row++)
        {
            var i = ((2 + row) * size) * 4;
            Assert.Equal(row + 1, (int)surface.Pixels[i]);
        }

        Assert.Equal(new GfxRect(0, 2, size, 4), surface.Dirty);
    }

    /// <summary>
    /// 目标点为负(窗口滑出左/上边界)时两边一起裁:目标往右收回界内,源跟着右移同量。
    /// 既不能整块丢(旧行为,残影根因),也不能源不跟着移(拷错列)。
    /// </summary>
    [Fact]
    public void NegativeDestinationClipsBothSides()
    {
        const int size = 8;
        var surface = new RdpGfxSurface(0, size, size);

        // 第 c 列的 B 分量 = c+1,搬完能认出目标每一列拷的是源哪一列。
        for (var row = 0; row < size; row++)
            for (var col = 0; col < size; col++)
                surface.Pixels[(row * size + col) * 4] = (byte)(col + 1);

        // 源列 2..5 搬到 x=-2:目标裁成 0..1,源跟着右移 2 → 拷的是源列 4..5(值 5、6)。
        Assert.True(surface.BlitFrom(surface, new GfxRect(2, 0, 4, 4), -2, 0));

        for (var row = 0; row < 4; row++)
        {
            Assert.Equal(5, (int)surface.Pixels[(row * size + 0) * 4]);
            Assert.Equal(6, (int)surface.Pixels[(row * size + 1) * 4]);
            Assert.Equal(3, (int)surface.Pixels[(row * size + 2) * 4]); // 没被波及
        }

        Assert.Equal(new GfxRect(0, 0, 2, 4), surface.Dirty);

        // 整块都在界外:裁完为空,返回 false 且不动脏区。
        surface.Dirty = GfxRect.Empty;
        Assert.False(surface.BlitFrom(surface, new GfxRect(0, 0, 4, 4), -4, 0));
        Assert.True(surface.Dirty.IsEmpty);
    }

    /// <summary>
    /// 线上 destPts 以补码出现(0xFFFE = −2)时必须读成有符号并裁着贴,
    /// 不能当 65535 整块丢(旧行为:SurfaceBlitDrops + 窗口停旧位置)。
    /// </summary>
    [Fact]
    public void NegativeDestPointOnWireIsReadAsSigned()
    {
        const int canvasWidth = 128;
        const int canvasHeight = 64;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        var fill = new RdpWriter()
            .UInt16(0)
            .UInt32(0x00FF0000)                    // 不透明红
            .UInt16(1)
            .UInt16(0).UInt16(0).UInt16(64).UInt16(64)
            .ToArray();

        // 源矩形 64 宽搬到 dx=-2:目标裁成 0..61,源从列 2 开始。
        var move = new RdpWriter()
            .UInt16(0).UInt16(1)
            .UInt16(0).UInt16(0).UInt16(64).UInt16(64)
            .UInt16(1)
            .UInt16(0xFFFE).UInt16(0)              // −2 的补码
            .ToArray();

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(64).UInt16(64).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(1).UInt16(64).UInt16(64).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(1).UInt16(0).UInt32(64).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdSolidFill, fill),
            GfxCommand(RdpGfxWire.CmdSurfaceToSurface, move),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out var ack));

        var stats = renderer.Stats;
        Assert.Equal(1, stats.SurfaceBlits);       // 关键:没被当 65535 丢掉
        Assert.Equal(0, stats.SurfaceBlitDrops);

        // 目标 surface 在画布 x=64 起:裁后宽 62,即 x=64..125 是红;
        // 126..127 没被碰过,保持画布初值(全 0)。
        var hit = (10 * canvasWidth + 70) * 4;
        Assert.Equal(0xFF, (int)canvas[hit + 2]);
        Assert.Equal(0xFF, (int)canvas[hit + 3]);
        var miss = (10 * canvasWidth + 127) * 4;
        Assert.Equal(0x00, (int)canvas[miss + 2]);
        Assert.Equal(0x00, (int)canvas[miss + 3]);

        Assert.Equal(new GfxRect(0, 0, 126, 64), dirty);
    }

    /// <summary>
    /// 认不出来的命令至少要能说出 id —— 只有一个计数等于没记。
    /// </summary>
    [Fact]
    public void UnknownCommandIsNamed()
    {
        var stats = new RdpGfxRenderStats();
        stats.UnknownCommand(0x0010);

        Assert.Equal(1, stats.UnknownCommands);
        Assert.Contains("0x0010", stats.UnknownNote);
        Assert.Contains("CACHE_IMPORT_OFFER", stats.UnknownNote);
    }

    // ---- 报文拼装(和 RdpGfxSurfaceEdgeTests 同一套写法) ----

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
