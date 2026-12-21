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
/// 【为什么直接写目标表面】按 FreeRDP clear.c 的口径:解码器写的就是 surface 自己的像素
/// (行距 = 表面宽×4),没有被任何一层覆盖到的像素保持表面原样。旧实现先解到一块独立的
/// 全黑临时缓冲再整块贴回,既多一次拷贝/分配,又会把「块内没覆盖到的旧内容」整片刷黑;
/// 在带透明叠加/窗口开关的场景下那些没覆盖的边角就是残留的花块/窗口水印。
///
/// 缓存语义按规范和 FreeRDP clear.c 逐条对齐:vBar 有「完整条带」与「短条带」两套存储,
/// 各带一个环形游标;CACHE_RESET 只把游标归零、不清像素。glyph 缓存按索引存整块位图,
/// 容量只增不减,命中判据是「目标像素数 ≤ 缓存历史最大像素数」。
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

    /// <summary>单个字形块允许的最大像素数(FreeRDP 的上限护栏)。</summary>
    private const int MaxGlyphPixels = 1024 * 1024;

    private static readonly byte[] LowMasks = [0x00, 0x01, 0x03, 0x07, 0x0F, 0x1F, 0x3F, 0x7F, 0xFF];

    /// <summary>一个 vBar 条目的像素(BGRA)、分配像素数(Size)与当前有效像素数(Count)。</summary>
    private sealed class VBarEntry
    {
        public byte[] Pixels = [];
        public int Size;
        public int Count;
    }

    /// <summary>一个字形槽:像素(BGRA,紧凑排列)、分配像素数(Size)与历史最大像素数(Count)。</summary>
    private sealed class GlyphEntry
    {
        public byte[] Pixels = [];
        public int Size;
        public int Count;
    }

    private readonly Dictionary<int, VBarEntry> _vBars = [];
    private readonly Dictionary<int, VBarEntry> _shortVBars = [];
    private readonly Dictionary<int, GlyphEntry> _glyphs = [];
    private readonly RdpNscCodec _nsc = new();

    /// <summary>残差层临时缓冲(一整块 ClearCodec 矩形的 BGRA)。按需扩容,复用。</summary>
    private byte[] _residualBuffer = [];

    /// <summary>NSCodec 子编码的临时输出缓冲。按需扩容,复用。</summary>
    private byte[] _nscBuffer = [];

    private int _vBarCursor;
    private int _shortVBarCursor;
    private byte _sequence;

    /// <summary>收到的块数。</summary>
    public int Blocks { get; private set; }

    /// <summary>seqNumber 与预期不符的次数(FreeRDP 口径:不连续即整块失败)。</summary>
    public int SequenceGaps { get; private set; }

    /// <summary>字形缓存命中的次数。</summary>
    public int GlyphHits { get; private set; }

    /// <summary>
    /// 解一块 CLEARCODEC_BITMAP_STREAM,直接写进目标表面。
    ///
    /// <paramref name="dst"/> 是整块表面(行距 <paramref name="dstWidth"/>×4),
    /// ClearCodec 矩形落在 (<paramref name="dstX"/>,<paramref name="dstY"/>)
    /// 起 <paramref name="width"/>×<paramref name="height"/>。未覆盖到的像素保持原样。
    /// 失败时 <paramref name="note"/> 说卡在哪一层。
    /// </summary>
    public bool TryDecompress(
        ReadOnlySpan<byte> blob, byte[] dst, int dstWidth, int dstHeight,
        int dstX, int dstY, int width, int height, out string note)
    {
        note = "";
        Blocks++;

        if (dst is null || dstWidth <= 0 || dstHeight <= 0 ||
            dst.Length < (long)dstWidth * dstHeight * 4)
        {
            note = $"目标表面非法 {dstWidth}x{dstHeight}(缓冲 {dst?.Length ?? 0} 字节)";
            return false;
        }

        if (width <= 0 || height <= 0 || width > 0xFFFF || height > 0xFFFF ||
            (long)width * height > 16L * 1024 * 1024)
        {
            note = $"尺寸非法 {width}x{height}";
            return false;
        }

        if (dstX < 0 || dstY < 0 || dstX > dstWidth || dstY > dstHeight)
        {
            note = $"目标原点 {dstX},{dstY} 超出表面 {dstWidth}x{dstHeight}";
            return false;
        }

        if (blob.Length < 2)
        {
            note = $"数据只有 {blob.Length} 字节";
            return false;
        }

        var flags = blob[0];
        var sequence = blob[1];

        // FreeRDP 口径:首块把非零 seq 当起点;之后必须严格 +1,不连续整块失败
        // (失败时不推进预期 seq,下一块若仍对不上会继续报,这正是抓坏流的证据)。
        if (_sequence == 0 && sequence != 0)
            _sequence = sequence;
        if (sequence != _sequence)
        {
            SequenceGaps++;
            note = $"seq 不连续(收到 {sequence},预期 {_sequence})";
            return false;
        }

        _sequence = (byte)(sequence + 1);

        if ((flags & FlagCacheReset) != 0)
        {
            // 只清游标,不清像素 —— 规范如此,缓存条目本身还能被旧索引取到。
            _vBarCursor = 0;
            _shortVBarCursor = 0;
        }

        var offset = 2;
        if (!ReadGlyph(
                blob, flags, dst, dstWidth, dstHeight, dstX, dstY, width, height,
                ref offset, out var glyphData, out note))
            return false;

        if (blob.Length - offset < 12)
        {
            // HIT|INDEX 且没有组合负载:纯字形命中,命中像素已经写进表面,直接成功。
            if ((flags & (FlagGlyphHit | FlagGlyphIndex)) == (FlagGlyphHit | FlagGlyphIndex))
                return true;

            note = $"组合负载头被截断(还剩 {blob.Length - offset} 字节)";
            return false;
        }

        var residualBytes = ReadUInt32(blob, offset);
        var bandsBytes = ReadUInt32(blob, offset + 4);
        var subcodecBytes = ReadUInt32(blob, offset + 8);
        offset += 12;

        if (residualBytes > 0)
        {
            if (residualBytes > (uint)(blob.Length - offset))
            {
                note = $"残差段声明 {residualBytes} 字节,只剩 {blob.Length - offset}";
                return false;
            }

            if (!ApplyResidual(
                    blob.Slice(offset, (int)residualBytes), dst, dstWidth, dstHeight,
                    dstX, dstY, width, height, out note))
                return false;

            offset += (int)residualBytes;
        }

        if (bandsBytes > 0)
        {
            if (bandsBytes > (uint)(blob.Length - offset))
            {
                note = $"条带段声明 {bandsBytes} 字节,只剩 {blob.Length - offset}";
                return false;
            }

            if (!ApplyBands(
                    blob.Slice(offset, (int)bandsBytes), dst, dstWidth, dstHeight,
                    dstX, dstY, width, height, out note))
                return false;

            offset += (int)bandsBytes;
        }

        if (subcodecBytes > 0)
        {
            if (subcodecBytes > (uint)(blob.Length - offset))
            {
                note = $"子编码段声明 {subcodecBytes} 字节,只剩 {blob.Length - offset}";
                return false;
            }

            if (!ApplySubcodecs(
                    blob.Slice(offset, (int)subcodecBytes), dst, dstWidth, dstHeight,
                    dstX, dstY, width, height, out note))
                return false;

            offset += (int)subcodecBytes;
        }

        // 只有 INDEX(没有 HIT)才走到这里:把目标矩形里的像素回存进字形槽。
        // FreeRDP 的裁剪口径:w = min(nWidth, nDstWidth),再按原点越界截成 0 或剩余宽度。
        if (glyphData is not null)
        {
            var w = Math.Min(width, dstWidth);
            if (dstX > dstWidth)
                w = 0;
            else if (dstX + w > dstWidth)
                w = dstWidth - dstX;

            var h = Math.Min(height, dstHeight);
            if (dstY > dstHeight)
                h = 0;
            else if (dstY + h > dstHeight)
                h = dstHeight - dstY;

            if (w > 0 && h > 0)
            {
                var pixels = glyphData.Pixels;
                for (var row = 0; row < h; row++)
                    Buffer.BlockCopy(
                        dst, ((dstY + row) * dstWidth + dstX) * 4,
                        pixels, row * w * 4, w * 4);
            }
        }

        return true;
    }

    /// <summary>
    /// 旧调用口径:解到一块独立的 width×height BGRA 里(背景按不透明黑预填),
    /// 供测试和离线工具使用。Render 路径走上面的表面直写重载。
    /// </summary>
    public bool TryDecompress(
        ReadOnlySpan<byte> blob, int width, int height, out byte[] bgra, out string note)
    {
        bgra = [];
        if (width <= 0 || height <= 0 || (long)width * height * 4 > int.MaxValue)
        {
            Blocks++;
            note = $"尺寸非法 {width}x{height}";
            return false;
        }

        var pixels = new byte[width * height * 4];
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 0xFF;

        if (!TryDecompress(blob, pixels, width, height, 0, 0, width, height, out note))
            return false;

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
        if ((flags & FlagGlyphHit) != 0)
            text += " HIT";
        if ((flags & FlagGlyphIndex) != 0)
            text += " INDEX";

        var offset = 2;
        if ((flags & FlagGlyphIndex) != 0 && offset + 2 <= blob.Length)
        {
            text += $" glyph={ReadUInt16(blob, offset)}";
            offset += 2;
        }

        if (offset + 12 > blob.Length)
        {
            if ((flags & (FlagGlyphHit | FlagGlyphIndex)) == (FlagGlyphHit | FlagGlyphIndex))
                return text + " 字形命中(无组合负载)";

            return text + " 组合负载头缺失";
        }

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
    /// 字形层:处理 GLYPH_INDEX / GLYPH_HIT。
    ///
    /// 命中(HIT)按 FreeRDP clear.c 直接 convert_color 把缓存像素写进目标表面并返回 ——
    /// 即使同时带了 INDEX 也不会把目标矩形回存(缓存里那份就是原样)。
    /// 只有 INDEX 时才登记槽位,<paramref name="glyphData"/> 非空,解码完由调用方回存像素。
    /// </summary>
    private bool ReadGlyph(
        ReadOnlySpan<byte> blob, byte flags,
        byte[] dst, int dstWidth, int dstHeight, int dstX, int dstY, int width, int height,
        ref int offset, out GlyphEntry? glyphData, out string note)
    {
        glyphData = null;
        note = "";

        if ((flags & FlagGlyphHit) != 0 && (flags & FlagGlyphIndex) == 0)
        {
            note = $"非法字形标志 0x{flags:X2}(HIT 必须同时带 INDEX)";
            return false;
        }

        if ((flags & FlagGlyphIndex) == 0)
            return true;

        if ((long)width * height > MaxGlyphPixels)
        {
            note = $"字形过大 {width}x{height}";
            return false;
        }

        if (offset + 2 > blob.Length)
        {
            note = "glyphIndex 被截断";
            return false;
        }

        var glyphIndex = ReadUInt16(blob, offset);
        offset += 2;
        if (glyphIndex >= GlyphSlots)
        {
            note = $"glyphIndex {glyphIndex} 超出 {GlyphSlots}";
            return false;
        }

        if ((flags & FlagGlyphHit) != 0)
        {
            if (!_glyphs.TryGetValue(glyphIndex, out var entry) || entry.Pixels.Length == 0)
            {
                note = $"字形缓存 {glyphIndex} 不存在";
                return false;
            }

            if ((long)width * height > entry.Count)
            {
                note = $"字形命中 {width}x{height}={width * height} 超过缓存像素 {entry.Count}";
                return false;
            }

            // 源行距固定为目标宽 width×4(不是裁剪后的宽),再按表面边界裁宽高。
            var w = width;
            var h = height;
            if (dstX + w > dstWidth)
                w = dstWidth - dstX;
            if (dstY + h > dstHeight)
                h = dstHeight - dstY;

            var srcStride = width * 4;
            var pixels = entry.Pixels;
            for (var row = 0; row < h; row++)
            {
                var src = row * srcStride;
                var to = ((dstY + row) * dstWidth + dstX) * 4;
                for (var x = 0; x < w; x++, src += 4, to += 4)
                {
                    dst[to] = pixels[src];
                    dst[to + 1] = pixels[src + 1];
                    dst[to + 2] = pixels[src + 2];
                    dst[to + 3] = 0xFF;
                }
            }

            GlyphHits++;
            return true;
        }

        // GLYPH_INDEX:容量只增不减(新增像素零填充);count 保留历史最大值,
        // 这样后面更小的目标矩形也能命中同一槽。
        var count = width * height;
        if (!_glyphs.TryGetValue(glyphIndex, out var glyph))
        {
            glyph = new GlyphEntry();
            _glyphs[glyphIndex] = glyph;
        }

        if (count > glyph.Size)
        {
            var grown = new byte[count * 4];
            if (glyph.Pixels.Length > 0)
                Buffer.BlockCopy(glyph.Pixels, 0, grown, 0, Math.Min(glyph.Pixels.Length, grown.Length));
            glyph.Pixels = grown;
            glyph.Size = count;
            glyph.Count = count;
        }

        if (glyph.Pixels.Length == 0)
        {
            note = $"字形槽 {glyphIndex} 没有像素缓冲";
            return false;
        }

        glyphData = glyph;
        return true;
    }

    /// <summary>
    /// 残差层:一串 RGB 游程,必须正好铺满 width×height 个像素(规范要求,缺一个都算坏流;
    /// 铺满之后再出现任何一段也算坏流)。解到临时缓冲后按表面边界裁着写进目标。
    /// </summary>
    private bool ApplyResidual(
        ReadOnlySpan<byte> data, byte[] dst, int dstWidth, int dstHeight,
        int dstX, int dstY, int width, int height, out string note)
    {
        note = "";
        var count = width * height;
        var need = count * 4;
        if (_residualBuffer.Length < need)
            _residualBuffer = new byte[Math.Max(need, _residualBuffer.Length * 2)];

        var temp = _residualBuffer;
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
            long run = data[offset + 3];
            offset += 4;

            // 游程字段是三级逃逸:0xFF 说明真长度在下一个 16 位里,0xFFFF 再往下读 32 位。
            if (run >= 0xFF)
            {
                if (offset + 2 > data.Length)
                {
                    note = "残差 16 位游程被截断";
                    return false;
                }

                run = ReadUInt16(data, offset);
                offset += 2;

                if (run >= 0xFFFF)
                {
                    if (offset + 4 > data.Length)
                    {
                        note = "残差 32 位游程被截断";
                        return false;
                    }

                    run = ReadUInt32(data, offset);
                    offset += 4;
                }
            }

            if (pixel >= count || run > count - pixel)
            {
                note = $"残差游程 {run} 越界(已有 {pixel}/{count})";
                return false;
            }

            var target = pixel * 4;
            for (long i = 0; i < run; i++, target += 4)
            {
                temp[target] = b;
                temp[target + 1] = g;
                temp[target + 2] = r;
                temp[target + 3] = 0xFF;
            }

            pixel += (int)run;
        }

        if (pixel != count)
        {
            note = $"残差只铺了 {pixel}/{count} 像素";
            return false;
        }

        // convert_color:从临时缓冲按原宽 width 取像素,写进目标表面 (dstX,dstY),
        // 宽高按表面边界裁掉;源行距仍是原宽 width×4。
        var copyW = width;
        var copyH = height;
        if (dstX + copyW > dstWidth)
            copyW = dstWidth - dstX;
        if (dstY + copyH > dstHeight)
            copyH = dstHeight - dstY;
        if (copyW <= 0 || copyH <= 0)
            return true;

        for (var row = 0; row < copyH; row++)
            Buffer.BlockCopy(
                temp, row * width * 4,
                dst, ((dstY + row) * dstWidth + dstX) * 4,
                copyW * 4);

        return true;
    }

    /// <summary>
    /// 条带层。每个条带 = 背景色 + (xEnd-xStart+1) 个竖条,每个竖条覆盖条带整高。
    /// 竖条头是 16 位混合的:bit15=1 是完整缓存命中;否则 bit14 决定是「短条缓存命中」
    /// (再读 1 字节 yOn) 还是「短条缓存缺失」(6 位 yOff)。
    /// </summary>
    private bool ApplyBands(
        ReadOnlySpan<byte> data, byte[] dst, int dstWidth, int dstHeight,
        int dstX, int dstY, int width, int height, out string note)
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

            if (xEnd < xStart)
            {
                note = $"条带 x 反了 {xStart}..{xEnd}";
                return false;
            }

            if (yEnd < yStart)
            {
                note = $"条带 y 反了 {yStart}..{yEnd}";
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

                var barHeight = yEnd - yStart + 1;
                if (barHeight > MaxBandHeight)
                {
                    note = $"条带高 {barHeight} 超过 {MaxBandHeight}";
                    return false;
                }

                VBarEntry? bar = null;
                VBarEntry? shortEntry = null;
                var yOn = 0;
                var shortCount = 0;
                var update = false;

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
                    if (!_shortVBars.TryGetValue(index, out shortEntry))
                    {
                        // 空槽按 count=0 处理(FreeRDP 的零初始化数组就是这语义,不算失败)。
                        shortEntry = new VBarEntry();
                        _shortVBars[index] = shortEntry;
                    }

                    shortCount = shortEntry.Count;
                    update = true;
                }
                else if ((header & 0xC000) == 0x0000)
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

                    if (!_shortVBars.TryGetValue(_shortVBarCursor, out shortEntry))
                    {
                        shortEntry = new VBarEntry();
                        _shortVBars[_shortVBarCursor] = shortEntry;
                    }

                    shortEntry.Count = shortCount;
                    if (!ResizeVBarEntry(shortEntry, out note))
                        return false;

                    var pixels = shortEntry.Pixels;
                    for (var p = 0; p < shortCount; p++)
                    {
                        var at = p * 4;
                        pixels[at] = data[offset++];
                        pixels[at + 1] = data[offset++];
                        pixels[at + 2] = data[offset++];
                        pixels[at + 3] = 0xFF;
                    }

                    _shortVBarCursor = (_shortVBarCursor + 1) % ShortVBarSlots;
                    update = true;
                }
                else if ((header & 0x8000) != 0)
                {
                    // VBAR_CACHE_HIT:15 位索引,整条直接取缓存。
                    // RESET 后引用了空槽(size==0)时,FreeRDP 按当前条带高补一条零像素的假条带,
                    // 后面若 cache hit 不刷新内容,贴出去就是一条黑柱(等价于清掉旧残留)。
                    var index = header & 0x7FFF;
                    if (!_vBars.TryGetValue(index, out bar))
                    {
                        bar = new VBarEntry();
                        _vBars[index] = bar;
                    }

                    if (bar.Size == 0)
                    {
                        bar.Count = barHeight;
                        if (!ResizeVBarEntry(bar, out note))
                            return false;
                    }
                }
                else
                {
                    note = $"竖条头 0x{header:X4} 不认识";
                    return false;
                }

                if (update)
                {
                    // 无论短条命中还是缺失,都要按「背景[0,yOn) → 短条 → 背景」把整条拼出来,
                    // 再作为一条新的完整竖条入环(规范 3.3.1.10/3.3.1.11 的游标语义)。
                    if (!_vBars.TryGetValue(_vBarCursor, out bar))
                    {
                        bar = new VBarEntry();
                        _vBars[_vBarCursor] = bar;
                    }

                    bar.Count = barHeight;
                    if (!ResizeVBarEntry(bar, out note))
                        return false;

                    var pixels = bar.Pixels;
                    var first = Math.Min(yOn, barHeight);
                    for (var y = 0; y < first; y++)
                        WritePixel(pixels, y, cb, cg, cr);

                    if (yOn < barHeight)
                    {
                        var rows = Math.Min(shortCount, barHeight - yOn);
                        if (rows > 0)
                        {
                            // FreeRDP 判据:offset(0)+count 不能超过短条条目自己的 count。
                            if (shortEntry is null || rows > shortCount || rows > shortEntry.Count ||
                                shortEntry.Pixels.Length < rows * 4)
                            {
                                note = "短条像素不足,拼不出完整竖条";
                                return false;
                            }

                            Buffer.BlockCopy(shortEntry.Pixels, 0, pixels, yOn * 4, rows * 4);
                        }
                    }

                    var tail = yOn + shortCount;
                    for (var y = tail; y < barHeight; y++)
                        WritePixel(pixels, y, cb, cg, cr);

                    bar.Count = barHeight;
                    _vBarCursor = (_vBarCursor + 1) % VBarSlots;
                }

                if (bar is null)
                {
                    note = "竖条缓存条目为空";
                    return false;
                }

                // 条带高和条目 count 对不上:按条带高对齐;变高时新行零填充(不是背景色)。
                if (bar.Count != barHeight)
                {
                    bar.Count = barHeight;
                    if (!ResizeVBarEntry(bar, out note))
                        return false;
                }

                // 贴柱:FreeRDP 只在 i < 目标矩形宽 时才贴;越出表面就整块失败。
                if (i >= width)
                    continue;

                var dstXRel = dstX + xStart;
                var dstYRel = dstY + yStart;
                if (dstXRel + i >= dstWidth)
                {
                    note = $"竖条 x {dstXRel + i} 越界(表面宽 {dstWidth})";
                    return false;
                }

                var rowsToBlit = Math.Min(bar.Count, height);
                var source = bar.Pixels;
                for (var y = 0; y < rowsToBlit; y++)
                {
                    if (dstYRel + y >= dstHeight)
                    {
                        note = $"竖条 y {dstYRel + y} 越界(表面高 {dstHeight})";
                        return false;
                    }

                    var from = y * 4;
                    var to = ((dstYRel + y) * dstWidth + dstXRel + i) * 4;
                    dst[to] = source[from];
                    dst[to + 1] = source[from + 1];
                    dst[to + 2] = source[from + 2];
                    dst[to + 3] = 0xFF;
                }
            }
        }

        return true;
    }

    /// <summary>条目容量不够时扩容;只增不减,新行零填充。</summary>
    private static bool ResizeVBarEntry(VBarEntry entry, out string note)
    {
        note = "";
        if (entry.Count > entry.Size)
        {
            var grown = new byte[entry.Count * 4];
            if (entry.Pixels.Length > 0)
                Buffer.BlockCopy(entry.Pixels, 0, grown, 0, Math.Min(entry.Pixels.Length, grown.Length));
            entry.Pixels = grown;
            entry.Size = entry.Count;
        }

        if (entry.Pixels.Length == 0 && entry.Size > 0)
        {
            note = $"竖条缓冲缺失(size={entry.Size})";
            return false;
        }

        return true;
    }

    private static void WritePixel(byte[] pixels, int y, byte b, byte g, byte r)
    {
        var at = y * 4;
        pixels[at] = b;
        pixels[at + 1] = g;
        pixels[at + 2] = r;
        pixels[at + 3] = 0xFF;
    }

    /// <summary>子编码层:一串子矩形,每个自带位置、尺寸、编码方式和字节数。</summary>
    private bool ApplySubcodecs(
        ReadOnlySpan<byte> data, byte[] dst, int dstWidth, int dstHeight,
        int dstX, int dstY, int width, int height, out string note)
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
            var byteCountRaw = ReadUInt32(data, offset + 8);
            var codec = data[offset + 12];
            offset += 13;

            if (byteCountRaw > (uint)(data.Length - offset))
            {
                note = $"子编码声明 {byteCountRaw} 字节,只剩 {data.Length - offset}";
                return false;
            }

            var byteCount = (int)byteCountRaw;
            var dstXRel = dstX + xStart;
            var dstYRel = dstY + yStart;

            // FreeRDP 口径:表面边界与 ClearCodec 矩形边界两边都要校验,任一越界整块失败。
            if (blockWidth <= 0 || blockHeight <= 0 ||
                (long)dstXRel + blockWidth > dstWidth ||
                (long)dstYRel + blockHeight > dstHeight ||
                (long)xStart + blockWidth > width ||
                (long)yStart + blockHeight > height)
            {
                note = $"子编码块 {blockWidth}x{blockHeight}@{xStart},{yStart} 超出 {width}x{height}(表面 {dstWidth}x{dstHeight})";
                return false;
            }

            var body = data.Slice(offset, byteCount);
            switch (codec)
            {
                case 0x00:
                    if ((long)byteCount != (long)blockWidth * blockHeight * 3)
                    {
                        note = $"裸块长度 {byteCount} != {blockWidth}x{blockHeight}x3";
                        return false;
                    }

                    BlitRaw(body, dst, dstWidth, dstXRel, dstYRel, blockWidth, blockHeight);
                    break;

                case 0x01:
                {
                    var need = blockWidth * blockHeight * 4;
                    if (_nscBuffer.Length < need)
                        _nscBuffer = new byte[need];

                    if (!_nsc.TryDecompress(body, blockWidth, blockHeight, _nscBuffer, out var why))
                    {
                        note = $"子编码 NSCodec {blockWidth}x{blockHeight}: {why}";
                        return false;
                    }

                    for (var row = 0; row < blockHeight; row++)
                        Buffer.BlockCopy(
                            _nscBuffer, row * blockWidth * 4,
                            dst, ((dstYRel + row) * dstWidth + dstXRel) * 4,
                            blockWidth * 4);
                    break;
                }

                case 0x02:
                    if (!ApplyRlex(body, dst, dstWidth, dstXRel, dstYRel, blockWidth, blockHeight, out note))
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
        ReadOnlySpan<byte> body, byte[] dst, int dstWidth,
        int xStart, int yStart, int blockWidth, int blockHeight)
    {
        for (var y = 0; y < blockHeight; y++)
        {
            var source = y * blockWidth * 3;
            var target = ((yStart + y) * dstWidth + xStart) * 4;
            for (var x = 0; x < blockWidth; x++, source += 3, target += 4)
            {
                dst[target] = body[source];
                dst[target + 1] = body[source + 1];
                dst[target + 2] = body[source + 2];
                dst[target + 3] = 0xFF;
            }
        }
    }

    /// <summary>
    /// RLEX:调色板 + 「游程 + 渐变」两段式。一个 segment 先重复起点色 runLength 次,
    /// 再把 startIndex..stopIndex 之间的调色板颜色逐像素铺开。
    /// </summary>
    private static bool ApplyRlex(
        ReadOnlySpan<byte> data, byte[] dst, int dstWidth,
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
                WriteRlexPixel(dst, dstWidth, xStart, yStart, blockWidth, ref x, ref y, palette[startIndex]);
            pixel += run;

            var index = startIndex;
            for (var i = 0; i <= suiteDepth; i++)
            {
                WriteRlexPixel(dst, dstWidth, xStart, yStart, blockWidth, ref x, ref y, palette[index]);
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

    private static void WriteRlexPixel(
        byte[] dst, int dstWidth, int xStart, int yStart, int blockWidth,
        ref int x, ref int y, uint argb)
    {
        var target = ((yStart + y) * dstWidth + xStart + x) * 4;
        dst[target] = (byte)argb;
        dst[target + 1] = (byte)(argb >> 8);
        dst[target + 2] = (byte)(argb >> 16);
        dst[target + 3] = 0xFF;

        if (++x < blockWidth)
            return;

        x = 0;
        y++;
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
