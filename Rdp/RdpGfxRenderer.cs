using System;
using System.Collections.Generic;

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
/// 目前解 CA_PROGRESSIVE(0x0009/0x000D)、CLEARCODEC(0x0008) 和 PLANAR(0x000A);
/// AVC420/AVC444 与未压缩只计数(名字会出现在统计的「未解编码」那一栏)。
/// </summary>
public sealed class RdpGfxRenderer
{
    private readonly byte[] _canvas;
    private readonly int _canvasWidth;
    private readonly int _canvasHeight;
    private readonly Dictionary<ushort, RdpGfxSurface> _surfaces = [];
    private readonly Dictionary<ushort, GfxCachedBitmap> _cache = [];

    /// <summary>CLEARCODEC 解码器。必须跨块复用 —— vBar/字形缓存就存在它身上。</summary>
    private readonly RdpClearCodec _clear = new();

    private bool _frameOpen;
    private uint _frameId;
    private bool _frameEnded;
    private uint _endedFrameId;

    public RdpGfxRenderer(byte[] canvas, int width, int height)
    {
        if (canvas.Length < width * height * 4)
            throw new ArgumentException($"画布至少需要 {width * height * 4} 字节,实际 {canvas.Length}", nameof(canvas));

        _canvas = canvas;
        _canvasWidth = width;
        _canvasHeight = height;
    }

    /// <summary>渲染目标是哪块画布。窗格换帧缓冲(改分辨率)时靠它判断要不要重建。</summary>
    public byte[] Canvas => _canvas;

    public int Width => _canvasWidth;

    public int Height => _canvasHeight;

    public RdpGfxRenderStats Stats { get; } = new();

    /// <summary>已经成帧(收到 END_FRAME 并贴进画布)的次数。</summary>
    public int Frames => Stats.Frames;

    /// <summary>解出的帧数(END_FRAME 计数),比 <see cref="Frames"/> 多出那些没有绘图命令的空帧。</summary>
    public int FramesDecoded => Stats.FramesDecoded;

    /// <summary>
    /// 处理一条 GFX 通道报文(已拆信封、已解 RDP8 的内层明文,里面是若干条 RDPGFX 命令)。
    ///
    /// 返回 true 表示这一报文让一帧收尾了:<paramref name="dirty"/> 是画布上动过的区域
    /// (可以是空 —— 空帧也得回 ack),<paramref name="ackFrameId"/> 是该回的
    /// FRAME_ACKNOWLEDGE 的帧号。
    /// </summary>
    public bool Process(ReadOnlySpan<byte> plain, out GfxRect dirty, out uint ackFrameId)
    {
        dirty = GfxRect.Empty;
        ackFrameId = 0;
        _frameEnded = false;

        Stats.Messages++;

        var offset = 0;
        while (offset + RdpGfxWire.HeaderSize <= plain.Length)
        {
            var cmd = ReadUInt16(plain, offset);
            var length = (int)ReadUInt32(plain, offset + 4);
            if (length < RdpGfxWire.HeaderSize || offset + length > plain.Length)
            {
                Stats.BrokenMessages++;
                break;
            }

            Handle(cmd, plain.Slice(offset + RdpGfxWire.HeaderSize, length - RdpGfxWire.HeaderSize));
            offset += length;
        }

        // 半帧(收过 START_FRAME、还没等到 END_FRAME)不往外推,等下一报。
        if (_frameOpen && !_frameEnded)
            return false;

        var flushed = Flush();

        // END_FRAME 一到就必须成帧并回 ack —— 哪怕这一帧一条绘图命令都没有。
        // 实测服务端在 RESET_GRAPHICS 之后会先发一帧空的 START/END;漏回它的 ack
        // 会让服务端的待确认窗口停在原地,它发两条后就判定客户端异常、直接断链。
        if (_frameEnded)
        {
            Stats.FramesDecoded++;
            Stats.Frames++;
            dirty = flushed;
            ackFrameId = _endedFrameId;
            return true;
        }

        // 没有 END_FRAME 的报文(例如纯 SOLID_FILL)也要把画面推出去,不然脏区会攒到下一帧才显。
        // 但它不算「解出一帧」,不回 ack。
        if (flushed.IsEmpty)
            return false;

        Stats.Frames++;
        dirty = flushed;
        ackFrameId = _frameId;
        return true;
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

            case RdpGfxWire.CmdMapSurfaceToOutput:
                if (body.Length >= 10)
                    MapSurface(ReadUInt16(body, 8), (int)ReadUInt32(body, 0), (int)ReadUInt32(body, 4));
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
                _frameEnded = true;
                _endedFrameId = body.Length >= 4 ? ReadUInt32(body, 0) : _frameId;
                return;

            case RdpGfxWire.CmdResetGraphics:
                _surfaces.Clear();
                _cache.Clear();
                return;

            // 渐进编码上下文的删除不影响系数基准(基准按 surface 存,参考实现同样不动),
            // 服务端也不会发 FRAME_ACKNOWLEDGE,这两条静默放过。
            case RdpGfxWire.CmdDeleteEncodingContext:
            case RdpGfxWire.CmdFrameAcknowledge:
            case RdpGfxWire.CmdCapsAdvertise:
            case RdpGfxWire.CmdCapsConfirm:
                return;

            default:
                Stats.UnknownCommands++;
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

        _surfaces[id] = new RdpGfxSurface(id, width, height);
    }

    private void MapSurface(ushort id, int x, int y)
    {
        if (!_surfaces.TryGetValue(id, out var surface))
            return;

        surface.OutputX = x;
        surface.OutputY = y;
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
        if (dataLength <= 0 || header + dataLength > body.Length)
        {
            Stats.BrokenMessages++;
            return;
        }

        if (!_surfaces.TryGetValue(surfaceId, out var surface))
            return;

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

        if (codec is not (RdpGfxWire.CodecProgressive or RdpGfxWire.CodecProgressiveV2))
        {
            Stats.SkipCodec(codec);
            return;
        }

        surface.TryApplyProgressive(body.Slice(header, dataLength), Stats);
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

        if (!_clear.TryDecompress(body.Slice(header, dataLength), width, height, out var bgra, out var note))
        {
            // 失败就整块不贴 —— 宁可少一块也不能把半成品抄上屏。原因留在统计里,
            // 和「统计 …」那行日志一起看。
            Stats.ClearFailures++;
            Stats.ClearNote = $"{width}x{height}@{left},{top}: {note}";
            return;
        }

        surface.BlitBgra(bgra, width, height, left, top);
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

    private void SolidFill(ReadOnlySpan<byte> body)
    {
        // surfaceId(2) fillPixel(4) rectCount(2) rects[](left,top,right,bottom 各 2)
        if (body.Length < 8)
        {
            Stats.BrokenMessages++;
            return;
        }

        if (!_surfaces.TryGetValue(ReadUInt16(body, 0), out var surface))
            return;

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

    /// <summary>SURFACE_TO_CACHE:surfaceId(2) cacheKey(8) cacheSlot(2) destRect(8)。</summary>
    private void SurfaceToCache(ReadOnlySpan<byte> body)
    {
        if (body.Length < 20)
        {
            Stats.BrokenMessages++;
            return;
        }

        if (!_surfaces.TryGetValue(ReadUInt16(body, 0), out var surface))
            return;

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
        if (!_cache.TryGetValue(slot, out var bitmap) ||
            !_surfaces.TryGetValue(ReadUInt16(body, 2), out var surface))
            return;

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

    /// <summary>把所有 surface 的脏区贴到画布,返回画布上动过的总区域。</summary>
    private GfxRect Flush()
    {
        var result = GfxRect.Empty;
        foreach (var surface in _surfaces.Values)
            surface.FlushTo(_canvas, _canvasWidth, _canvasHeight, ref result);

        return result;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
}
