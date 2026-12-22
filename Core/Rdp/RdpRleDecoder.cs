using System.Runtime.InteropServices;

namespace TalosDesk.Rdp;

/// <summary>
/// 交错 RLE(Interleaved RLE)位图解码,逐条对应 MS-RDPBCGR 3.1.9 的伪代码。
///
/// 和普通 RLE 最大的不同是「插值」语义:背景 run 的像素取自上一扫描行,
/// 前景 run 的像素是「上一扫描行 XOR 当前前景色」。因此解码必须严格按行推进,
/// 且首行是特例(没有上一行,背景取黑、前景取前景色)。
/// 另外连续两个背景 run 之间要补一个前景像素(伪代码里的 fInsertFgPel)。
///
/// 解出来的像素顺序和未压缩位图一致:第一个扫描行就是图像的**最底行**,
/// 所以贴图时必须再垂直翻转一次(topDown = false)。
/// </summary>
public static class RdpRleDecoder
{
    private const int RegularBgRun = 0x0;
    private const int RegularFgRun = 0x1;
    private const int RegularFgBgImage = 0x2;
    private const int RegularColorRun = 0x3;
    private const int RegularColorImage = 0x4;

    private const int LiteSetFgFgRun = 0xC;
    private const int LiteSetFgFgBgImage = 0xD;
    private const int LiteDitheredRun = 0xE;

    private const int MegaMegaBgRun = 0xF0;
    private const int MegaMegaFgRun = 0xF1;
    private const int MegaMegaFgBgImage = 0xF2;
    private const int MegaMegaColorRun = 0xF3;
    private const int MegaMegaColorImage = 0xF4;

    // MEGA_MEGA 码表(MS-RDPBCGR 2.2.9.1.2.1.5.5/5.7 与 FreeRDP interleaved.c 一致):
    //   0xF6 MEGA_MEGA_SET_FG_RUN      ← LITE 的 0xC
    //   0xF7 MEGA_MEGA_SET_FGBG_IMAGE  ← LITE 的 0xD
    //   0xF8 MEGA_MEGA_DITHERED_RUN    ← LITE 的 0xE
    // 0xF5/0xFB/0xFC 没有定义,遇到只能当坏流停下。之前误写成 F5/F6/F7(整体偏了一位),
    // 结果 0xF7 的 SET_FGBG_IMAGE(头 3 字节 + fgPel + bitmask)被当成 DITHERED
    // (头 3 字节 + 两个像素)解,一条 order 少消耗几十个 bitmask 字节,码流从此
    // 错位 —— bitmask 里的 0x00 被当成一串「32 像素的背景 run」,像素超发、
    // 后半个贴片的字节全解歪。8.10 那种「壁纸清晰、图标区 64px 网格噪块」正是它。
    private const int MegaMegaSetFgRun = 0xF6;
    private const int MegaMegaSetFgFgBgImage = 0xF7;
    private const int MegaMegaDitheredRun = 0xF8;
    private const int SpecialFgBg1 = 0xF9;
    private const int SpecialFgBg2 = 0xFA;
    private const int White = 0xFD;
    private const int Black = 0xFE;

    private const byte MaskSpecialFgBg1 = 0x03;
    private const byte MaskSpecialFgBg2 = 0x05;

    /// <summary>上一次解码结束的原因(排查用)。</summary>
    public static string LastStop { get; internal set; } = "";

    /// <summary>上一次解码写入的像素数。</summary>
    public static int LastPixelsWritten { get; internal set; }

    /// <summary>上一次解码消费的码流字节数,不到长度说明中途断了。</summary>
    public static int LastBytesConsumed { get; internal set; }

    /// <summary>
    /// 上一次解码的逐条 order 记录(排查用,默认不填)。
    /// 格式:「码 0xXX 长度 N @源偏移 M」。空列表表示没开追踪。
    /// </summary>
    public static List<string> Trace { get; } = [];

    /// <summary>要不要记 order 轨迹。排查码流错位时才打开,正常解码别开(会攒内存)。</summary>
    public static bool TraceOrders { get; set; }

    /// <summary>解出一块矩形,返回原始扫描行顺序的像素缓冲(每行 width * pixelSize 字节,无补齐)。</summary>
    public static byte[] Decompress(byte[] src, int pixelSize, int width, int height)
    {
        var rowDelta = width * pixelSize;
        var dst = new byte[rowDelta * height];

        var srcPos = 0;
        var dstPos = 0;
        var end = src.Length;

        var fgPel = WhitePixel(pixelSize);
        var insertFgPel = false;
        var firstLine = true;
        LastStop = "";

        if (TraceOrders)
            Trace.Clear();

        while (srcPos < end)
        {
            // 越过第一扫描行之后,首行特例结束,连续背景 run 也不再需要补前景像素。
            if (firstLine && dstPos >= rowDelta)
            {
                firstLine = false;
                insertFgPel = false;
            }

            var code = ExtractCodeId(src[srcPos]);
            var orderAt = srcPos;
            var run = 0;

            if (TraceOrders)
                Trace.Add($"码 0x{code:X2} @源偏移 {orderAt} ->目的像素 {dstPos / pixelSize}");

            if (code == RegularBgRun || code == MegaMegaBgRun)
            {
                run = ExtractRunLength(code, src, srcPos, end);
                srcPos = AdvanceOverOrderHeader(code, src, srcPos);

                if (insertFgPel && run > 0)
                {
                    // 连续背景 run 之间补的那一个前景像素,计入本次 run 长度。
                    WriteInFirstLineOrXor(dst, dstPos, rowDelta, fgPel, pixelSize, firstLine, fgPel);
                    dstPos += pixelSize;
                    run--;
                }

                // 背景 run 就是「把上一扫描行原样搬到这一行」—— 全屏重绘里最长的一类 order。
                // 只要不跨过行尾,源和目的就不重叠,一次 BlockCopy 顶得上几十万次逐像素读写;
                // 跨行尾那种(一段长过一整行)必须逐像素:它的语义是「读已经写过的新值」,
                // 块拷在重叠区间上的结果不可靠 —— 不拿正确性换速度。
                var bytes = run * pixelSize;
                if (!firstLine && dstPos >= rowDelta && bytes <= rowDelta &&
                    dstPos + bytes <= dst.Length)
                {
                    Buffer.BlockCopy(dst, dstPos - rowDelta, dst, dstPos, bytes);
                    dstPos += bytes;
                }
                else
                {
                    while (run-- > 0 && dstPos + pixelSize <= dst.Length)
                    {
                        var pixel = firstLine
                            ? 0u
                            : Read(dst, dstPos - rowDelta, pixelSize);
                        Write(dst, dstPos, pixel, pixelSize);
                        dstPos += pixelSize;
                    }
                }

                insertFgPel = true;
                continue;
            }

            insertFgPel = false;

            if (code is RegularFgRun or MegaMegaFgRun or LiteSetFgFgRun or MegaMegaSetFgRun)
            {
                run = ExtractRunLength(code, src, srcPos, end);
                srcPos = AdvanceOverOrderHeader(code, src, srcPos);

                if (code is LiteSetFgFgRun or MegaMegaSetFgRun)
                {
                    fgPel = Read(src, srcPos, pixelSize);
                    srcPos += pixelSize;
                }

                // 前景 run:首行直写前景色(整段同值,一趟填完),其余行是「上一行 XOR 前景色」。
                var count = Math.Min(run, (dst.Length - dstPos) / pixelSize);
                if (count > 0)
                {
                    if (firstLine)
                        FillRun(dst, dstPos, fgPel, count, pixelSize);
                    else
                        XorAbove(dst, dstPos, rowDelta, count, fgPel, pixelSize);
                    dstPos += count * pixelSize;
                }

                continue;
            }

            if (code is LiteDitheredRun or MegaMegaDitheredRun)
            {
                run = ExtractRunLength(code, src, srcPos, end);
                srcPos = AdvanceOverOrderHeader(code, src, srcPos);

                var pixelA = Read(src, srcPos, pixelSize);
                srcPos += pixelSize;
                var pixelB = Read(src, srcPos, pixelSize);
                srcPos += pixelSize;

                while (run-- > 0 && dstPos + 2 * pixelSize <= dst.Length)
                {
                    Write(dst, dstPos, pixelA, pixelSize);
                    dstPos += pixelSize;
                    Write(dst, dstPos, pixelB, pixelSize);
                    dstPos += pixelSize;
                }

                continue;
            }

            if (code is RegularColorRun or MegaMegaColorRun)
            {
                run = ExtractRunLength(code, src, srcPos, end);
                srcPos = AdvanceOverOrderHeader(code, src, srcPos);

                var pixel = Read(src, srcPos, pixelSize);
                srcPos += pixelSize;

                // 纯色 run:整段同一个值,按像素数截到缓冲区末尾后一趟填完。
                var count = Math.Min(run, (dst.Length - dstPos) / pixelSize);
                if (count > 0)
                {
                    FillRun(dst, dstPos, pixel, count, pixelSize);
                    dstPos += count * pixelSize;
                }

                continue;
            }

            if (code is RegularFgBgImage or MegaMegaFgBgImage or LiteSetFgFgBgImage or MegaMegaSetFgFgBgImage)
            {
                run = ExtractRunLength(code, src, srcPos, end);
                srcPos = AdvanceOverOrderHeader(code, src, srcPos);

                if (code is LiteSetFgFgBgImage or MegaMegaSetFgFgBgImage)
                {
                    fgPel = Read(src, srcPos, pixelSize);
                    srcPos += pixelSize;
                }

                while (run > 8 && srcPos < end)
                {
                    var bitmask = src[srcPos++];
                    WriteFgBgImage(dst, ref dstPos, rowDelta, bitmask, fgPel, 8, pixelSize, firstLine);
                    run -= 8;
                }

                if (run > 0 && srcPos < end)
                {
                    var bitmask = src[srcPos++];
                    WriteFgBgImage(dst, ref dstPos, rowDelta, bitmask, fgPel, run, pixelSize, firstLine);
                }

                continue;
            }

            if (code is RegularColorImage or MegaMegaColorImage)
            {
                run = ExtractRunLength(code, src, srcPos, end);
                srcPos = AdvanceOverOrderHeader(code, src, srcPos);

                // 图像 run 就是一段原样字节,整段一次拷完;超出码流或目的缓冲就截到界限上。
                var copy = Math.Min(run * pixelSize, Math.Min(end - srcPos, dst.Length - dstPos));
                if (copy > 0)
                {
                    Buffer.BlockCopy(src, srcPos, dst, dstPos, copy);
                    srcPos += copy;
                    dstPos += copy;
                }

                continue;
            }

            // 下面几个都是「单字节 order」:码本身占 1 字节,没有 run 头也没有附加数据。
            // 必须自己把 srcPos 推过去,否则同一个字节会被反复解释成同一个 order。
            if (code == SpecialFgBg1 || code == SpecialFgBg2)
            {
                srcPos++;

                var bitmask = code == SpecialFgBg1 ? MaskSpecialFgBg1 : MaskSpecialFgBg2;
                WriteFgBgImage(dst, ref dstPos, rowDelta, bitmask, fgPel, 8, pixelSize, firstLine);
                continue;
            }

            if (code == White)
            {
                srcPos++;

                if (dstPos + pixelSize > dst.Length)
                    break;

                Write(dst, dstPos, WhitePixel(pixelSize), pixelSize);
                dstPos += pixelSize;
                continue;
            }

            if (code == Black)
            {
                srcPos++;

                if (dstPos + pixelSize > dst.Length)
                    break;

                Write(dst, dstPos, 0, pixelSize);
                dstPos += pixelSize;
                continue;
            }

            // 认不出来的码就停下,把已解出的部分交出去,由上层判断够不够用。
            LastStop = $"未知码 0x{code:X2}@pos{srcPos}";
            break;
        }

        LastPixelsWritten = dstPos / pixelSize;
        LastBytesConsumed = srcPos;
        if (LastStop.Length == 0)
            LastStop = "end";

        return dst;
    }

    /// <summary>首行直接写前景色,其余行写「上一行 XOR 前景色」。</summary>
    private static void WriteInFirstLineOrXor(
        byte[] dst, int dstPos, int rowDelta, uint pixel, int pixelSize, bool firstLine, uint fgPel)
    {
        if (dstPos - (firstLine ? 0 : rowDelta) + pixelSize > dst.Length)
            return;

        var value = firstLine ? pixel : Read(dst, dstPos - rowDelta, pixelSize) ^ fgPel;
        Write(dst, dstPos, value, pixelSize);
    }

    private static void WriteFgBgImage(
        byte[] dst, ref int dstPos, int rowDelta, byte bitmask, uint fgPel, int count, int pixelSize, bool firstLine)
    {
        for (var i = 0; i < count; i++)
        {
            var one = ((bitmask >> i) & 1) != 0;
            uint pixel;
            if (firstLine)
            {
                pixel = one ? fgPel : 0u;
            }
            else
            {
                var prev = Read(dst, dstPos - rowDelta, pixelSize);
                pixel = one ? prev ^ fgPel : prev;
            }

            Write(dst, dstPos, pixel, pixelSize);
            dstPos += pixelSize;
        }
    }

    /// <summary>把同一个像素值重复写 count 次(纯色 run / 首行前景 run 用)。</summary>
    /// <remarks>
    /// 会走进来的有 8bpp(pixelSize=1)、15/16bpp(pixelSize=2)和 24bpp(pixelSize=3):
    /// 32bpp 的压缩位图是 RDP 6.0 平面编码,根本不经过交错 RLE(见 RdpBitmapRect.IsPlanarCompressed)。
    /// 纯色 run 在一次全屏重绘里能占掉大半像素,2 字节像素一趟 ushort fill 就够;
    /// 1/3 字节没有对应的基础类型,只能逐像素写。
    /// </remarks>
    private static void FillRun(byte[] dst, int dstPos, uint value, int count, int pixelSize)
    {
        switch (pixelSize)
        {
            case 2:
                MemoryMarshal.Cast<byte, ushort>(dst.AsSpan(dstPos, count * 2)).Fill((ushort)value);
                return;
            default:
                for (var i = 0; i < count; i++)
                    Write(dst, dstPos + i * pixelSize, value, pixelSize);
                return;
        }
    }

    /// <summary>前景 run 的非首行写法:每个像素 = 上一扫描行同列 XOR 前景色。</summary>
    /// <remarks>
    /// 交错 RLE 承载 8/15/16/24bpp(像素 1~3 字节),所以这里没有 uint 版 —— 1/3 字节像素
    /// 本来就得逐字节拼装。32bpp 走 RDP 6.0 平面编码,不会到这里。
    /// </remarks>
    private static void XorAbove(byte[] dst, int dstPos, int rowDelta, int count, uint fgPel, int pixelSize)
    {
        for (var i = 0; i < count; i++)
        {
            var pos = dstPos + i * pixelSize;
            Write(dst, pos, Read(dst, pos - rowDelta, pixelSize) ^ fgPel, pixelSize);
        }
    }

    private static int ExtractCodeId(byte header)
    {
        if ((header & 0xF0) == 0xF0)
            return header;
        if ((header & 0xC0) == 0xC0)
            return header >> 4;     // 紧凑型(0xC/0xD/0xE)
        return header >> 5;         // 常规型(0x0~0x4)
    }

    /// <summary>取流里的字节;越界当作 0,避免截断的贴片把解码器打穿。</summary>
    private static int At(byte[] src, int pos, int end) => pos >= 0 && pos < end ? src[pos] : 0;

    private static int ExtractRunLength(int code, byte[] src, int pos, int end)
    {
        if (code is MegaMegaBgRun or MegaMegaFgRun or MegaMegaFgBgImage or MegaMegaColorRun or
            MegaMegaColorImage or MegaMegaSetFgRun or MegaMegaSetFgFgBgImage or MegaMegaDitheredRun)
        {
            return At(src, pos + 1, end) | (At(src, pos + 2, end) << 8);
        }

        if (code is RegularFgBgImage or LiteSetFgFgBgImage)
        {
            var run = At(src, pos, end) & (code == RegularFgBgImage ? 0x1F : 0x0F);
            return run == 0 ? At(src, pos + 1, end) + 1 : run * 8;
        }

        if (code is LiteSetFgFgRun or LiteDitheredRun)
        {
            var run = At(src, pos, end) & 0x0F;
            return run == 0 ? At(src, pos + 1, end) + 16 : run;
        }

        var regular = At(src, pos, end) & 0x1F;
        return regular == 0 ? At(src, pos + 1, end) + 32 : regular;
    }

    private static int AdvanceOverOrderHeader(int code, byte[] src, int pos)
    {
        if (code >= 0xF0)
            return pos + 3;                 // MEGA_MEGA:码 + 2 字节长度

        // 紧凑型的 run 长度只有 4 位,其它(常规型)是 5 位。
        // 注意要按码值判,别拿原始头字节判 —— 码值只有 0xC/0xD/0xE。
        var mask = code is LiteSetFgFgRun or LiteSetFgFgBgImage or LiteDitheredRun ? 0x0F : 0x1F;
        return (src[pos] & mask) == 0 ? pos + 2 : pos + 1;
    }

    private static uint WhitePixel(int pixelSize) => pixelSize switch
    {
        1 => 0xFF,
        2 => 0xFFFF,
        3 => 0xFFFFFF,
        _ => 0xFFFFFFFF,
    };

    private static uint Read(byte[] buffer, int pos, int pixelSize)
    {
        if (pos < 0 || pos + pixelSize > buffer.Length)
            return 0;

        return pixelSize switch
        {
            1 => buffer[pos],
            2 => (uint)(buffer[pos] | (buffer[pos + 1] << 8)),
            3 => (uint)(buffer[pos] | (buffer[pos + 1] << 8) | (buffer[pos + 2] << 16)),
            _ => (uint)(buffer[pos] | (buffer[pos + 1] << 8) | (buffer[pos + 2] << 16) | (buffer[pos + 3] << 24)),
        };
    }

    private static void Write(byte[] buffer, int pos, uint value, int pixelSize)
    {
        if (pos < 0 || pos + pixelSize > buffer.Length)
            return;

        buffer[pos] = (byte)value;
        if (pixelSize >= 2)
            buffer[pos + 1] = (byte)(value >> 8);
        if (pixelSize >= 3)
            buffer[pos + 2] = (byte)(value >> 16);
        if (pixelSize >= 4)
            buffer[pos + 3] = (byte)(value >> 24);
    }
}
