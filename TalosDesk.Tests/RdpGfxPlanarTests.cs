using System;
using System.Collections.Generic;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// PLANAR(0x000A)进 GFX 渲染器这条线的回归测试。
///
/// 线上的字节就是 RDP6_BITMAP_STREAM(MS-RDPEGDI 2.2.2.5.1),和老的 RDP 位图路径
/// 同一种格式,所以这里钉的是两件事:
///
/// 1. <see cref="RdpPlanarDecoder"/> 认得服务端真正发的那种流 —— 第一个用例的字节形状
///    是从真机探针里抄下来的(64×64、513 字节、每行两个控制字节);
/// 2. GFX 那层把 destRect 当尺寸、把解出来的 BGRA 贴到正确位置 —— 别的用例。
///
/// 真机上服务端只用 CA_PROGRESSIVE,PLANAR 一个块都没发过,所以这里没有能回放的真报文。
///
/// 【不能和其他类并行跑】<see cref="RdpPlanarDecoder"/> 的 LastStop / LastBytesConsumed /
/// LastPlanes 是进程级静态字段,解完就得马上断言;并行跑会被别的用例覆写,
/// 报出来的是一个「值不对但代码没错」的假失败。它们和 RdpBitmapDecodeTests 同属一族,放同一个集合里串行。
/// </summary>
[Collection("RdpPlanarDecoder 诊断字段")]
public class RdpGfxPlanarTests
{
    private const ushort CodecPlanar = 0x000A;

    /// <summary>
    /// 真机那种「每行两个控制字节」的纯色平面:0xF2 = 游程 32+15 = 47,0x11 = 游程 16+1 = 17,
    /// 一行正好 64 个像素、占 2 字节。四个平面各 64 行 → 4×128 字节,加 1 字节头 = 513。
    ///
    /// 这份数字和探针落在 tools/rdp-check/planar.txt 里的完全一致:
    /// 「消费 513/513 字节、4 个平面、纯色、首值 0、整块黑」。
    /// </summary>
    [Fact]
    public void ServerShapedStreamDecodesToOpaqueBlack()
    {
        var stream = ServerShapedStream(64, 64);

        Assert.Equal(513, stream.Length);
        Assert.True(RdpPlanarDecoder.TryDecompress(stream, 64, 64, out var bgra), RdpPlanarDecoder.LastStop);
        Assert.Equal(513, RdpPlanarDecoder.LastBytesConsumed);
        Assert.Equal(4, RdpPlanarDecoder.LastPlanes.Length);

        // 整块黑、不透明。alpha 平面照抄的话会是全 0(服务端就是不填这一层),
        // 所以这里同时钉住「alpha 一律当不透明」这条。
        for (var i = 0; i < 64 * 64 * 4; i += 4)
        {
            Assert.Equal(0, bgra[i]);
            Assert.Equal(0, bgra[i + 1]);
            Assert.Equal(0, bgra[i + 2]);
            Assert.Equal(0xFF, bgra[i + 3]);
        }
    }

    /// <summary>
    /// RLE=0(原始平面)时平面的落料顺序是 Alpha、R、G、B,输出是 BGRA。
    /// 顺便钉住「RLE=0 末尾那 1 字节 Pad」—— 少算它下一块就会整体错一位。
    /// </summary>
    [Fact]
    public void RawStreamMapsPlaneOrderToBgra()
    {
        var stream = RawStream(2, 2, alpha: 0x11, r: 0x10, g: 0x20, b: 0x30);

        Assert.True(RdpPlanarDecoder.TryDecompress(stream, 2, 2, out var bgra), RdpPlanarDecoder.LastStop);

        // 1 头 + 4 平面 × 4 像素 + 1 Pad。
        Assert.Equal(18, RdpPlanarDecoder.LastBytesConsumed);
        for (var i = 0; i < 2 * 2 * 4; i += 4)
        {
            Assert.Equal(0x30, bgra[i]);     // B
            Assert.Equal(0x20, bgra[i + 1]); // G
            Assert.Equal(0x10, bgra[i + 2]); // R
            Assert.Equal(0xFF, bgra[i + 3]); // A:平面里的 0x11 不用
        }
    }

    /// <summary>
    /// 端到端:WIRE_TO_SURFACE_1 + PLANAR 一块 4×4 贴到表面 (2,3)。
    ///
    /// destRect 是 RECT16(left,top,right,bottom),尺寸得减出来 —— 按 w,h 读会贴错位置,
    /// 这也正是这块最容错的一处。
    /// </summary>
    [Fact]
    public void PlanarBlockPaintsThroughWireToSurface()
    {
        const int canvasWidth = 16;
        const int canvasHeight = 16;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            // 未映射到输出的 surface 不上屏,这里补上映射(真实服务端 CREATE 之后必发)。
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdWireToSurface1, WireToSurface1(
                surface: 0, codec: CodecPlanar, left: 2, top: 3, right: 6, bottom: 7,
                data: RawStream(4, 4, alpha: 0xFF, r: 0x40, g: 0x50, b: 0x60))),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out var ack));
        Assert.Equal(1u, ack);
        Assert.Equal(new GfxRect(2, 3, 4, 4), dirty);

        var stats = renderer.Stats;
        Assert.Equal(1, stats.PlanarBlocks);
        Assert.Equal(0, stats.PlanarFailures);
        Assert.Equal("", stats.PlanarNote);

        // 别的编码一律不该被算进来。
        Assert.Equal(0, stats.OtherCodecs);
        Assert.Equal("", stats.OtherNote);

        var corner = (3 * canvasWidth + 2) * 4;
        Assert.Equal(0x60, canvas[corner]);
        Assert.Equal(0x50, canvas[corner + 1]);
        Assert.Equal(0x40, canvas[corner + 2]);
        Assert.Equal(0xFF, canvas[corner + 3]);

        // 矩形外一个像素都不能动(画布初值 alpha=0)。
        Assert.Equal(0, canvas[((3 * canvasWidth) + 1) * 4 + 3]);
        Assert.Equal(0, canvas[((7 * canvasWidth) + 2) * 4 + 3]);
    }

    /// <summary>
    /// 解不开时必须整块不贴、并且留下原因 —— 宁可少一块,也不能把半成品抄上屏。
    /// </summary>
    [Fact]
    public void TruncatedPlanarBlockIsCountedNotPainted()
    {
        const int canvasWidth = 8;
        const int canvasHeight = 8;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        // 原始流砍掉最后一个平面:格式认得出来,数据不够。
        var full = RawStream(4, 4, alpha: 0xFF, r: 1, g: 2, b: 3);
        var truncated = full.AsSpan(0, full.Length - 4 - 1).ToArray();

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdWireToSurface1, WireToSurface1(
                surface: 0, codec: CodecPlanar, left: 0, top: 0, right: 4, bottom: 4, data: truncated)),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(2).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out _));
        Assert.True(dirty.IsEmpty);

        var stats = renderer.Stats;
        Assert.Equal(0, stats.PlanarBlocks);
        Assert.Equal(1, stats.PlanarFailures);
        Assert.NotEqual("", stats.PlanarNote);
        Assert.Contains("4x4", stats.PlanarNote);

        // 一个像素都不该被写。
        Assert.Equal(0, canvas[3]);
    }

    /// <summary>
    /// 还没解的编码必须报出名字:AVC420 现在只计数,但统计里要能直接看出缺的是哪一类,
    /// 否则「其它编码=1」和「服务端根本没发」分不清。
    /// </summary>
    [Fact]
    public void Avc420IsCountedByName()
    {
        var canvas = new byte[8 * 8 * 4];
        var renderer = new RdpGfxRenderer(canvas, 8, 8);

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(8).UInt16(8).Byte(0x21).ToArray()),
            // PDU_2 没有 destRect,AVC 自己带几何;这里只要有几条合法字节让它走到分派。
            GfxCommand(RdpGfxWire.CmdWireToSurface2,
                new RdpWriter().UInt16(0).UInt16(RdpGfxWire.CodecAvc420).UInt32(1)
                    .Byte(0x21).UInt32(4).Raw(new byte[] { 1, 2, 3, 4 }).ToArray()),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(3).ToArray()));

        Assert.True(renderer.Process(message, out _, out _));

        var stats = renderer.Stats;
        Assert.Equal(1, stats.OtherCodecs);
        Assert.Equal("AVC420×1", stats.OtherNote);
        Assert.Contains("未解编码: AVC420×1", stats.ToString());
    }

    /// <summary>
    /// 服务端真正发的那种流:四个平面都是「0xF2 0x11」重复到行尾,值全 0。
    /// </summary>
    private static byte[] ServerShapedStream(int width, int height)
    {
        // 一行 64 个像素 = 游程 47 + 游程 17。
        if (width != 64)
            throw new ArgumentOutOfRangeException(nameof(width), "这个形状是照着 64 宽的行长的");

        var stream = new List<byte>(1 + 4 * height * 2) { 0x10 }; // RLE=1,带 alpha 平面
        for (var plane = 0; plane < 4; plane++)
        {
            for (var y = 0; y < height; y++)
            {
                stream.Add(0xF2);
                stream.Add(0x11);
            }
        }

        return stream.ToArray();
    }

    /// <summary>
    /// RLE=0 的原始流:头(0x00 = ARGB + 不带 RLE + 有 alpha 平面)+ 四个平面 + 1 字节 Pad。
    /// </summary>
    private static byte[] RawStream(int width, int height, byte alpha, byte r, byte g, byte b)
    {
        var plane = width * height;
        var stream = new byte[1 + plane * 4 + 1];
        stream[0] = 0x00;

        Array.Fill(stream, alpha, 1, plane);
        Array.Fill(stream, r, 1 + plane, plane);
        Array.Fill(stream, g, 1 + plane * 2, plane);
        Array.Fill(stream, b, 1 + plane * 3, plane);

        // 最后一字节保持 0:那就是 RLE=0 时的 Pad。
        return stream;
    }

    /// <summary>
    /// WIRE_TO_SURFACE_1 的体:surfaceId(2) codecId(2) pixelFormat(1) destRect(8) len(4) data。
    /// </summary>
    private static byte[] WireToSurface1(
        ushort surface, ushort codec, ushort left, ushort top, ushort right, ushort bottom, byte[] data) =>
        new RdpWriter()
            .UInt16(surface)
            .UInt16(codec)
            .Byte(0x21)              // BGRX,和真机 CREATE_SURFACE 的一样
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
