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

    /// <summary>UPGRADE 遍的 tile 数。Simplified-RL 还没实现,只计数。</summary>
    public int TilesUpgrade { get; set; }

    public int TileFailures { get; set; }

    public int TileOutOfRange { get; set; }

    public int SolidFills { get; set; }

    public int CacheStores { get; set; }

    public int CacheBlits { get; set; }

    /// <summary>不是 CA_PROGRESSIVE 的 WIRE_TO_SURFACE(比如 AVC/平面编码),目前不解。</summary>
    public int OtherCodecs { get; set; }

    public int UnknownCommands { get; set; }

    public int BrokenMessages { get; set; }

    public override string ToString() =>
        $"帧={Frames}(解出 {FramesDecoded}) tile={TilesFirst}(增量 {TilesDifference},UPGRADE {TilesUpgrade}) " +
        $"失败={TileFailures} 越界={TileOutOfRange} 整块填={SolidFills} 缓存入={CacheStores} " +
        $"缓存贴={CacheBlits} 其它编码={OtherCodecs} 未知命令={UnknownCommands} 坏报文={BrokenMessages}";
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
    /// UPGRADE 遍(Simplified-RL)还没实现,只计数、不改像素。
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
                case RdpGfxProgressive.WbtTileFirst:
                    stats.TilesFirst++;
                    applied |= ApplyFirst(blob, region, tile, stats);
                    break;

                case RdpGfxProgressive.WbtTileUpgrade:
                    stats.TilesUpgrade++;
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
            stats.TileFailures++;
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
            stats.TileFailures++;
            return false;
        }

        _decoder.RenderCoefficients(
            _current[key], _current[key + 1], _current[key + 2], _tile, TileStride);

        return BlitTile(tile.XIdx, tile.YIdx, stats);
    }

    /// <summary>
    /// 按 <c>RFX_TILE_DIFFERENCE</c> 决定覆盖还是累加。累加是逐元素加后夹到 int16 ——
    /// 参考实现用的是 add_16s_inplace,同样会饱和。
    /// </summary>
    private bool Accumulate(
        int key, ReadOnlySpan<byte> data,
        RdpProgressivePixel.QuantTable quant,
        RdpProgressivePixel.QuantTable progressive,
        bool differ)
    {
        if (!RdpProgressivePixel.Decoder.TryReadCoefficients(data, quant, progressive, _scratch))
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
