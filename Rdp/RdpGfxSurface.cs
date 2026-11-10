using System;
using System.Collections.Generic;

namespace TalosDesk.Rdp;

/// <summary>一块像素矩形:左上角 + 宽高,单位像素。宽度或高度不为正表示「空」。</summary>
public readonly record struct GfxRect(int X, int Y, int Width, int Height)
{
    public static GfxRect Empty => default;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public GfxRect Union(GfxRect other)
    {
        if (IsEmpty)
            return other;
        if (other.IsEmpty)
            return this;

        var left = Math.Min(X, other.X);
        var top = Math.Min(Y, other.Y);
        var right = Math.Max(X + Width, other.X + other.Width);
        var bottom = Math.Max(Y + Height, other.Y + other.Height);
        return new GfxRect(left, top, right - left, bottom - top);
    }

    /// <summary>裁到 [0,width)×[0,height) 之内;整块在外面时返回空。</summary>
    public GfxRect Clip(int width, int height)
    {
        if (IsEmpty)
            return Empty;

        var left = Math.Max(X, 0);
        var top = Math.Max(Y, 0);
        var right = Math.Min(X + Width, width);
        var bottom = Math.Min(Y + Height, height);
        return right > left && bottom > top ? new GfxRect(left, top, right - left, bottom - top) : Empty;
    }

    public override string ToString() => $"{Width}x{Height}@{X},{Y}";
}

/// <summary>缓存槽里的位图:整块 BGRA、行距 = Width×4。</summary>
public sealed record GfxCachedBitmap(int Width, int Height, byte[] Bgra);

/// <summary>
/// GFX 渲染的累计计数器。日志只在第一次和出错时才打,平时靠这些数字说话。
/// </summary>
public sealed class RdpGfxRenderStats
{
    public int Messages { get; set; }

    public int Frames { get; set; }

    /// <summary>
    /// 收到 END_FRAME 的累计帧数 —— FRAME_ACKNOWLEDGE 里的 totalFramesDecoded 就是它。
    ///
    /// 和 <see cref="Frames"/> 不是一回事:一帧可能只有 START_FRAME + END_FRAME、
    /// 一条绘图命令都没有(实测服务端在 RESET_GRAPHICS 之后会先发这么一帧),那一帧
    /// 不上屏、但**必须**回 ack;反过来,不带 END_FRAME 的报文如果动了像素也会上屏,
    /// 却不该回 ack。
    /// </summary>
    public int FramesDecoded { get; set; }

    /// <summary>收过 START_FRAME 但还没等到 END_FRAME 的消息数。</summary>
    public int OpenFrames { get; set; }

    public int TilesFirst { get; set; }

    /// <summary>带 RFX_TILE_DIFFERENCE 的 tile 数(增量系数)。</summary>
    public int TilesDifference { get; set; }

    /// <summary>收到的 UPGRADE tile 数(其中成功精化的见 <see cref="UpgradeRefined"/>)。</summary>
    public int TilesUpgrade { get; set; }

    /// <summary>UPGRADE 真的补上低位并重新上屏的次数。</summary>
    public int UpgradeRefined { get; set; }

    /// <summary>第一次 UPGRADE 位流「没对齐」的说明(raw/SRL 剩的位数超出字节 padding)。</summary>
    public string UpgradeNote { get; set; } = "";

    public int TileFailures { get; set; }

    /// <summary>最近一次 tile 解码失败的原因(哪一块、卡在哪一步)。</summary>
    public string TileNote { get; set; } = "";

    public int TileOutOfRange { get; set; }

    public int SolidFills { get; set; }

    public int CacheStores { get; set; }

    public int CacheBlits { get; set; }

    /// <summary>认得出、但还没实现解码的 WIRE_TO_SURFACE(目前只剩 AVC420/AVC444/未压缩)。</summary>
    public int OtherCodecs { get; set; }

    /// <summary>
    /// 被挂起的那几块分别是什么编码。「其它编码=3」看不出缺的是哪一类,
    /// 这里按编码名聚合成 <c>AVC420×3</c> 这样的明细。
    /// </summary>
    public string OtherNote { get; private set; } = "";

    private readonly Dictionary<ushort, int> _skipped = [];

    /// <summary>
    /// 记一块「认得命令、但编码还解不了」的 WIRE_TO_SURFACE。
    /// 它对应的矩形会空着,所以编码名一定要看得见 —— 将来真碰上 PLANAR/AVC 以外的
    /// 编码时,日志里直接就能读出是哪一种。
    /// </summary>
    public void SkipCodec(ushort codec)
    {
        OtherCodecs++;
        _skipped.TryGetValue(codec, out var count);
        _skipped[codec] = count + 1;
        OtherNote = string.Join(" ", _skipped.Select(p => $"{RdpGfxWire.CodecName(p.Key)}×{p.Value}"));
    }

    /// <summary>CLEARCODEC 块成功解出并贴上的次数。</summary>
    public int ClearBlocks { get; set; }

    /// <summary>CLEARCODEC 块解码失败的次数。</summary>
    public int ClearFailures { get; set; }

    /// <summary>最近一次 CLEARCODEC 解码失败的原因(矩形 + 卡在哪一层)。</summary>
    public string ClearNote { get; set; } = "";

    /// <summary>PLANAR(0x000A,即 RDP6 平面编码)块成功解出并贴上的次数。</summary>
    public int PlanarBlocks { get; set; }

    /// <summary>PLANAR 块解码失败的次数。</summary>
    public int PlanarFailures { get; set; }

    /// <summary>最近一次 PLANAR 解码失败的原因。</summary>
    public string PlanarNote { get; set; } = "";

    public int UnknownCommands { get; set; }

    public int BrokenMessages { get; set; }

    public override string ToString() =>
        $"帧={Frames}(解出 {FramesDecoded}) tile={TilesFirst}(增量 {TilesDifference},UPGRADE {TilesUpgrade}/精化 {UpgradeRefined}) " +
        $"失败={TileFailures} 越界={TileOutOfRange} 整块填={SolidFills} 缓存入={CacheStores} " +
        $"缓存贴={CacheBlits} Clear={ClearBlocks}(失败 {ClearFailures}) " +
        $"Planar={PlanarBlocks}(失败 {PlanarFailures}) 其它编码={OtherCodecs} " +
        $"未知命令={UnknownCommands} 坏报文={BrokenMessages}" +
        (TileNote.Length > 0 ? $" 最近 tile 失败: {TileNote}" : "") +
        (UpgradeNote.Length > 0 ? $" UPGRADE 位流: {UpgradeNote}" : "") +
        (ClearNote.Length > 0 ? $" 最近 Clear 失败: {ClearNote}" : "") +
        (PlanarNote.Length > 0 ? $" 最近 Planar 失败: {PlanarNote}" : "") +
        (OtherNote.Length > 0 ? $" 未解编码: {OtherNote}" : "");
}

/// <summary>
/// 一块 GFX surface(服务端绘图的目标)。像素是 BGRA32、自上而下,行距 = Width×4。
///
/// 除了像素,它还替 CA_PROGRESSIVE 保管**每个 tile、每个分量上一帧的逆量化系数**:
/// 置了 RFX_TILE_DIFFERENCE 的 tile 送的是增量,必须叠在这份基准上;
/// 而「这一帧没送到的 tile」屏幕上保持原样,所以像素本身也要跨帧留着。
///
/// tile 坐标是相对 surface 的绝对像素(xIdx×64),不叠加 WIRE_TO_SURFACE 里的 destRect。
/// </summary>
public sealed class RdpGfxSurface
{
    public const int TileSize = RdpProgressivePixel.TileSize;

    private const int TileStride = TileSize * 4;

    private readonly Dictionary<int, short[]> _current = [];

    /// <summary>
    /// 每个 tile、每个分量的「首遍熵解码原样输出」。UPGRADE 靠它的符号决定哪个系数走 raw、
    /// 哪个走 SRL。它**不是** <see cref="_current"/> 的别名:增量 tile 累加只改 _current,
    /// 而这里留的只是那一份增量的非零位置(参考实现的 RFX_PROGRESSIVE_TILE::sign)。
    /// </summary>
    private readonly Dictionary<int, short[]> _sign = [];

    /// <summary>
    /// 每个 tile、每个分量在**上一遍**用的「位深」(分量量化表 + 渐进量化表,逐子带)。
    /// UPGRADE 每个系数要读多少位 = 这里的值 − 这一遍的值，所以它必须跨遍记住，
    /// 参考实现把它存在 RFX_PROGRESSIVE_TILE::yBitPos/cbBitPos/crBitPos 里。
    /// </summary>
    private readonly Dictionary<int, RdpProgressivePixel.QuantTable> _bitPos = [];
    private readonly RdpProgressivePixel.Decoder _decoder = new();
    private readonly short[] _scratch = new short[RdpProgressivePixel.CoefficientCount];
    private readonly byte[] _tile = new byte[TileSize * TileStride];

    public RdpGfxSurface(ushort id, int width, int height)
    {
        Id = id;
        Width = width;
        Height = height;
        Pixels = new byte[width * height * 4];

        // 初值当不透明黑:服务端第一帧之前不该露出「没画过」的乱码。
        for (var i = 3; i < Pixels.Length; i += 4)
            Pixels[i] = 0xFF;
    }

    public ushort Id { get; }

    public int Width { get; }

    public int Height { get; }

    public byte[] Pixels { get; }

    /// <summary>贴到输出画布上的左上角(MAP_SURFACE_TO_OUTPUT 给的原点)。</summary>
    public int OutputX { get; set; }

    public int OutputY { get; set; }

    /// <summary>自上次 flush 之后动过的像素区域(surface 本地坐标)。</summary>
    public GfxRect Dirty { get; set; }

    private int GridWidth => (Width + TileSize - 1) / TileSize;

    /// <summary>
    /// 解一段 CA_PROGRESSIVE 的 bitmapData。返回 true 表示至少有一个 tile 真的落到像素上。
    ///
    /// 三种 tile 都走到底：SIMPLE / FIRST 解系数(RLGR1 → 逆量化 → 逆 DWT)，
    /// UPGRADE 在已有系数上补低位后重跑逆 DWT。
    /// </summary>
    public bool TryApplyProgressive(ReadOnlySpan<byte> blob, RdpGfxRenderStats stats)
    {
        var applied = false;
        var offset = 0;

        while (offset + 6 <= blob.Length)
        {
            var type = ReadUInt16(blob, offset);
            var length = (int)ReadUInt32(blob, offset + 2);
            if (length < 6 || offset + length > blob.Length)
                break;

            if (type == RdpGfxProgressive.WbtRegion &&
                RdpGfxProgressive.TryReadRegion(blob, offset, out var region))
                applied |= ApplyRegion(blob, region, stats);

            offset += length;
        }

        return applied;
    }

    private bool ApplyRegion(
        ReadOnlySpan<byte> blob, RdpGfxProgressive.Region region, RdpGfxRenderStats stats)
    {
        var applied = false;
        var p = region.TilesOffset;
        var end = region.TilesOffset + region.TilesLength;

        while (p + 6 <= end)
        {
            if (!RdpGfxProgressive.TryReadTileHeader(blob, p, out var tile))
                break;

            switch (tile.Type)
            {
                case RdpGfxProgressive.WbtTileSimple:
                    // SIMPLE 与 FIRST 同一条解码路径，区别只是头里没有 quality(当 0xFF = 满精度)。
                    stats.TilesFirst++;
                    applied |= ApplyFirst(blob, region, tile, stats);
                    break;

                case RdpGfxProgressive.WbtTileFirst:
                    stats.TilesFirst++;
                    applied |= ApplyFirst(blob, region, tile, stats);
                    break;

                case RdpGfxProgressive.WbtTileUpgrade:
                    stats.TilesUpgrade++;
                    applied |= ApplyUpgrade(blob, region, tile, stats);
                    break;
            }

            p += tile.Length;
        }

        return applied;
    }

    private bool ApplyFirst(
        ReadOnlySpan<byte> blob, RdpGfxProgressive.Region region, RdpGfxProgressive.TileHeader tile,
        RdpGfxRenderStats stats)
    {
        if (!TryReadQuantTables(region, tile,
                out var quantY, out var quantCb, out var quantCr,
                out var progY, out var progCb, out var progCr))
        {
            Fail(stats, tile, "量化表取不到(quality 越界)");
            return false;
        }

        var yStart = tile.DataOffset;
        var cbStart = yStart + tile.ComponentLengths[0];
        var crStart = cbStart + tile.ComponentLengths[1];
        var crEnd = crStart + tile.ComponentLengths[2];

        var key = (tile.YIdx * GridWidth + tile.XIdx) * 3;
        var differ = (tile.Flags & RdpProgressivePixel.TileDifferenceFlag) != 0;
        if (differ)
            stats.TilesDifference++;

        if (!Accumulate(key, blob[yStart..cbStart], quantY, progY, differ) ||
            !Accumulate(key + 1, blob[cbStart..crStart], quantCb, progCb, differ) ||
            !Accumulate(key + 2, blob[crStart..crEnd], quantCr, progCr, differ))
        {
            Fail(stats, tile, "首遍位流解不出 4096 个系数");
            return false;
        }

        // 记住这一遍的位深：下一个 UPGRADE 就靠它算 numBits。
        _bitPos[key] = quantY.Plus(progY);
        _bitPos[key + 1] = quantCb.Plus(progCb);
        _bitPos[key + 2] = quantCr.Plus(progCr);

        _decoder.RenderCoefficients(
            _current[key], _current[key + 1], _current[key + 2], _tile, TileStride);

        return BlitTile(tile.XIdx, tile.YIdx, stats);
    }

    /// <summary>
    /// UPGRADE 遍：拿首遍(或上一遍 UPGRADE)留在 <c>_current</c> 里的系数就地把低位补回去,
    /// 然后重跑逆 DWT + 上屏。六个长度字段的顺序就是数据段的顺序：
    /// Y 的 SRL、Y 的 raw、Cb 的 SRL、Cb 的 raw、Cr 的 SRL、Cr 的 raw。
    ///
    /// 哪些系数走 raw 由 <see cref="_sign"/> 判,不是由 _current 判 —— 两者在增量 tile
    /// 累加后就不再相同。
    ///
    /// 注意这一遍**没有** flags、也没有 tail：头是 3 + 2 + 2 + quality + 6×len = 26 字节。
    /// </summary>
    private bool ApplyUpgrade(
        ReadOnlySpan<byte> blob, RdpGfxProgressive.Region region, RdpGfxProgressive.TileHeader tile,
        RdpGfxRenderStats stats)
    {
        if (!TryReadQuantTables(region, tile,
                out var quantY, out var quantCb, out var quantCr,
                out var progY, out var progCb, out var progCr))
        {
            Fail(stats, tile, "量化表取不到(quality 越界)");
            return false;
        }

        var key = (tile.YIdx * GridWidth + tile.XIdx) * 3;

        // 这一遍的位深(分量表 + 渐进表)；上一遍的位深由 _bitPos 记着,
        // 两者之差就是每个系数要读的位数。
        var bitY = quantY.Plus(progY);
        var bitCb = quantCb.Plus(progCb);
        var bitCr = quantCr.Plus(progCr);

        if (!TryUpgradeTables(key, bitY, out var shiftY, out var numY) ||
            !TryUpgradeTables(key + 1, bitCb, out var shiftCb, out var numCb) ||
            !TryUpgradeTables(key + 2, bitCr, out var shiftCr, out var numCr))
        {
            Fail(stats, tile, "这一遍的位深不高于上一遍(numBits 为负)");
            return false;
        }

        var lengths = tile.ComponentLengths;
        var data = blob.Slice(tile.DataOffset, tile.ComponentTotal);
        var at = 0;
        var ySrl = data.Slice(at, lengths[0]);
        at += lengths[0];
        var yRaw = data.Slice(at, lengths[1]);
        at += lengths[1];
        var cbSrl = data.Slice(at, lengths[2]);
        at += lengths[2];
        var cbRaw = data.Slice(at, lengths[3]);
        at += lengths[3];
        var crSrl = data.Slice(at, lengths[4]);
        at += lengths[4];
        var crRaw = data.Slice(at, lengths[5]);

        var y = Coeffs(_current, key);
        var cb = Coeffs(_current, key + 1);
        var cr = Coeffs(_current, key + 2);
        var ySign = Coeffs(_sign, key);
        var cbSign = Coeffs(_sign, key + 1);
        var crSign = Coeffs(_sign, key + 2);

        if (!RdpProgressiveUpgrade.TryDecode(ySrl, yRaw, y, ySign, shiftY, numY, out var yStats) ||
            !RdpProgressiveUpgrade.TryDecode(cbSrl, cbRaw, cb, cbSign, shiftCb, numCb, out var cbStats) ||
            !RdpProgressiveUpgrade.TryDecode(crSrl, crRaw, cr, crSign, shiftCr, numCr, out var crStats))
        {
            Fail(stats, tile, "UPGRADE 位流解不开");
            return false;
        }

        // 位流没对齐不拦上屏 —— 但这是「numBits 算歪了」的证据,留一句在统计里。
        if (stats.UpgradeNote.Length == 0)
            stats.UpgradeNote = yStats.Note.Length > 0 ? $"Y {yStats.Note}"
                : cbStats.Note.Length > 0 ? $"Cb {cbStats.Note}"
                : crStats.Note.Length > 0 ? $"Cr {crStats.Note}"
                : "";

        // 这一遍成功才算数：下一遍的 numBits 从它算。
        _bitPos[key] = bitY;
        _bitPos[key + 1] = bitCb;
        _bitPos[key + 2] = bitCr;

        _decoder.RenderCoefficients(y, cb, cr, _tile, TileStride);
        stats.UpgradeRefined++;
        return BlitTile(tile.XIdx, tile.YIdx, stats);
    }

    /// <summary>
    /// 算 UPGRADE 用的两个表：这一遍的位移(位深 − 1)和每个系数要读的位数(上一遍位深 − 这一遍位深)。
    /// 上一遍位深没记过就当全零 —— 参考实现那边 tiles[zIdx] 还没解过时也是全零,
    /// 于是 numBits 算成负数、这一段直接判失败，两边行为一致。
    /// </summary>
    private bool TryUpgradeTables(
        int key, RdpProgressivePixel.QuantTable bitPos,
        out RdpProgressivePixel.QuantTable shift, out RdpProgressivePixel.QuantTable numBits)
    {
        numBits = default;
        _bitPos.TryGetValue(key, out var previous);
        return bitPos.TryMinusOne(out shift) && previous.TryMinus(bitPos, out numBits);
    }

    /// <summary>取一个 (tile, 分量) 的系数缓冲区；没解过就给一块全零的。</summary>
    private static short[] Coeffs(Dictionary<int, short[]> store, int key)
    {
        if (!store.TryGetValue(key, out var coefficients))
        {
            coefficients = new short[RdpProgressivePixel.CoefficientCount];
            store[key] = coefficients;
        }

        return coefficients;
    }

    /// <summary>tile 层级的失败：计数 + 留下第一句原因，日志里能看出是「真坏」还是「还不支持」。</summary>
    private static void Fail(
        RdpGfxRenderStats stats, RdpGfxProgressive.TileHeader tile, string note)
    {
        stats.TileFailures++;
        if (stats.TileNote.Length == 0)
            stats.TileNote = $"{RdpGfxProgressive.BlockName(tile.Type)} {tile.XIdx},{tile.YIdx}: {note}";
    }

    /// <summary>
    /// 按 <c>RFX_TILE_DIFFERENCE</c> 决定覆盖还是累加。累加是逐元素加后夹到 int16 ——
    /// 参考实现用的是 add_16s_inplace,同样会饱和。
    ///
    /// 不管走哪条路,<see cref="_sign"/> 都**只记这一份位流自己的熵解码结果**,
    /// 不跟着累加 —— 这正是它的用途。
    /// </summary>
    private bool Accumulate(
        int key, ReadOnlySpan<byte> data,
        RdpProgressivePixel.QuantTable quant,
        RdpProgressivePixel.QuantTable progressive,
        bool differ)
    {
        if (!RdpProgressivePixel.Decoder.TryReadCoefficients(
                data, quant, progressive, _scratch, Coeffs(_sign, key)))
            return false;

        if (differ && _current.TryGetValue(key, out var existing))
        {
            for (var i = 0; i < _scratch.Length; i++)
            {
                var sum = existing[i] + _scratch[i];
                existing[i] = sum > short.MaxValue ? short.MaxValue
                    : sum < short.MinValue ? short.MinValue
                    : (short)sum;
            }

            return true;
        }

        _current[key] = (short[])_scratch.Clone();
        return true;
    }

    /// <summary>分量量化表按 tile 头里的 quantIdx 取;渐进表按 progressiveQuality 取。</summary>
    private static bool TryReadQuantTables(
        RdpGfxProgressive.Region region, RdpGfxProgressive.TileHeader tile,
        out RdpProgressivePixel.QuantTable quantY,
        out RdpProgressivePixel.QuantTable quantCb,
        out RdpProgressivePixel.QuantTable quantCr,
        out RdpProgressivePixel.QuantTable progY,
        out RdpProgressivePixel.QuantTable progCb,
        out RdpProgressivePixel.QuantTable progCr)
    {
        progY = default;
        progCb = default;
        progCr = default;
        quantY = default;
        quantCb = default;
        quantCr = default;

        if (!TryGetQuant(region.QuantValues, tile.QuantY, out quantY) ||
            !TryGetQuant(region.QuantValues, tile.QuantCb, out quantCb) ||
            !TryGetQuant(region.QuantValues, tile.QuantCr, out quantCr))
            return false;

        // quality 0xFF 是「满精度」:参考实现这时用 quantProgValFull,那张表除了 quality 字段之外
        // 全零,也就是「没有额外的精度余量」。实测工具提示那几帧就是 progQuant=0 + quality=0xFF。
        if (tile.ProgressiveQuality == 0xFF)
            return true; // progY/Cb/Cr 已置成全零

        var index = tile.ProgressiveQuality;
        var table = region.ProgressiveQuantValues;
        if (index < 0 || (index + 1) * 16 > table.Length)
            return false;

        var span = table.AsSpan(index * 16, 16);
        return RdpProgressivePixel.QuantTable.TryRead(span[1..6], out progY) &&
            RdpProgressivePixel.QuantTable.TryRead(span[6..11], out progCb) &&
            RdpProgressivePixel.QuantTable.TryRead(span[11..16], out progCr);
    }

    private static bool TryGetQuant(
        byte[] table, int index, out RdpProgressivePixel.QuantTable quant)
    {
        quant = default;
        if (index < 0 || (index + 1) * 5 > table.Length)
            return false;

        return RdpProgressivePixel.QuantTable.TryRead(table.AsSpan(index * 5, 5), out quant);
    }

    private bool BlitTile(int xIdx, int yIdx, RdpGfxRenderStats stats)
    {
        var x = xIdx * TileSize;
        var y = yIdx * TileSize;
        if (x < 0 || y < 0 || x + TileSize > Width || y + TileSize > Height)
        {
            stats.TileOutOfRange++;
            return false;
        }

        for (var row = 0; row < TileSize; row++)
            Buffer.BlockCopy(_tile, row * TileStride, Pixels, ((y + row) * Width + x) * 4, TileStride);

        Dirty = Dirty.Union(new GfxRect(x, y, TileSize, TileSize));
        return true;
    }

    /// <summary>纯色填充。<paramref name="argb"/> 按线上小端读出来就是 0xAARRGGBB。</summary>
    public void Fill(uint argb, GfxRect rect)
    {
        var area = rect.Clip(Width, Height);
        if (area.IsEmpty)
            return;

        var b = (byte)argb;
        var g = (byte)(argb >> 8);
        var r = (byte)(argb >> 16);
        var a = (byte)(argb >> 24);

        for (var y = area.Y; y < area.Y + area.Height; y++)
        {
            var offset = (y * Width + area.X) * 4;
            for (var x = 0; x < area.Width; x++, offset += 4)
            {
                Pixels[offset] = b;
                Pixels[offset + 1] = g;
                Pixels[offset + 2] = r;
                Pixels[offset + 3] = a;
            }
        }

        Dirty = Dirty.Union(area);
    }

    /// <summary>把一块矩形抄进缓存槽(SURFACE_TO_CACHE)。</summary>
    public GfxCachedBitmap? StoreToCache(GfxRect rect)
    {
        var area = rect.Clip(Width, Height);
        if (area.IsEmpty)
            return null;

        var bgra = new byte[area.Width * area.Height * 4];
        for (var y = 0; y < area.Height; y++)
            Buffer.BlockCopy(
                Pixels, ((area.Y + y) * Width + area.X) * 4, bgra, y * area.Width * 4, area.Width * 4);

        return new GfxCachedBitmap(area.Width, area.Height, bgra);
    }

    /// <summary>把缓存里的位图贴到 (x,y)(CACHE_TO_SURFACE)。超出 surface 的部分裁掉。</summary>
    public void BlitCached(GfxCachedBitmap bitmap, int x, int y)
    {
        var width = Math.Min(bitmap.Width, Width - x);
        var height = Math.Min(bitmap.Height, Height - y);
        if (x < 0 || y < 0 || width <= 0 || height <= 0)
            return;

        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(bitmap.Bgra, row * bitmap.Width * 4, Pixels, ((y + row) * Width + x) * 4, width * 4);

        Dirty = Dirty.Union(new GfxRect(x, y, width, height));
    }

    /// <summary>
    /// 把一块任意尺寸的 BGRA(行距 width×4)贴到 surface 的 (x,y)。
    ///
    /// CA_PROGRESSIVE 是按 64×64 tile 落的,直接写 Pixels 即可;而 ClearCodec 解出来的是
    /// destRect 那么大的整块(实测 64×64、14×10 都有),得走这条带裁剪的通用路径。
    /// </summary>
    public void BlitBgra(ReadOnlySpan<byte> bgra, int width, int height, int x, int y)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return;

        var area = new GfxRect(x, y, width, height).Clip(Width, Height);
        if (area.IsEmpty)
            return;

        var srcX = area.X - x;
        var srcY = area.Y - y;

        for (var row = 0; row < area.Height; row++)
            bgra.Slice(((srcY + row) * width + srcX) * 4, area.Width * 4)
                .CopyTo(Pixels.AsSpan(((area.Y + row) * Width + area.X) * 4));

        Dirty = Dirty.Union(area);
    }

    /// <summary>把脏区抄到输出画布上并清空脏标记。</summary>
    public void FlushTo(byte[] canvas, int canvasWidth, int canvasHeight, ref GfxRect output)
    {
        var area = Dirty;
        Dirty = GfxRect.Empty;
        if (area.IsEmpty)
            return;

        // 目标矩形 = surface 本地矩形平移到输出坐标,再裁进画布。
        var dst = new GfxRect(OutputX + area.X, OutputY + area.Y, area.Width, area.Height)
            .Clip(canvasWidth, canvasHeight);
        if (dst.IsEmpty)
            return;

        var srcX = dst.X - OutputX;
        var srcY = dst.Y - OutputY;

        for (var row = 0; row < dst.Height; row++)
            Buffer.BlockCopy(
                Pixels, ((srcY + row) * Width + srcX) * 4,
                canvas, ((dst.Y + row) * canvasWidth + dst.X) * 4,
                dst.Width * 4);

        output = output.Union(dst);
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
}
