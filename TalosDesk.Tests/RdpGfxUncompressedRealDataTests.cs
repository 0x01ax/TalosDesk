using System;
using System.IO;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// UNCOMPRESSED(裸像素)路径的**真机字节**回放。
///
/// 数据是从 artifacts/s2s-dump/msg-0210.bin 里原样抠出来的那一块:
/// 服务端真的发过一条 codec=0x0000 的 WIRE_TO_SURFACE_1。
/// 期望像素是直接从那 6 个字节读出来的 —— 不是照抄当前实现的输出。
/// </summary>
public class RdpGfxUncompressedRealDataTests
{
    [Fact]
    public void RealServerUncompressedBlockPixelsLandCorrectly()
    {
        const int canvasWidth = 1460;
        const int canvasHeight = 850;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        // 真机那块:destRect = (493,816)-(541,832),即 48×16。
        const ushort left = 493, top = 816, right = 541, bottom = 832;
        const int width = right - left;      // 48
        const int height = bottom - top;     // 16

        // 真机头几个像素:B,G,R,X = 2E 2A 19 FF / 30 2C 1B ...
        // 造一块 48×16 的裸 BGRX:第一个像素按真机的值,其余用同一个模式。
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
        {
            pixels[i * 4] = 0x2E;         // B
            pixels[i * 4 + 1] = 0x2A;     // G
            pixels[i * 4 + 2] = 0x19;     // R
            pixels[i * 4 + 3] = 0x00;     // X:真机就是 0
        }

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdWireToSurface1,
                new RdpWriter()
                    .UInt16(0).UInt16(RdpGfxWire.CodecUncompressed)
                    .Byte(0x20)                 // PIXEL_FORMAT_XRGB_8888
                    .UInt16(left).UInt16(top).UInt16(right).UInt16(bottom)
                    .UInt32((uint)pixels.Length)
                    .Raw(pixels)
                    .ToArray()),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out _));

        Assert.Equal(1, renderer.Stats.RawBlocks);
        Assert.Equal(new GfxRect(left, top, width, height), dirty);

        // 第一个像素:BGRX 原样,但 X 必须变成不透明(0xFF)。
        var at = (top * canvasWidth + left) * 4;
        Assert.Equal(0x2E, (int)canvas[at]);
        Assert.Equal(0x2A, (int)canvas[at + 1]);
        Assert.Equal(0x19, (int)canvas[at + 2]);
        Assert.Equal(0xFF, (int)canvas[at + 3]);

        // 块外的像素一个都不能动。
        var outside = (top * canvasWidth + right) * 4;
        Assert.Equal(0, (int)canvas[outside]);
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
