using System;
using System.Collections.Generic;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>
/// MS-RDPEGFX 2.2.4.2「RemoteFX Progressive Codec」的**结构解析器**:只拆容器,
/// 不解像素。用来回答「CA_PROGRESSIVE 的字节我们到底认得全不全」。
///
/// 字节口径(全部按规范,不按猜测):
/// <code>
/// RFX_PROGRESSIVE_DATABLOCK = blockType(2) | blockLen(4) | blockData[]
///   blockLen 含 blockType 与 blockLen 自己,所以下一块在 offset + blockLen。
///   WBT_SYNC 0xCCC0 / WBT_FRAME_BEGIN 0xCCC1 / WBT_FRAME_END 0xCCC2 /
///   WBT_CONTEXT 0xCCC3 / WBT_REGION 0xCCC4 /
///   WBT_TILE_SIMPLE 0xCCC5 / WBT_TILE_PROGRESSIVE_FIRST 0xCCC6 /
///   WBT_TILE_PROGRESSIVE_UPGRADE 0xCCC7
///
/// RFX_PROGRESSIVE_REGION(紧跟 6 字节块头之后):
///   tileSize(1) numRects(2) numQuant(1) numProgQuant(1) flags(1)
///   numTiles(2) tileDataSize(4)
///   rects[numRects] × TS_RFX_RECT(x,y,w,h 各 2 字节)
///   quantVals[numQuant] × RFX_COMPONENT_CODEC_QUANT(5 字节:十个子带各 4 位)
///   quantProgVals[numProgQuant] × RFX_PROGRESSIVE_CODEC_QUANT(16 字节:quality + Y/Cb/Cr 各 5)
///   tiles 区(tileDataSize 字节),里面再是 DATABLOCK 序列
/// </code>
///
/// 三个 tile 头长度不一样,别互相套:
///   TILE_SIMPLE  22 字节 = 6 + quantIdxY/Cb/Cr(3) + xIdx(2) + yIdx(2) + flags(1) + 4×len(8)
///   TILE_FIRST   23 字节 = 同上再加 progressiveQuality(1)
///   TILE_UPGRADE 26 字节 = 6 + 3 + 2 + 2 + progressiveQuality(1) + 6×len(12)
/// </summary>
public static class RdpGfxProgressive
{
    public const ushort WbtSync = 0xCCC0;
    public const ushort WbtFrameBegin = 0xCCC1;
    public const ushort WbtFrameEnd = 0xCCC2;
    public const ushort WbtContext = 0xCCC3;
    public const ushort WbtRegion = 0xCCC4;
    public const ushort WbtTileSimple = 0xCCC5;
    public const ushort WbtTileFirst = 0xCCC6;
    public const ushort WbtTileUpgrade = 0xCCC7;

    /// <summary>DATABLOCK 头长度:blockType(2) + blockLen(4)。</summary>
    private const int BlockHeaderSize = 6;

    /// <summary>REGION 块固定字段:6 字节块头之后的 12 字节。</summary>
    private const int RegionFixedSize = 12;

    /// <summary>TS_RFX_RECT 长度。</summary>
    private const int RectSize = 8;

    /// <summary>RFX_COMPONENT_CODEC_QUANT 长度:十个子带的量化值各 4 位,共 5 字节。</summary>
    private const int ComponentQuantSize = 5;

    /// <summary>
    /// RFX_PROGRESSIVE_CODEC_QUANT 长度:quality(1) + Y/Cb/Cr 各一份 5 字节量化表 = 16。
    /// 这个 16 是实测对出来的 —— 服务端只在部分帧里带这张表,布局能互相校对。
    /// </summary>
    private const int ProgressiveQuantSize = 16;

    public const int TileSimpleHeaderSize = 22;
    public const int TileFirstHeaderSize = 23;
    public const int TileUpgradeHeaderSize = 26;

    /// <summary>一个 64×64 tile、单个分量经三级小波后的系数个数 = 像素数。</summary>
    public const int TileCoefficientCount = 64 * 64;

    /// <summary>一个矩形,单位是像素。</summary>
    public readonly record struct Rect(ushort X, ushort Y, ushort Width, ushort Height);

    /// <summary>
    /// 一个 REGION 块里除 tiles 之外的部分。<see cref="TilesOffset"/> 是 bitmapData 内的绝对偏移;
    /// tiles 区按 DATABLOCK 逐块走,用 <see cref="TryReadTileHeader"/> 读头。
    /// </summary>
    public sealed record Region(
        int TileSize,
        int Flags,
        Rect[] Rects,
        byte[] QuantValues,
        byte[] ProgressiveQuantValues,
        int NumTiles,
        int TilesOffset,
        int TilesLength);

    /// <summary>
    /// 一个 tile 块的头。三种 tile 的字段集合不同,这里统一成
    /// 「共有字段 + 按类型的长度数组」,省得到处 switch。
    /// </summary>
    public readonly record struct TileHeader(
        ushort Type,
        int Offset,
        int Length,
        int QuantY,
        int QuantCb,
        int QuantCr,
        int XIdx,
        int YIdx,
        int Flags,
        int ProgressiveQuality,
        int[] ComponentLengths)
    {
        public int HeaderSize => Type switch
        {
            WbtTileSimple => TileSimpleHeaderSize,
            WbtTileFirst => TileFirstHeaderSize,
            WbtTileUpgrade => TileUpgradeHeaderSize,
            _ => 0,
        };

        /// <summary>第一个分量数据在 bitmapData 内的绝对偏移。</summary>
        public int DataOffset => Offset + HeaderSize;

        /// <summary>各分量长度之和(不含 tail),用来核对头长度猜得对不对。</summary>
        public int ComponentTotal
        {
            get
            {
                var total = 0;
                foreach (var len in ComponentLengths)
                    total += len;
                return total;
            }
        }
    }

    /// <summary>
    /// 走一遍整段 CA_PROGRESSIVE 的 bitmapData,把块序列和每个 region 的关键数字报出来。
    ///
    /// 返回 false 表示走到不认识的块类型或长度越界 —— 那说明还有没认全的字段,
    /// 这本身就是结论的一部分,所以原文照报而不是抛异常。
    /// </summary>
    public static bool TryDescribe(byte[] bitmapData, out string text)
    {
        var lines = new List<string>();
        var offset = 0;
        var ok = true;

        while (offset + BlockHeaderSize <= bitmapData.Length)
        {
            var type = ReadUInt16(bitmapData, offset);
            // blockLen 紧跟 blockType,也就是 +2 —— 不是 +4。写错一位会把相邻字段当成长度。
            var length = (int)ReadUInt32(bitmapData, offset + 2);

            if (length < BlockHeaderSize || offset + length > bitmapData.Length)
            {
                lines.Add($"{BlockName(type)}/{length} 越界(只剩 {bitmapData.Length - offset} 字节)");
                ok = false;
                break;
            }

            switch (type)
            {
                case WbtSync:
                    lines.Add(length >= 12
                        ? $"SYNC/{length} magic=0x{ReadUInt32(bitmapData, offset + 6):X8} version=0x{ReadUInt16(bitmapData, offset + 10):X4}"
                        : $"SYNC/{length} 过短");
                    break;

                case WbtContext:
                    lines.Add(length >= 10
                        ? $"CONTEXT/{length} ctxId={bitmapData[offset + 6]} tileSize={ReadUInt16(bitmapData, offset + 7)} properties=0x{bitmapData[offset + 9]:X2}"
                        : $"CONTEXT/{length} 过短");
                    break;

                case WbtFrameBegin:
                    lines.Add(length >= 12
                        ? $"FRAME_BEGIN/{length} frameIdx={ReadUInt32(bitmapData, offset + 6)} numRegions={ReadUInt16(bitmapData, offset + 10)}"
                        : $"FRAME_BEGIN/{length} 过短");
                    break;

                case WbtFrameEnd:
                    lines.Add($"FRAME_END/{length}");
                    break;

                case WbtRegion:
                    lines.Add(DescribeRegion(bitmapData, offset, ref ok));
                    break;

                case WbtTileSimple:
                case WbtTileFirst:
                case WbtTileUpgrade:
                    // 正常情况下 tile 只会出现在 REGION 的 tiles 区里,这里出现说明走偏了。
                    lines.Add($"{BlockName(type)}/{length} 出现在 region 之外");
                    ok = false;
                    break;

                default:
                    lines.Add($"未知块 0x{type:X4}/{length}");
                    ok = false;
                    break;
            }

            offset += length;
        }

        if (ok && offset != bitmapData.Length)
        {
            lines.Add($"尾巴 {bitmapData.Length - offset} 字节");
            ok = false;
        }

        text = lines.Count == 0 ? $"空数据({bitmapData.Length} 字节)" : string.Join(" | ", lines);
        return ok;
    }

    /// <summary>拆一个 REGION 块。字段自洽性检查失败时返回 false。</summary>
    public static bool TryReadRegion(ReadOnlySpan<byte> data, int offset, out Region region)
    {
        region = null!;
        var body = offset + BlockHeaderSize;
        if (body + RegionFixedSize > data.Length)
            return false;

        var length = (int)ReadUInt32(data, offset + 2);
        var end = offset + length;
        if (length < BlockHeaderSize + RegionFixedSize || end > data.Length)
            return false;

        var tileSize = data[body];
        var numRects = ReadUInt16(data, body + 1);
        var numQuant = data[body + 3];
        var numProgQuant = data[body + 4];
        var flags = data[body + 5];
        var numTiles = ReadUInt16(data, body + 6);
        var tileDataSize = (int)ReadUInt32(data, body + 8);

        var cursor = body + RegionFixedSize;
        var rectsEnd = cursor + numRects * RectSize;
        var quantEnd = rectsEnd + numQuant * ComponentQuantSize;
        var progQuantEnd = quantEnd + numProgQuant * ProgressiveQuantSize;

        // tiles 区的位置另从块尾倒推,两边对不上就说明布局还有没认全的字段。
        var tilesStart = end - tileDataSize;
        if (numTiles == 0 || rectsEnd > end || tilesStart > end || progQuantEnd != tilesStart)
            return false;

        var rects = new Rect[numRects];
        for (var i = 0; i < numRects; i++)
        {
            var r = cursor + i * RectSize;
            rects[i] = new Rect(
                ReadUInt16(data, r),
                ReadUInt16(data, r + 2),
                ReadUInt16(data, r + 4),
                ReadUInt16(data, r + 6));
        }

        region = new Region(
            tileSize,
            flags,
            rects,
            data.Slice(rectsEnd, numQuant * ComponentQuantSize).ToArray(),
            data.Slice(quantEnd, numProgQuant * ProgressiveQuantSize).ToArray(),
            numTiles,
            tilesStart,
            tileDataSize);
        return true;
    }

    /// <summary>读一个 tile 块的头。长度或类型不对时返回 false。</summary>
    public static bool TryReadTileHeader(ReadOnlySpan<byte> data, int offset, out TileHeader header)
    {
        header = default;
        if (offset + BlockHeaderSize > data.Length)
            return false;

        var type = ReadUInt16(data, offset);
        var length = (int)ReadUInt32(data, offset + 2);
        var headerSize = type switch
        {
            WbtTileSimple => TileSimpleHeaderSize,
            WbtTileFirst => TileFirstHeaderSize,
            WbtTileUpgrade => TileUpgradeHeaderSize,
            _ => 0,
        };

        if (headerSize == 0 || length < headerSize || offset + length > data.Length)
            return false;

        var p = offset + BlockHeaderSize;
        var quantY = data[p];
        var quantCb = data[p + 1];
        var quantCr = data[p + 2];
        var xIdx = ReadUInt16(data, p + 3);
        var yIdx = ReadUInt16(data, p + 5);

        int flags;
        int quality;
        int[] lengths;

        if (type == WbtTileUpgrade)
        {
            quality = data[p + 7];
            lengths =
            [
                ReadUInt16(data, p + 8),
                ReadUInt16(data, p + 10),
                ReadUInt16(data, p + 12),
                ReadUInt16(data, p + 14),
                ReadUInt16(data, p + 16),
                ReadUInt16(data, p + 18),
            ];
            flags = 0;
        }
        else
        {
            flags = data[p + 7];
            // SIMPLE 的头里没有 quality 字节 —— 参考实现直接当 0xFF(满精度、渐进表全零)
            // 走同一条首遍解码路径,所以这里得跟着补成 0xFF,不能拿 0 去索引渐进量化表。
            quality = type == WbtTileFirst ? data[p + 8] : 0xFF;
            var lens = type == WbtTileFirst ? p + 9 : p + 8;
            lengths =
            [
                ReadUInt16(data, lens),
                ReadUInt16(data, lens + 2),
                ReadUInt16(data, lens + 4),
                ReadUInt16(data, lens + 6),
            ];
        }

        var total = 0;
        foreach (var len in lengths)
            total += len;
        if (headerSize + total > length)
            return false;

        header = new TileHeader(
            type, offset, length, quantY, quantCb, quantCr, xIdx, yIdx, flags, quality, lengths);
        return true;
    }

    /// <summary>拆一个 REGION 块并描述它:矩形、两张量化表、以及 tiles 区里每个 tile 的头。</summary>
    private static string DescribeRegion(byte[] data, int offset, ref bool ok)
    {
        var length = (int)ReadUInt32(data, offset + 2);
        if (!TryReadRegion(data, offset, out var region))
        {
            ok = false;
            return $"REGION/{length} 字段自洽性不符";
        }

        var text = new StringBuilder();
        text.Append($"REGION/{length} tileSize={region.TileSize} rects={region.Rects.Length} " +
            $"tiles={region.NumTiles} tileData={region.TilesLength} " +
            $"quant={region.QuantValues.Length / ComponentQuantSize} " +
            $"progQuant={region.ProgressiveQuantValues.Length / ProgressiveQuantSize} " +
            $"flags=0x{region.Flags:X2}");

        // 第一张 progressive 量化表首字节是 quality(0–100),能看出当前帧处在哪一档精化。
        if (region.ProgressiveQuantValues.Length > 0)
            text.Append($" quality={region.ProgressiveQuantValues[0]}");

        // 第一张分量量化表首字节的低 4 位是 LL3,拿它看量级是否落在 0–15。
        if (region.QuantValues.Length > 0)
            text.Append($" LL3={region.QuantValues[0] & 0x0F}");

        var rectText = new StringBuilder();
        foreach (var r in region.Rects)
        {
            if (rectText.Length > 0)
                rectText.Append(',');
            rectText.Append($"{r.X},{r.Y} {r.Width}x{r.Height}");
        }

        if (rectText.Length > 0)
            text.Append($" 矩形[{rectText}]");

        // 走 tiles 区。
        var counts = new SortedDictionary<ushort, int>();
        var sum = 0;
        var p = region.TilesOffset;
        var end = region.TilesOffset + region.TilesLength;
        var tileOk = true;

        while (p + BlockHeaderSize <= end)
        {
            if (!TryReadTileHeader(data, p, out var header))
            {
                tileOk = false;
                break;
            }

            counts[header.Type] = counts.GetValueOrDefault(header.Type) + 1;
            sum += header.Length;
            p += header.Length;
        }

        foreach (var (type, count) in counts)
            text.Append($" {count}个{BlockName(type)}");
        text.Append($" 长度和={sum}");

        if (!tileOk || sum != region.TilesLength)
        {
            text.Append("(与 tileData 不符)");
            ok = false;
        }

        return text.ToString();
    }

    /// <summary>块名,日志和测试都用它,免得各处各写一份。</summary>
    public static string BlockName(ushort type) => type switch
    {
        WbtSync => "WBT_SYNC",
        WbtFrameBegin => "WBT_FRAME_BEGIN",
        WbtFrameEnd => "WBT_FRAME_END",
        WbtContext => "WBT_CONTEXT",
        WbtRegion => "WBT_REGION",
        WbtTileSimple => "WBT_TILE_SIMPLE",
        WbtTileFirst => "WBT_TILE_FIRST",
        WbtTileUpgrade => "WBT_TILE_UPGRADE",
        _ => $"0x{type:X4}",
    };

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
}
