using System;
using System.Collections.Generic;
using TalosDesk.Remote;

namespace TalosDesk.Rdp;

/// <summary>
/// MS-RDPEGFX 的绘图命令分派:surface 生命周期、WIRE_TO_SURFACE(CA_PROGRESSIVE)、
/// SOLID_FILL、缓存命令,以及 START_FRAME / END_FRAME 的成帧与脏区合并。
///
/// 输出直接写进调用方给的画布数组(就是 <see cref="RdpFramebuffer.Pixels"/>),
/// 所以上屏那一步不需要再拷一遍整屏。
///
/// 一条通道报文里可能装好几条命令,也可能只有半帧 —— START_FRAME 和 END_FRAME
/// 经常分在两条报文里(实测 msg-0004 只有 START_FRAME + WIRE,END_FRAME 在 msg-0005),
/// 所以「帧」的状态必须跨报文留着。
///
/// 目前解 CA_PROGRESSIVE(0x0009/0x000D)、CLEARCODEC(0x0008)、PLANAR(0x000A)、
/// UNCOMPRESSED(0x0000)、AVC420(0x000B,H.264)、ALPHACODEC(0x000C)
/// 与 AVC444/AVC444v2(0x000E/0x000F,H.264 的 YUV444 模式)。
/// </summary>
public sealed class RdpGfxRenderer
{
    /// <summary>
    /// 每收到一块 H.264 码块就回调一次(codec + 原始 bitmapData)。
    ///
    /// 【为什么要有】AVC444 的线格式要靠真字节才能验:两个子流怎么切、
    /// LC 字段怎么算、辅助视图的码流能不能单独解 —— 这些都得对着真数据看。
    /// 只在诊断时挂上,平时为 null,不影响热路径。
    /// </summary>
    public Action<ushort, byte[]>? H264BlockReceived;

    /// <summary>
    /// AVC444/AVC444v2 的常驻解码会话。
    ///
    /// 【为什么必须缓存】AVC444 的码块是一条**连续的**码流
    /// (实测 frame_num 从 0 到 37 严格连续),P 帧要引用前一帧。
    /// 每块新开一个解码器 → DPB(参考帧缓存)是空的 → P 帧全解不出来。
    /// </summary>
    private RdpAvc444Session? _avcSession;

    /// <summary>当前会话对应的是不是 AVC444v2(辅助视图布局不同,不能混用)。</summary>
    private bool _avcSessionV2;

    /// <summary>
    /// 渲染画布。**可以换** —— 见 <see cref="CanvasResize"/>。
    ///
    /// 【为什么要能换】GFX 模式下服务端改分辨率不会发 Demand Active,
    /// 它只会 RESET_GRAPHICS + 重建 surface(MS-RDPEDISP 1.3)。新 surface 的尺寸
    /// 就是新的桌面尺寸,画布必须跟着换 —— 不换的话新画面会被塞进老画布的左上角,
    /// 右边留一条老帧的脏像素,窗格再按老尺寸缩放,整幅画面就是「左边清楚、右边花」。
    /// </summary>
    private byte[] _canvas;
    private int _canvasWidth;
    private int _canvasHeight;

    private readonly Dictionary<ushort, RdpGfxSurface> _surfaces = [];
    private readonly Dictionary<ushort, GfxCachedBitmap> _cache = [];

    /// <summary>
    /// 输出画布的尺寸:所有「映射到输出」的 surface 的覆盖范围并起来。
    ///
    /// 【口径】MAP_SURFACE_TO_OUTPUT 给的是 surface 在输出上的原点,输出本身没有尺寸字段;
    /// 输出尺寸得由 surface 的尺寸推出来(单显示器全桌面会话下 surface 就是整块桌面)。
    /// </summary>
    private int _outputWidth;
    private int _outputHeight;

    /// <summary>渐进块解码前的暂存区(并行段只能用数组，进不去 span)。按需扩容，不回收。</summary>
    private byte[] _progressiveBuffer = new byte[64 * 1024];

    /// <summary>
    /// CLEARCODEC 解码器。必须跨块复用 —— vBar/字形缓存就存在它身上。
    /// </summary>
    private readonly RdpClearCodec _clear = new();

    /// <summary>surface 单边最大像素(8192 足够覆盖所有真实桌面)。</summary>
    private const int MaxSurfaceDimension = 8192;

    /// <summary>surface 像素上限(64MB = 1600 万像素,约 4096×4096)。</summary>
    private const long MaxSurfaceBytes = 64L * 1024 * 1024;

    /// <summary>PIXEL_FORMAT_XRGB_8888:32bpp,第四字节不用(MS-RDPEGFX 2.2.1.4)。</summary>
    private const byte PixelFormatXrgb8888 = 0x20;

    /// <summary>PIXEL_FORMAT_ARGB_8888:32bpp,第四字节是 alpha。</summary>
    private const byte PixelFormatArgb8888 = 0x21;

    private bool _frameOpen;
    private uint _frameId;

    /// <summary><c>TALOS_S2S_TRACE=1</c> 时把 SURFACE_TO_SURFACE 的搬运参数写一行日志(Console.Error 在 GUI 进程里没有落点)。</summary>
    private static readonly bool _traceS2S =
        Environment.GetEnvironmentVariable("TALOS_S2S_TRACE") == "1";

    internal RenderPerformance? Performance { get; init; }

    public RdpGfxRenderer(byte[] canvas, int width, int height)
    {
        if (canvas.Length < width * height * 4)
            throw new ArgumentException($"画布至少需要 {width * height * 4} 字节,实际 {canvas.Length}", nameof(canvas));

        _canvas = canvas;
        _canvasWidth = width;
        _canvasHeight = height;
    }

    /// <summary>渲染目标是哪块画布。窗格外换帧缓冲(改分辨率)时靠它判断要不要挂新画布。</summary>
    public byte[] Canvas => _canvas;
    private RdpPixelCoverage? _initializedOutput;
    private RdpFirstImageConfirmation _firstImage = new();
    internal bool CompleteImage => _initializedOutput?.Complete == true;

    internal void BeginFirstImageRefresh()
    {
        if (!_firstImage.BeginRefresh()) return;
        ResetFirstImageCoverage();
    }

    private void ResetFirstImageCoverage()
    {
        _initializedOutput = null;
        foreach (var surface in _surfaces.Values) surface.ResetInitialization();
        // 保留像素和缓存槽以供协议正常使用，但旧缓存不能证明刷新后的像素覆盖。
        foreach (var slot in _cache.Keys.ToArray())
            _cache[slot] = _cache[slot] with { Initialized = false };
    }

    /// <summary>
    /// 换一块画布(帧缓冲被 ConfirmActive 换掉时用)。surface 与输出尺寸作废,
    /// 但 **保留** GFX 缓存槽、ClearCodec 的 vBar/字形缓存和 AVC 会话 ——
    /// 服务端跨尺寸变化仍可能引用旧缓存槽/字形索引,重建整个渲染器会把它们全丢掉。
    /// </summary>
    public void AttachCanvas(byte[] canvas, int width, int height)
    {
        if (canvas.Length < width * height * 4)
            throw new ArgumentException($"画布至少需要 {width * height * 4} 字节,实际 {canvas.Length}", nameof(canvas));

        _canvas = canvas;
        _canvasWidth = width;
        _canvasHeight = height;
        _surfaces.Clear();
        _initializedOutput = null;
        _firstImage = new();
        _outputWidth = 0;
        _outputHeight = 0;
    }

    public int Width => _canvasWidth;

    public int Height => _canvasHeight;

    /// <summary>输出画布的尺寸(由映射到输出的 surface 推出来)。0 表示还没映射过。</summary>
    public int OutputWidth => _outputWidth;

    /// <summary>输出画布的尺寸(由映射到输出的 surface 推出来)。0 表示还没映射过。</summary>
    public int OutputHeight => _outputHeight;

    /// <summary>
    /// 输出尺寸变了、要换画布时回调一次:传新宽高,返回新的画布数组。
    ///
    /// 返回 null 表示不换(调用方拒绝了这个尺寸)—— 这时老画布留着,画面照旧按老尺寸上屏,
    /// 顶多糊一点,不会崩。回调在 <see cref="Process"/> 内部、flush 之前触发,
    /// 所以 surface 上刚解出来的像素会直接落进新画布,不会白丢一帧。
    ///
    /// 【为什么要回调而不是渲染器自己 new】帧缓冲是 <see cref="RdpFramebuffer"/>,
    /// 换掉它得让 <see cref="RdpClient"/> 知道 —— 只有那边知道新的帧缓冲该给谁看。
    /// </summary>
    public Func<int, int, byte[]?>? CanvasResize { get; set; }

    /// <summary>上一次换画布时用掉的尺寸(给调用方判断「确实换过了」)。</summary>
    public bool CanvasResized { get; private set; }

    /// <summary>取走「画布换过尺寸」这个标记(取过就复位)。</summary>
    public bool TakeCanvasResized()
    {
        var value = CanvasResized;
        CanvasResized = false;
        return value;
    }

    public RdpGfxRenderStats Stats { get; } = new();

    /// <summary>已提交的帧数,包括 END_FRAME 空帧和没有帧标记的绘图提交。</summary>
    public int Frames => Stats.Frames;

    /// <summary>收到 END_FRAME 的累计次数,包括无绘图的空帧;不包含帧外绘图。</summary>
    public int FramesDecoded => Stats.FramesDecoded;

    /// <summary>
    /// 上一次 <see cref="Process"/> 之后,这一报文该不该回 FRAME_ACKNOWLEDGE。
    ///
    /// 单独一个标记而不是拿帧号 0 当哨兵 —— 帧号 0 本身是合法的
    /// (服务端的第一个帧就是 0),拿它当「没有」的记号会漏掉那一帧的 ack。
    /// </summary>
    public bool ShouldAcknowledge { get; private set; }

    /// <summary>
    /// 处理一条 GFX 通道报文(已拆信封、已解 RDP8 的内层明文,里面是若干条 RDPGFX 命令)。
    ///
    /// 返回 true 表示有已完成帧,或帧外绘图已经提交;未结束的帧继续留在 surface 中。
    /// 调用方只需将本报文已提交画面的脏区合并后上屏一次。
    ///
    /// <paramref name="ackFrameId"/> 是本报文最后一个 END_FRAME 的帧号,包括合法的帧号 0。
    /// 是否回 FRAME_ACKNOWLEDGE 由 <see cref="ShouldAcknowledge"/> 判断,
    /// 累计解帧数按每个 END_FRAME 计数,不能按通道报文计数。
    /// </summary>
    public bool Process(ReadOnlySpan<byte> plain, out GfxRect dirty, out uint ackFrameId)
    {
        var started = Performance?.Start() ?? 0;
        try
        {
            return ProcessCore(plain, out dirty, out ackFrameId);
        }
        finally
        {
            Performance?.Finish(RenderStage.GfxProcess, started, plain.Length);
        }
    }

    private bool ProcessCore(ReadOnlySpan<byte> plain, out GfxRect dirty, out uint ackFrameId)
    {
        dirty = GfxRect.Empty;
        ackFrameId = 0;
        ShouldAcknowledge = false;
        LastFlushChanged = false;
        var changed = false;

        Stats.Messages++;

        var offset = 0;
        while (offset + RdpGfxWire.HeaderSize <= plain.Length)
        {
            var cmd = ReadUInt16(plain, offset);
            var length = (int)ReadUInt32(plain, offset + 4);
            if (length < RdpGfxWire.HeaderSize || length > plain.Length - offset)
            {
                Stats.BrokenMessages++;
                break;
            }

            var body = plain.Slice(offset + RdpGfxWire.HeaderSize, length - RdpGfxWire.HeaderSize);
            if (Performance is { Enabled: true } performance)
            {
                var started = performance.Start();
                try
                {
                    Handle(cmd, body);
                }
                finally
                {
                    var elapsed = performance.Start() - started;
                    var stage = CommandStage(cmd, body);
                    performance.Record(stage, elapsed, body.Length);
                    if (stage == RenderStage.AvcCommands)
                    {
                        // 能力集只说明支持什么,以收到的 codecId 确认实际路径。
                        var codecStage = ReadUInt16(body, 2) switch
                        {
                            RdpGfxWire.CodecAvc420 => RenderStage.Avc420,
                            RdpGfxWire.CodecAvc444 => RenderStage.Avc444,
                            _ => RenderStage.Avc444V2,
                        };
                        performance.Record(codecStage, elapsed, body.Length);
                    }
                }
            }
            else
                Handle(cmd, body);
            offset += length;

            if (cmd == RdpGfxWire.CmdEndFrame)
            {
                // 按命令边界提交:同报文下一帧的部分绘制、RESET 或 DELETE_SURFACE
                // 都不能改写/丢掉这一帧。surface 继续解码,已提交画布留给上层同步复制。
                FlushOutput(ref dirty, ref changed);
                Stats.FramesDecoded++;
                Stats.Frames++;
                ackFrameId = body.Length >= 4 ? ReadUInt32(body, 0) : _frameId;
                ShouldAcknowledge = true;
            }
        }

        // 纯 SOLID_FILL 等帧外绘制仍及时提交,但不使用旧帧号回 ACK。
        // 尾部若已开始下一帧,连尺寸也等到它结束时再切换,避免上一完整画面变成空画布。
        if (!_frameOpen)
        {
            FlushOutput(ref dirty, ref changed);
            if (!ShouldAcknowledge && !dirty.IsEmpty)
                Stats.Frames++;
        }

        LastFlushChanged = changed;
        return ShouldAcknowledge || !dirty.IsEmpty;
    }

    /// <summary>提交当前完整画面,合并同报文脏区;尺寸改变后旧画布的脏区不再有效。</summary>
    private void FlushOutput(ref GfxRect dirty, ref bool changed)
    {
        var started = Performance?.Start() ?? 0;
        try
        {
            FlushOutputCore(ref dirty, ref changed);
        }
        finally
        {
            Performance?.Finish(RenderStage.SurfaceFlush, started);
        }
    }

    private void FlushOutputCore(ref GfxRect dirty, ref bool changed)
    {
        var previousCanvas = _canvas;
        SyncCanvasToOutput();
        if (!ReferenceEquals(previousCanvas, _canvas))
        {
            _initializedOutput = null;
            _firstImage = new();
            dirty = GfxRect.Empty;
            changed = false;
        }

        dirty = dirty.Union(Flush());
        if (!CompleteImage)
        {
            var mapped = _surfaces.Values.Where(s => s.MappedToOutput).ToArray();
            if (mapped.Any(s => !s.Initialized))
                _initializedOutput = null;
            else
            {
                _initializedOutput ??= new(_canvasWidth, _canvasHeight);
                foreach (var surface in mapped)
                    _initializedOutput.Mark(new GfxRect(surface.OutputX, surface.OutputY,
                        surface.ScaleWidth > 0 ? surface.ScaleWidth : surface.Width,
                        surface.ScaleHeight > 0 ? surface.ScaleHeight : surface.Height));
            }
        }
        // 后续空帧/相同像素重绘不能抹掉本报文先前已提交的变化。
        changed |= LastFlushChanged;
        if (CompleteImage && !_firstImage.Commit(_canvas, _canvasWidth, _canvasHeight))
        {
            // 初始填充与新一轮像素覆盖分开；纯色可由主动刷新后的完整重绘确认。
            ResetFirstImageCoverage();
        }
    }

    private static RenderStage CommandStage(ushort cmd, ReadOnlySpan<byte> body)
    {
        if (cmd is not (RdpGfxWire.CmdWireToSurface1 or RdpGfxWire.CmdWireToSurface2) || body.Length < 4)
            return RenderStage.OtherCommands;
        return ReadUInt16(body, 2) switch
        {
            RdpGfxWire.CodecAvc420 or RdpGfxWire.CodecAvc444 or RdpGfxWire.CodecAvc444v2 => RenderStage.AvcCommands,
            RdpGfxWire.CodecProgressive or RdpGfxWire.CodecProgressiveV2 => RenderStage.ProgressiveCommands,
            _ => RenderStage.OtherCommands,
        };
    }

    private void Handle(ushort cmd, ReadOnlySpan<byte> body)
    {
        switch (cmd)
        {
            case RdpGfxWire.CmdCreateSurface:
                if (body.Length < 7)
                {
                    Stats.BrokenMessages++;
                    return;
                }

                CreateSurface(ReadUInt16(body, 0), ReadUInt16(body, 2), ReadUInt16(body, 4));
                return;

            case RdpGfxWire.CmdDeleteSurface:
                if (body.Length >= 2)
                    _surfaces.Remove(ReadUInt16(body, 0));
                return;

            // body = surfaceId(2) + reserved(2) + outputOriginX(4) + outputOriginY(4) —— 12 字节。
            // 顺序不能凭印象写:surfaceId 在最前,origin 从偏移 4 开始。
            // (以前这里读成 surfaceId@8 / x@0 / y@4,对方发 origin≠0 时整块 surface 会画到错位置。)
            case RdpGfxWire.CmdMapSurfaceToOutput:
                if (body.Length < 12)
                {
                    Stats.BrokenMessages++;
                    return;
                }

                MapSurface(ReadUInt16(body, 0), (int)ReadUInt32(body, 4), (int)ReadUInt32(body, 8));
                return;

            // MAP_SURFACE_TO_SCALED_OUTPUT(0x0017): surfaceId(2) + reserved(2) +
            // outputOriginX(4) + outputOriginY(4) + targetWidth(4) + targetHeight(4) —— 20 字节。
            //
            // 【和普通映射的区别】服务端把 surface 按 targetWidth×targetHeight 缩放后贴到输出。
            // 之前它按普通映射处理(缩放参数直接丢掉),画面就是按 surface 原始尺寸贴的 ——
            // 服务端要的是缩放后的尺寸,我们给的是原尺寸,尺寸对不上,画布尺寸也就算错。
            // 这里把缩放目标记下来,flush 时按它缩放,输出尺寸也按它算。
            case RdpGfxWire.CmdMapSurfaceToScaledOutput:
                if (body.Length < 20)
                {
                    Stats.BrokenMessages++;
                    return;
                }

                MapSurface(
                    ReadUInt16(body, 0),
                    (int)ReadUInt32(body, 4),
                    (int)ReadUInt32(body, 8),
                    (int)ReadUInt32(body, 12),
                    (int)ReadUInt32(body, 16));
                return;

            // MAP_SURFACE_TO_WINDOW(0x0015) / SCALED_WINDOW(0x0018) 是 RemoteApp 才用的:
            // surfaceId(2) + windowId(8) + mappedWidth(4) + mappedHeight(4)。
            // 全桌面会话没有 RAIL 窗口,只要确认 surface 存在、把报文消费掉即可,
            // 不能让它掉进 UnknownCommand 一直攒计数。
            case RdpGfxWire.CmdMapSurfaceToWindow:
            case RdpGfxWire.CmdMapSurfaceToScaledWindow:
                if (body.Length < 2)
                {
                    Stats.BrokenMessages++;
                    return;
                }

                if (!_surfaces.ContainsKey(ReadUInt16(body, 0)))
                    Stats.SurfaceMisses++;
                return;

            case RdpGfxWire.CmdWireToSurface1:
                WireToSurface(body, pdu2: false);
                return;

            case RdpGfxWire.CmdWireToSurface2:
                WireToSurface(body, pdu2: true);
                return;

            case RdpGfxWire.CmdSolidFill:
                SolidFill(body);
                return;

            case RdpGfxWire.CmdSurfaceToSurface:
                SurfaceToSurface(body);
                return;

            case RdpGfxWire.CmdSurfaceToCache:
                SurfaceToCache(body);
                return;

            case RdpGfxWire.CmdCacheToSurface:
                CacheToSurface(body);
                return;

            case RdpGfxWire.CmdEvictCacheEntry:
                if (body.Length >= 2)
                    _cache.Remove(ReadUInt16(body, 0));
                return;

            case RdpGfxWire.CmdStartFrame:
                if (body.Length >= 8)
                {
                    // 体是 timestamp(4) + frameId(4),别把两位读反 —— 帧号在后。
                    _frameOpen = true;
                    _frameId = ReadUInt32(body, 4);
                }
                return;

            case RdpGfxWire.CmdEndFrame:
                _frameOpen = false;
                return;

            case RdpGfxWire.CmdResetGraphics:
                _initializedOutput = null;
                _firstImage = new();
                // 服务端重启动画管线(典型场景:改分辨率)。规范(MS-RDPEGFX
                // Processing an RDPGFX_RESET_GRAPHICS_PDU)只要求客户端调整 Graphics
                // Output Buffer 尺寸,参考实现 gdi_ResetGraphics 也**保留** GFX 缓存槽 ——
                // 服务端在 RESET 之后会继续用 CACHE_TO_SURFACE 引用 RESET 之前
                // SURFACE_TO_CACHE 存下的槽。之前这里把 _cache 一起清零,导致那些
                // CACHE_TO_SURFACE 整条找不到槽被丢弃,屏幕上留下一片片 64 对齐的
                // 黑块/灰块(改分辨率后缓存缺槽从 350 一路涨)。缓存槽的生命周期只归
                // SURFACE_TO_CACHE / EVICT_CACHE_ENTRY 管,这里绝不能清。
                //
                // surface 与输出尺寸仍清零:服务端随后会发 DELETE_SURFACE +
                // CREATE_SURFACE + MAP_SURFACE_TO_OUTPUT 重建;若不清输出尺寸,新尺寸
                // 对不上时不会触发换画布 —— 那正是「画面停在老分辨率」的老毛病。
                _surfaces.Clear();
                _outputWidth = 0;
                _outputHeight = 0;
                return;

            // 渐进编码上下文的删除不影响系数基准(基准按 surface 存,参考实现同样不动),
            // 服务端也不会发 FRAME_ACKNOWLEDGE,这两条静默放过。
            case RdpGfxWire.CmdDeleteEncodingContext:
            case RdpGfxWire.CmdFrameAcknowledge:
            case RdpGfxWire.CmdCapsAdvertise:
            case RdpGfxWire.CmdCapsConfirm:
                return;

            default:
                Stats.UnknownCommand(cmd);
                return;
        }
    }

    private void CreateSurface(ushort id, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            Stats.BrokenMessages++;
            return;
        }

        // 【surface 尺寸必须有上限】CREATE_SURFACE 的宽高是 UInt16,服务端发
        // 65535×65535 就会让 RdpGfxSurface 去分配 17GB;再大一点的尺寸
        // (如 40000×40000)连 int 乘法都溢,直接抛 OverflowException。
        // 两种情况都会冒到 RdpClient 的兜底 catch,整条 GFX 报文被丢掉 ——
        // 一个 surface 都建不出来,后面所有绘制命令全废。
        //
        // 正常的桌面尺寸远小于这个上限(实测 1460×850 / 1920×1080),
        // 服务端也不会建比画布还大的 surface —— 所以超了就是坏数据,直接拒掉。
        if (width > MaxSurfaceDimension || height > MaxSurfaceDimension ||
            (long)width * height * 4 > MaxSurfaceBytes)
        {
            Stats.BrokenMessages++;
            AppLog.Write($"RDP gfx 拒绝超大 surface {id}:{width}x{height}(上限 {MaxSurfaceDimension}px / {MaxSurfaceBytes / 1024 / 1024}MB)");
            return;
        }

        _surfaces[id] = new RdpGfxSurface(id, width, height);
    }

    private void MapSurface(ushort id, int x, int y, int targetWidth = 0, int targetHeight = 0)
    {
        if (!_surfaces.TryGetValue(id, out var surface))
        {
            Stats.SurfaceMisses++;
            return;
        }

        surface.OutputX = x;
        surface.OutputY = y;
        surface.MappedToOutput = true;

        // 缩放映射(MAP_SURFACE_TO_SCALED_OUTPUT)的目标尺寸才是它在输出上占多大;
        // 普通映射就是 surface 自己的尺寸。
        if (targetWidth > 0 && targetHeight > 0)
        {
            surface.ScaleWidth = targetWidth;
            surface.ScaleHeight = targetHeight;
        }
        else
        {
            surface.ScaleWidth = surface.Width;
            surface.ScaleHeight = surface.Height;
        }

        // 输出尺寸 = 所有映射到输出的 surface 的覆盖范围并起来。
        // 单显示器全桌面会话里只有一个 surface,它的尺寸就是桌面尺寸 ——
        // 服务端改分辨率后新建的 surface 带着新尺寸,这里就把输出尺寸顶上去。
        RecomputeOutputSize();
    }

    /// <summary>
    /// 重新算输出画布的尺寸:所有「映射到输出」的 surface 的覆盖范围并起来。
    ///
    /// 只有映射过的 surface 才算 —— 没映射的 surface(服务端拿来做中间缓冲的)
    /// 尺寸再大也不影响输出画面。
    /// </summary>
    private void RecomputeOutputSize()
    {
        var width = 0;
        var height = 0;

        foreach (var surface in _surfaces.Values)
        {
            // 没映射过的 surface OutputX/OutputY 都是 0,和映射到原点(0,0)没法区分。
            // 这里靠 surface 是不是「被显式映射过」来判断。
            if (!surface.MappedToOutput)
                continue;

            width = Math.Max(width, surface.OutputX + surface.ScaleWidth);
            height = Math.Max(height, surface.OutputY + surface.ScaleHeight);
        }

        _outputWidth = width;
        _outputHeight = height;
    }

    /// <summary>
    /// 输出尺寸和画布尺寸对不上时换画布。
    ///
    /// 【为什么必须在这里换】flush 把 surface 的像素贴到画布上,贴之前画布得是对的大小:
    /// 画布比输出小,新画面右边被裁掉;画布比输出大,右边留一条老帧的脏像素。
    /// 两种都会让窗格按老尺寸缩放,把「清楚的左边 + 花掉的右边」一起缩小,看着像糊了。
    ///
    /// 换画布的时机在 flush 之前 —— surface 上刚解出来的像素直接落进新画布,
    /// 不用等下一帧才补上。
    /// </summary>
    private void SyncCanvasToOutput()
    {
        // 还没映射过任何 surface:输出尺寸未知,不动画布。
        if (_outputWidth <= 0 || _outputHeight <= 0)
            return;

        if (_outputWidth == _canvasWidth && _outputHeight == _canvasHeight)
            return;

        var oldWidth = _canvasWidth;
        var oldHeight = _canvasHeight;

        var canvas = CanvasResize?.Invoke(_outputWidth, _outputHeight);
        if (canvas is null || canvas.Length < _outputWidth * _outputHeight * 4)
        {
            // 换不了就维持原样:画面按老尺寸上屏,顶多糊一点,不会崩。
            return;
        }

        _canvas = canvas;
        _canvasWidth = _outputWidth;
        _canvasHeight = _outputHeight;
        CanvasResized = true;

        AppLog.Write($"RDP gfx 画布换到 {_canvasWidth}x{_canvasHeight}(原 {oldWidth}x{oldHeight})");
    }

    /// <summary>
    /// WIRE_TO_SURFACE_1 / _2。两种命令只是头不一样:
    ///   _1 = surfaceId(2) codecId(2) pixelFormat(1) destRect(8) bitmapDataLength(4) data
    ///   _2 = surfaceId(2) codecId(2) codecContextId(4) pixelFormat(1) bitmapDataLength(4) data
    /// codecId 和 destRect 的位置不同,不能共用一套偏移。
    /// </summary>
    private void WireToSurface(ReadOnlySpan<byte> body, bool pdu2)
    {
        var header = pdu2 ? 13 : 17;
        if (body.Length < header)
        {
            Stats.BrokenMessages++;
            return;
        }

        var surfaceId = ReadUInt16(body, 0);
        var codec = ReadUInt16(body, 2);
        var dataLength = (int)ReadUInt32(body, header - 4);
        if (dataLength <= 0 || dataLength > body.Length - header)
        {
            Stats.BrokenMessages++;
            return;
        }

        if (!_surfaces.TryGetValue(surfaceId, out var surface))
        {
            Stats.SurfaceMisses++;
            return;
        }

        if (codec == RdpGfxWire.CodecClearCodec)
        {
            ApplyClearCodec(surface, body, header, dataLength, pdu2);
            return;
        }

        if (codec == RdpGfxWire.CodecPlanar)
        {
            ApplyPlanar(surface, body, header, dataLength, pdu2);
            return;
        }

        if (codec == RdpGfxWire.CodecUncompressed)
        {
            ApplyUncompressed(surface, body, header, dataLength, pdu2);
            return;
        }

        if (codec == RdpGfxWire.CodecAvc420)
        {
            ApplyAvc420(surface, body, header, dataLength, pdu2);
            return;
        }

        if (codec is RdpGfxWire.CodecAvc444 or RdpGfxWire.CodecAvc444v2)
        {
            ApplyAvc444(surface, body, header, dataLength, pdu2, codec);
            return;
        }

        if (codec == RdpGfxWire.CodecAlpha)
        {
            ApplyAlpha(surface, body, header, dataLength, pdu2);
            return;
        }

        if (codec is not (RdpGfxWire.CodecProgressive or RdpGfxWire.CodecProgressiveV2))
        {
            Stats.SkipCodec(codec);
            return;
        }

        // 渐进解码要并行，而 span 进不了 lambda —— 把这一块抄进复用缓冲再交过去。
        // 一次几十 KB，拷贝代价在 5μs 量级，相对于一帧 50ms 的解码可以忽略。
        if (_progressiveBuffer.Length < dataLength)
            _progressiveBuffer = new byte[Math.Max(dataLength, _progressiveBuffer.Length * 2)];
        body.Slice(header, dataLength).CopyTo(_progressiveBuffer);
        surface.TryApplyProgressive(_progressiveBuffer, 0, dataLength, Stats);
    }

    /// <summary>
    /// CLEARCODEC(MS-RDPEGFX 2.2.4.1)块。它自己不带位置和尺寸 —— 目标矩形就是 destRect,
    /// 而 WIRE_TO_SURFACE_PDU_1 的 RDPGFX_RECT16 是 **left,top,right,bottom**(不是 x,y,w,h,
    /// 实测 64,256,128,320 对应一块 64×64),所以宽高得减出来。
    ///
    /// PDU_2 没有 destRect,规范也没给 ClearCodec 配 PDU_2 的用法,只计数跳过。
    /// 另:解码器是有状态的(vBar/字形缓存),必须跨块复用。
    /// </summary>
    private void ApplyClearCodec(
        RdpGfxSurface surface, ReadOnlySpan<byte> body, int header, int dataLength, bool pdu2)
    {
        if (pdu2)
        {
            Stats.SkipCodec(RdpGfxWire.CodecClearCodec);
            return;
        }

        var left = ReadUInt16(body, 5);
        var top = ReadUInt16(body, 7);
        var right = ReadUInt16(body, 9);
        var bottom = ReadUInt16(body, 11);
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0)
        {
            Stats.BrokenMessages++;
            return;
        }

        // 直接解进 surface 自己的像素(FreeRDP 口径):块内没被任何一层覆盖到的位置
        // 保持表面原样,不再先解到全黑临时缓冲再整块贴回 —— 那样会把旧内容刷黑/留残影。
        if (!_clear.TryDecompress(
                body.Slice(header, dataLength), surface.Pixels, surface.Width, surface.Height,
                left, top, width, height, out var note))
        {
            // 失败就整块不贴(不标脏,半成品不会上屏)。原因留在统计里,
            // 和「统计 …」那行日志一起看。
            Stats.ClearFailures++;
            Stats.ClearNote = $"{width}x{height}@{left},{top}: {note}";
            return;
        }

        surface.MarkDirty(new GfxRect(left, top, width, height));
        Stats.ClearBlocks++;
    }

    /// <summary>
    /// PLANAR(0x000A)块。线上的字节就是 RDP6_BITMAP_STREAM(MS-RDPEGDI 2.2.2.5.1),
    /// 跟老 RDP 位图路径同一个格式,所以直接交给 <see cref="RdpPlanarDecoder"/>。
    ///
    /// 尺寸同样取 destRect(RECT16 是 left,top,right,bottom,得减出宽高),
    /// 而且同一个 PDU_1 只装一块 —— 不分瓦片。
    ///
    /// PDU_2 没有 destRect,没地方落料;它的设计用途本来就是自带几何的 AVC。
    /// </summary>
    private void ApplyPlanar(
        RdpGfxSurface surface, ReadOnlySpan<byte> body, int header, int dataLength, bool pdu2)
    {
        if (pdu2)
        {
            Stats.SkipCodec(RdpGfxWire.CodecPlanar);
            return;
        }

        var left = ReadUInt16(body, 5);
        var top = ReadUInt16(body, 7);
        var right = ReadUInt16(body, 9);
        var bottom = ReadUInt16(body, 11);
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0)
        {
            Stats.BrokenMessages++;
            return;
        }

        if (!RdpPlanarDecoder.TryDecompress(body.Slice(header, dataLength), width, height, out var bgra))
        {
            Stats.PlanarFailures++;
            Stats.PlanarNote = $"{width}x{height}@{left},{top}: {RdpPlanarDecoder.LastStop}";
            return;
        }

        // TryDecompress 返回的是每线程复用缓冲,必须当场贴走。
        surface.BlitBgra(bgra, width, height, left, top);
        Stats.PlanarBlocks++;
    }

    /// <summary>
    /// AVC420(0x000B,即 H.264 in YUV420p)块。
    ///
    /// 【为什么单独一个解码器】CA_PROGRESSIVE(RemoteFX 渐进)是「每轮量化重发一遍」,
    /// 实测同机只有 9~11 fps —— 因为画面没变的地方服务端也要反复重传。
    /// H.264 是帧间编码,只传变化的部分,同机能到 30fps 以上。
    /// 这就是同类远控那种手感的技术底座。
    ///
    /// 【尺寸从哪来】AVC420 的 destRect 是「包围盒」而不是精确矩形 ——
    /// 规范 2.2.2.1 明确说:当 codecId 是 AVC420/AVC444/AVC444V2 时,
    /// destRect 表示一个边界框,真正的内容由码流里的 regionRects 掩码裁出。
    /// 所以我们按包围盒的宽高解码,再由解码器内部的 region 掩码决定哪些像素有效。
    ///
    /// PDU_2 没有 destRect,没地方落料,跳过。
    /// </summary>
    private void ApplyAvc420(
        RdpGfxSurface surface, ReadOnlySpan<byte> body, int header, int dataLength, bool pdu2)
    {
        if (pdu2)
        {
            Stats.SkipCodec(RdpGfxWire.CodecAvc420);
            return;
        }

        var left = ReadUInt16(body, 5);
        var top = ReadUInt16(body, 7);
        var right = ReadUInt16(body, 9);
        var bottom = ReadUInt16(body, 11);
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0)
        {
            Stats.BrokenMessages++;
            return;
        }

        if (!RdpAvcDecoder.TryDecode(
                body.Slice(header, dataLength), width, height, out var bgra))
        {
            Stats.AvcFailures++;
            Stats.AvcNote = $"{width}x{height}@{left},{top}: {RdpAvcDecoder.LastStop}";
            return;
        }

        // 【为什么要用解出来的尺寸,不用 destRect 的】
        // destRect 是「对齐后」的外接框(规范 2.2.4.4:H.264 码流的宽高
        // MUST 按 16 对齐),而真实画幅要小一点(比如 640×360 对齐成 640×368)。
        // 按 destRect 的宽高贴出去,底部会多贴 8 行垃圾像素。
        var drawW = RdpAvcDecoder.LastWidth > 0 ? RdpAvcDecoder.LastWidth : width;
        var drawH = RdpAvcDecoder.LastHeight > 0 ? RdpAvcDecoder.LastHeight : height;

        // 【★ 必须按 regionRects 逐个贴,不能整块贴】
        //
        // 规范 2.2.4.4:码流「MUST 被 regionRects 指定的区域掩码裁剪」。
        // regionRects 里每个矩形是「这块画面的哪部分变了」,
        // 坐标空间和 destRect 一样(都是 surface 绝对坐标),
        // 而它的像素来自解码帧里**同一个坐标**的位置 —— 源 = 目标。
        //
        // 整块贴(从帧原点 0,0 拷)会出两个问题:
        //   1. 位置错:区域矩形在 (x,y) 不在 (0,0),贴到左上角去了;
        //   2. 覆盖错:区域之间的空隙被这块画面盖住,不该变的地方也变了。
        // 参考实现 IronRDP 踩过同样的坑(它的 issue #2042),修法就是按矩形逐个贴。
        //
        // 没有 regionRects 的流(元数据说 0 个)才退回整块贴 ——
        // 那时只能把 destRect 当包围盒,从原点拷。
        var regions = RdpAvcDecoder.LastRegions;
        if (regions.Count == 0)
        {
            surface.BlitBgra(bgra, drawW, drawH, left, top);
        }
        else
        {
            foreach (var region in regions)
            {
                // regionRects 是 surface 绝对坐标,解码帧与 surface 同坐标系
                // (见 IronRDP #2042 / FreeRDP:帧不是按 destRect 裁的) —— 源=目标。
                // 不能减 destRect 原点:partial 更新的 destRect 不在 (0,0) 时
                // 会把帧里错位的像素贴到别处,或者整块被跳过。
                if (region.X < 0 || region.Y < 0 || region.X >= drawW || region.Y >= drawH)
                    continue;

                var w = Math.Min(region.Width, drawW - region.X);
                var h = Math.Min(region.Height, drawH - region.Y);
                if (w <= 0 || h <= 0)
                    continue;

                surface.BlitBgraRegion(bgra, drawW, region.X, region.Y, w, h, region.X, region.Y);
            }
        }

        Stats.AvcBlocks++;
    }

    /// <summary>
    /// AVC444(0x000E)/ AVC444v2(0x000F)块:H.264 的 YUV444 模式。
    ///
    /// 【为什么必须有】实测(报 10.4 档 + AVC_THINCLIENT):服务端一发 H.264
    /// 就是发 AVC444v2 —— 不解它,画面整块空着,帧率是 0。
    /// 合成算法见 <see cref="RdpAvc444Decoder"/>。
    ///
    /// 【和 AVC420 的差别】AVC444 的码流里有两个子流(主视图 + 辅助视图),
    /// 要合成为 YUV444 再转 RGB;AVC420 只有一个流,直接 YUV420p 转 RGB。
    /// 贴图规则一样:按 regionRects 逐块贴,源=目标坐标。
    /// </summary>
    private void ApplyAvc444(
        RdpGfxSurface surface, ReadOnlySpan<byte> body, int header, int dataLength,
        bool pdu2, ushort codec)
    {
        if (pdu2)
        {
            Stats.SkipCodec(codec);
            return;
        }

        var left = ReadUInt16(body, 5);
        var top = ReadUInt16(body, 7);
        var right = ReadUInt16(body, 9);
        var bottom = ReadUInt16(body, 11);
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0)
        {
            Stats.BrokenMessages++;
            return;
        }

        var v2 = codec == RdpGfxWire.CodecAvc444v2;
        if (H264BlockReceived is { } onH264)
            onH264(codec, body.Slice(header, dataLength).ToArray());

        // AVC444 的码块是一条**连续的**码流(P 帧要引用前一帧),
        // 所以必须用一个跨块存活的解码会话,不能每块新开一个解码器。
        var session = GetAvc444Session(v2);
        if (session is null)
        {
            Stats.AvcFailures++;
            Stats.AvcNote = $"{Name(v2)}: 开不出解码会话";
            return;
        }

        if (!session.TryDecode(
                body.Slice(header, dataLength), width, height, out var bgra, out var regions))
        {
            // 【异步解码器晚一拍出帧不算失败】MF 在后台线程解,刚建会话或画面刚恢复时
            // 偶尔这一块还没吐帧。旧画面不能当新帧贴上去,也不该计成解码失败 ——
            // 跳过这一块,下一块接着取。
            if (session.AwaitingOutput)
                return;

            Stats.AvcFailures++;
            Stats.AvcNote = $"{Name(v2)} {width}x{height}@{left},{top}: {session.LastStop}";
            return;
        }

        // 【★★ 贴图必须用「行距」,不能用 destRect 的宽度】
        //
        // AVC444 的 BGRA 是按**按 16 对齐的画幅**生成的:
        //   桌面 1460×850 → 对齐 1472×864 → BGRA 行距 = 1472。
        //
        // 而 destRect 给的是 1460×850(真实画幅)。如果拿 1460 当行距,
        // 每行都会少 12 像素,逐行累积剪切 —— 画面被斜着切开,
        // **表现就是满屏噪点**,而且解码统计显示「零失败」,
        // 数据全对、只是贴错了行距,极难定位。
        //
        // 贴图按 regionRects 逐块贴(与 AVC420 同一条规范 2.2.4.4):
        // destRect 只是包围盒,包围盒内不在 regionRects 里的像素是解码帧里
        // 没刷新的旧参考内容 —— 整块贴会把陈旧像素盖到桌面上,
        // 半透明窗口(输入框/菜单)把它透出来,看上去就是整段旧文字的「重影」。
        var stride = session.Stride > 0 ? session.Stride : width;
        var frameH = session.DecodedHeight > 0 ? session.DecodedHeight : height;

        BlitDecodedRegions(
            surface, bgra, stride, stride, frameH, width, height, left, top, regions);

        Stats.AvcBlocks++;
    }

    /// <summary>
    /// 把一块解码好的 BGRA 按 regionRects 贴到 surface(源 = 目标坐标)。
    ///
    /// 【为什么必须逐块贴】规范 2.2.2.1 / 2.2.4.4:AVC 编码块给了 destRect 时,
    /// destRect 只是边界框,真正有效的内容由 regionRects 掩码裁出。
    /// 解码帧里区域之外的像素可能是参考帧里的陈旧画面(码流甚至没编码那里),
    /// 整块贴过去就把桌面原本正确的内容覆盖成旧画面 —— 落在半透明浮层底下
    /// 就是「重影」。没有 regionRects(服务端没给)时才退回整块贴包围盒。
    ///
    /// 【坐标系】解码帧与 surface 同坐标系:Windows 实测 H.264 更新总是整幅
    /// surface 大小的帧,destRect 只是变化区域的包围盒;regionRects 用 surface
    /// 绝对坐标。所以源坐标 = 目标坐标,既不能加也不能减 destRect 原点。
    /// </summary>
    /// <param name="stride">解码帧行距(像素)。</param>
    /// <param name="frameW">解码帧实际宽(像素)。</param>
    /// <param name="frameH">解码帧实际高(像素)。</param>
    /// <param name="destW">没给 regionRects 时按 destRect 包围盒贴的宽。</param>
    /// <param name="destH">没给 regionRects 时按 destRect 包围盒贴的高。</param>
    internal static void BlitDecodedRegions(
        RdpGfxSurface surface, ReadOnlySpan<byte> bgra,
        int stride, int frameW, int frameH,
        int destW, int destH, int left, int top,
        List<GfxRect> regions)
    {
        if (stride <= 0 || frameW <= 0 || frameH <= 0)
            return;

        if (regions.Count == 0)
        {
            var drawW = Math.Min(destW > 0 ? destW : frameW, frameW);
            var drawH = Math.Min(destH > 0 ? destH : frameH, frameH);
            if (drawW <= 0 || drawH <= 0)
                return;

            if (stride == drawW)
                surface.BlitBgra(bgra, stride, drawH, left, top);
            else
                surface.BlitBgraCrop(bgra, stride, drawW, drawH, left, top);
            return;
        }

        // 源宽不能超过行距,源高不能超过解码帧实际行数 —— 边界区域要裁掉,不能整块丢。
        var limitW = Math.Min(frameW, stride);
        var limitH = Math.Min(frameH, bgra.Length / (stride * 4));
        if (limitW <= 0 || limitH <= 0)
            return;

        foreach (var region in regions)
        {
            // 源 = 目标(都是 surface 坐标)。
            if (region.X < 0 || region.Y < 0 || region.X >= limitW || region.Y >= limitH)
                continue;

            var w = Math.Min(region.Width, limitW - region.X);
            var h = Math.Min(region.Height, limitH - region.Y);
            if (w <= 0 || h <= 0)
                continue;

            surface.BlitBgraRegion(bgra, stride, region.X, region.Y, w, h, region.X, region.Y);
        }
    }

    /// <summary>AVC444v2 的会话和 AVC444 的不同(辅助视图布局不一样),要分开。.</summary>
    private static string Name(bool v2) => v2 ? "AVC444v2" : "AVC444";

    /// <summary>
    /// 拿到(必要时创建)对应模式的 AVC444 解码会话。
    ///
    /// 【为什么要缓存】AVC444 的码流是连续的,会话必须跨块存活。
    /// 每块新开一个解码器 → DPB 是空的 → P 帧全解不出来。
    /// </summary>
    private RdpAvc444Session? GetAvc444Session(bool v2)
    {
        if (_avcSession is not null && _avcSessionV2 == v2)
            return _avcSession;

        _avcSession?.Dispose();
        _avcSession = RdpAvc444Session.TryOpen(v2, out var note);
        _avcSessionV2 = v2;
        if (_avcSession is not null)
            _avcSession.Performance = Performance;
        if (_avcSession is null)
            Stats.AvcNote = $"{Name(v2)}: 开不出解码会话({note})";

        return _avcSession;
    }

    /// <summary>
    /// ALPHACODEC(0x000C)块:只带 alpha 平面,RGB 不动。
    /// 服务端先发彩色块(RGB),再发一块 ALPHA 只改 A —— 菜单阴影/半透明窗口就靠它。
    /// 以前这里直接 SkipCodec,阴影区停在旧 alpha(白底)上,菜单关掉后那块半透明
    /// 就「焊」在桌面上,正是截图里那块发白残留。
    /// 桌面按不透明合成:消费掉这块流(计 AlphaBlocks),像素保持不透明即可。
    /// </summary>
    private void ApplyAlpha(
        RdpGfxSurface surface, ReadOnlySpan<byte> body, int header, int dataLength, bool pdu2)
    {
        if (pdu2)
        {
            Stats.SkipCodec(RdpGfxWire.CodecAlpha);
            return;
        }

        var left = ReadUInt16(body, 5);
        var top = ReadUInt16(body, 7);
        var right = ReadUInt16(body, 9);
        var bottom = ReadUInt16(body, 11);
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0)
        {
            Stats.BrokenMessages++;
            return;
        }

        if (!RdpAlphaCodec.TryDecompress(body.Slice(header, dataLength), width, height, out var alpha, out var note))
        {
            Stats.AlphaFailures++;
            Stats.AlphaNote = $"{width}x{height}@{left},{top}: {note}";
            return;
        }

        surface.BlitAlpha(alpha, width, height, left, top);
        Stats.AlphaBlocks++;
    }

    /// <summary>
    /// UNCOMPRESSED(0x0000)块 —— 裸像素,一行不用解码。
    ///
    /// 规范(MS-RDPEGFX 2.2.2.1):像素从左到右、从上到下排列,
    /// pixelFormat 是 PIXEL_FORMAT_XRGB_8888(0x20)时每个像素 4 字节、小端 B、G、R、X,
    /// 其中 X 不参与运算(MUST be ignored)。
    ///
    /// 【为什么以前把它跳过了】它长得最简单,反而最容易被忽略 —— 反正跳过了也只有一小块
    /// 停在旧内容上,不致命。但那正是「打开某个程序,右下角一小块永远是旧画面」这种
    /// 说不清的毛病。真机上确实出现过(48×16 的一小块)。
    ///
    /// 【X 字节要改成不透明】XRGB 的 X 是「不用」的,照抄下来就是 alpha=0,
    /// 上屏时透过 WPF 的 alpha 合成露出底色(黑)—— 表现出来又是「一块黑」。
    /// 处理办法在 <see cref="RdpGfxSurface.BlitBgrx"/> 里。
    ///
    /// PDU_2 没有 destRect,没地方落料 —— 但裸像素自己带不了几何,跳过。
    /// </summary>
    private void ApplyUncompressed(
        RdpGfxSurface surface, ReadOnlySpan<byte> body, int header, int dataLength, bool pdu2)
    {
        if (pdu2)
        {
            Stats.SkipCodec(RdpGfxWire.CodecUncompressed);
            return;
        }

        var pixelFormat = body[4];
        if (pixelFormat != PixelFormatXrgb8888 && pixelFormat != PixelFormatArgb8888)
        {
            Stats.RawFailures++;
            Stats.RawNote = $"像素格式不认识 0x{pixelFormat:X2}";
            return;
        }

        var left = ReadUInt16(body, 5);
        var top = ReadUInt16(body, 7);
        var right = ReadUInt16(body, 9);
        var bottom = ReadUInt16(body, 11);
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0)
        {
            Stats.BrokenMessages++;
            return;
        }

        // 长度必须正好够一张图。短了就是坏流,多了是别的格式 —— 两种都不该往上贴。
        var expected = width * height * 4;
        if (dataLength < expected)
        {
            Stats.RawFailures++;
            Stats.RawNote = $"{width}x{height}@{left},{top}: 数据 {dataLength} 字节,需要 {expected}";
            return;
        }

        surface.BlitBgrx(body.Slice(header, expected), width, height, left, top);
        Stats.RawBlocks++;
    }

    private void SolidFill(ReadOnlySpan<byte> body)
    {
        // surfaceId(2) fillPixel(4) rectCount(2) rects[](left,top,right,bottom 各 2)
        if (body.Length < 8)
        {
            Stats.BrokenMessages++;
            return;
        }

        if (!_surfaces.TryGetValue(ReadUInt16(body, 0), out var surface))
        {
            Stats.SurfaceMisses++;
            return;
        }

        var pixel = ReadUInt32(body, 2);
        var count = ReadUInt16(body, 6);
        var offset = 8;

        for (var i = 0; i < count; i++, offset += 8)
        {
            if (offset + 8 > body.Length)
                break;

            var left = ReadUInt16(body, offset);
            var top = ReadUInt16(body, offset + 2);
            var right = ReadUInt16(body, offset + 4);
            var bottom = ReadUInt16(body, offset + 6);
            surface.Fill(pixel, new GfxRect(left, top, right - left, bottom - top));
            Stats.SolidFills++;
        }
    }

    /// <summary>
    /// SURFACE_TO_SURFACE(MS-RDPEGFX 2.2.2.4):surfaceIdSrc(2) surfaceIdDest(2) rectSrc(8)
    /// destPtsCount(2) destPts[](x(2), y(2))。
    ///
    /// 服务端用它「把一块画面原样搬到别处」省重传 —— 拖窗口、滚动列表都走这条路。
    /// 以前它落在 default 分支,只涨一个「未知命令」计数然后静默丢掉:目标位置永远画不出来,
    /// 屏幕上就是内容停在旧帧的残影(窗口阴影最明显)。
    /// </summary>
    private void SurfaceToSurface(ReadOnlySpan<byte> body)
    {
        if (body.Length < 14)
        {
            Stats.BrokenMessages++;
            return;
        }

        if (!_surfaces.TryGetValue(ReadUInt16(body, 0), out var source))
        {
            Stats.SurfaceMisses++;
            return;
        }

        if (!_surfaces.TryGetValue(ReadUInt16(body, 2), out var target))
        {
            Stats.SurfaceMisses++;
            return;
        }

        // rectSrc 同样是 RECTANGLE_16(left,top,right,bottom),宽高得减出来。
        var left = ReadUInt16(body, 4);
        var top = ReadUInt16(body, 6);
        var right = ReadUInt16(body, 8);
        var bottom = ReadUInt16(body, 10);
        var rect = new GfxRect(left, top, right - left, bottom - top);

        var count = ReadUInt16(body, 12);
        var offset = 14;

        if (_traceS2S)
        {
            var first = body.Length >= offset + 4
                ? $"{ReadUInt16(body, offset)},{ReadUInt16(body, offset + 2)}"
                : "?";
            AppLog.Write(
                $"RDP S2S src={ReadUInt16(body, 0)} dst={ReadUInt16(body, 2)} " +
                $"rect={left},{top} {rect.Width}x{rect.Height} pts={count} first={first}");
        }

        for (var i = 0; i < count; i++, offset += 4)
        {
            if (offset + 4 > body.Length)
                break;

            // destPts 协议写的是 UINT16(FreeRDP 也按无符号读),这里读成有符号纯属防御:
            // 万一哪个服务端实现真把负偏移以补码塞进来(65535 = −1),按无符号读会把它当
            // 65535 整块丢弃,窗口就停在旧位置;读成有符号至少能按规矩裁对。
            // 桌面坐标不会超过 32767,所以这种读法不会把合法坐标误判成负数。
            var dx = (short)ReadUInt16(body, offset);
            var dy = (short)ReadUInt16(body, offset + 2);
            if (target.BlitFrom(source, rect, dx, dy))
                Stats.SurfaceBlits++;
            else
                Stats.SurfaceBlitDrops++;
        }
    }

    /// <summary>SURFACE_TO_CACHE:surfaceId(2) cacheKey(8) cacheSlot(2) destRect(8)。</summary>
    private void SurfaceToCache(ReadOnlySpan<byte> body)
    {
        if (body.Length < 20)
        {
            Stats.BrokenMessages++;
            return;
        }

        if (!_surfaces.TryGetValue(ReadUInt16(body, 0), out var surface))
        {
            Stats.SurfaceMisses++;
            Stats.CacheStoreFailures++;
            return;
        }

        var slot = ReadUInt16(body, 10);

        // destRect 是 RDPGFX_RECT16(left,top,right,bottom),不是 x,y,w,h ——
        // 实测同一帧里就是 190 块 64×64 拼满屏,按 w,h 读会把每块都抓宽一倍。
        var left = ReadUInt16(body, 12);
        var top = ReadUInt16(body, 14);
        var right = ReadUInt16(body, 16);
        var bottom = ReadUInt16(body, 18);
        var rect = new GfxRect(left, top, right - left, bottom - top);

        if (surface.StoreToCache(rect) is { } bitmap)
        {
            _cache[slot] = bitmap;
            Stats.CacheStores++;
        }
        else
        {
            // 矩形裁完为空(或 surface 尺寸对不上):后面 CACHE_TO_SURFACE 就贴不到东西。
            Stats.CacheStoreFailures++;
        }
    }

    /// <summary>
    /// CACHE_TO_SURFACE:cacheSlot(2) surfaceId(2) destPtsCount(2) destPts[](x(2), y(2))。
    /// 缓存的位图按原尺寸贴到每个目标点,没有源矩形 —— 这一点和 SURFACE_TO_CACHE 不对称。
    /// </summary>
    private void CacheToSurface(ReadOnlySpan<byte> body)
    {
        if (body.Length < 6)
        {
            Stats.BrokenMessages++;
            return;
        }

        var slot = ReadUInt16(body, 0);
        if (!_cache.TryGetValue(slot, out var bitmap))
        {
            // 槽不在:这条 PDU 的所有目标点一起丢 —— 屏幕上一整片 64 对齐的黑。
            Stats.CacheMisses++;
            return;
        }

        if (!_surfaces.TryGetValue(ReadUInt16(body, 2), out var surface))
        {
            Stats.SurfaceMisses++;
            return;
        }

        var count = ReadUInt16(body, 4);
        var offset = 6;

        for (var i = 0; i < count; i++, offset += 4)
        {
            if (offset + 4 > body.Length)
                break;

            surface.BlitCached(bitmap, ReadUInt16(body, offset), ReadUInt16(body, offset + 2));
            Stats.CacheBlits++;
        }
    }

    /// <summary>
    /// 上一次刷进画布时像素是否真的变了。
    ///
    /// 【为什么要记】慢 H.264 下刷新回包的「重绘同一张干净桌面」也要跨越 1~3 秒才到齐,
    /// 300ms 回包窗口兜不住;如果它们被当成新一波改动,就会冷却一到又补刷新,
    /// 形成「刷新→回包→再刷」的自激循环(1.1.91 打开文件夹持续卡顿的根因)。
    /// 像素与画布完全一致的重绘不会置位,上层据此直接忽略。
    /// </summary>
    public bool LastFlushChanged { get; private set; }

    /// <summary>把所有 surface 的脏区贴到画布,返回画布上动过的总区域。</summary>
    private GfxRect Flush()
    {
        // Pixels 是唯一真相源,渐进 tile 直接写 Pixels 并标脏,
        // 这里只管把脏区抄进画布,不做跨层提交。
        var result = GfxRect.Empty;
        var changed = false;
        foreach (var surface in _surfaces.Values)
        {
            // 只有映射到输出的 surface 才该出现在画布上;没映射的中间 surface OutputX/Y 都是 0,
            // 刷出去会把整块中间缓冲盖到桌面左上角。
            if (!surface.MappedToOutput)
                continue;

            if (!surface.Dirty.IsEmpty && !surface.Initialized) _initializedOutput = null;
            surface.FlushTo(_canvas, _canvasWidth, _canvasHeight, ref result, ref changed);
        }

        LastFlushChanged = changed;
        return result;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
}
