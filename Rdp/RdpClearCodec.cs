using System;
using System.Collections.Generic;

namespace TalosDesk.Rdp;

/// <summary>
/// ClearCodec(MS-RDPEGFX 2.2.4.1)解压。三层叠加,后一层盖前一层:
/// <list type="number">
/// <item>残差层(residual):整块 RGB 游程,铺满矩形;</item>
/// <item>条带层(bands):若干水平条,每条是「背景色 + 一排竖条(vBar)」,竖条带缓存;</item>
/// <item>子编码层(subcodec):一块块子矩形,子编码可以是裸 BGR / NSCodec / RLEX。</item>
/// </list>
///
/// 外层口径:
/// <code>
/// CLEARCODEC_BITMAP_STREAM = flags(1) | seqNumber(1) | [glyphIndex(2)] | compositePayload
/// flags: 0x01 GLYPH_INDEX(带 glyphIndex) / 0x02 GLYPH_HIT(整块取自字形缓存) / 0x04 CACHE_RESET
/// compositePayload       = residualByteCount(4) | bandsByteCount(4) | subcodecByteCount(4) | 三段数据
/// </code>
///
/// 这台服务端实测三种层都用:有的块只有 subcodec(NSCodec),有的块只有 residual+bands
/// (纯色文本条),所以三层都得实现,少一层就有一类矩形缺角。
///
/// 缓存语义按规范和 FreeRDP clear.c 对读:vBar 有「完整条带」与「短条带」两套存储,
/// 各带一个环形游标;CACHE_RESET 只把游标归零、不清像素。glyph 缓存按索引存整块位图。
/// </summary>
public sealed class RdpClearCodec
{
    private const byte FlagGlyphIndex = 0x01;
    private const byte FlagGlyphHit = 0x02;
    private const byte FlagCacheReset = 0x04;

    /// <summary>完整 vBar 存储的环长(15 位索引)。</summary>
    private const int VBarSlots = 32768;

    /// <summary>短 vBar 存储的环长(14 位索引)。</summary>
    private const int ShortVBarSlots = 16384;

    /// <summary>条带最大高度(MS-RDPEGFX 规定,超过就是不认识的流)。</summary>
    private const int MaxBandHeight = 52;

    /// <summary>字形缓存上限(服务端下发的索引是 16 位,规范实现按 4000 个槽做)。</summary>
    private const int GlyphSlots = 4000;

    private static readonly byte[] LowMasks = [0x00, 0x01, 0x03, 0x07, 0x0F, 0x1F, 0x3F, 0x7F, 0xFF];

    /// <summary>一个 vBar 条目的像素(BGRA)与像素数。</summary>
    private sealed class VBarEntry
    {
        public byte[] Pixels { get; init; } = [];

        public int Count { get; init; }
    }

    private sealed record GlyphEntry(int Width, int Height, byte[] Bgra);

    private readonly Dictionary<int, VBarEntry> _vBars = [];
    private readonly Dictionary<int, VBarEntry> _shortVBars = [];
    private readonly Dictionary<int, GlyphEntry> _glyphs = [];
    private readonly RdpNscCodec _nsc = new();

    private int _vBarCursor;
    private int _shortVBarCursor;
    private byte _sequence;

    /// <summary>收到的块数。</summary>
    public int Blocks { get; private set; }

    /// <summary>seqNumber 与预期不符的次数(只统计,不中断 —— 丢一条不该把整路作废)。</summary>
    public int SequenceGaps { get; private set; }

    /// <summary>字形缓存命中的次数。</summary>
    public int GlyphHits { get; private set; }

    /// <summary>
    /// 解一块 CLEARCODEC_BITMAP_STREAM。成功时 <paramref name="bgra"/> 是 width×height 的
    /// BGRA(行距 width×4);失败时 <paramref name="note"/> 说卡在哪一层。
    /// </summary>
    public bool TryDecompress(
        ReadOnlySpan<byte> blob, int width, int height, out byte[] bgra, out string note)
    {
        bgra = [];
        note = "";
        Blocks++;

        if (width <= 0 || height <= 0)
        {
            note = $"尺寸非法 {width}x{height}";
            return false;
        }

        if (blob.Length < 2)
        {
            note = $"数据只有 {blob.Length} 字节";
            return false;
        }

        var flags = blob[0];
        var sequence = blob[1];
        if (sequence != _sequence)
            SequenceGaps++;

        _sequence = (byte)(sequence + 1);

        if ((flags & FlagCacheReset) != 0)
        {
            // 只清游标,不清像素 —— 规范如此,缓存条目本身还能被旧索引取到。
            _vBarCursor = 0;
            _shortVBarCursor = 0;
        }

        var offset = 2;
        var glyphIndex = -1;
        if ((flags & FlagGlyphIndex) != 0)
        {
            if (offset + 2 > blob.Length)
            {
                note = "glyphIndex 被截断";
                return false;
            }

            glyphIndex = ReadUInt16(blob, offset);
            offset += 2;
        }

        // 字形命中:整块直接取缓存,后面没有组合负载。FreeRDP 只按「行宽相同、像素够用」判,
        // 这里同样允许缓存块比目标高(它按目标宽取前 height 行)。
        if ((flags & FlagGlyphHit) != 0 && glyphIndex >= 0 &&
            _glyphs.TryGetValue(glyphIndex, out var glyph) &&
            glyph.Width == width && glyph.Height >= height)
        {
            bgra = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
                Buffer.BlockCopy(glyph.Bgra, y * glyph.Width * 4, bgra, y * width * 4, width * 4);

            GlyphHits++;
            return true;
        }

        if (offset + 12 > blob.Length)
        {
            note = $"组合负载头被截断(还剩 {blob.Length - offset} 字节)";
            return false;
        }

        var residualBytes = (int)ReadUInt32(blob, offset);
        var bandsBytes = (int)ReadUInt32(blob, offset + 4);
        var subcodecBytes = (int)ReadUInt32(blob, offset + 8);
        offset += 12;

        if (residualBytes < 0 || bandsBytes < 0 || subcodecBytes < 0 ||
            offset + residualBytes + bandsBytes + subcodecBytes > blob.Length)
        {
            note = $"三段声明 {residualBytes}/{bandsBytes}/{subcodecBytes} 超过剩余 {blob.Length - offset} 字节";
            return false;
        }

        var pixels = new byte[width * height * 4];
        FillAlpha(pixels);

        var residualStart = offset;
        var bandsStart = residualStart + residualBytes;
        var subcodecStart = bandsStart + bandsBytes;

        if (residualBytes > 0 &&
            !ApplyResidual(blob.Slice(residualStart, residualBytes), pixels, width, height, out note))
            return false;

        if (bandsBytes > 0 &&
            !ApplyBands(blob.Slice(bandsStart, bandsBytes), pixels, width, height, out note))
            return false;

        if (subcodecBytes > 0 &&
            !ApplySubcodecs(blob.Slice(subcodecStart, subcodecBytes), pixels, width, height, out note))
            return false;

        if ((flags & FlagGlyphIndex) != 0 && glyphIndex >= 0 && glyphIndex < GlyphSlots)
            _glyphs[glyphIndex] = new GlyphEntry(width, height, (byte[])pixels.Clone());

        bgra = pixels;
        return true;
    }

    /// <summary>
    /// 只走一遍结构、不解像素。给探针用:回答「这块里到底有哪几层、子编码是什么」。
    /// 失败也把已经看出来的部分报出来,不抛异常。
    /// </summary>
    public static string Describe(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 2)
            return $"过短({blob.Length} 字节)";

        var flags = blob[0];
        var text = $"flags=0x{flags:X2} seq={blob[1]}";
        if ((flags & FlagCacheReset) != 0)
            text += " RESET";

        var offset = 2;
        if ((flags & FlagGlyphIndex) != 0 && offset + 2 <= blob.Length)
        {
            text += $" glyph={ReadUInt16(blob, offset)}";
            offset += 2;
        }

        if (offset + 12 > blob.Length)
            return text + " 组合负载头缺失";

        var residual = (int)ReadUInt32(blob, offset);
        var bands = (int)ReadUInt32(blob, offset + 4);
        var subcodec = (int)ReadUInt32(blob, offset + 8);
        offset += 12;

        text += $" 残差={residual} 条带={bands} 子编码={subcodec}";

        if (subcodec > 0 && offset + residual + bands + 13 <= blob.Length)
        {
            var at = offset + residual + bands;
            text += $" 子={ReadUInt16(blob, at + 4)}x{ReadUInt16(blob, at + 6)}" +
                $" id={blob[at + 12]} 字节={ReadUInt32(blob, at + 8)}";
        }

        return text;
    }

    /// <summary>
    /// 残差层:一串 RGB 游程,必须正好铺满 width×height 个像素(规范要求,缺一个都算坏流)。
    /// </summary>
    private static bool ApplyResidual(
        ReadOnlySpan<byte> data, byte[] dst, int width, int height, out string note)
    {
        note = "";
        var count = width * height;
        var pixel = 0;
        var offset = 0;

        while (offset < data.Length)
        {
            if (offset + 4 > data.Length)
            {
                note = $"残差游程头被截断(@{offset}/{data.Length})";
                return false;
            }

            var b = data[offset];
            var g = data[offset + 1];
            var r = data[offset + 2];
            int run = data[offset + 3];
            offset += 4;

            // 游程字段是三级逃逸:0xFF 说明真长度在下一个 16 位里,0xFFFF 再往下读 32 位。
            if (run == 0xFF)
            {
                if (offset + 2 > data.Length)
                {
                    note = "残差 16 位游程被截断";
                    return false;
                }

                run = ReadUInt16(data, offset);
                offset += 2;

                if (run == 0xFFFF)
                {
                    if (offset + 4 > data.Length)
                    {
                        note = "残差 32 位游程被截断";
                        return false;
                    }

                    run = (int)ReadUInt32(data, offset);
                    offset += 4;
                }
            }

            if (pixel + run > count)
            {
                note = $"残差游程 {run} 越界(已有 {pixel}/{count})";
                return false;
            }

            FillPixels(dst, pixel, run, b, g, r);
            pixel += run;
        }

        if (pixel != count)
        {
            note = $"残差只铺了 {pixel}/{count} 像素";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 条带层。每个条带 = 背景色 + (xEnd-xStart+1) 个竖条,每个竖条覆盖条带整高。
    /// 竖条头是 16/24 位混合的:先读 16 位,bit15=1 是完整缓存命中;
    /// 否则 bit14 决定是「短条缓存命中」(再读 1 字节 yOn) 还是「短条缓存缺失」(6 位 yOff)。
    /// </summary>
    private bool ApplyBands(
        ReadOnlySpan<byte> data, byte[] dst, int width, int height, out string note)
    {
        note = "";
        var offset = 0;

        while (offset < data.Length)
        {
            if (offset + 11 > data.Length)
            {
                note = $"条带头被截断(@{offset}/{data.Length})";
                return false;
            }

            int xStart = ReadUInt16(data, offset);
            int xEnd = ReadUInt16(data, offset + 2);
            int yStart = ReadUInt16(data, offset + 4);
            int yEnd = ReadUInt16(data, offset + 6);
            byte cb = data[offset + 8];
            byte cg = data[offset + 9];
            byte cr = data[offset + 10];
            offset += 11;

            if (xEnd < xStart || yEnd < yStart)
            {
                note = $"条带坐标反了 x={xStart}..{xEnd} y={yStart}..{yEnd}";
                return false;
            }

            var bandHeight = yEnd - yStart + 1;
            if (bandHeight > MaxBandHeight)
            {
                note = $"条带高 {bandHeight} 超过 {MaxBandHeight}";
                return false;
            }

            var bars = xEnd - xStart + 1;
            for (var i = 0; i < bars; i++)
            {
                if (offset + 2 > data.Length)
                {
                    note = $"竖条头被截断(第 {i}/{bars} 条)";
                    return false;
                }

                var header = ReadUInt16(data, offset);
                offset += 2;

                var yOn = 0;
                var shortCount = 0;
                ReadOnlySpan<byte> shortPixels = default;
                VBarEntry? cached = null;
                var refresh = false;

                if ((header & 0xC000) == 0x4000)
                {
                    // SHORT_VBAR_CACHE_HIT:14 位索引 + x=01,后面再跟 1 字节 yOn。
                    var index = header & 0x3FFF;
                    if (offset + 1 > data.Length)
                    {
                        note = "短条 yOn 被截断";
                        return false;
                    }

                    yOn = data[offset++];
                    if (_shortVBars.TryGetValue(index, out var entry))
                    {
                        shortPixels = entry.Pixels;
                        shortCount = entry.Count;
                    }

                    refresh = true;
                }
                else if ((header & 0xC000) == 0)
                {
                    // SHORT_VBAR_CACHE_MISS:yOn(8) + yOff(6) + x=00,后跟 3×(yOff-yOn) 字节。
                    yOn = header & 0xFF;
                    var yOff = (header >> 8) & 0x3F;
                    if (yOff < yOn)
                    {
                        note = $"短条 yOff {yOff} < yOn {yOn}";
                        return false;
                    }

                    shortCount = yOff - yOn;
                    if (shortCount > MaxBandHeight)
                    {
                        note = $"短条长 {shortCount} 超过 {MaxBandHeight}";
                        return false;
                    }

                    if (offset + shortCount * 3 > data.Length)
                    {
                        note = "短条像素被截断";
                        return false;
                    }

                    var pixels = new byte[shortCount * 4];
                    for (var p = 0; p < shortCount; p++)
                    {
                        pixels[p * 4] = data[offset++];
                        pixels[p * 4 + 1] = data[offset++];
                        pixels[p * 4 + 2] = data[offset++];
                        pixels[p * 4 + 3] = 0xFF;
                    }

                    _shortVBars[_shortVBarCursor] =
                        new VBarEntry { Pixels = pixels, Count = shortCount };
                    _shortVBarCursor = (_shortVBarCursor + 1) % ShortVBarSlots;
                    shortPixels = pixels;
                    refresh = true;
                }
                else if ((header & 0x8000) != 0)
                {
                    // VBAR_CACHE_HIT:15 位索引,整条直接取缓存。
                    // 取不到(例如 RESET 之后又引用了旧索引)时 FreeRDP 拿一条全零的假条带顶上,
                    // 这里同样补一条不透明黑,别把上一帧的像素留在屏幕上。
                    var index = header & 0x7FFF;
                    if (!_vBars.TryGetValue(index, out cached))
                    {
                        var blank = new byte[bandHeight * 4];
                        for (var y = 0; y < bandHeight; y++)
                            blank[y * 4 + 3] = 0xFF;

                        cached = new VBarEntry { Pixels = blank, Count = bandHeight };
                    }
                }
                else
                {
                    note = $"竖条头 0x{header:X4} 不认识";
                    return false;
                }

                if (refresh)
                {
                    // 无论命中还是缺失,都要按「背景 → 短条 → 背景」把整条补出来,
                    // 再作为一条新的完整竖条入环(规范 3.3.1.10/3.3.1.11 的游标语义)。
                    var pixels = new byte[bandHeight * 4];
                    var valid = Math.Min(shortCount, bandHeight - Math.Min(yOn, bandHeight));
                    for (var y = 0; y < bandHeight; y++)
                    {
                        var target = y * 4;
                        pixels[target + 3] = 0xFF;

                        if (y >= yOn && y < yOn + valid && shortPixels.Length >= (y - yOn + 1) * 4)
                        {
                            var source = (y - yOn) * 4;
                            pixels[target] = shortPixels[source];
                            pixels[target + 1] = shortPixels[source + 1];
                            pixels[target + 2] = shortPixels[source + 2];
                        }
                        else
                        {
                            pixels[target] = cb;
                            pixels[target + 1] = cg;
                            pixels[target + 2] = cr;
                        }
                    }

                    cached = new VBarEntry { Pixels = pixels, Count = bandHeight };
                    _vBars[_vBarCursor] = cached;
                    _vBarCursor = (_vBarCursor + 1) % VBarSlots;
                }

                if (cached is null)
                    continue;

                BlitBar(dst, width, height, xStart + i, yStart, cached);
            }
        }

        return true;
    }

    /// <summary>把一个竖条画成一列像素。缓存长度和条带高不一致时按小的来,不越界。</summary>
    private static void BlitBar(byte[] dst, int width, int height, int x, int yStart, VBarEntry bar)
    {
        if (x < 0 || x >= width)
            return;

        var rows = Math.Min(bar.Count, height - yStart);
        for (var y = 0; y < rows; y++)
        {
            var source = y * 4;
            var target = ((yStart + y) * width + x) * 4;
            dst[target] = bar.Pixels[source];
            dst[target + 1] = bar.Pixels[source + 1];
            dst[target + 2] = bar.Pixels[source + 2];
        }
    }

    /// <summary>子编码层:一串子矩形,每个自带位置、尺寸、编码方式和字节数。</summary>
    private bool ApplySubcodecs(
        ReadOnlySpan<byte> data, byte[] dst, int width, int height, out string note)
    {
        note = "";
        var offset = 0;

        while (offset < data.Length)
        {
            if (offset + 13 > data.Length)
            {
                note = $"子编码头被截断(@{offset}/{data.Length})";
                return false;
            }

            int xStart = ReadUInt16(data, offset);
            int yStart = ReadUInt16(data, offset + 2);
            int blockWidth = ReadUInt16(data, offset + 4);
            int blockHeight = ReadUInt16(data, offset + 6);
            var byteCount = (int)ReadUInt32(data, offset + 8);
            var codec = data[offset + 12];
            offset += 13;

            if (byteCount < 0 || offset + byteCount > data.Length)
            {
                note = $"子编码声明 {byteCount} 字节,只剩 {data.Length - offset}";
                return false;
            }

            if (blockWidth <= 0 || blockHeight <= 0 || xStart + blockWidth > width ||
                yStart + blockHeight > height)
            {
                note = $"子编码块 {blockWidth}x{blockHeight}@{xStart},{yStart} 超出 {width}x{height}";
                return false;
            }

            var body = data.Slice(offset, byteCount);
            switch (codec)
            {
                case 0x00:
                    if (byteCount != blockWidth * blockHeight * 3)
                    {
                        note = $"裸块长度 {byteCount} != {blockWidth}x{blockHeight}x3";
                        return false;
                    }

                    BlitRaw(body, dst, width, height, xStart, yStart, blockWidth, blockHeight);
                    break;

                case 0x01:
                {
                    var block = new byte[blockWidth * blockHeight * 4];
                    if (!_nsc.TryDecompress(body, blockWidth, blockHeight, block, out var why))
                    {
                        note = $"子编码 NSCodec {blockWidth}x{blockHeight}: {why}";
                        return false;
                    }

                    BlitBgra(block, dst, width, height, xStart, yStart, blockWidth, blockHeight);
                    break;
                }

                case 0x02:
                    if (!ApplyRlex(body, dst, width, height, xStart, yStart, blockWidth, blockHeight,
                            out note))
                        return false;
                    break;

                default:
                    note = $"子编码 id=0x{codec:X2} 不认识";
                    return false;
            }

            offset += byteCount;
        }

        return true;
    }

    /// <summary>裸块:每像素 B,G,R 三字节,自左上到右下。</summary>
    private static void BlitRaw(
        ReadOnlySpan<byte> body, byte[] dst, int width, int height,
        int xStart, int yStart, int blockWidth, int blockHeight)
    {
        for (var y = 0; y < blockHeight; y++)
        {
            var source = y * blockWidth * 3;
            var target = ((yStart + y) * width + xStart) * 4;
            for (var x = 0; x < blockWidth; x++, source += 3, target += 4)
            {
                dst[target] = body[source];
                dst[target + 1] = body[source + 1];
                dst[target + 2] = body[source + 2];
                dst[target + 3] = 0xFF;
            }
        }
    }

    private static void BlitBgra(
        ReadOnlySpan<byte> block, byte[] dst, int width, int height,
        int xStart, int yStart, int blockWidth, int blockHeight)
    {
        for (var y = 0; y < blockHeight; y++)
            block.Slice(y * blockWidth * 4, blockWidth * 4)
                .CopyTo(dst.AsSpan(((yStart + y) * width + xStart) * 4));
    }

    /// <summary>
    /// RLEX:调色板 + 「游程 + 渐变」两段式。一个 segment 先重复起点色 runLength 次,
    /// 再把 startIndex..stopIndex 之间的调色板颜色逐像素铺开。
    /// </summary>
    private static bool ApplyRlex(
        ReadOnlySpan<byte> data, byte[] dst, int width, int height,
        int xStart, int yStart, int blockWidth, int blockHeight, out string note)
    {
        note = "";
        if (data.Length < 1)
        {
            note = "RLEX 没有调色板计数";
            return false;
        }

        int paletteCount = data[0];
        if (paletteCount is < 1 or > 0x7F)
        {
            note = $"调色板 {paletteCount} 个越界";
            return false;
        }

        var offset = 1 + paletteCount * 3;
        if (offset > data.Length)
        {
            note = "RLEX 调色板被截断";
            return false;
        }

        var palette = new uint[paletteCount];
        for (var i = 0; i < paletteCount; i++)
        {
            var at = 1 + i * 3;
            palette[i] = 0xFF000000u | ((uint)data[at + 2] << 16) | ((uint)data[at + 1] << 8) | data[at];
        }

        var bits = Log2Floor(paletteCount - 1) + 1;
        var total = blockWidth * blockHeight;
        var pixel = 0;
        var x = 0;
        var y = 0;

        while (offset < data.Length)
        {
            if (offset + 2 > data.Length)
            {
                note = $"RLEX 段头被截断(@{offset}/{data.Length})";
                return false;
            }

            var packed = data[offset];
            int run = data[offset + 1];
            offset += 2;

            var suiteDepth = (packed >> bits) & LowMasks[8 - bits];
            var stopIndex = packed & LowMasks[bits];
            var startIndex = stopIndex - suiteDepth;

            if (run >= 0xFF)
            {
                if (offset + 2 > data.Length)
                {
                    note = "RLEX 16 位游程被截断";
                    return false;
                }

                run = ReadUInt16(data, offset);
                offset += 2;

                if (run >= 0xFFFF)
                {
                    if (offset + 4 > data.Length)
                    {
                        note = "RLEX 32 位游程被截断";
                        return false;
                    }

                    run = (int)ReadUInt32(data, offset);
                    offset += 4;
                }
            }

            if (startIndex < 0 || startIndex >= paletteCount || stopIndex >= paletteCount)
            {
                note = $"RLEX 索引 {startIndex}..{stopIndex} 超出调色板 {paletteCount}";
                return false;
            }

            if (pixel + run + suiteDepth + 1 > total)
            {
                note = $"RLEX 像素 {pixel}+{run}+{suiteDepth + 1} 超过 {total}";
                return false;
            }

            for (var i = 0; i < run; i++)
                WritePixel(dst, width, xStart, yStart, blockWidth, ref x, ref y, palette[startIndex]);
            pixel += run;

            var index = startIndex;
            for (var i = 0; i <= suiteDepth; i++)
            {
                WritePixel(dst, width, xStart, yStart, blockWidth, ref x, ref y, palette[index]);
                index++;
            }

            pixel += suiteDepth + 1;
        }

        if (pixel != total)
        {
            note = $"RLEX 只铺了 {pixel}/{total} 像素";
            return false;
        }

        return true;
    }

    private static void WritePixel(
        byte[] dst, int width, int xStart, int yStart, int blockWidth,
        ref int x, ref int y, uint argb)
    {
        var target = ((yStart + y) * width + xStart + x) * 4;
        dst[target] = (byte)argb;
        dst[target + 1] = (byte)(argb >> 8);
        dst[target + 2] = (byte)(argb >> 16);
        dst[target + 3] = 0xFF;

        if (++x < blockWidth)
            return;

        x = 0;
        y++;
    }

    private static void FillPixels(byte[] dst, int pixel, int count, byte b, byte g, byte r)
    {
        var offset = pixel * 4;
        for (var i = 0; i < count; i++, offset += 4)
        {
            dst[offset] = b;
            dst[offset + 1] = g;
            dst[offset + 2] = r;
            dst[offset + 3] = 0xFF;
        }
    }

    private static void FillAlpha(byte[] dst)
    {
        for (var i = 3; i < dst.Length; i += 4)
            dst[i] = 0xFF;
    }

    private static int Log2Floor(int value)
    {
        var result = 0;
        while (value > 1)
        {
            value >>= 1;
            result++;
        }

        return result;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
}
