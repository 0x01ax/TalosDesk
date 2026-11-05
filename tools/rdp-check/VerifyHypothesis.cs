using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 验证假设:小贴片按「不剥头 + 0xF2 读到流尾」解,出来的是不是正确的画面。
///
/// 做法:拿抓包里的所有贴片都这么解,拼成整屏,看是不是清晰的桌面。
/// 如果是,这就是正确解法;如果还是花,说明还差别的什么。
/// </summary>
internal static class VerifyHypothesis
{
    public static int Run(string path, int width, int height, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var raw = File.ReadAllBytes(path);
        var screen = new byte[width * height * 4];
        var msgIndex = 0;
        var pos = 0;
        var full = 0;
        var partial = 0;
        var stops = new Dictionary<string, int>();

        while (pos + 4 <= raw.Length)
        {
            var len = raw[pos] | (raw[pos + 1] << 8) | (raw[pos + 2] << 16) | (raw[pos + 3] << 24);
            pos += 4;
            if (len <= 0 || pos + len > raw.Length)
                break;

            var msg = raw[pos..(pos + len)];
            pos += len;
            msgIndex++;

            if (msg.Length < 4)
                continue;

            var count = msg[2] | (msg[3] << 8);
            var mpos = 4;

            for (var i = 0; i < count; i++)
            {
                if (mpos + 18 > msg.Length)
                    break;

                var dl = msg[mpos] | (msg[mpos + 1] << 8);
                var dt = msg[mpos + 2] | (msg[mpos + 3] << 8);
                var w = msg[mpos + 8] | (msg[mpos + 9] << 8);
                var h = msg[mpos + 10] | (msg[mpos + 11] << 8);
                var bpp = msg[mpos + 12] | (msg[mpos + 13] << 8);
                var flags = msg[mpos + 14] | (msg[mpos + 15] << 8);
                var dlen = msg[mpos + 16] | (msg[mpos + 17] << 8);
                mpos += 18;

                if (mpos + dlen > msg.Length)
                    break;

                var payload = msg[mpos..(mpos + dlen)];
                mpos += dlen;

                // 假设:payload 整体就是码流(不剥 CD header)。
                var bytesPerPixel = bpp == 15 ? 2 : bpp / 8;
                var pixels = Decode(payload, bytesPerPixel, w, h);
                var written = RdpRleDecoder.LastPixelsWritten;

                stops.TryGetValue(RdpRleDecoder.LastStop, out var c);
                stops[RdpRleDecoder.LastStop] = c + 1;

                if (written == w * h)
                    full++;
                else
                    partial++;

                Blit(screen, width, height, dl, dt, w, h, pixels, written);
            }
        }

        Console.WriteLine($"贴片: 解满 {full} 块,未解满 {partial} 块");
        Console.WriteLine("停止原因分布:");
        foreach (var kv in stops.OrderByDescending(k => k.Value).Take(8))
            Console.WriteLine($"  {kv.Key,-24} x{kv.Value}");

        var png = Path.Combine(outDir, $"verify-{width}x{height}.png");
        RdpProbe.PngWriter.SaveBgra(png, width, height, screen);
        Console.WriteLine($"→ {png}");

        return 0;
    }

    /// <summary>假设版解码器:0xF2 按「读到流尾的 FGBG IMAGE」处理,其它 order 照常。</summary>
    private static byte[] Decode(byte[] src, int pixelSize, int width, int height)
    {
        var rowDelta = width * pixelSize;
        var dst = new byte[rowDelta * height];
        var srcPos = 0;
        var dstPos = 0;
        var end = src.Length;
        var fgPel = pixelSize switch { 2 => 0xFFFFu, 3 => 0xFFFFFFu, _ => 0xFFFFFFFFu };
        var firstLine = true;
        var insertFgPel = false;
        RdpRleDecoder.LastStop = "end";

        while (srcPos < end && dstPos < dst.Length)
        {
            if (firstLine && dstPos >= rowDelta)
            {
                firstLine = false;
                insertFgPel = false;
            }

            var header = src[srcPos];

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

            if (code == 0x0 || code == 0xF0)
            {
                var run = RunLen(code, src, srcPos, end);
                srcPos = Advance(code, src, srcPos);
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

            if (code == 0x1 || code == 0xF1 || code == 0xC || code == 0xF5)
            {
                var run = RunLen(code, src, srcPos, end);
                srcPos = Advance(code, src, srcPos);
                if (code is 0xC or 0xF5)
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

            if (code == 0x2 || code == 0xF2 || code == 0xD || code == 0xF6)
            {
                var run = RunLen(code, src, srcPos, end);
                srcPos = Advance(code, src, srcPos);
                if (code is 0xD or 0xF6)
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

            if (code == 0x3 || code == 0xF3)
            {
                var run = RunLen(code, src, srcPos, end);
                srcPos = Advance(code, src, srcPos);
                var px = Read(src, srcPos, pixelSize);
                srcPos += pixelSize;
                while (run-- > 0 && dstPos + pixelSize <= dst.Length)
                {
                    Write(dst, dstPos, px, pixelSize);
                    dstPos += pixelSize;
                }

                continue;
            }

            if (code == 0x4 || code == 0xF4)
            {
                var run = RunLen(code, src, srcPos, end);
                srcPos = Advance(code, src, srcPos);
                var bytes = run * pixelSize;
                while (bytes-- > 0 && srcPos < end && dstPos < dst.Length)
                    dst[dstPos++] = src[srcPos++];
                continue;
            }

            if (code is 0xE or 0xF7)
            {
                var run = RunLen(code, src, srcPos, end);
                srcPos = Advance(code, src, srcPos);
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
                Write(dst, dstPos, fgPel, pixelSize);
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

            RdpRleDecoder.LastStop = $"未知码 0x{code:X2}@pos{srcPos}";
            break;
        }

        RdpRleDecoder.LastPixelsWritten = dstPos / pixelSize;
        RdpRleDecoder.LastBytesConsumed = srcPos;
        return dst;
    }

    private static int RunLen(int code, byte[] src, int pos, int end)
    {
        if (code >= 0xF0)
            return At(src, pos + 1, end) | (At(src, pos + 2, end) << 8);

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

    private static int Advance(int code, byte[] src, int pos)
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

    private static void Blit(byte[] screen, int sw, int sh, int x, int y, int w, int h, byte[] pixels, int written)
    {
        if (x + w > sw || written <= 0)
            return;

        var rows = Math.Min(h, written / w);
        var stride = w * 4;
        for (var row = 0; row < rows; row++)
        {
            var dstY = y + row;
            if (dstY < 0 || dstY >= sh)
                continue;

            var srcRow = (h - 1 - row) * stride;
            if (srcRow + stride > pixels.Length)
                continue;

            Buffer.BlockCopy(pixels, srcRow, screen, dstY * sw * 4 + x * 4, stride);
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
