using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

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
public sealed record GfxCachedBitmap(int Width, int Height, byte[] Bgra)
{
    internal bool Initialized { get; init; } = true;
}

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

    /// <summary>
    /// 引用了不存在的 surface 的命令数。正常只可能出现在 CREATE_SURFACE 之前那一瞬;
    /// 要是稳态下还在涨,说明我们把手里的 surface 弄丢了(重建渲染器 / RESET_GRAPHICS),
    /// 而服务端还在往旧 surface 上画 —— 那一片就会一直是黑的。
    /// </summary>
    public int SurfaceMisses { get; set; }

    /// <summary>
    /// CACHE_TO_SURFACE 找不到缓存槽的次数。一次丢的不是一小块,而是**这条 PDU 的全部目标点** ——
    /// 屏幕上就是一片 64 对齐的黑。以前这里静默返回,黑块出现了日志里一个字都没有。
    /// </summary>
    public int CacheMisses { get; set; }

    /// <summary>SURFACE_TO_CACHE 没存进槽的次数(矩形裁完为空 / surface 不在)。</summary>
    public int CacheStoreFailures { get; set; }

    public int SolidFills { get; set; }

    public int CacheStores { get; set; }

    public int CacheBlits { get; set; }

    /// <summary>SURFACE_TO_SURFACE 真的搬过去的块数(服务端用它省重传)。</summary>
    public int SurfaceBlits { get; set; }

    /// <summary>SURFACE_TO_SURFACE 里目标矩形裁完为空(整块在 surface 外)的次数。</summary>
    public int SurfaceBlitDrops { get; set; }

    /// <summary>
    /// 认得出、但还没实现解码的 WIRE_TO_SURFACE(常见编码 ClearCodec/Planar/AVC420/AVC444/
    /// Alpha/未压缩都已实现;这里只剩未知编码或带几何约束的 PDU_2 形状块被跳过)。
    /// </summary>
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

    /// <summary>UNCOMPRESSED(0x0000,裸像素)块成功贴上的次数。</summary>
    public int RawBlocks { get; set; }

    /// <summary>UNCOMPRESSED 块解码失败的次数(长度对不上 / 像素格式不认识)。</summary>
    public int RawFailures { get; set; }

    /// <summary>最近一次 UNCOMPRESSED 解码失败的原因。</summary>
    public string RawNote { get; set; } = "";

    /// <summary>AVC420(0x000B,H.264)块成功解码并贴上的次数。</summary>
    public int AvcBlocks { get; set; }

    /// <summary>AVC420 块解码失败的次数。</summary>
    public int AvcFailures { get; set; }

    /// <summary>最近一次 AVC420 解码失败的原因。</summary>
    public string AvcNote { get; set; } = "";

    /// <summary>ALPHACODEC(0x000C)块成功消费的次数。</summary>
    public int AlphaBlocks { get; set; }

    /// <summary>ALPHACODEC 块解码失败的次数。</summary>
    public int AlphaFailures { get; set; }

    /// <summary>最近一次 ALPHACODEC 解码失败的原因。</summary>
    public string AlphaNote { get; set; } = "";

    public int UnknownCommands { get; set; }

    private readonly Dictionary<ushort, int> _unknownCommands = [];

    /// <summary>丢掉的未知命令分别是什么(id/名字×次数)。</summary>
    public string UnknownNote { get; private set; } = "";

    /// <summary>
    /// 记一条认不出来的 RDPGFX 命令。
    ///
    /// 以前这类命令只涨一个「未知命令」计数、日志里从来看不见是哪一条 —— 而它静默丢掉的
    /// 可能正是重画某块区域的唯一一条命令,屏幕上就是那块画面永远停在旧帧上
    /// (窗口阴影的残影最典型)。把 id 记下来,日志一眼就知道缺的是哪条。
    /// </summary>
    public void UnknownCommand(ushort cmd)
    {
        UnknownCommands++;
        _unknownCommands.TryGetValue(cmd, out var count);
        _unknownCommands[cmd] = count + 1;

        UnknownNote = string.Join(" ", _unknownCommands.Select(p =>
        {
            var name = RdpGfxWire.CommandName(p.Key);
            return $"0x{p.Key:X4}{(name.Length > 0 ? "/" + name : "")}×{p.Value}";
        }));
    }

    public int BrokenMessages { get; set; }

    /// <summary>
    /// 解码累计耗时(毫秒)。只有 <c>TALOS_GFX_TRACE</c> 打开时才计 ——
    /// 正常跑不需要它,而它会多一次取时钟。
    ///
    /// 【为什么要有它】帧率本身是**实时指标**,会随服务端内容变化剧烈波动,
    /// 单看一个 fps 数字没法回答「瓶颈在谁身上」。
    /// 拿它和窗口时长比就能分清:
    /// 累加耗时远小于窗口时长 → 我们还有大量余裕,帧率低是服务端没发帧;
    /// 累加耗时接近窗口时长 → 是我们解得慢,得优化管线。
    /// </summary>
    public double DecodeMilliseconds { get; set; }

    /// <summary>单帧解码耗时的峰值(毫秒)。抖动大说明有偶发的重活。</summary>
    public double DecodeMillisecondsMax { get; set; }

    public override string ToString() =>
        $"帧={Frames}(解出 {FramesDecoded}) tile={TilesFirst}(增量 {TilesDifference},UPGRADE {TilesUpgrade}/精化 {UpgradeRefined}) " +
        $"失败={TileFailures} 越界={TileOutOfRange} 整块填={SolidFills} 缓存入={CacheStores} " +
        $"缓存贴={CacheBlits} Clear={ClearBlocks}(失败 {ClearFailures}) " +
        (SurfaceMisses > 0 ? $"无主surface={SurfaceMisses} " : "") +
        (CacheMisses > 0 ? $"缓存缺槽={CacheMisses} " : "") +
        (CacheStoreFailures > 0 ? $"缓存存失败={CacheStoreFailures} " : "") +
        $"Planar={PlanarBlocks}(失败 {PlanarFailures}) 其它编码={OtherCodecs} " +
        (RawBlocks > 0 ? $"裸像素={RawBlocks}(失败 {RawFailures}) " : "") +
        (AvcBlocks > 0 || AvcFailures > 0 ? $"H264={AvcBlocks}(失败 {AvcFailures}) " : "") +
        (AlphaBlocks > 0 || AlphaFailures > 0 ? $"Alpha={AlphaBlocks}(失败 {AlphaFailures}) " : "") +
        (SurfaceBlits > 0 ? $"块搬移={SurfaceBlits} " : "") +
        (SurfaceBlitDrops > 0 ? $"搬移丢弃={SurfaceBlitDrops} " : "") +
        $"未知命令={UnknownCommands} 坏报文={BrokenMessages}" +
        (TileNote.Length > 0 ? $" 最近 tile 失败: {TileNote}" : "") +
        (AvcNote.Length > 0 ? $" H264 失败: {AvcNote}" : "") +
        (UpgradeNote.Length > 0 ? $" UPGRADE 位流: {UpgradeNote}" : "") +
        (ClearNote.Length > 0 ? $" 最近 Clear 失败: {ClearNote}" : "") +
        (PlanarNote.Length > 0 ? $" 最近 Planar 失败: {PlanarNote}" : "") +
        (RawNote.Length > 0 ? $" 最近 Raw 失败: {RawNote}" : "") +
        (AlphaNote.Length > 0 ? $" 最近 Alpha 失败: {AlphaNote}" : "") +
        (UnknownNote.Length > 0 ? $" 未认命令: {UnknownNote}" : "") +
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

    /// <summary>
    /// 每个 tile、每个分量上一帧的逆量化系数，下标 <c>(yIdx*GridWidth+xIdx)*3+分量</c>。
    ///
    /// 【为什么是数组不是字典】整屏一帧有 322 个 tile，串行解要 50~130ms —— 而 tile 之间
    /// 互不相干，并行解是唯一能把这段时间压下去的地方。字典不是线程安全的，而 key 的取值范围
    /// 由 surface 尺寸直接决定(网格宽×高×3)，数组天然够用，并发写不同下标也是安全的。
    /// </summary>
    private readonly short[]?[] _current;

    /// <summary>
    /// 同 <see cref="_current"/> 的下标，存「这一份位流自己的熵解码原样输出」。UPGRADE 靠它的
    /// 符号决定哪个系数走 raw、哪个走 SRL。它**不是** <see cref="_current"/> 的别名:增量 tile
    /// 累加只改 _current，而这里留的只是那一份增量的非零位置(参考实现的 RFX_PROGRESSIVE_TILE::sign)。
    /// </summary>
    private readonly short[]?[] _sign;

    /// <summary>
    /// 每个 tile、每个分量在**上一遍**用的「位深」(分量量化表 + 渐进量化表，逐子带)。
    /// UPGRADE 每个系数要读多少位 = 这里的值 − 这一遍的值，所以它必须跨遍记住。
    /// null 表示还没解过(参考实现那边也是全零，于是 numBits 算成负数、这一段判失败)。
    /// </summary>
    private readonly RdpProgressivePixel.QuantTable?[] _bitPos;

    /// <summary>
    /// 一个线程解一个 tile 所需的全部临时缓冲。
    ///
    /// 【为什么跟线程走而不是跟 tile 走】一帧整屏 322 个 tile，串行解要 50~130ms，
    /// 服务端的渐进编码又是「先 q50 首遍、再 q75 精化」两遍 —— 两段 60ms 拼起来，用户看到的就是
    /// 「先半透明、再慢慢变清楚」的渐入感，中间所有帧还全部排队。tile 之间没有依赖，按线程各给
    /// 一份缓冲并行解，就能把这 60ms 压到十几毫秒。一份约 96KB，不是每个 tile 一份。
    /// </summary>
    private sealed class TileWork
    {
        public readonly short[] Scratch = new short[RdpProgressivePixel.CoefficientCount];
        public readonly short[] Y = new short[RdpProgressivePixel.CoefficientCount];
        public readonly short[] Cb = new short[RdpProgressivePixel.CoefficientCount];
        public readonly short[] Cr = new short[RdpProgressivePixel.CoefficientCount];
        public readonly short[] Temp = new short[RdpProgressivePixel.CoefficientCount];
        public readonly byte[] Bgra = new byte[TileSize * TileStride];
    }

    [ThreadStatic]
    private static TileWork? _tlsWork;

    private static TileWork Work => _tlsWork ??= new TileWork();

    /// <summary>当前 region 里的 tile 头，复用一份避免每帧分配。</summary>
    private readonly List<RdpGfxProgressive.TileHeader> _regionTiles = [];

    private bool[] _tileOk = new bool[64];
    private GfxRect[] _tileRects = new GfxRect[64];
    private string?[] _tileNotes = new string?[64];

    /// <summary>UPGRADE 位流没对齐的第一句提示，由串行段收到 <see cref="RdpGfxRenderStats.UpgradeNote"/>。</summary>
    private string? _upgradeNote;

    public RdpGfxSurface(ushort id, int width, int height)
    {
        Id = id;
        Width = width;
        Height = height;
        _initialized = new(width, height);
        Pixels = new byte[width * height * 4];

        var cells = ((width + TileSize - 1) / TileSize) * ((height + TileSize - 1) / TileSize) * 3;
        _current = new short[]?[cells];
        _sign = new short[]?[cells];
        _bitPos = new RdpProgressivePixel.QuantTable?[cells];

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

    /// <summary>
    /// 这个 surface 有没有被显式映射到输出。
    ///
    /// 【为什么要有这个标记】没映射过的 surface,OutputX/OutputY 都还是 0 ——
    /// 和「映射到输出原点(0,0)」长得一模一样。输出尺寸是拿 surface 的覆盖范围推的,
    /// 不区分这两个就会把服务端拿来当中间缓冲的 surface 也算进去,尺寸算错。
    /// </summary>
    public bool MappedToOutput { get; set; }

    /// <summary>
    /// 它在输出上占多大(MAP_SURFACE_TO_SCALED_OUTPUT 的缩放目标)。
    /// 普通映射时等于自身尺寸。
    /// </summary>
    public int ScaleWidth { get; set; }

    /// <inheritdoc cref="ScaleWidth"/>
    public int ScaleHeight { get; set; }

    /// <summary>自上次 flush 之后动过的像素区域(surface 本地坐标)。</summary>
    public GfxRect Dirty { get; set; }
    private RdpPixelCoverage _initialized;
    internal bool Initialized => _initialized.Complete;
    internal void ResetInitialization() => _initialized = new(Width, Height);

    /// <summary>把一块矩形并入脏区(裁到 surface 内)。ClearCodec 直写像素后靠它标脏。</summary>
    public void MarkDirty(GfxRect rect)
    {
        var area = rect.Clip(Width, Height);
        if (!area.IsEmpty)
        {
            _initialized.Mark(area);
            Dirty = Dirty.Union(area);
        }
    }

    private int GridWidth => (Width + TileSize - 1) / TileSize;

    /// <summary>网格高(和 <see cref="GridWidth"/> 同一口径:向上取整)。</summary>
    private int GridHeight => (Height + TileSize - 1) / TileSize;

    /// <summary>
    /// 解一段 CA_PROGRESSIVE 的 bitmapData。返回 true 表示至少有一个 tile 真的落到像素上。
    ///
    /// 三种 tile 都走到底：SIMPLE / FIRST 解系数(RLGR1 → 逆量化 → 逆 DWT)，
    /// UPGRADE 在已有系数上补低位后重跑逆 DWT。
    ///
    /// 【为什么收 byte[] 而不是 span】tile 解码要并行，而 span 是 ref struct，进不了 lambda。
    /// 所以这里收底层数组 + 起点/长度，内部再按需切片。
    /// </summary>
    public bool TryApplyProgressive(byte[] blob, int blobStart, int blobLength, RdpGfxRenderStats stats)
    {
        var data = blob.AsSpan(blobStart, blobLength);
        var applied = false;
        var offset = 0;

        while (offset + 6 <= data.Length)
        {
            var type = ReadUInt16(data, offset);
            var length = (int)ReadUInt32(data, offset + 2);
            if (length < 6 || offset + length > data.Length)
                break;

            if (type == RdpGfxProgressive.WbtRegion &&
                RdpGfxProgressive.TryReadRegion(data, offset, out var region))
                applied |= ApplyRegion(blob, blobStart, blobLength, region, stats);

            offset += length;
        }

        return applied;
    }

    /// <summary>
    /// 解一个 region 里的所有 tile。
    ///
    /// 先把 tile 头全部扫出来(很快)，再分两段做：
    /// 1. 并行解每个 tile —— 熵解码 + 累加 + 逆 DWT + 写进自己的 64×64 BGRA；
    /// 2. 串行收尾 —— 统计、合并脏区。
    ///
    /// tile 之间在像素上不重叠、在系数上不同下标，所以第 1 段可以放心并行；
    /// 脏区和计数器是共享状态，全部挤到第 2 段。
    /// </summary>
    private bool ApplyRegion(
        byte[] blob, int blobStart, int blobLength, RdpGfxProgressive.Region region, RdpGfxRenderStats stats)
    {
        // 【必须按本帧 blob 的长度裁】_progressiveBuffer 是复用缓冲,常比本帧大。
        // 不裁的话 TryReadTileHeader 的长度校验是拿「整个缓冲」做的,一个「跨帧但不超缓冲」
        // 的坏 tile 长度会过校验,然后解到上一帧残留的字节上(轻则失败计数,重则花 tile 上屏)。
        var data = blob.AsSpan(blobStart, blobLength);
        var p = region.TilesOffset;
        var end = region.TilesOffset + region.TilesLength;

        _regionTiles.Clear();
        while (p + 6 <= end)
        {
            if (!RdpGfxProgressive.TryReadTileHeader(data, p, out var tile))
                break;

            if (tile.Type is RdpGfxProgressive.WbtTileSimple or RdpGfxProgressive.WbtTileFirst
                or RdpGfxProgressive.WbtTileUpgrade)
                _regionTiles.Add(tile);

            p += tile.Length;
        }

        var count = _regionTiles.Count;
        if (count == 0)
            return false;

        if (_tileOk.Length < count)
        {
            var size = Math.Max(count, 64);
            _tileOk = new bool[size];
            _tileRects = new GfxRect[size];
            _tileNotes = new string?[size];
        }

        var tiles = _regionTiles;
        var ok = _tileOk;
        var rects = _tileRects;
        var notes = _tileNotes;

        // 单个 tile 的并行调度开销大过收益，量太少就走串行。
        if (count < 8 || Environment.ProcessorCount < 2)
        {
            for (var i = 0; i < count; i++)
                ok[i] = DecodeTile(blob, blobStart, region, tiles[i], out rects[i], out notes[i]);
        }
        else
        {
            Parallel.For(0, count, i =>
            {
                ok[i] = DecodeTile(blob, blobStart, region, tiles[i], out rects[i], out notes[i]);
            });
        }

        var applied = false;
        for (var i = 0; i < count; i++)
        {
            var tile = tiles[i];
            var upgrade = tile.Type == RdpGfxProgressive.WbtTileUpgrade;
            if (upgrade)
                stats.TilesUpgrade++;
            else
                stats.TilesFirst++;

            if (!ok[i])
            {
                // 【越界的 tile 不算「解码失败」】它是服务端发的索引不对,
                // 不是位流解不开 —— 两个计数混在一起,日志里就会把「服务端发了坏索引」
                // 误读成「我们的熵解码器坏了」。分开记,诊断才指得准。
                var note = notes[i];
                if (note is not null && note.Contains("tile 索引越界"))
                {
                    stats.TileOutOfRange++;
                    if (stats.TileNote.Length == 0)
                        stats.TileNote = note;
                }
                else
                {
                    Fail(stats, tile, notes[i] ?? "解码失败");
                }
                continue;
            }

            if (!upgrade && (tile.Flags & RdpProgressivePixel.TileDifferenceFlag) != 0)
                stats.TilesDifference++;
            if (upgrade)
                stats.UpgradeRefined++;

            // 块落在 surface 外面:只记数，不动脏区。
            if (rects[i].IsEmpty)
            {
                stats.TileOutOfRange++;
                continue;
            }

            // 直接标脏:Pixels 是所有编解码的唯一真相源,渐进 tile 与
            // SOLID_FILL / ClearCodec / 缓存贴片写同一块像素,不存在跨层覆盖。
            // 只并 tile 自己的矩形,不并外包围盒 —— 两个不相邻 tile 之间的缝隙
            // 绝不能被顺带拷走(之前就是这里把黑缝拷上了记事本)。
            MarkDirty(rects[i]);
            applied = true;
        }

        // UPGRADE 的对齐提示只在第一次落到统计里，跟并行段收上来的合并。
        if (stats.UpgradeNote.Length == 0 && _upgradeNote is { } upgradeNote)
            stats.UpgradeNote = upgradeNote;

        return applied;
    }

    /// <summary>解一个 tile 并直接写进 surface 像素。串行/并行两条路共用。</summary>
    private bool DecodeTile(
        byte[] blob, int blobStart, RdpGfxProgressive.Region region,
        RdpGfxProgressive.TileHeader tile, out GfxRect rect, out string? note) =>
        tile.Type == RdpGfxProgressive.WbtTileUpgrade
            ? ApplyUpgrade(blob, blobStart, region, tile, Work, out rect, out note)
            : ApplyFirst(blob, blobStart, region, tile, Work, out rect, out note);

    /// <summary>
    /// 一个 tile 的系数槽下标基址(每个 tile 三个分量,各占一个槽)。
    ///
    /// 【必须先校验索引合法性】<c>key</c> 直接当数组下标用,而 tile 头里的
    /// xIdx/yIdx 是服务端给的 16 位数 —— 越界时 <see cref="Coeffs"/> 会直接
    /// IndexOutOfRangeException。而这个异常会一路冒到 <c>RdpClient</c> 的兜底 catch,
    /// **整条 GFX 报文被丢掉**:一块越界的 tile 就让这一帧完全不更新。
    /// 所以越界的 tile 在这里就该被挡下来,记一次「越界」然后跳过。
    /// </summary>
    private bool TryTileKey(RdpGfxProgressive.TileHeader tile, out int key, out string? note)
    {
        key = 0;
        note = null;

        if (tile.XIdx < 0 || tile.YIdx < 0 ||
            tile.XIdx >= GridWidth || tile.YIdx >= GridHeight)
        {
            note = $"tile 索引越界({tile.XIdx},{tile.YIdx}),网格 {GridWidth}x{GridHeight}";
            return false;
        }

        key = (tile.YIdx * GridWidth + tile.XIdx) * 3;
        return true;
    }

    /// <summary>
    /// 一块 64×64 tile、单个分量经三级小波后的系数个数 = 像素数。
    /// </summary>
    private bool ApplyFirst(
        byte[] blob, int blobStart, RdpGfxProgressive.Region region, RdpGfxProgressive.TileHeader tile,
        TileWork work, out GfxRect rect, out string? note)
    {
        rect = GfxRect.Empty;
        note = null;

        if (!TryTileKey(tile, out var key, out note))
            return false;

        if (!TryReadQuantTables(region, tile,
                out var quantY, out var quantCb, out var quantCr,
                out var progY, out var progCb, out var progCr))
        {
            note = "量化表取不到(quality 越界)";
            return false;
        }

        var yStart = blobStart + tile.DataOffset;
        var cbStart = yStart + tile.ComponentLengths[0];
        var crStart = cbStart + tile.ComponentLengths[1];
        var crEnd = crStart + tile.ComponentLengths[2];

        var differ = (tile.Flags & RdpProgressivePixel.TileDifferenceFlag) != 0;

        if (!Accumulate(key, blob.AsSpan(yStart, cbStart - yStart), quantY, progY, differ, work) ||
            !Accumulate(key + 1, blob.AsSpan(cbStart, crStart - cbStart), quantCb, progCb, differ, work) ||
            !Accumulate(key + 2, blob.AsSpan(crStart, crEnd - crStart), quantCr, progCr, differ, work))
        {
            note = "首遍位流解不出 4096 个系数";
            return false;
        }

        // 记住这一遍的位深：下一个 UPGRADE 就靠它算 numBits。
        _bitPos[key] = quantY.Plus(progY);
        _bitPos[key + 1] = quantCb.Plus(progCb);
        _bitPos[key + 2] = quantCr.Plus(progCr);

        RdpProgressivePixel.Decoder.RenderCoefficients(
            Coeffs(_current, key), Coeffs(_current, key + 1), Coeffs(_current, key + 2),
            work.Bgra, TileStride, work.Y, work.Cb, work.Cr, work.Temp);

        // 块落在 surface 外面不算解码失败，只是没粘贴位置(rect 留空，由串行段收回 TileOutOfRange)。
        BlitFrom(work.Bgra, tile.XIdx, tile.YIdx, out rect);
        return true;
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
        byte[] blob, int blobStart, RdpGfxProgressive.Region region, RdpGfxProgressive.TileHeader tile,
        TileWork work, out GfxRect rect, out string? note)
    {
        rect = GfxRect.Empty;
        note = null;

        if (!TryTileKey(tile, out var key, out note))
            return false;

        if (!TryReadQuantTables(region, tile,
                out var quantY, out var quantCb, out var quantCr,
                out var progY, out var progCb, out var progCr))
        {
            note = "量化表取不到(quality 越界)";
            return false;
        }

        // 这一遍的位深(分量表 + 渐进表)；上一遍的位深由 _bitPos 记着,
        // 两者之差就是每个系数要读的位数。
        var bitY = quantY.Plus(progY);
        var bitCb = quantCb.Plus(progCb);
        var bitCr = quantCr.Plus(progCr);

        if (!TryUpgradeTables(key, bitY, out var shiftY, out var numY) ||
            !TryUpgradeTables(key + 1, bitCb, out var shiftCb, out var numCb) ||
            !TryUpgradeTables(key + 2, bitCr, out var shiftCr, out var numCr))
        {
            note = "这一遍的位深不高于上一遍(numBits 为负)";
            return false;
        }

        var lengths = tile.ComponentLengths;
        var data = blob.AsSpan(blobStart + tile.DataOffset, tile.ComponentTotal);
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
            note = "UPGRADE 位流解不开";
            return false;
        }

        // 位流没对齐不拦上屏 —— 但这是「numBits 算歪了」的证据,留一句给串行段收。
        // 并行时多个 tile 可能同时写，用 Interlocked 换掉第一个非空值就行:
        // 这只是诊断信息，丢掉几条不影响上屏正确性。
        if (yStats.Note.Length > 0 || cbStats.Note.Length > 0 || crStats.Note.Length > 0)
        {
            var text = yStats.Note.Length > 0 ? $"Y {yStats.Note}"
                : cbStats.Note.Length > 0 ? $"Cb {cbStats.Note}"
                : $"Cr {crStats.Note}";
            Interlocked.CompareExchange(ref _upgradeNote, text, null);
        }

        // 这一遍成功才算数：下一遍的 numBits 从它算。
        _bitPos[key] = bitY;
        _bitPos[key + 1] = bitCb;
        _bitPos[key + 2] = bitCr;

        RdpProgressivePixel.Decoder.RenderCoefficients(
            y, cb, cr, work.Bgra, TileStride, work.Y, work.Cb, work.Cr, work.Temp);

        BlitFrom(work.Bgra, tile.XIdx, tile.YIdx, out rect);
        return true;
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
        var previous = _bitPos[key] ?? default;
        return bitPos.TryMinusOne(out shift) && previous.TryMinus(bitPos, out numBits);
    }

    /// <summary>取一个 (tile, 分量) 的系数缓冲区；没解过就给一块全零的。</summary>
    private static short[] Coeffs(short[]?[] store, int key) =>
        store[key] ??= new short[RdpProgressivePixel.CoefficientCount];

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
        bool differ, TileWork work)
    {
        if (!RdpProgressivePixel.Decoder.TryReadCoefficients(
                data, quant, progressive, work.Scratch, Coeffs(_sign, key)))
            return false;

        if (differ && _current[key] is { } existing)
        {
            var delta = work.Scratch;
            for (var i = 0; i < delta.Length; i++)
            {
                var sum = existing[i] + delta[i];
                existing[i] = sum > short.MaxValue ? short.MaxValue
                    : sum < short.MinValue ? short.MinValue
                    : (short)sum;
            }

            return true;
        }

        _current[key] = (short[])work.Scratch.Clone();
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

    /// <summary>
    /// 把一块解好的 64×64 贴到 surface 的 (xIdx,yIdx)，返回落到的像素矩形。
    ///
    /// 【边界必须裁着贴,不能整块丢】桌面尺寸不是 64 的整数倍(实测 1460×850),
    /// 最后一列/最后一行只露出半块。以前这里要求整块 64×64 完全落在 surface 内,
    /// 于是每帧丢掉 23 + 14 − 1 = 36 块边界 tile(统计里「越界」每帧 +36),
    /// 右边 52px、下边 18px 永远画不出来 —— 用户看到的「右边一条黑 + 底部一条黑」就是它。
    ///
    /// 这里在并行段被调，所以**不碰** Dirty(共享状态，由串行段合并)。
    /// </summary>
    private bool BlitFrom(byte[] bgra, int xIdx, int yIdx, out GfxRect rect)
    {
        rect = GfxRect.Empty;
        var x = xIdx * TileSize;
        var y = yIdx * TileSize;
        var width = Math.Min(TileSize, Width - x);
        var height = Math.Min(TileSize, Height - y);
        if (x < 0 || y < 0 || width <= 0 || height <= 0)
            return false;

        // 直接写 Pixels:它是所有编解码的唯一真相源,渐进 tile 与
        // SOLID_FILL / ClearCodec / 缓存贴片写同一块像素,不存在跨层覆盖。
        // tile 各占 64x64 网格互不重叠,并行写安全;脏区由串行段合并。
        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(bgra, row * TileStride, Pixels, ((y + row) * Width + x) * 4, width * 4);

        rect = new GfxRect(x, y, width, height);
        return true;
    }

    /// <summary>
    /// 把 ALPHACODEC 解出的 alpha 平面打到已有像素上(RGB 不动,只改 A)。
    /// 菜单阴影/半透明窗口就靠它,不解的话直接丢弃会留下白底残影。
    /// 上屏仍是不透明合成:只把非 0 alpha 收敛到 255,不做真混合。
    /// </summary>
    public void BlitAlpha(byte[] alpha, int width, int height, int x, int y)
    {
        if (width <= 0 || height <= 0 || alpha.Length < width * height)
            return;

        var area = new GfxRect(x, y, width, height).Clip(Width, Height);
        if (area.IsEmpty)
            return;

        // 不透明合成:桌面本身不做真 alpha 混合,这里只消费这块 alpha 流
        // (免得它变成「未解编码」一直攒着),像素保持不透明,顺带把 A 字节收敛到 255。
        // 菜单阴影这类半透明因此不会留下白底残影,也不会因为 A=0 透出黑底。
        for (var row = 0; row < area.Height; row++)
        {
            var dstRow = ((area.Y + row) * Width + area.X) * 4 + 3;
            for (var col = 0; col < area.Width; col++)
                Pixels[dstRow + col * 4] = 0xFF;
        }

        Dirty = Dirty.Union(area);
    }

    /// <summary>
    /// 纯色填充。<paramref name="argb"/> 按线上小端读出来就是 0xAARRGGBB。
    ///
    /// 【alpha 一律写 255】GFX surface 的像素格式是 XRGB(高字节不用),服务端也就不填它 ——
    /// 实测两个 SOLID_FILL 的 fillPixel 分别读到 0x00000000 和 0x00FF0000,alpha 全是 0。
    /// 照抄下来就是「全透明」,上屏时透过 WPF 的 alpha 合成露出底色(黑)。
    /// 这里只取 RGB,alpha 固定不透明。
    /// </summary>
    public void Fill(uint argb, GfxRect rect)
    {
        var area = rect.Clip(Width, Height);
        if (area.IsEmpty)
            return;

        var b = (byte)argb;
        var g = (byte)(argb >> 8);
        var r = (byte)(argb >> 16);
        const byte a = 255;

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

        MarkDirty(area);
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

        return new GfxCachedBitmap(area.Width, area.Height, bgra) { Initialized = _initialized.Contains(area) };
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
        if (bitmap.Initialized) _initialized.Mark(new GfxRect(x, y, width, height));
        else _initialized = new(Width, Height);
    }

    /// <summary>
    /// 从一块 BGRA 里截取一个子矩形,贴到 surface 的指定位置。
    ///
    /// 【为什么需要它】AVC420 的 regionRects 是一组「局部更新」矩形,
    /// 每个矩形的像素来自解码帧里**同一个坐标**的位置(源=目标),
    /// 而不是从帧的原点(0,0)拷。整块贴会把「左上角的像素」画到「右下角」去。
    /// 详见 <see cref="RdpGfxRenderer"/> 里 ApplyAvc420 的说明。
    ///
    /// 参数:
    ///   bgra     —— 解码出来的像素,行距 = srcStride×4
    ///   srcStride—— bgra 的每行像素数
    ///   srcX/srcY —— 取块在 bgra 里的左上角
    ///   width/height —— 取块大小
    ///   dstX/dstY —— 贴到 surface 的哪个位置
    /// </summary>
    public void BlitBgraRegion(
        ReadOnlySpan<byte> bgra, int srcStride, int srcX, int srcY,
        int width, int height, int dstX, int dstY)
    {
        if (width <= 0 || height <= 0 || srcStride <= 0)
            return;

        // 源区域必须完整在 bgra 之内。
        if (srcX < 0 || srcY < 0 ||
            srcX + width > srcStride ||
            (long)(srcY + height) * srcStride * 4 > bgra.Length)
            return;

        var area = new GfxRect(dstX, dstY, width, height).Clip(Width, Height);
        if (area.IsEmpty)
            return;

        var skipX = area.X - dstX;
        var skipY = area.Y - dstY;

        for (var row = 0; row < area.Height; row++)
        {
            var src = ((srcY + skipY + row) * srcStride + srcX + skipX) * 4;
            var dst = ((area.Y + row) * Width + area.X) * 4;

            bgra.Slice(src, area.Width * 4).CopyTo(Pixels.AsSpan(dst));
        }

        MarkDirty(area);
    }

    /// <summary>
    /// 把一块 BGRA 贴到 surface 的 (x,y),**源的行距和要贴的宽度可以不同**。
    ///
    /// 【为什么需要这条】AVC444 的 BGRA 是按「按 16 对齐的画幅」生成的
    /// (1460×850 的桌面对齐成 1472×864),所以:
    ///   · 源的行距是 1472(每行 1472 个像素)
    ///   · 但真正要贴出去的只有 1460×850(真实画幅)
    ///
    /// 之前是拿 1460 当行距去贴 1472 行距的缓冲,
    /// 每行少 12 像素、逐行累积剪切 —— **画面被斜着切开,满屏噪点**,
    /// 而且解码统计「零失败」,完全看不出哪里错了。
    ///
    /// 这条路径把两者分开:按 stride 取源、按 drawW×drawH 决定画多少。
    /// </summary>
    /// <param name="bgra">源像素。</param>
    /// <param name="stride">源的行距(像素数)。</param>
    /// <param name="drawW">要贴的宽。</param>
    /// <param name="drawH">要高。</param>
    /// <param name="x">目标左上角 x。</param>
    /// <param name="y">目标左上角 y。</param>
    public void BlitBgraCrop(
        ReadOnlySpan<byte> bgra, int stride, int drawW, int drawH, int x, int y)
    {
        if (stride <= 0 || drawW <= 0 || drawH <= 0)
            return;
        if (bgra.Length < stride * drawH * 4)
            return;

        var area = new GfxRect(x, y, drawW, drawH).Clip(Width, Height);
        if (area.IsEmpty)
            return;

        var srcX = area.X - x;
        var srcY = area.Y - y;

        for (var row = 0; row < area.Height; row++)
        {
            var src = ((srcY + row) * stride + srcX) * 4;
            var dst = ((area.Y + row) * Width + area.X) * 4;

            bgra.Slice(src, area.Width * 4).CopyTo(Pixels.AsSpan(dst));
        }

        MarkDirty(area);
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

        MarkDirty(area);
    }

    /// <summary>
    /// 把一块裸 BGRX 像素(XRGB_8888:小端 B、G、R、X)贴到 surface 的 (x,y)。
    ///
    /// 【X 字节一律填 0xFF】XRGB 的第 4 字节是「不用」的,照抄下来就是全透明 ——
    /// 上屏时透过 alpha 合成露出底色(黑),表现出来是「一块黑」。
    /// 这和 SOLID_FILL 的 fillPixel 是同一个坑(见 <see cref="Fill"/>)。
    ///
    /// 行距 = width×4(规范:像素从左到右、从上到下排列)。
    /// </summary>
    public void BlitBgrx(ReadOnlySpan<byte> bgrx, int width, int height, int x, int y)
    {
        if (width <= 0 || height <= 0 || bgrx.Length < width * height * 4)
            return;

        var area = new GfxRect(x, y, width, height).Clip(Width, Height);
        if (area.IsEmpty)
            return;

        var srcX = area.X - x;
        var srcY = area.Y - y;

        for (var row = 0; row < area.Height; row++)
        {
            var src = ((srcY + row) * width + srcX) * 4;
            var dst = ((area.Y + row) * Width + area.X) * 4;

            bgrx.Slice(src, area.Width * 4).CopyTo(Pixels.AsSpan(dst));

            // 把刚拷进来的那一块的 X 字节改成不透明。只动刚写进去的像素,
            // 不会碰到这块之外的任何东西。
            for (var i = 3; i < area.Width * 4; i += 4)
                Pixels[dst + i] = 0xFF;
        }

        MarkDirty(area);
    }

    /// <summary>S2S 自拷贝用的快照缓冲(见 <see cref="BlitFrom"/>)。跨调用留着,省得每次重分配。</summary>
    private byte[] _blitScratch = [];

    /// <summary>
    /// 把另一块 surface 的矩形搬到本 surface 的 (dx,dy)(SURFACE_TO_SURFACE)。
    ///
    /// 同块自拷贝也要支持(服务端拖动窗口时就靠它,实测一次搬 1020×660),所以源和目标
    /// 必然大面积重叠:逐行 BlockCopy 只能解决**行间**重叠(向下搬要先拷最后一行);
    /// **行内**重叠得先整块取快照 —— 否则向右搬时读到的正是刚写进去的字节,
    /// 内容会沿水平方向被拖成一片,关闭窗口后的标题/菜单文字就是这么“焊”在壁纸上的。
    /// </summary>
    public bool BlitFrom(RdpGfxSurface source, GfxRect rect, int dx, int dy)
    {
        var area = rect.Clip(source.Width, source.Height);
        if (area.IsEmpty)
            return false;

        // 目标矩形裁到本 surface 内。
        //
        // 【目标为负不能丢】窗口向左/向上滑出屏幕时，服务端发的目标点就是负的(补码读成
        // 655xx)。以前这里 <0 直接 return false,整块丢弃 —— 窗口就停在旧位置,屏幕上留下
        // 一整块动画中间态的残影,这正是「关窗后标题栏/菜单还挂在那」的根因。
        // 正确做法是把越界的那部分**两边一起裁**:目标往右/下收多少,源就跟着往右/下移多少。
        var tx = Math.Max(0, dx);
        var ty = Math.Max(0, dy);
        var shiftX = tx - dx;
        var shiftY = ty - dy;

        var availW = area.Width - shiftX;
        var availH = area.Height - shiftY;
        var width = Math.Min(availW, Width - tx);
        var height = Math.Min(availH, Height - ty);
        if (width <= 0 || height <= 0)
            return false;

        var sx = area.X + shiftX;
        var sy = area.Y + shiftY;
        var initialized = source._initialized.Contains(new GfxRect(sx, sy, width, height));

        if (ReferenceEquals(source, this))
        {
            var need = width * height * 4;
            if (_blitScratch.Length < need)
                _blitScratch = new byte[need];

            var scratch = _blitScratch;
            for (var row = 0; row < height; row++)
                Buffer.BlockCopy(
                    Pixels, ((sy + row) * Width + sx) * 4,
                    scratch, row * width * 4, width * 4);

            for (var row = 0; row < height; row++)
                Buffer.BlockCopy(
                    scratch, row * width * 4,
                    Pixels, ((ty + row) * Width + tx) * 4, width * 4);
        }
        else
        {
            for (var row = 0; row < height; row++)
                Buffer.BlockCopy(
                    source.Pixels, ((sy + row) * source.Width + sx) * 4,
                    Pixels, ((ty + row) * Width + tx) * 4, width * 4);
        }

        Dirty = Dirty.Union(new GfxRect(tx, ty, width, height));
        if (initialized) _initialized.Mark(new GfxRect(tx, ty, width, height));
        else _initialized = new(Width, Height);
        return true;
    }

    /// <summary>
    /// 把脏区抄到输出画布上并清空脏标记。
    /// <paramref name="changed"/> 记录本次是否真的改动了画布像素:与画布内容完全一致的重绘
    /// (刷新回包把同样的画面重发一遍)不会置位,自愈判定据此不再把它们当成新活动。
    /// </summary>
    public void FlushTo(
        byte[] canvas, int canvasWidth, int canvasHeight, ref GfxRect output, ref bool changed)
    {
        var area = Dirty;
        Dirty = GfxRect.Empty;
        if (area.IsEmpty)
            return;

        // 【缩放映射】MAP_SURFACE_TO_SCALED_OUTPUT 让服务端按 targetWidth×targetHeight
        // 把 surface 缩放后贴到输出。输出尺寸是按缩放后的尺寸算的,
        // 这里不缩放的话画面就比输出小一块(右下角空出来)。
        var scaleX = ScaleWidth > 0 ? ScaleWidth / (double)Width : 1.0;
        var scaleY = ScaleHeight > 0 ? ScaleHeight / (double)Height : 1.0;

        if (Math.Abs(scaleX - 1.0) > 0.001 || Math.Abs(scaleY - 1.0) > 0.001)
        {
            FlushScaled(canvas, canvasWidth, canvasHeight, area, scaleX, scaleY, ref output);
            changed = true;     // 缩放路径少见,保守当作有改动
            return;
        }

        // 目标矩形 = surface 本地矩形平移到输出坐标,再裁进画布。
        var dst = new GfxRect(OutputX + area.X, OutputY + area.Y, area.Width, area.Height)
            .Clip(canvasWidth, canvasHeight);
        if (dst.IsEmpty)
            return;

        var srcX = dst.X - OutputX;
        var srcY = dst.Y - OutputY;
        var rowBytes = dst.Width * 4;

        for (var row = 0; row < dst.Height; row++)
        {
            var srcOffset = ((srcY + row) * Width + srcX) * 4;
            var dstOffset = ((dst.Y + row) * canvasWidth + dst.X) * 4;

            // 还没发现改动时先比一下:像素一模一样就既不算改动、也不用再拷。
            if (!changed &&
                !new ReadOnlySpan<byte>(Pixels, srcOffset, rowBytes)
                    .SequenceEqual(new ReadOnlySpan<byte>(canvas, dstOffset, rowBytes)))
                changed = true;

            if (changed)
                Buffer.BlockCopy(Pixels, srcOffset, canvas, dstOffset, rowBytes);
        }

        output = output.Union(dst);
    }

    /// <summary>
    /// 按缩放比例把脏区搬到输出画布上(最近邻)。
    ///
    /// 【为什么用最近邻】这是「服务端让客户端缩放」的兜底路径,不是主路径 ——
    /// 主路径是服务端直接按目标尺寸发像素过来。只有服务端明确要求缩放时才走这里,
    /// 画面清晰度差一点也比尺寸对不上强。
    /// </summary>
    private void FlushScaled(
        byte[] canvas, int canvasWidth, int canvasHeight, GfxRect area,
        double scaleX, double scaleY, ref GfxRect output)
    {
        // 脏区按缩放比例放大,再平移到输出坐标。
        var scaled = new GfxRect(
            OutputX + (int)Math.Floor(area.X * scaleX),
            OutputY + (int)Math.Floor(area.Y * scaleY),
            (int)Math.Ceiling(area.Width * scaleX),
            (int)Math.Ceiling(area.Height * scaleY))
            .Clip(canvasWidth, canvasHeight);
        if (scaled.IsEmpty)
            return;

        for (var row = 0; row < scaled.Height; row++)
        {
            // 目标行对应的源行:反算回去,取最近的一行。
            var srcY = area.Y + (int)((scaled.Y + row - OutputY) / scaleY);
            if (srcY < 0) srcY = 0;
            if (srcY >= Height) srcY = Height - 1;

            var dstRow = (scaled.Y + row) * canvasWidth + scaled.X;
            var srcRow = srcY * Width;

            for (var col = 0; col < scaled.Width; col++)
            {
                var srcX = area.X + (int)((scaled.X + col - OutputX) / scaleX);
                if (srcX < 0) srcX = 0;
                if (srcX >= Width) srcX = Width - 1;

                var src = (srcRow + srcX) * 4;
                var dst = (dstRow + col) * 4;
                canvas[dst] = Pixels[src];
                canvas[dst + 1] = Pixels[src + 1];
                canvas[dst + 2] = Pixels[src + 2];
                canvas[dst + 3] = Pixels[src + 3];
            }
        }

        output = output.Union(scaled);
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
}
