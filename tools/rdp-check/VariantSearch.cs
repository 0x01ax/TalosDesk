using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 穷举解码器变体,找出能把这块贴片解成**纯色**的解法。
///
/// 背景:服务端发的小贴片(505 字节)每次都一样,解出来是彩色噪点。
/// 推测它们其实是「纯黑背景块」—— 服务端先把整屏刷成底色,再画真实内容。
/// 如果解码正确,这块应该是纯黑的。
///
/// 所以判据很明确:**解出来的黑色像素占比**。
/// 正确的解法 → 接近 100% 纯黑;错误的解法 → 彩色噪点(接近 0%)。
///
/// 穷举维度:
///   - 起点偏移(码流从哪开始)
///   - 码值提取方式(header >> 5 / >> 4 / & 0x0F)
///   - 每像素字节数(2/3/4)
///   - mega-mega 长度的字节序(小端/大端)
/// </summary>
internal static class VariantSearch
{
    public static int Run(string path)
    {
        var raw = File.ReadAllBytes(path);
        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", "variants");
        Directory.CreateDirectory(dir);

        Console.WriteLine($"码流 {raw.Length} 字节: {Convert.ToHexString(raw.AsSpan(0, Math.Min(32, raw.Length)))}");

        var results = new List<(string Name, double Black, int Pixels, string Stop)>();

        for (var offset = 0; offset <= 24 && offset < raw.Length; offset++)
        {
            foreach (var scheme in new[] { Scheme.Shift5, Scheme.Shift4, Scheme.LowNibble })
            {
                foreach (var pixelSize in new[] { 2, 3, 4 })
                {
                    foreach (var bigEndian in new[] { false, true })
                    {
                        var slice = raw[offset..];
                        var (pixels, written, stop) = Decode(slice, pixelSize, 64, 64, scheme, bigEndian);

                        if (written == 0)
                            continue;

                        var black = CountBlack(pixels, written, pixelSize);
                        var name = $"off{offset:D2}-{scheme}-px{pixelSize}-{(bigEndian ? "BE" : "LE")}";

                        results.Add((name, black, written, stop));
                    }
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine("按「黑色像素占比」排序(越高越可能是纯色块):");
        foreach (var r in results.OrderByDescending(r => r.Black).Take(15))
            Console.WriteLine($"  {r.Name,-28} 黑={r.Black,7:P1} 像素={r.Pixels,6} 停止={r.Stop}");

        // 把最好的几个存成 PNG 肉眼看。
        var top = results.OrderByDescending(r => r.Black).Take(4);
        foreach (var r in top)
        {
            var (offsetText, schemeText, pxText, beText) = Split(r.Name);
            var offset = int.Parse(offsetText.Substring(3));
            var scheme = Enum.Parse<Scheme>(schemeText);
            var pixelSize = int.Parse(pxText.Substring(2));
            var be = beText == "BE";

            var slice = raw[offset..];
            var (pixels, written, _) = Decode(slice, pixelSize, 64, 64, scheme, be);

            var rgba = new byte[64 * 64 * 4];
            for (var i = 0; i < written && i * pixelSize + pixelSize <= pixels.Length; i++)
            {
                // BGRA → RGBA。
                rgba[i * 4 + 0] = pixels[i * pixelSize + 2];
                rgba[i * 4 + 1] = pixels[i * pixelSize + 1];
                rgba[i * 4 + 2] = pixels[i * pixelSize + 0];
                rgba[i * 4 + 3] = 0xFF;
            }

            var png = Path.Combine(dir, $"best-{r.Name}.png");
            RdpProbe.PngWriter.SaveBgra(png, 64, 64, rgba);
            Console.WriteLine($"  → {Path.GetFileName(png)}");
        }

        return 0;
    }

    private enum Scheme
    {
        Shift5,
        Shift4,
        LowNibble,
    }

    private static (string Off, string Scheme, string Px, string Be) Split(string name)
    {
        var parts = name.Split('-');
        return (parts[0], parts[1], parts[2], parts[3]);
    }

    /// <summary>黑色像素占比(把 alpha 也算上,全 0 即黑)。</summary>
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

    /// <summary>可配置的 RLE 解码器(按 MS-RDPBCGR 3.1.9,但码值提取和长度字节序可调)。</summary>
    private static (byte[] Pixels, int Written, string Stop) Decode(
        byte[] src, int pixelSize, int width, int height, Scheme scheme, bool bigEndian)
    {
        var rowDelta = width * pixelSize;
        var dst = new byte[rowDelta * height];
        var srcPos = 0;
        var dstPos = 0;
        var end = src.Length;
        var fgPel = pixelSize switch { 2 => 0xFFFFu, 3 => 0xFFFFFFu, _ => 0xFFFFFFFFu };
        var insertFgPel = false;
        var firstLine = true;
        var stop = "end";

        while (srcPos < end && dstPos < dst.Length)
        {
            if (firstLine && dstPos >= rowDelta)
            {
                firstLine = false;
                insertFgPel = false;
            }

            var header = src[srcPos];
            var code = Code(header, scheme);

            var run = 0;
            if (code is 0x0 or 0xF0)
            {
                run = RunLength(code, src, srcPos, end, bigEndian);
                srcPos = Advance(code, src, srcPos, bigEndian);
                if (insertFgPel && run > 0)
                {
                    Write(dst, dstPos, firstLine ? 0u : Read(dst, dstPos - rowDelta, pixelSize) ^ fgPel, pixelSize);
                    dstPos += pixelSize;
                    run--;
                }

                while (run-- > 0 && dstPos + pixelSize <= dst.Length)
                {
                    var px = firstLine ? 0u : Read(dst, dstPos - rowDelta, pixelSize);
                    Write(dst, dstPos, px, pixelSize);
                    dstPos += pixelSize;
                }

                insertFgPel = true;
                continue;
            }

            insertFgPel = false;

            if (code is 0x1 or 0xF1 or 0xC or 0xF6)
            {
                run = RunLength(code, src, srcPos, end, bigEndian);
                srcPos = Advance(code, src, srcPos, bigEndian);
                if (code is 0xC or 0xF6)
                {
                    fgPel = Read(src, srcPos, pixelSize);
                    srcPos += pixelSize;
                }

                while (run-- > 0 && dstPos + pixelSize <= dst.Length)
                {
                    Write(dst, dstPos, firstLine ? fgPel : Read(dst, dstPos - rowDelta, pixelSize) ^ fgPel, pixelSize);
                    dstPos += pixelSize;
                }

                continue;
            }

            if (code is 0x2 or 0xF2 or 0xD or 0xF7)
            {
                run = RunLength(code, src, srcPos, end, bigEndian);
                srcPos = Advance(code, src, srcPos, bigEndian);
                if (code is 0xD or 0xF7)
                {
                    fgPel = Read(src, srcPos, pixelSize);
                    srcPos += pixelSize;
                }

                while (run > 8 && srcPos < end)
                {
                    var mask = src[srcPos++];
                    WriteFgBg(dst, ref dstPos, rowDelta, mask, fgPel, 8, pixelSize, firstLine);
                    run -= 8;
                }

                if (run > 0 && srcPos < end)
                {
                    var mask = src[srcPos++];
                    WriteFgBg(dst, ref dstPos, rowDelta, mask, fgPel, run, pixelSize, firstLine);
                }

                continue;
            }

            if (code is 0x3 or 0xF3)
            {
                run = RunLength(code, src, srcPos, end, bigEndian);
                srcPos = Advance(code, src, srcPos, bigEndian);
                var px = Read(src, srcPos, pixelSize);
                srcPos += pixelSize;
                while (run-- > 0 && dstPos + pixelSize <= dst.Length)
                {
                    Write(dst, dstPos, px, pixelSize);
                    dstPos += pixelSize;
                }

                continue;
            }

            if (code is 0x4 or 0xF4)
            {
                run = RunLength(code, src, srcPos, end, bigEndian);
                srcPos = Advance(code, src, srcPos, bigEndian);
                var bytes = run * pixelSize;
                while (bytes-- > 0 && srcPos < end && dstPos < dst.Length)
                    dst[dstPos++] = src[srcPos++];
                continue;
            }

            if (code is 0xE or 0xF8)
            {
                run = RunLength(code, src, srcPos, end, bigEndian);
                srcPos = Advance(code, src, srcPos, bigEndian);
                var a = Read(src, srcPos, pixelSize);
                srcPos += pixelSize;
                var b = Read(src, srcPos, pixelSize);
                srcPos += pixelSize;
                while (run-- > 0 && dstPos + 2 * pixelSize <= dst.Length)
                {
                    Write(dst, dstPos, a, pixelSize);
                    dstPos += pixelSize;
                    Write(dst, dstPos, b, pixelSize);
                    dstPos += pixelSize;
                }

                continue;
            }

            if (code is 0xF9 or 0xFA)
            {
                srcPos++;
                var mask = code == 0xF9 ? (byte)0x03 : (byte)0x05;
                WriteFgBg(dst, ref dstPos, rowDelta, mask, fgPel, 8, pixelSize, firstLine);
                continue;
            }

            if (code == 0xFD)
            {
                srcPos++;
                Write(dst, dstPos, pixelSize switch { 2 => 0xFFFFu, 3 => 0xFFFFFFu, _ => 0xFFFFFFFFu }, pixelSize);
                dstPos += pixelSize;
                continue;
            }

            if (code == 0xFE)
            {
                srcPos++;
                Write(dst, dstPos, 0, pixelSize);
                dstPos += pixelSize;
                continue;
            }

            stop = $"未知码 0x{code:X2}@pos{srcPos}";
            break;
        }

        return (dst, dstPos / pixelSize, stop);
    }

    private static int Code(byte header, Scheme scheme) => scheme switch
    {
        Scheme.Shift5 => (header & 0xF0) == 0xF0 ? header : (header & 0xC0) == 0xC0 ? header >> 4 : header >> 5,
        Scheme.Shift4 => header >> 4,
        _ => header & 0x0F,
    };

    private static int RunLength(int code, byte[] src, int pos, int end, bool bigEndian)
    {
        if (code >= 0xF0)
        {
            var lo = At(src, pos + 1, end);
            var hi = At(src, pos + 2, end);
            return bigEndian ? (hi << 8) | lo : lo | (hi << 8);
        }

        if (code is 0x2 or 0xD)
        {
            var r = At(src, pos, end) & (code == 0x2 ? 0x1F : 0x0F);
            return r == 0 ? At(src, pos + 1, end) + 1 : r * 8;
        }

        if (code is 0xC or 0xE)
        {
            var r = At(src, pos, end) & 0x0F;
            return r == 0 ? At(src, pos + 1, end) + 16 : r;
        }

        var reg = At(src, pos, end) & 0x1F;
        return reg == 0 ? At(src, pos + 1, end) + 32 : reg;
    }

    private static int Advance(int code, byte[] src, int pos, bool bigEndian)
    {
        if (code >= 0xF0)
            return pos + 3;

        var mask = code is 0xC or 0xD or 0xE ? 0x0F : 0x1F;
        return (src[pos] & mask) == 0 ? pos + 2 : pos + 1;
    }

    private static int At(byte[] src, int pos, int end) => pos >= 0 && pos < end ? src[pos] : 0;

    private static void WriteFgBg(byte[] dst, ref int dstPos, int rowDelta, byte mask, uint fgPel, int count, int pixelSize, bool firstLine)
    {
        for (var i = 0; i < count; i++)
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
