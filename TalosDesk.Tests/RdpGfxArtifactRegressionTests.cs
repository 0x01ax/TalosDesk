using System;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 截图里两处毛病的回归:
/// 1) 右键菜单关掉后留一块发白残留 —— ALPHACODEC(0x000C)以前直接 SkipCodec,
///    阴影区停在旧 alpha 上;现在必须消费掉并计 AlphaBlocks。
/// 2) 记事本里一块黑 —— 以前精化层按外包围盒提交,两块不相邻 tile 之间的缝隙
///    会被顺带拷走(黑缝);现在直接写 Pixels、只并 tile 自己的矩形,缝隙不动。
/// 3) MAP_SURFACE_TO_SCALED_OUTPUT(0x0017)以前是未知命令,surface 一直没映射。
/// </summary>
public class RdpGfxArtifactRegressionTests
{
    [Fact]
    public void AlphaCodecBlockIsConsumedNotSkipped()
    {
        Assert.True(RdpAlphaCodec.TryDecompress(
            new byte[] { 0x4C, 0x41, 0x00, 0x00, 0x80, 0x90 },
            2, 1, out var alpha, out var note));
        Assert.Equal(new byte[] { 0x80, 0x90 }, alpha);

        // RLE: (0xAA × 3)
        Assert.True(RdpAlphaCodec.TryDecompress(
            new byte[] { 0x4C, 0x41, 0x01, 0x00, 0xAA, 0x03 },
            3, 1, out alpha, out note));
        Assert.Equal(new byte[] { 0xAA, 0xAA, 0xAA }, alpha);

        // 坏流:铺不满
        Assert.False(RdpAlphaCodec.TryDecompress(
            new byte[] { 0x4C, 0x41, 0x00, 0x00, 0x80 },
            2, 1, out _, out note));
        Assert.Contains("只剩", note);
    }

    [Fact]
    public void AlphaWireToSurfaceMarksDirtyWithoutSkippedCodec()
    {
        const int w = 64, h = 64;
        var canvas = new byte[w * h * 4];
        var renderer = new RdpGfxRenderer(canvas, w, h);

        var alphaStream = new byte[] { 0x4C, 0x41, 0x00, 0x00, 0x7F, 0x7F, 0x7F, 0x7F };
        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(w).UInt16(h).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdWireToSurface1,
                new RdpWriter()
                    .UInt16(0).UInt16(RdpGfxWire.CodecAlpha)
                    .Byte(0x20)
                    .UInt16(0).UInt16(0).UInt16(2).UInt16(2)
                    .UInt32((uint)alphaStream.Length)
                    .Raw(alphaStream)
                    .ToArray()),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out _));
        Assert.Equal(1, renderer.Stats.AlphaBlocks);
        Assert.Equal(0, renderer.Stats.AlphaFailures);
        Assert.Equal(0, renderer.Stats.OtherCodecs);
        Assert.Equal(new GfxRect(0, 0, 2, 2), dirty);
    }

    [Fact]
    public void ScaledOutputMapsSurfaceLikePlainOutput()
    {
        const int w = 128, h = 64;
        var canvas = new byte[w * h * 4];
        var renderer = new RdpGfxRenderer(canvas, w, h);

        var fill = new RdpWriter()
            .UInt16(0).UInt32(0x00FF0000).UInt16(1)
            .UInt16(0).UInt16(0).UInt16(64).UInt16(64)
            .ToArray();

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(64).UInt16(64).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToScaledOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0)
                    .UInt32(64).UInt32(64).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdSolidFill, fill),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out _));
        Assert.Equal(0, renderer.Stats.UnknownCommands);
        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);

        var at = (10 * w + 10) * 4;
        Assert.Equal(0xFF, (int)canvas[at + 2]);
    }

    [Fact]
    public void MapSurfaceToWindowIsConsumedNotUnknown()
    {
        const int w = 64, h = 64;
        var canvas = new byte[w * h * 4];
        var renderer = new RdpGfxRenderer(canvas, w, h);

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(64).UInt16(64).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToWindow,
                new RdpWriter().UInt16(0)
                    .UInt32(0x78).UInt32(0x56).UInt32(64).UInt32(64).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        Assert.True(renderer.Process(message, out _, out _));
        Assert.Equal(0, renderer.Stats.UnknownCommands);
    }

    [Fact]
    public void DisjointTilesDoNotPaintTheGapBetweenThem()
    {
        var surface = new RdpGfxSurface(0, 192, 64);

        // tile(0,0) 写成红色,tile(2,0) 写成绿色,中间 tile(1,0) 一直是初始黑。
        var red = new byte[64 * 64 * 4];
        var green = new byte[64 * 64 * 4];
        for (var i = 0; i < red.Length; i += 4)
        {
            red[i + 2] = 0xFF; red[i + 3] = 0xFF;
            green[i + 1] = 0xFF; green[i + 3] = 0xFF;
        }

        surface.BlitBgra(red, 64, 64, 0, 0);
        surface.BlitBgra(green, 64, 64, 128, 0);

        // 脏区必须是两块 tile 的并(外包围盒也一样大),但关键是缝隙像素没被动过:
        // 缝隙 tile(1,0) 必须是初始不透明黑,而不是被拷成红/绿。
        var gap = (32 * 192 + 96) * 4;
        Assert.Equal(0x00, surface.Pixels[gap]);
        Assert.Equal(0x00, surface.Pixels[gap + 1]);
        Assert.Equal(0x00, surface.Pixels[gap + 2]);
        Assert.Equal(0xFF, surface.Pixels[gap + 3]);
    }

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
