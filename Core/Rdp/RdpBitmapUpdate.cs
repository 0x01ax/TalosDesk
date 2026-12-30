using System.Collections.Generic;
using TalosDesk.Remote;

namespace TalosDesk.Rdp;

/// <summary>TS_BITMAP_DATA:一块被裁剪出来的屏幕矩形。</summary>
public sealed class RdpBitmapRect
{
    public ushort DestLeft { get; init; }

    public ushort DestTop { get; init; }

    public ushort DestRight { get; init; }

    public ushort DestBottom { get; init; }

    public ushort Width { get; init; }

    public ushort Height { get; init; }

    public ushort BitsPerPixel { get; init; }

    public ushort Flags { get; init; }

    /// <summary>
    /// bitmapDataStream(已跳过可选的 8 字节 TS_CD_HEADER)。
    /// </summary>
    public required byte[] Data { get; init; }

    /// <summary>
    /// 贴片的原始 payload(没剥 TS_CD_HEADER 之前的那一整段,含 bitmapDataStream)。
    /// 排查「码流错位」时需要它:剥掉 8 字节头到底对不对,看原始的就知道。
    /// </summary>
    public byte[] RawPayload { get; init; } = [];

    public bool IsCompressed => (Flags & BitmapCompression) != 0;

    /// <summary>
    /// 是否是 RDP 6.0 平面编码的压缩位图。
    ///
    /// MS-RDPBCGR 2.2.9.1.1.3.1.2.2 原文:
    ///   "Compressed bitmaps not in 32 bpp format are compressed using Interleaved RLE ...
    ///    while compressed bitmaps at a color depth of 32 bpp are compressed using
    ///    RDP 6.0 Bitmap Compression ..."
    /// 所以 32bpp 走 RDP 6.0,其余(8/15/16/24bpp)才走交错 RLE。
    /// </summary>
    public bool IsPlanarCompressed => IsCompressed && BitsPerPixel == 32;

    public const ushort BitmapCompression = 0x0001;

    public const ushort NoBitmapCompressionHdr = 0x0400;

    public override string ToString() =>
        $"{Width}x{Height}@{BitsPerPixel}bpp 目标({DestLeft},{DestTop})-({DestRight},{DestBottom}) " +
        $"flags=0x{Flags:X4} 数据 {Data.Length} 字节";
}

/// <summary>
/// 位图更新(TS_UPDATE_BITMAP_DATA)的解析与合成。
/// 未压缩位图是「自下而上、向左到右、每行补齐到 4 字节」的像素流,
/// 和 BMP 里倒着存的行序一致,所以逐行反着贴回帧缓冲即可。
/// </summary>
public static class RdpBitmapUpdate
{
    public const ushort UpdateTypeBitmap = 0x0001;

    private const ushort TsCdHeaderLength = 8;

    public static List<RdpBitmapRect> Parse(byte[] data)
    {
        var rects = new List<RdpBitmapRect>();
        var reader = new RdpReader(data);
        var updateType = reader.UInt16();
        if (updateType != UpdateTypeBitmap)
            throw new RdpException($"位图更新里的 updateType 不是 UPDATETYPE_BITMAP:0x{updateType:X4}");

        var count = reader.UInt16();
        for (var i = 0; i < count; i++)
        {
            var left = reader.UInt16();
            var top = reader.UInt16();
            var right = reader.UInt16();
            var bottom = reader.UInt16();
            var width = reader.UInt16();
            var height = reader.UInt16();
            var bpp = reader.UInt16();
            var flags = reader.UInt16();
            var length = reader.UInt16();

            // BITMAP_COMPRESSION 且没有 NO_BITMAP_COMPRESSION_HDR 时,前面 8 字节是 TS_CD_HEADER。
            var hasCdHeader = (flags & RdpBitmapRect.BitmapCompression) != 0 &&
                              (flags & RdpBitmapRect.NoBitmapCompressionHdr) == 0;

            var payload = reader.Raw(length);

            // 声明了 TS_CD_HEADER 却连 8 字节都不到,报文自己就不自洽。
            // 以前这里直接切片,越界抛的是 ArgumentOutOfRangeException —— 不是 RdpException,
            // 上层的 catch 接不住,一条坏矩形就能把整条收帧线程打断。
            if (hasCdHeader && bpp != 32 && payload.Length < TsCdHeaderLength)
                throw new RdpException(
                    $"位图矩形 {width}x{height}@{bpp}bpp 声明了 TS_CD_HEADER,但只有 {payload.Length} 字节");

            // 32bpp 的压缩位图走 RDP 6.0 平面编码(见 IsPlanarCompressed 的说明),
            // 它的码流开头就是 FormatHeader,没有 TS_CD_HEADER。实测 .59 上的服务端
            // 虽然把 flags 置成 0x0001(按规范应该带头),实际却没发那 8 字节 ——
            // 硬剥会把码流整体错位 8 字节,解出来全是噪点。
            //
            // 所以这里不预先剥头,而是留给解码阶段按「能否整段解完」来判定。
            var stream = bpp == 32 ? payload : (hasCdHeader ? payload[TsCdHeaderLength..] : payload);

            rects.Add(new RdpBitmapRect
            {
                DestLeft = left,
                DestTop = top,
                DestRight = right,
                DestBottom = bottom,
                Width = width,
                Height = height,
                BitsPerPixel = bpp,
                Flags = flags,
                Data = stream,
                RawPayload = payload,
            });
        }

        return rects;
    }
}

/// <summary>
/// 客户端侧的整屏帧缓冲(BGRA,每像素 4 字节)。
/// WPF 直接把这个数组当 WriteableBitmap 的像素源用,所以顺序固定是 B,G,R,A。
/// </summary>
public sealed class RdpFramebuffer
{
    private const long MaxPixels = 64L * 1024 * 1024;
    public RdpFramebuffer(int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384 || (long)width * height > MaxPixels)
            throw new RdpException("RDP 桌面尺寸非法或超过像素上限");
        Width = width;
        Height = height;
        Pixels = new byte[width * height * 4];
        _initialized = new(width, height);
        for (var i = 3; i < Pixels.Length; i += 4)
            Pixels[i] = 0xFF;
    }

    public int Width { get; }

    public int Height { get; }

    public byte[] Pixels { get; }
    private RdpPixelCoverage _initialized;
    private readonly RdpFirstImageConfirmation _firstImage = new();
    internal bool CompleteImage => _initialized.Complete;
    internal void BeginFirstImageRefresh()
    {
        if (_firstImage.BeginRefresh()) _initialized = new(Width, Height);
    }
    internal bool CommitImage()
    {
        if (_initialized.Complete && !_firstImage.Commit(Pixels, Width, Height))
            _initialized = new(Width, Height);
        return _initialized.Complete;
    }

    public int RectCount { get; private set; }

    /// <summary>收到过的「码流不完整」贴片数。正常情况下应长期为 0。</summary>
    public int DecodeAnomalies { get; private set; }

    public long PixelBytes => RectCount == 0 ? 0 : _pixelBytes;

    private long _pixelBytes;

    /// <summary>
    /// 把一块位图贴进帧缓冲。
    /// 压缩位图(BITMAP_COMPRESSION = 交错 RLE)解出来的行序和未压缩位图一样都是自下而上,
    /// 区别只在于未压缩的每行要补齐到 4 字节。
    /// </summary>
    public void Apply(RdpBitmapRect rect)
    {
        Apply(rect, null);
    }

    /// <summary>
    /// 带调色板的贴图:8bpp 索引位图按 <paramref name="palette"/>(256 项 BGRA,由
    /// <see cref="RdpPaletteUpdate.Parse"/> 产出)查色。其它位深不需要调色板,传 null 即可。
    /// </summary>
    public void Apply(RdpBitmapRect rect, byte[]? palette)
    {
        if (rect.Width == 0 || rect.Height == 0 || (long)rect.Width * rect.Height > MaxPixels ||
            rect.DestRight < rect.DestLeft || rect.DestBottom < rect.DestTop)
            throw new RdpException("位图矩形尺寸非法");
        var anomalies = DecodeAnomalies;
        if (rect.BitsPerPixel is not (8 or 15 or 16 or 24 or 32))
            throw new RdpException($"不支持的位深:{rect.BitsPerPixel}");
        if (rect.BitsPerPixel == 8 && (palette is null || palette.Length < RdpPaletteUpdate.MaxColors * RdpPaletteUpdate.BytesPerEntry))
            throw new RdpException("收到 8bpp 位图,但此前没有可用的调色板");

        // 15bpp 的像素在流里也是 2 字节,和 16bpp 同样宽度。
        var bytesPerPixel = rect.BitsPerPixel == 15 ? 2 : rect.BitsPerPixel / 8;

        byte[] source;
        int stride;
        bool topDown;

        // 平面解码出来的像素在 Combine 里已经补过 alpha=FF,贴图时不用再补一遍。
        // 全屏 1.17M 像素就是少 1.17M 次字节写 —— 小钱,但白送。
        var alphaIsOpaque = rect.IsPlanarCompressed;

        if (rect.IsCompressed)
        {
            if (rect.IsPlanarCompressed)
            {
                // 32bpp: RDP 6.0 平面编码。解出来的已经是自上而下的 BGRA。
                if (!RdpPlanarDecoder.TryDecompress(rect.Data, rect.Width, rect.Height, out source))
                {
                    DecodeAnomalies++;
                    _initialized = new(Width, Height);
                    return;
                }

                stride = rect.Width * 4;

                // 平面编码解出来的行序也是自下而上的(MS-RDPEGDI 的码流按屏幕坐标自下而上走),
                // 当成自上而下贴会让整幅画面上下翻转 —— 任务栏跑到顶部。
                topDown = false;
            }
            else
            {
                source = RdpRleDecoder.Decompress(rect.Data, bytesPerPixel, rect.Width, rect.Height);

                // 码流不完整(服务端截断)时解码器会提前收工,这时已解出的部分仍然可用:
                // 宁可留下一块旧内容,也不要把整个会话打断。异常只用计数,不抛。
                if (RdpRleDecoder.LastPixelsWritten != rect.Width * rect.Height ||
                    RdpRleDecoder.LastBytesConsumed != rect.Data.Length)
                {
                    DecodeAnomalies++;
                    _initialized = new(Width, Height);
                }

                // 交错 RLE 的像素流和未压缩位图一样是自下而上的。
                stride = rect.Width * bytesPerPixel;
                topDown = false;
            }
        }
        else
        {
            stride = ((rect.Width * rect.BitsPerPixel + 31) / 32) * 4;
            var needed = stride * rect.Height;
            if (rect.Data.Length < needed)
                throw new RdpException($"位图数据不足:需要 {needed} 字节,实际 {rect.Data.Length}");

            source = rect.Data;
            topDown = false;
        }

        Blit(source, rect, palette, bytesPerPixel, stride, topDown, alphaIsOpaque, ref _pixelBytes);
        if (DecodeAnomalies == anomalies)
            _initialized.Mark(new GfxRect(rect.DestLeft, rect.DestTop,
                Math.Min(rect.Width, rect.DestRight - rect.DestLeft + 1),
                Math.Min(rect.Height, rect.DestBottom - rect.DestTop + 1)));

        RectCount++;
    }

    private void Blit(
        byte[] source, RdpBitmapRect rect, byte[]? palette, int bytesPerPixel, int stride, bool topDown,
        bool alphaIsOpaque, ref long pixelBytes)
    {
        var written = 0L;

        // 贴到屏幕外的部分先裁掉,循环里就不用逐像素判边界了。
        var columns = Math.Min(Math.Min(rect.Width, rect.DestRight - rect.DestLeft + 1), Width - rect.DestLeft);
        var rows = Math.Min(Math.Min(rect.Height, rect.DestBottom - rect.DestTop + 1), Height - rect.DestTop);
        if (columns <= 0)
            return;

        // 32bpp 的像素本来就是 B,G,R,X 四字节,整行搬过去再补 alpha 就行;
        // 逐像素走 switch 也能画对,但全屏重绘时慢一个数量级。
        var fast32 = rect.BitsPerPixel == 32 && columns == rect.Width;
        var rowBytes = rect.Width * 4;

        for (var y = 0; y < rows; y++)
        {
            var dstY = rect.DestTop + y;
            if (dstY >= Height)
                continue;

            var srcRow = (topDown ? y : rect.Height - 1 - y) * stride;

            if (fast32 && srcRow + rowBytes <= source.Length)
            {
                var dstRow = (dstY * Width + rect.DestLeft) * 4;
                Buffer.BlockCopy(source, srcRow, Pixels, dstRow, rowBytes);
                if (!alphaIsOpaque)
                {
                    for (var i = dstRow + 3; i < dstRow + rowBytes; i += 4)
                        Pixels[i] = 0xFF;
                }

                written += rect.Width;
                continue;
            }

            for (var x = 0; x < columns; x++)
            {
                var dstX = rect.DestLeft + x;
                var src = srcRow + x * bytesPerPixel;
                if (src + bytesPerPixel > source.Length)
                    continue;

                var dst = (dstY * Width + dstX) * 4;
                switch (rect.BitsPerPixel)
                {
                    case 8:
                    {
                        var p = source[src] * 4;
                        Pixels[dst] = palette![p];
                        Pixels[dst + 1] = palette[p + 1];
                        Pixels[dst + 2] = palette[p + 2];
                        Pixels[dst + 3] = 0xFF;
                        break;
                    }
                    case 15:
                    {
                        var v = (ushort)(source[src] | (source[src + 1] << 8));
                        Pixels[dst + 2] = Expand((v >> 10) & 0x1F, 5);
                        Pixels[dst + 1] = Expand((v >> 5) & 0x1F, 5);
                        Pixels[dst] = Expand(v & 0x1F, 5);
                        break;
                    }
                    case 16:
                    {
                        var v = (ushort)(source[src] | (source[src + 1] << 8));
                        Pixels[dst + 2] = Expand((v >> 11) & 0x1F, 5);
                        Pixels[dst + 1] = Expand((v >> 5) & 0x3F, 6);
                        Pixels[dst] = Expand(v & 0x1F, 5);
                        break;
                    }
                    default:
                        // 24/32bpp 都是 B,G,R(,X) 顺序。
                        Pixels[dst] = source[src];
                        Pixels[dst + 1] = source[src + 1];
                        Pixels[dst + 2] = source[src + 2];
                        Pixels[dst + 3] = 0xFF;
                        break;
                }

                written++;
            }
        }

        pixelBytes += written;
    }

    /// <summary>把 n 位的分量线性拉到 8 位。</summary>
    private static byte Expand(int value, int bits)
    {
        var max = (1 << bits) - 1;
        return (byte)((value * 255 + max / 2) / max);
    }
}
