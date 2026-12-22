using System;

namespace TalosDesk.Rdp;

/// <summary>
/// RDP 6.0 位图压缩(MS-RDPEGDI 2.2.2.5.1)的解码器。
///
/// 【为什么必须有这个解码器】
/// MS-RDPBCGR 2.2.9.1.1.3.1.2.2(TS_BITMAP_DATA)原文:
///
///   "Compressed bitmaps not in 32 bpp format are compressed using Interleaved RLE
///    and encapsulated in an RLE Compressed Bitmap Stream structure, while compressed
///    bitmaps at a color depth of 32 bpp are compressed using RDP 6.0 Bitmap
///    Compression and stored inside an RDP 6.0 Bitmap Compressed Stream structure."
///
/// 也就是说:16bpp 用交错 RLE,32bpp 用 RDP 6.0 平面编码 —— 两者格式完全不同。
/// 之前拿交错 RLE 去解 32bpp 的数据,解出来必然是乱码。
///
/// 【RDP6_BITMAP_STREAM 的结构】
///   FormatHeader (1 字节):
///     bit0-2 CLL   颜色损失级别。0 = ARGB,1~7 = AYCoCg
///     bit3   CS    色度二次采样(只在 AYCoCg 下有意义)
///     bit4   RLE   1 = 各颜色平面用 RDP 6.0 RLE 压缩,0 = 原始字节
///     bit5   NA    1 = 没有 alpha 平面(当作全不透明),0 = 有 alpha 平面
///   然后是 4 个(或 3 个)颜色平面:
///     有 alpha:Alpha, LumaOrRed(Y/R), OrangeChromaOrGreen(Co/G), GreenChromaOrBlue(Cg/B)
///     无 alpha:LumaOrRed, OrangeChromaOrGreen, GreenChromaOrBlue
///   RLE==0 时末尾还有 1 字节 Pad。
///
/// 【色度二次采样(CS,MS-RDPEGDI 3.1.9.1.3)】
///   CS=1 时 Co/Cg 平面是 2x2 平均下采样后的半尺寸:宽 ceil(width/2)、高 ceil(height/2),
///   奇数尺寸的边缘一格对应 2x1 / 1x2 / 1x1 像素。解码按最近邻 2x2 展开即可
///   (与 FreeRDP planar_subsample_expand 一致),RLE 时 Co/Cg 各按自己的半尺寸独立解。
///
/// 【颜色损失(CLL,MS-RDPEGDI 3.1.9.1.4)】
///   CLL = 1~7 时编码端把色度右移了 (CLL-1) 位,解码要先左移回来,
///   再按 8bit 有符号数取(Co/Cg 是 9bit 的 -255..255,不是无符号 0..255)。
///
/// 【RDP 6.0 RLE Segment(MS-RDPEGDI 2.2.2.5.1.2)】
///   controlByte (1 字节):bit0-3 = nRunLength,bit4-7 = cRawBytes
///     nRunLength==1 → 实际 run = 16 + cRawBytes,且没有 raw 值
///     nRunLength==2 → 实际 run = 32 + cRawBytes,且没有 raw 值
///   rawValues (cRawBytes 字节):
///     第一条扫描线 = 绝对值;之后的扫描线 = 相对上一条扫描线的增量,
///     增量用「符号-数值」编码:奇数表示负数 -(v>>1)-1,偶数表示正数 v>>1。
/// </summary>
public static class RdpPlanarDecoder
{
    /// <summary>上一次解码的结束原因(排查用)。</summary>
    public static string LastStop { get; internal set; } = "";

    /// <summary>上一次解码实际消费的字节数。</summary>
    public static int LastBytesConsumed { get; internal set; }

    /// <summary>上一次解码出来的各个颜色平面(索引 0=Alpha 或 Red,1..3=其余通道),排查用。</summary>
    public static byte[][] LastPlanes { get; internal set; } = [];

    private const int CllMask = 0x07;
    private const int CsBit = 0x08;
    private const int RleBit = 0x10;
    private const int NaBit = 0x20;

    /// <summary>
    /// 解码用的临时平面缓冲(每线程一套,只扩容不释放)。
    ///
    /// 平面解码是屏幕级别的分配:一块 1444x810 的贴片要 4 个 1.17MB 平面再加一个
    /// 4.7MB 的组合缓冲。服务端一次重绘能发几百块贴片,每块 new 一遍就是几十上百 MB
    /// 垃圾 —— GC 一停本地界面就跟着卡,这也是「远端打开程序本地卡顿」的主因之一。
    /// 收帧线程是单线程顺序解码,一套缓冲反复用就能把这条分配彻底抹掉。
    /// </summary>
    [ThreadStatic]
    private static byte[][]? _planes;

    [ThreadStatic]
    private static byte[]? _combined;

    /// <summary>
    /// 解一段 RDP 6.0 位图流,返回 BGRA 像素(自上而下,每像素 4 字节)。
    /// </summary>
    /// <param name="src">RDP6_BITMAP_STREAM 的字节。</param>
    /// <param name="width">贴片宽度。</param>
    /// <param name="height">贴片高度。</param>
    /// <param name="out">解出来的 BGRA 像素,长度 ≥ width * height * 4。</param>
    /// <returns>成功返回 true;格式不认识或数据不足返回 false。</returns>
    /// <remarks>
    /// 【生命周期】返回的数组是每线程复用的解码缓冲,**到本线程下一次解码就失效**。
    /// 调用方必须当场拷走(RdpFramebuffer.Apply 是同步 Blit),不能存起来晚点再用。
    ///
    /// 【同一份格式的两条来路】老 RDP 位图路径(TS_BITMAP_DATA)和 GFX 的 PLANAR(0x000A)
    /// 送的都就是这个 RDP6_BITMAP_STREAM,所以两边共用这一个解码器。参数收 span 是为了
    /// GFX 那边能直接从报文切片解,不必先拷一份。
    /// </remarks>
    public static bool TryDecompress(ReadOnlySpan<byte> src, int width, int height, out byte[] @out)
    {
        @out = [];
        LastStop = "";
        LastBytesConsumed = 0;

        if (src.Length < 1)
        {
            LastStop = "空数据";
            return false;
        }

        var header = src[0];
        var cll = header & CllMask;
        var cs = (header & CsBit) != 0;
        var rle = (header & RleBit) != 0;
        var hasAlpha = (header & NaBit) == 0;

        if (cll == 0 && cs)
        {
            LastStop = "ARGB 下不允许色度二次采样";
            return false;
        }

        var planeSize = width * height;

        // CS=1 时 Co/Cg 是半尺寸:宽高各自向上取整,奇数边缘那一格对应 2x1 / 1x2 / 1x1。
        var chromaWidth = cs ? (width + 1) / 2 : width;
        var chromaHeight = cs ? (height + 1) / 2 : height;
        var chromaSize = chromaWidth * chromaHeight;

        var planes = RentPlanes(planeSize);

        try
        {
            var pos = 1;
            if (rle)
            {
                if (hasAlpha)
                {
                    if (!TryDecodePlane(src, pos, width, height, planes[3], out var used))
                        return false;

                    pos += used;
                }
                else
                {
                    Array.Fill(planes[3], (byte)0xFF, 0, planeSize);
                }

                if (!TryDecodePlane(src, pos, width, height, planes[0], out var usedR))
                    return false;

                pos += usedR;

                // 色度平面有自己的尺寸:CS 时按半尺寸解,不能拿全尺寸去读。
                if (!TryDecodePlane(src, pos, chromaWidth, chromaHeight, planes[1], out var usedG))
                    return false;

                pos += usedG;

                if (!TryDecodePlane(src, pos, chromaWidth, chromaHeight, planes[2], out var usedB))
                    return false;

                pos += usedB;
            }
            else
            {
                // 原始平面:整段字节,顺序同样是 Alpha(可选)、Y/R、Co/G、Cg/B。
                var need = (hasAlpha ? planeSize : 0) + planeSize + chromaSize * 2;
                if (src.Length - pos < need)
                {
                    LastStop = $"原始平面数据不足:需要 {need} 字节,实际 {src.Length - pos}";
                    return false;
                }

                if (hasAlpha)
                {
                    src.Slice(pos, planeSize).CopyTo(planes[3]);
                    pos += planeSize;
                }
                else
                {
                    Array.Fill(planes[3], (byte)0xFF, 0, planeSize);
                }

                src.Slice(pos, planeSize).CopyTo(planes[0]);
                pos += planeSize;
                src.Slice(pos, chromaSize).CopyTo(planes[1]);
                pos += chromaSize;
                src.Slice(pos, chromaSize).CopyTo(planes[2]);
                pos += chromaSize;

                // RLE==0 时末尾还有 1 字节 Pad。有的发送方不带这一字节,
                // 有就跳过,没有不算错。
                if (pos < src.Length)
                    pos += 1;
            }

            LastBytesConsumed = pos;
            LastPlanes = planes;
            @out = Combine(planes[0], planes[1], planes[2], planes[3], width, height, cll, chromaWidth, cs);
            return true;
        }
        catch (Exception ex)
        {
            LastStop = $"异常:{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 取一套可复用的平面缓冲。只扩容不缩 —— 贴片变小了不必重新分配,
    /// 解码器只会写前 planeSize 字节。
    /// </summary>
    private static byte[][] RentPlanes(int planeSize)
    {
        var planes = _planes ??= [new byte[0], new byte[0], new byte[0], new byte[0]];
        for (var i = 0; i < planes.Length; i++)
        {
            if (planes[i].Length < planeSize)
                planes[i] = new byte[planeSize];
        }

        return planes;
    }

    /// <summary>解一个颜色平面(带 RDP 6.0 RLE),返回消费的源字节数。</summary>
    private static bool TryDecodePlane(ReadOnlySpan<byte> src, int start, int width, int height, byte[] dst, out int used)
    {
        used = 0;

        var pos = start;
        var end = src.Length;

        for (var y = 0; y < height; y++)
        {
            var rowBase = y * width;
            var x = 0;
            short pixel = 0;

            while (x < width)
            {
                if (pos >= end)
                {
                    LastStop = $"平面数据不足:y={y} x={x}";
                    return false;
                }

                var control = src[pos++];
                if (control == 0)
                {
                    LastStop = $"控制字节为 0(非法):y={y} x={x}";
                    return false;
                }

                var nRunLength = control & 0x0F;
                var cRawBytes = (control >> 4) & 0x0F;

                if (nRunLength == 1)
                {
                    nRunLength = cRawBytes + 16;
                    cRawBytes = 0;
                }
                else if (nRunLength == 2)
                {
                    nRunLength = cRawBytes + 32;
                    cRawBytes = 0;
                }

                if (x + cRawBytes + nRunLength > width)
                {
                    LastStop = $"扫描线溢出:y={y} x={x} 需要 {cRawBytes + nRunLength} 像素";
                    return false;
                }

                if (y == 0)
                {
                    // 第一条扫描线:绝对值。
                    while (cRawBytes > 0)
                    {
                        if (pos >= end)
                        {
                            LastStop = "原始值数据不足";
                            return false;
                        }

                        pixel = src[pos++];
                        dst[rowBase + x] = (byte)Clamp(pixel);
                        x++;
                        cRawBytes--;
                    }

                    while (nRunLength > 0)
                    {
                        dst[rowBase + x] = (byte)Clamp(pixel);
                        x++;
                        nRunLength--;
                    }
                }
                else
                {
                    // 后续扫描线:相对上一条扫描线的增量。
                    //
                    // 注意这里是 mod 256 回绕、不是饱和截断:编码端把
                    // delta = cur - prev 先截进 int8(绝对值超过 127 就环绕,
                    // 比如 -200 会发成 +56),解码端必须用同样的模运算加回去才能还原。
                    // 参考实现(FreeRDP planar.c)的 clamp 就是 (UINT8) 强转。
                    // 之前用饱和钳位,文字这种行间大跳变的像素会被剪到 0/255,
                    // 画面平滑区无恙、高频区出彩色条纹 —— 正是"屏幕不清晰"的根因。
                    var prevBase = rowBase - width;
                    while (cRawBytes > 0)
                    {
                        if (pos >= end)
                        {
                            LastStop = "增量数据不足";
                            return false;
                        }

                        var raw = src[pos++];
                        pixel = (raw & 1) != 0 ? (short)-((raw >> 1) + 1) : (short)(raw >> 1);
                        dst[rowBase + x] = (byte)(dst[prevBase + x] + pixel);
                        x++;
                        cRawBytes--;
                    }

                    while (nRunLength > 0)
                    {
                        dst[rowBase + x] = (byte)(dst[prevBase + x] + pixel);
                        x++;
                        nRunLength--;
                    }
                }
            }
        }

        used = pos - start;
        return true;
    }

    private static byte[] Combine(
        byte[] r, byte[] g, byte[] b, byte[] a,
        int width, int height, int cll, int chromaWidth, bool chromaSubsampling)
    {
        var count = width * height;
        var yCoCg = cll != 0;

        // 编码端按 CLL 把色度右移了 (CLL-1) 位,解码得左移回来;
        // 移位后超出 8bit 的高位是色度的符号位,要当 sbyte 取。
        var shift = cll > 0 ? cll - 1 : 0;

        // 输出缓冲同样复用:这是每块里最大的一笔分配(4 字节/像素),
        // 也是 GC 最容易停一下的地方。
        var result = _combined;
        if (result is null || result.Length < count * 4)
        {
            result = new byte[count * 4];
            _combined = result;
        }

        for (var y = 0; y < height; y++)
        {
            var row = y * width;
            var chromaRow = chromaSubsampling ? (y >> 1) * chromaWidth : row;

            for (var x = 0; x < width; x++)
            {
                var i = row + x;
                byte br, bg, bb;

                if (yCoCg)
                {
                    // AYCoCg → RGB:R = Y + Co - Cg,G = Y + Cg,B = Y - Co - Cg
                    // CS 时色度按最近邻 2x2 展开:第 (x,y) 个像素取半尺寸平面上 (x/2,y/2) 那一格。
                    var ci = chromaSubsampling ? chromaRow + (x >> 1) : i;
                    var yv = r[i];
                    var co = (sbyte)(byte)(g[ci] << shift);
                    var cg = (sbyte)(byte)(b[ci] << shift);
                    var t = yv - cg;
                    br = (byte)Clamp(t + co);
                    bg = (byte)Clamp(yv + cg);
                    bb = (byte)Clamp(t - co);
                }
                else
                {
                    br = r[i];
                    bg = g[i];
                    bb = b[i];
                }

                var o = i * 4;
                result[o] = bb;
                result[o + 1] = bg;
                result[o + 2] = br;

                // alpha 平面直接忽略,一律当不透明。
                //
                // RDP 的屏幕像素本来就没有透明度语义,FreeRDP 也是用 BGRX(无 alpha)格式
                // 落地,直接丢掉 alpha 平面。实测 .59 上的服务端给的 alpha 平面全是 0,
                // 如果照搬就会把整屏画成全透明(看起来就是一片白)。
                result[o + 3] = 0xFF;
            }
        }

        return result;
    }

    private static int Clamp(int value) => value < 0 ? 0 : value > 255 ? 255 : value;
}
