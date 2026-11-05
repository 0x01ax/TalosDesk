using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 离线暴力搜索:同一块 513 字节的小贴片,穷举各种解码参数,看谁能解出「有意义的图」。
///
/// 这块贴片的码流从头到尾就是 `10 F2 11 F2 11 F2 ...`(1 个 0x10 + 256 个 0xF2)。
/// 按规范 0xF2 = MEGA_MEGA_FGBG_IMAGE,后面跟 2 字节长度 —— 但这里读出来是 61969,荒谬。
///
/// 关键洞察:0xF2 后面跟的是 **1 字节的 bitmask**(每 bit 一个像素),不是长度。
/// 0xF2 这个码在 MS-RDPBCGR 里表示「FOREGROUND/BACKGROUND IMAGE」,长度是「剩余所有像素」。
/// 真正的长度来自 **绝对边界编码(absolute mode)**,由码流开头的 0x02 给出。
///
/// 所以要试的组合是:
///   - 起点偏移
///   - 0xF2 是否当作「读到流尾」
///   - 码值提取方式
/// </summary>
internal static class BruteForce
{
    public static int Run(string path)
    {
        var raw = File.ReadAllBytes(path);
        Console.WriteLine($"码流 {raw.Length} 字节: {Convert.ToHexString(raw.AsSpan(0, Math.Min(32, raw.Length)))}");

        // 找出一个「真实的」大贴片作对照 —— 里面有真正的画面内容。
        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", "brute");
        Directory.CreateDirectory(dir);

        // 试:0xF2 当作「剩余全部」来解。
        Console.WriteLine();
        Console.WriteLine("--- 假设 0xF2 = 读到流尾的 FGBG IMAGE ---");

        for (var offset = 0; offset <= 16 && offset < raw.Length; offset++)
        {
            var slice = raw[offset..];
            var (pixels, written, stop) = DecodeF2ToEnd(slice, 4, 64, 64);
            var black = CountBlack(pixels, written, 4);
            Console.WriteLine($"  偏移 {offset,2}: 像素 {written,6}/4096 停止={stop,-22} 黑={black,7:P1}");
        }

        return 0;
    }

    /// <summary>0xF2(MEGA_MEGA_FGBG_IMAGE)按「剩余全读完」处理。</summary>
    private static (byte[] Pixels, int Written, string Stop) DecodeF2ToEnd(byte[] src, int pixelSize, int width, int height)
    {
        var rowDelta = width * pixelSize;
        var dst = new byte[rowDelta * height];
        var srcPos = 0;
        var dstPos = 0;
        var end = src.Length;
        var fgPel = 0xFFFFFFFFu;
        var firstLine = true;
        var stop = "end";

        while (srcPos < end && dstPos < dst.Length)
        {
            if (firstLine && dstPos >= rowDelta)
                firstLine = false;

            var header = src[srcPos];

            // 0xF2: 后面每 8 个字节一个 bitmask(每个 bit 一个像素),一直读到流尾。
            if (header == 0xF2)
            {
                srcPos++;
                while (srcPos < end && dstPos + pixelSize <= dst.Length)
                {
                    var mask = src[srcPos++];
                    for (var i = 0; i < 8 && dstPos + pixelSize <= dst.Length; i++)
                    {
                        var one = ((mask >> i) & 1) != 0;
                        uint px;
                        if (firstLine)
                            px = one ? fgPel : 0u;
                        else
                        {
                            var prev = Read(dst, dstPos - rowDelta, pixelSize);
                            px = one ? prev ^ fgPel : prev;
                        }

                        Write(dst, dstPos, px, pixelSize);
                        dstPos += pixelSize;
                    }
                }

                continue;
            }

            var code = (header & 0xF0) == 0xF0 ? header : (header & 0xC0) == 0xC0 ? header >> 4 : header >> 5;

            if (code == 0x0)
            {
                var reg = header & 0x1F;
                var run = reg == 0 ? (srcPos + 1 < end ? src[srcPos + 1] : 0) + 32 : reg;
                srcPos += reg == 0 ? 2 : 1;
                while (run-- > 0 && dstPos + pixelSize <= dst.Length)
                {
                    var px = firstLine ? 0u : Read(dst, dstPos - rowDelta, pixelSize);
                    Write(dst, dstPos, px, pixelSize);
                    dstPos += pixelSize;
                }

                continue;
            }

            if (code == 0x1)
            {
                var reg = header & 0x1F;
                var run = reg == 0 ? (srcPos + 1 < end ? src[srcPos + 1] : 0) + 32 : reg;
                srcPos += reg == 0 ? 2 : 1;
                while (run-- > 0 && dstPos + pixelSize <= dst.Length)
                {
                    Write(dst, dstPos, firstLine ? fgPel : Read(dst, dstPos - rowDelta, pixelSize) ^ fgPel, pixelSize);
                    dstPos += pixelSize;
                }

                continue;
            }

            stop = $"未知码 0x{code:X2}@pos{srcPos}";
            break;
        }

        return (dst, dstPos / pixelSize, stop);
    }

    private static double CountBlack(byte[] pixels, int written, int pixelSize)
    {
        var black = 0;
        for (var i = 0; i < written; i++)
        {
            var o = i * pixelSize;
            if (o + pixelSize > pixels.Length)
                break;

            var isBlack = true;
            for (var c = 0; c < pixelSize; c++)
            {
                if (pixels[o + c] != 0)
                {
                    isBlack = false;
                    break;
                }
            }

            if (isBlack)
                black++;
        }

        return written == 0 ? 0 : (double)black / written;
    }

    private static uint Read(byte[] buf, int pos, int pixelSize)
    {
        if (pos < 0 || pos + pixelSize > buf.Length)
            return 0;

        return pixelSize switch
        {
            2 => (uint)(buf[pos] | (buf[pos + 1] << 8)),
            3 => (uint)(buf[pos] | (buf[pos + 1] << 8) | (buf[pos + 2] << 16)),
            _ => (uint)(buf[pos] | (buf[pos + 1] << 8) | (buf[pos + 2] << 16) | (buf[pos + 3] << 24)),
        };
    }

    private static void Write(byte[] buf, int pos, uint value, int pixelSize)
    {
        if (pos < 0 || pos + pixelSize > buf.Length)
            return;

        buf[pos] = (byte)value;
        buf[pos + 1] = (byte)(value >> 8);
        if (pixelSize >= 3)
            buf[pos + 2] = (byte)(value >> 16);
        if (pixelSize >= 4)
            buf[pos + 3] = (byte)(value >> 24);
    }
}
