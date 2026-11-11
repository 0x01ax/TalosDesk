using System;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// surface 的边界与像素格式口径。
///
/// 两条都是「桌面尺寸不凑整 / 服务端不填 alpha」时才会露头的坑,
/// 而它们表现出来都是用户眼里的**黑块**,所以单独钉住。
/// </summary>
public class RdpGfxSurfaceEdgeTests
{
    /// <summary>
    /// 桌面 1460×850 不是 64 的整数倍:最后一列只露 52px、最后一行只露 18px。
    ///
    /// 以前 <c>BlitTile</c> 要求整块 64×64 完全落在 surface 内,于是这种边界 tile 被整块丢掉
    /// (1460×850 每帧丢 23 + 14 − 1 = 36 块,统计里「越界」每帧 +36),
    /// 右边一条 52px、底下一条 18px 永远是黑的。现在必须裁着贴。
    /// </summary>
    [Fact]
    public void BorderTileAtRightAndBottomEdgeIsClippedNotDropped()
    {
        const int canvasWidth = 1460;
        const int canvasHeight = 850;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        // 最后一列、最后一行:22×64 = 1408,13×64 = 832,整块会伸到 1472×896 —— 都在 surface 外。
        var region = SingleTileRegion(xIdx: 22, yIdx: 13);
        Assert.True(RdpGfxProgressive.TryReadRegion(region, 0, out var parsed), "region 自洽性(拼报文的手误)");
        Assert.Equal(1, parsed.NumTiles);

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdWireToSurface1, WireToSurface1(
                surface: 0, codec: RdpGfxWire.CodecProgressive, 0, 0, canvasWidth, canvasHeight,
                data: region)),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out var ack));
        Assert.Equal(1u, ack);

        var stats = renderer.Stats;
        Assert.Equal(0, stats.TileFailures);
        Assert.Equal(0, stats.TileOutOfRange);   // 关键:边界 tile 不算「越界丢弃」
        Assert.Equal(1, stats.TilesFirst);

        // 脏区必须被裁成 52×18,而不是 64×64(那会写到画布外/别处)。
        Assert.Equal(new GfxRect(1408, 832, canvasWidth - 1408, canvasHeight - 832), dirty);

        // 系数全零 → 三段 YCbCr 都落在 128,也就是中灰。初始像素是纯黑,所以「不是 0」就证明真画上了。
        var edge = ((canvasHeight - 1) * canvasWidth + (canvasWidth - 1)) * 4;
        Assert.Equal(128, (int)canvas[edge]);
        Assert.Equal(128, (int)canvas[edge + 1]);
        Assert.Equal(128, (int)canvas[edge + 2]);

        // 裁掉的部分不能溢出到下一行(行首 0 号像素仍是它自己的值,不是这块 tile 的内容)。
        var nextRowStart = (832 * canvasWidth) * 4;
        Assert.Equal(0, (int)canvas[nextRowStart]);
    }

    /// <summary>
    /// SOLID_FILL 的 fillPixel 高字节是「没用」的:实测服务端发的是 0x00FF0000 / 0x00000000。
    /// 照抄 alpha 就成了全透明,Bgra32 上屏时透过 alpha 合成露出底色(黑)。必须当不透明处理。
    /// </summary>
    [Fact]
    public void SolidFillIgnoresAlphaByte()
    {
        var surface = new RdpGfxSurface(0, 4, 4);
        surface.Fill(0x00FF0000, new GfxRect(0, 0, 4, 4));

        for (var i = 0; i < 4 * 4 * 4; i += 4)
        {
            Assert.Equal(0x00, (int)surface.Pixels[i]);     // B
            Assert.Equal(0x00, (int)surface.Pixels[i + 1]); // G
            Assert.Equal(0xFF, (int)surface.Pixels[i + 2]); // R
            Assert.Equal(0xFF, (int)surface.Pixels[i + 3]); // A:fillPixel 里是 0,但不该照抄
        }
    }

    /// <summary>
    /// 8 个 tile 的 region 正好踩中并行阈值(count >= 8 走 Parallel.For):
    /// 每个 tile 拿自己线程的临时缓冲,统计与脏区由串行段合并。
    /// 少解一块、解花一块、脏区漏一块,都是并行改造坏了的证据。
    /// </summary>
    [Fact]
    public void EightTileRegionDecodesCompletely()
    {
        const int canvasWidth = 200;   // 网格 4×2 = 8 tile,最后一列只露 8px
        const int canvasHeight = 100;  // 最后一行只露 36px
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        var region = EightTileRegion();
        Assert.True(RdpGfxProgressive.TryReadRegion(region, 0, out var parsed), "region 自洽性(拼报文的手误)");
        Assert.Equal(8, parsed.NumTiles);

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(canvasWidth).UInt16(canvasHeight).Byte(0x21).ToArray()),
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(1).ToArray()),
            GfxCommand(RdpGfxWire.CmdWireToSurface1, WireToSurface1(
                surface: 0, codec: RdpGfxWire.CodecProgressive, 0, 0, canvasWidth, canvasHeight,
                data: region)),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(1).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out var ack));

        var stats = renderer.Stats;
        Assert.Equal(8, stats.TilesFirst);
        Assert.Equal(0, stats.TileFailures);
        Assert.Equal(0, stats.TileOutOfRange);

        // 八块的并集就是整幅画面(边界 tile 裁完也要进脏区)。
        Assert.Equal(new GfxRect(0, 0, canvasWidth, canvasHeight), dirty);

        // 每块 tile 的中心都是中灰(零系数 → YCbCr 全 128),包括右下角那块边界 tile。
        foreach (var (px, py) in new[] { (10, 10), (100, 10), (196, 10), (10, 90), (196, 90) })
        {
            var i = (py * canvasWidth + px) * 4;
            Assert.Equal(128, (int)canvas[i]);
            Assert.Equal(128, (int)canvas[i + 1]);
            Assert.Equal(128, (int)canvas[i + 2]);
            Assert.Equal(0xFF, (int)canvas[i + 3]);
        }
    }

    // ---- 报文拼装 ----

    /// <summary>
    /// 一段只含一个 CA_PROGRESSIVE FIRST tile 的 bitmapData。三段分量都是「4096 个零系数」,
    /// 量化表全零、quality=0xFF(满精度,不用渐进量化表)—— 解出来是一块中灰。
    /// </summary>
    private static byte[] SingleTileRegion(int xIdx, int yIdx)
    {
        var zero = new byte[] { 0x00, 0x00, 0x08, 0x08, 0x00 };

        var tile = new RdpWriter()
            .UInt16(RdpGfxProgressive.WbtTileFirst)
            // 块的 length 包含 6 字节块头,而 TileFirstHeaderSize(23) 已经把块头算进去了。
            .UInt32((uint)(RdpGfxProgressive.TileFirstHeaderSize + (zero.Length * 3)))
            .Byte(0).Byte(0).Byte(0)                       // quantIdxY/Cb/Cr
            .UInt16((ushort)xIdx).UInt16((ushort)yIdx)     // 绝对 tile 索引
            .Byte(0)                                       // flags:首遍,不是增量
            .Byte(0xFF)                                    // progressiveQuality:满精度
            .UInt16((ushort)zero.Length).UInt16((ushort)zero.Length)
            .UInt16((ushort)zero.Length).UInt16(0)
            .Raw(zero).Raw(zero).Raw(zero)
            .ToArray();

        var body = new RdpWriter()
            .Byte(64)                                      // tileSize
            .UInt16(1)                                     // numRects
            .Byte(1)                                       // numQuant
            .Byte(0)                                       // numProgQuant
            .Byte(0)                                       // flags
            .UInt16(1)                                     // numTiles
            .UInt32((uint)tile.Length)                     // tileDataSize
            .UInt16((ushort)(xIdx * 64)).UInt16((ushort)(yIdx * 64))
            .UInt16(64).UInt16(64)                         // 一个 64×64 矩形(只作几何说明)
            .Raw(new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11 })   // 全 1 的分量量化表:shift = 1+0−1 = 0,正好等于「不放大」
            .Raw(tile)
            .ToArray();

        return new RdpWriter()
            .UInt16(RdpGfxProgressive.WbtRegion)
            .UInt32((uint)(6 + body.Length))
            .Raw(body)
            .ToArray();
    }

    /// <summary>4×2 = 8 个 FIRST tile(零系数 → 中灰),拼成一个 region。</summary>
    private static byte[] EightTileRegion()
    {
        var tiles = Array.Empty<byte>();
        for (var yIdx = 0; yIdx < 2; yIdx++)
            for (var xIdx = 0; xIdx < 4; xIdx++)
                tiles = Concat(tiles, FirstTile(xIdx, yIdx));

        var body = new RdpWriter()
            .Byte(64)                                      // tileSize
            .UInt16(1)                                     // numRects
            .Byte(1)                                       // numQuant
            .Byte(0)                                       // numProgQuant
            .Byte(0)                                       // flags
            .UInt16(8)                                     // numTiles
            .UInt32((uint)tiles.Length)                    // tileDataSize
            .UInt16(0).UInt16(0).UInt16(200).UInt16(100)   // 几何说明矩形
            .Raw(new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11 })
            .Raw(tiles)
            .ToArray();

        return new RdpWriter()
            .UInt16(RdpGfxProgressive.WbtRegion)
            .UInt32((uint)(6 + body.Length))
            .Raw(body)
            .ToArray();
    }

    /// <summary>一个零系数的 FIRST tile(解出来是中灰)。</summary>
    private static byte[] FirstTile(int xIdx, int yIdx)
    {
        var zero = new byte[] { 0x00, 0x00, 0x08, 0x08, 0x00 };

        return new RdpWriter()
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
    }

    /// <summary>WIRE_TO_SURFACE_PDU_1:surfaceId(2) codecId(2) pixelFormat(1) destRect(8) len(4)。</summary>
    private static byte[] WireToSurface1(
        ushort surface, ushort codec, ushort left, ushort top, ushort right, ushort bottom, byte[] data) =>
        new RdpWriter()
            .UInt16(surface)
            .UInt16(codec)
            .Byte(0x21)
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
