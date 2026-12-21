using System;
using System.Collections.Generic;
using System.IO;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// CA_PROGRESSIVE 解码链的回归测试。
///
/// 分两层:
/// 1) <see cref="AllZeroTileDecodesToFullCoefficientSet"/> —— 不依赖任何外部数据的
///    纯逻辑用例,位流是从真机报文里抄下来的一段(4096 个零系数)。
/// 2) 其余用例吃探针落在 artifacts/gfxprobe/gfxdump 里的真机报文。那份抓包不进仓库
///    (artifacts/ 被忽略),所以数据不在时直接跳过 —— 要重抓就:
///    rdpcheck 198.51.100.59 3389 administrator - 1024 768 gfxdump.png 12 gfxdump
///
/// 这里只断言「容器认得全 + 熵解码不截断」;更硬的「把系数重新编码回去和服务端字节
/// 逐字节相同」在探针里(rdpcheck --gfxparse gfxdump),那需要编码器,不放测试工程。
/// </summary>
public class RdpGfxProgressiveTests
{
    private const ushort CmdWireToSurface1 = 0x0001;
    private const ushort CmdWireToSurface2 = 0x0002;

    /// <summary>
    /// 真机里 Cb/Cr 常见的「整块全零」分量:游程 4096 个零 + 尾部 0 padding。
    /// 手算可得:20 个零位(游程分块)→ 终止位 1 → 10 位余数 4 = 总游程 4096,共 31 位。
    /// </summary>
    [Fact]
    public void AllZeroTileDecodesToFullCoefficientSet()
    {
        var data = new byte[] { 0x00, 0x00, 0x08, 0x08, 0x00 };
        var coeffs = new short[RdpGfxProgressive.TileCoefficientCount];

        var produced = RdpRlgr1.Decode(data, coeffs, out var bitsUsed, out var stop);

        Assert.Equal(RdpGfxProgressive.TileCoefficientCount, produced);
        Assert.Equal(RlgrStop.OutputFull, stop);
        Assert.All(coeffs, c => Assert.Equal(0, c));

        // 31 位真内容,余下 9 位是整字节之外的 0 padding。
        Assert.Equal(31, bitsUsed);
    }

    [Fact]
    public void EveryDumpedMessageParses()
    {
        var dump = FindDumpDirectory();
        if (dump is null)
            return;

        var segments = 0;
        foreach (var file in Directory.GetFiles(dump, "msg-*.bin"))
        {
            foreach (var blob in ProgressiveBlobs(File.ReadAllBytes(file)))
            {
                segments++;
                Assert.True(
                    RdpGfxProgressive.TryDescribe(blob, out var text),
                    $"{Path.GetFileName(file)} 结构不完整: {text}");
            }
        }

        Assert.True(segments >= 1, $"{dump} 里一段 CA_PROGRESSIVE 都没找到");
    }

    [Fact]
    public void FirstPassTilesDecodeWithoutTruncation()
    {
        var dump = FindDumpDirectory();
        if (dump is null)
            return;

        var firstTiles = 0;
        var coeffs = new short[RdpGfxProgressive.TileCoefficientCount];

        foreach (var file in Directory.GetFiles(dump, "msg-*.bin"))
        {
            foreach (var blob in ProgressiveBlobs(File.ReadAllBytes(file)))
            {
                foreach (var tile in ReadTiles(blob))
                {
                    // FIRST/SIMPLE 的分量是纯 RLGR1;UPGRADE 走 Simplified-RL,由
                    // RdpProgressiveUpgradeTests 和下面的整链路回放负责。
                    if (tile.Type != RdpGfxProgressive.WbtTileFirst)
                        continue;

                    firstTiles++;
                    DecodeComponent(blob, tile, 0, coeffs);
                    DecodeComponent(blob, tile, 1, coeffs);
                    DecodeComponent(blob, tile, 2, coeffs);
                }
            }
        }

        Assert.True(firstTiles > 0, $"{dump} 里一个 FIRST tile 都没找到");
    }

    /// <summary>
    /// 解一个分量并断言「没截断」:要么凑满 4096,要么游程扫到一半位流用尽
    /// (服务端省略了尾部全零游程,参考解码器同样补零收尾)。其余停止原因都算坏。
    /// </summary>
    private static void DecodeComponent(byte[] blob, RdpGfxProgressive.TileHeader tile, int component, short[] coeffs)
    {
        var start = tile.DataOffset;
        for (var i = 0; i < component; i++)
            start += tile.ComponentLengths[i];

        var data = new ReadOnlySpan<byte>(blob, start, tile.ComponentLengths[component]);
        var produced = RdpRlgr1.Decode(data, coeffs, out _, out var stop);

        Assert.True(
            stop is RlgrStop.OutputFull or RlgrStop.RunTerminator,
            $"tile({tile.XIdx},{tile.YIdx}) 分量 {component} 在码字中途断掉: {stop},只产出 {produced}");

        // 尾部的零系数个数本来就没上界(服务端可以整段不编码),所以这里只要一个粗界;
        // 系数值对不对由探针的回放校验拦(重新编码后和服务端字节逐字节比)。
        Assert.True(produced > 4000, $"tile({tile.XIdx},{tile.YIdx}) 分量 {component} 只产出 {produced}");
    }

    /// <summary>走一遍 region 的 tiles 区,把每个 tile 头读出来。</summary>
    private static List<RdpGfxProgressive.TileHeader> ReadTiles(byte[] blob)
    {
        var tiles = new List<RdpGfxProgressive.TileHeader>();
        var offset = 0;

        while (offset + 6 <= blob.Length)
        {
            var type = (ushort)(blob[offset] | (blob[offset + 1] << 8));
            var length = (int)BitConverter.ToUInt32(blob, offset + 2);
            if (length < 6 || offset + length > blob.Length)
                break;

            if (type == RdpGfxProgressive.WbtRegion && RdpGfxProgressive.TryReadRegion(blob, offset, out var region))
            {
                var p = region.TilesOffset;
                var end = region.TilesOffset + region.TilesLength;
                while (p + 6 <= end)
                {
                    if (!RdpGfxProgressive.TryReadTileHeader(blob, p, out var tile))
                        break;
                    tiles.Add(tile);
                    p += tile.Length;
                }
            }

            offset += length;
        }

        return tiles;
    }

    /// <summary>
    /// 从一条 GFX 报文里挑出 codec 是 CA_PROGRESSIVE 的 WIRE_TO_SURFACE 负载(bitmapData)。
    /// 两种 PDU 的 codecId 都在命令起点 +10,负载起点分别是 +25 / +21。
    /// </summary>
    private static IEnumerable<byte[]> ProgressiveBlobs(byte[] plain)
    {
        var offset = 0;
        while (offset + 8 <= plain.Length)
        {
            var cmd = (ushort)(plain[offset] | (plain[offset + 1] << 8));
            var length = (int)BitConverter.ToUInt32(plain, offset + 4);
            if (length < 8 || offset + length > plain.Length)
                break;

            if (cmd is CmdWireToSurface1 or CmdWireToSurface2)
            {
                var codecId = (ushort)(plain[offset + 10] | (plain[offset + 11] << 8));
                var header = cmd == CmdWireToSurface1 ? 25 : 21;
                var dataLength = (int)BitConverter.ToUInt32(plain, offset + header - 4);

                if (codecId is 0x0009 or 0x000D &&
                    dataLength > 0 &&
                    offset + header + dataLength <= plain.Length)
                {
                    yield return plain.AsSpan(offset + header, dataLength).ToArray();
                }
            }

            offset += length;
        }
    }

    /// <summary>
    /// 只有 LL3 有值、高频全零时,三级反向小波应该把 9×9 的低带铺成整张 64×64 平色。
    /// 这个用例同时钉住两件事:
    /// 1) 子带布局 —— LL3 的起点(4015)/尺寸(81)错一位,结果就不可能是平的;
    /// 2) 色彩换算 —— 2048 是 11.5 定点,除 32 再加 128 偏移,应当正好是 192 灰。
    /// </summary>
    [Fact]
    public void UniformDcReconstructsToFlatGray()
    {
        var coeffs = UniformDcTile(2048);

        // shift = 1 + 0 − 1 = 0,先不叠逆量化,单独验小波。
        var quant = FlatQuant(1);
        var prog = default(RdpProgressivePixel.QuantTable);
        Assert.True(RdpProgressivePixel.TryDequantize(coeffs, quant, prog));

        var bgra = new byte[RdpProgressivePixel.TileSize * 4 * RdpProgressivePixel.TileSize];
        new RdpProgressivePixel.Decoder().RenderCoefficients(
            coeffs, new short[RdpProgressivePixel.CoefficientCount], new short[RdpProgressivePixel.CoefficientCount],
            bgra, RdpProgressivePixel.TileSize * 4);

        foreach (var offset in new[] { 0, bgra.Length - 4 })
        {
            Assert.Equal(192, bgra[offset]);     // B
            Assert.Equal(192, bgra[offset + 1]); // G
            Assert.Equal(192, bgra[offset + 2]); // R
            Assert.Equal(255, bgra[offset + 3]); // A
        }
    }

    /// <summary>
    /// 同一张平色也能从「系数减半 + 移位一位」得到:逆量化的 shift 是两张表相加再减 1。
    /// 这里 quant.LL3 = 2、渐进表全 0 → shift 1,1024 &lt;&lt; 1 又回到 2048。
    /// </summary>
    [Fact]
    public void DequantShiftSumsBothTables()
    {
        var coeffs = UniformDcTile(1024);
        var quant = new RdpProgressivePixel.QuantTable(2, 1, 1, 1, 1, 1, 1, 1, 1, 1);
        Assert.True(RdpProgressivePixel.TryDequantize(coeffs, quant, default));
        Assert.Equal(2048, coeffs[4015]);

        // shift 算成 -1(两张表都当 0)时必须报错,而不是把系数右移。
        Assert.False(RdpProgressivePixel.TryDequantize(UniformDcTile(1024), default, default));
    }

    /// <summary>
    /// 量化表的半字节位序:低半字节在前,而且 HL1 与 LH1 跨在字节 3、4 之间。
    /// 这一组字节是从真机报文里抄下来的那一张(component LL3=6 … HH1=10)。
    /// </summary>
    [Fact]
    public void QuantTableNibbleOrderMatchesCapture()
    {
        var bytes = new byte[] { 0x66, 0x76, 0x88, 0x99, 0xA9 };
        Assert.True(RdpProgressivePixel.QuantTable.TryRead(bytes, out var quant));

        Assert.Equal(6, quant[RdpProgressivePixel.Band.LL3]);
        Assert.Equal(6, quant[RdpProgressivePixel.Band.HL3]);
        Assert.Equal(6, quant[RdpProgressivePixel.Band.LH3]);
        Assert.Equal(7, quant[RdpProgressivePixel.Band.HH3]);
        Assert.Equal(8, quant[RdpProgressivePixel.Band.HL2]);
        Assert.Equal(8, quant[RdpProgressivePixel.Band.LH2]);
        Assert.Equal(9, quant[RdpProgressivePixel.Band.HH2]);
        Assert.Equal(9, quant[RdpProgressivePixel.Band.HL1]);
        Assert.Equal(9, quant[RdpProgressivePixel.Band.LH1]);
        Assert.Equal(10, quant[RdpProgressivePixel.Band.HH1]);
    }

    /// <summary>
    /// 拿真机抓包走完整像素链路:首帧 192 个 FIRST tile 全部解得出来,拼成 1024×768
    /// 之后没有漏掉的 tile,而且颜色分布确实是一张照片(不是一片平色)。
    /// </summary>
    [Fact]
    public void FirstFrameRendersEveryTile()
    {
        var dump = FindDumpDirectory();
        if (dump is null)
            return;

        var decoder = new RdpProgressivePixel.Decoder();
        var tilePixels = new byte[RdpProgressivePixel.TileSize * 4 * RdpProgressivePixel.TileSize];
        var stride = RdpProgressivePixel.TileSize * 4;

        byte[]? canvas = null;
        var width = 0;
        var height = 0;
        var tiles = 0;
        var failures = 0;

        foreach (var file in Directory.GetFiles(dump, "msg-*.bin"))
        {
            foreach (var blob in ProgressiveBlobs(File.ReadAllBytes(file)))
            {
                foreach (var region in ReadRegions(blob))
                {
                    if (canvas is null)
                    {
                        width = region.Rects[0].Width;
                        height = region.Rects[0].Height;
                        canvas = new byte[width * height * 4];
                    }

                    foreach (var tile in ReadTiles(blob, region))
                    {
                        if (tile.Type != RdpGfxProgressive.WbtTileFirst)
                            continue;

                        Assert.True(TryGetQuant(region, tile, out var quantY, out var quantCb, out var quantCr,
                            out var progY, out var progCb, out var progCr), $"tile 量化表索引越界");

                        var yData = blob.AsSpan(tile.DataOffset, tile.ComponentLengths[0]).ToArray();
                        var cbData = blob.AsSpan(tile.DataOffset + tile.ComponentLengths[0], tile.ComponentLengths[1]).ToArray();
                        var crStart = tile.DataOffset + tile.ComponentLengths[0] + tile.ComponentLengths[1];
                        var crData = blob.AsSpan(crStart, tile.ComponentLengths[2]).ToArray();

                        if (!decoder.TryDecodeTile(yData, cbData, crData,
                                quantY, quantCb, quantCr, progY, progCb, progCr, tilePixels, stride))
                        {
                            failures++;
                            continue;
                        }

                        var x = tile.XIdx * RdpProgressivePixel.TileSize;
                        var y = tile.YIdx * RdpProgressivePixel.TileSize;
                        Assert.InRange(x, 0, width - RdpProgressivePixel.TileSize);
                        Assert.InRange(y, 0, height - RdpProgressivePixel.TileSize);

                        for (var row = 0; row < RdpProgressivePixel.TileSize; row++)
                        {
                            Buffer.BlockCopy(tilePixels, row * stride, canvas,
                                ((y + row) * width + x) * 4, stride);
                        }

                        tiles++;
                    }
                }

                // 首帧就是完整重画的那一帧:再多解一帧就会碰到跨帧增量,那是探针的事。
                if (tiles > 0)
                    break;
            }

            if (tiles > 0)
                break;
        }

        if (canvas is null)
            return;

        Assert.Equal(0, failures);
        Assert.True(tiles >= width / RdpProgressivePixel.TileSize * (height / RdpProgressivePixel.TileSize),
            $"只解出 {tiles} 个 tile,铺不满 {width}×{height}");

        // 拼完之后每个像素都应当被 tile 写过:画布初值 alpha=0,tile 写的是 alpha=255。
        // 颜色种类用来区分「真壁纸」和「一片平色」—— 渐变加文字远远不止几百种。
        var colors = new HashSet<int>();
        var untouched = 0;
        for (var i = 0; i < canvas.Length; i += 4)
        {
            if (canvas[i + 3] != 255)
                untouched++;
            colors.Add(canvas[i] | (canvas[i + 1] << 8) | (canvas[i + 2] << 16));
        }

        Assert.Equal(0, untouched);
        Assert.True(colors.Count > 1000, $"只有 {colors.Count} 种颜色,不像一张真桌面");
    }

    /// <summary>
    /// 产品链路整段回放:把抓包里 16 条 GFX 明文按顺序喂给 <see cref="RdpGfxRenderer"/>
    /// (上屏走的就是它),应当解出多帧、576 个 FIRST tile、0 失败,最后一帧把整屏铺满。
    ///
    /// 跟上面那个用例的区别:这里走的是 surface 管理 + 缓存命令 + 脏区合并的全套,
    /// 而不只是把 tile 直接拼到一块画布上。
    ///
    /// 同时钉住 UPGRADE 遍:全都得真精化成功(<see cref="RdpGfxRenderStats.UpgradeRefined"/>),
    /// 而且两个位流都要在字节 padding 内收尾(<see cref="RdpGfxRenderStats.UpgradeNote"/> 为空)。
    /// 后者是最硬的校验 —— 判错「哪些系数走 raw」会让 raw 位流读超或读不够,
    /// 真机首例就报过「raw 剩 −46 位」。
    /// </summary>
    [Fact]
    public void GoldenCaptureReplaysThroughRenderer()
    {
        var dump = FindDumpDirectory();
        if (dump is null)
            return;

        var files = Directory.GetFiles(dump, "msg-*.bin");
        Array.Sort(files, StringComparer.Ordinal);

        const int width = 1024;
        const int height = 768;
        var canvas = new byte[width * height * 4];
        var renderer = new RdpGfxRenderer(canvas, width, height);
        var frames = 0;
        var painted = 0;
        var sawAck = false;

        foreach (var file in files)
        {
            if (!renderer.Process(File.ReadAllBytes(file), out var dirty, out var ack))
                continue;

            frames++;
            sawAck |= ack != 0;

            // 空帧也要回 ack(END_FRAME 到了就算解出一帧),所以脏区可能是空的 ——
            // 只把「真的动了画面」的帧数记下来。
            if (!dirty.IsEmpty)
                painted++;
        }

        var stats = renderer.Stats;
        Assert.True(painted >= 3, $"只上屏了 {painted} 帧(解出 {frames} 帧)");
        Assert.True(sawAck, "一条 FRAME_ACKNOWLEDGE 都发不出去");
        Assert.Equal(0, stats.TileFailures);
        Assert.Equal(0, stats.TileOutOfRange);

        // 抓包是在会话中途掐断的,末尾两条(msg-0015/0016)本身就是半截数据。
        // 渲染器应当把它们计成坏报文然后跳过,而不是把整帧拖垮。
        Assert.InRange(stats.BrokenMessages, 0, 2);
        Assert.True(stats.TilesFirst >= 576, $"只解了 {stats.TilesFirst} 个 FIRST tile");
        Assert.True(stats.TilesUpgrade > 0, "抓包里应该有 UPGRADE 遍的 tile");
        Assert.True(stats.CacheBlits > 0, "抓包里应该有 CACHE_TO_SURFACE");

        // UPGRADE 遍必须真的补上低位,而且两个位流都要刚好收尾。
        Assert.Equal(stats.TilesUpgrade, stats.UpgradeRefined);
        Assert.Equal("", stats.UpgradeNote);

        // 最后一帧应当是一整屏真画面:整块 64×64 瓦片铺满,颜色远不止几种。
        var colors = new HashSet<int>();
        for (var i = 0; i < canvas.Length; i += 4)
            colors.Add(canvas[i] | (canvas[i + 1] << 8) | (canvas[i + 2] << 16));

        Assert.True(colors.Count > 1000, $"只有 {colors.Count} 种颜色,不像一张真桌面");
    }

    /// <summary>
    /// FRAME_ACKNOWLEDGE 的字节形状:16 字节、命令 0x000D、长度含头、帧号在前。
    /// 服务端的待确认帧窗口有限,这条报文发不出去等于让画面自己越走越慢。
    /// </summary>
    [Fact]
    public void FrameAcknowledgeMatchesSpecLayout()
    {
        var ack = RdpGfxWire.BuildFrameAcknowledge(0x11223344, 7);

        // MS-RDPEGFX 2.2.2.13:header(8) + queueDepth(4) + frameId(4) + totalFramesDecoded(4)。
        // queueDepth 这一格漏了就是 16 字节版 —— 真机上服务端收到它直接断链。
        Assert.Equal(20, ack.Length);
        Assert.Equal(RdpGfxWire.CmdFrameAcknowledge, BitConverter.ToUInt16(ack, 0));
        Assert.Equal(0, BitConverter.ToUInt16(ack, 2));
        Assert.Equal(20, (int)BitConverter.ToUInt32(ack, 4));
        Assert.Equal(0u, BitConverter.ToUInt32(ack, 8));
        Assert.Equal(0x11223344u, BitConverter.ToUInt32(ack, 12));
        Assert.Equal(7u, BitConverter.ToUInt32(ack, 16));
    }

    /// <summary>
    /// surface 映射 + 纯色填 + 缓存往返:一条报文里把 16×16 的块填成固定色,
    /// 存进缓存槽再贴到旁边;surface 映射到 y=8,所以结果应当落在画布第 8 行开始的位置。
    /// 顺便钉住 fillPixel 的字节序(线上小端 = 0xAARRGGBB)。
    /// </summary>
    [Fact]
    public void SolidFillAndCachePaintThroughSurfaceMapping()
    {
        const int canvasWidth = 64;
        const int canvasHeight = 32;
        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var renderer = new RdpGfxRenderer(canvas, canvasWidth, canvasHeight);

        var message = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(64).UInt16(16).Byte(0x21).ToArray()),
            // MAP_SURFACE_TO_OUTPUT 的体是 surfaceId(2) + reserved(2) + originX(4) + originY(4)。
            // 别按「x,y 在前」写 —— 那样拼出来的报文自己看着能跑,真报文一上来就把位置读歪了。
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(8).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame,
                new RdpWriter().UInt32(0).UInt32(5).ToArray()),
            GfxCommand(RdpGfxWire.CmdSolidFill,
                new RdpWriter().UInt16(0).UInt32(0xFF203040).UInt16(1)
                    .UInt16(0).UInt16(0).UInt16(16).UInt16(16).ToArray()),
            GfxCommand(RdpGfxWire.CmdSurfaceToCache,
                new RdpWriter().UInt16(0).UInt64(0x1122334455667788UL).UInt16(1)
                    .UInt16(0).UInt16(0).UInt16(16).UInt16(16).ToArray()),
            GfxCommand(RdpGfxWire.CmdCacheToSurface,
                new RdpWriter().UInt16(1).UInt16(0).UInt16(1).UInt16(16).UInt16(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(5).ToArray()));

        Assert.True(renderer.Process(message, out var dirty, out var ack));
        Assert.Equal(5u, ack);
        Assert.Equal(new GfxRect(0, 8, 32, 16), dirty);

        var first = (8 * canvasWidth) * 4;
        Assert.Equal(0x40, (int)canvas[first]);          // B
        Assert.Equal(0x30, (int)canvas[first + 1]);      // G
        Assert.Equal(0x20, (int)canvas[first + 2]);      // R
        Assert.Equal(0xFF, (int)canvas[first + 3]);      // A

        var copied = (8 * canvasWidth + 16) * 4;
        Assert.Equal((int)canvas[first], (int)canvas[copied]);
        Assert.Equal((int)canvas[first + 1], (int)canvas[copied + 1]);
        Assert.Equal((int)canvas[first + 2], (int)canvas[copied + 2]);
        Assert.Equal(1, renderer.Stats.CacheBlits);
    }

    /// <summary>
    /// START_FRAME 和 END_FRAME 经常分在两条报文里(抓包就是这样:msg-0004 只有
    /// START_FRAME + WIRE,END_FRAME 在 msg-0005)。帧状态必须跨报文留着:
    /// 先到的那条不能上屏,END_FRAME 到了才把攒下的脏区推出去。
    /// </summary>
    [Fact]
    public void FrameStateSurvivesAcrossMessages()
    {
        var canvas = new byte[64 * 64 * 4];
        var renderer = new RdpGfxRenderer(canvas, 64, 64);

        var open = Concat(
            GfxCommand(RdpGfxWire.CmdCreateSurface,
                new RdpWriter().UInt16(0).UInt16(64).UInt16(64).Byte(0x21).ToArray()),
            // 未映射到输出的 surface 不上屏,这里补上映射(真实服务端 CREATE 之后必发)。
            GfxCommand(RdpGfxWire.CmdMapSurfaceToOutput,
                new RdpWriter().UInt16(0).UInt16(0).UInt32(0).UInt32(0).ToArray()),
            GfxCommand(RdpGfxWire.CmdStartFrame, new RdpWriter().UInt32(0).UInt32(9).ToArray()),
            GfxCommand(RdpGfxWire.CmdSolidFill,
                new RdpWriter().UInt16(0).UInt32(0xFF102030).UInt16(1)
                    .UInt16(0).UInt16(0).UInt16(64).UInt16(64).ToArray()));

        Assert.False(renderer.Process(open, out _, out _));

        var close = GfxCommand(RdpGfxWire.CmdEndFrame, new RdpWriter().UInt32(9).ToArray());
        Assert.True(renderer.Process(close, out var dirty, out var ack));
        Assert.Equal(9u, ack);
        Assert.Equal(new GfxRect(0, 0, 64, 64), dirty);
        Assert.Equal(1, renderer.Stats.Frames);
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

    /// <summary>LL3 整段填同一个 DC、其余子带全零 —— 反向小波之后应当是一张平色。</summary>
    private static short[] UniformDcTile(int dc)
    {
        var coeffs = new short[RdpProgressivePixel.CoefficientCount];
        for (var i = 4015; i < 4096; i++)
            coeffs[i] = (short)dc;
        return coeffs;
    }

    private static RdpProgressivePixel.QuantTable FlatQuant(int value) =>
        new(value, value, value, value, value, value, value, value, value, value);

    /// <summary>从 region + tile 头里取出三对量化表。</summary>
    private static bool TryGetQuant(
        RdpGfxProgressive.Region region, RdpGfxProgressive.TileHeader tile,
        out RdpProgressivePixel.QuantTable quantY,
        out RdpProgressivePixel.QuantTable quantCb,
        out RdpProgressivePixel.QuantTable quantCr,
        out RdpProgressivePixel.QuantTable progY,
        out RdpProgressivePixel.QuantTable progCb,
        out RdpProgressivePixel.QuantTable progCr)
    {
        quantY = quantCb = quantCr = progY = progCb = progCr = default;

        var q = region.QuantValues;
        if ((tile.QuantY + 1) * 5 > q.Length || (tile.QuantCb + 1) * 5 > q.Length ||
            (tile.QuantCr + 1) * 5 > q.Length)
            return false;

        var p = region.ProgressiveQuantValues;
        if ((tile.ProgressiveQuality + 1) * 16 > p.Length)
            return false;

        var prog = p.AsSpan(tile.ProgressiveQuality * 16, 16);
        return
            RdpProgressivePixel.QuantTable.TryRead(q.AsSpan(tile.QuantY * 5, 5), out quantY) &&
            RdpProgressivePixel.QuantTable.TryRead(q.AsSpan(tile.QuantCb * 5, 5), out quantCb) &&
            RdpProgressivePixel.QuantTable.TryRead(q.AsSpan(tile.QuantCr * 5, 5), out quantCr) &&
            RdpProgressivePixel.QuantTable.TryRead(prog[1..6], out progY) &&
            RdpProgressivePixel.QuantTable.TryRead(prog[6..11], out progCb) &&
            RdpProgressivePixel.QuantTable.TryRead(prog[11..16], out progCr);
    }

    /// <summary>一段 bitmapData 里的所有 REGION。</summary>
    private static List<RdpGfxProgressive.Region> ReadRegions(byte[] blob)
    {
        var regions = new List<RdpGfxProgressive.Region>();
        var offset = 0;
        while (offset + 6 <= blob.Length)
        {
            var type = (ushort)(blob[offset] | (blob[offset + 1] << 8));
            var length = (int)BitConverter.ToUInt32(blob, offset + 2);
            if (length < 6 || offset + length > blob.Length)
                break;

            if (type == RdpGfxProgressive.WbtRegion &&
                RdpGfxProgressive.TryReadRegion(blob, offset, out var region))
                regions.Add(region);

            offset += length;
        }

        return regions;
    }

    /// <summary>一段 bitmapData 里某个 REGION 的 tiles。</summary>
    private static List<RdpGfxProgressive.TileHeader> ReadTiles(byte[] blob, RdpGfxProgressive.Region region)
    {
        var tiles = new List<RdpGfxProgressive.TileHeader>();
        var p = region.TilesOffset;
        var end = region.TilesOffset + region.TilesLength;
        while (p + 6 <= end)
        {
            if (!RdpGfxProgressive.TryReadTileHeader(blob, p, out var tile))
                break;
            tiles.Add(tile);
            p += tile.Length;
        }

        return tiles;
    }

    /// <summary>从测试可执行文件往上找仓库根(认 TalosDesk.csproj),再看抓包目录在不在。</summary>
    private static string? FindDumpDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TalosDesk.csproj")))
            {
                var dump = Path.Combine(dir.FullName, "artifacts", "gfxprobe", "gfxdump");
                return Directory.Exists(dump) ? dump : null;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
