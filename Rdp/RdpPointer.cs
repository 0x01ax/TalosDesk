using TalosDesk.Remote;

namespace TalosDesk.Rdp;

/// <summary>
/// FastPath 指针更新(0x5~0xC)的载荷解码。
///
/// 对照 MS-RDPBCGR 2.2.9.1.2.1.7/8/11 + FreeRDP freerdp_image_copy_from_pointer_data:
///   0x5 Hidden / 0x6 Default : 0 字节;
///   0x8 Position             : x(2) y(2);
///   0xA Cached               : cacheIndex(2);
///   0x9 Color: cache(2) hotX(2) hotY(2) w(2) h(2) andLen(2) xorLen(2)
///              + XOR(xorLen) + AND(andLen),XOR 固定 24bpp;
///   0xB New  : xorBpp(2) + 上面 14 字节 + XOR + AND,XOR 位深由 xorBpp 定(1/8/16/24/32);
///   0xC Large: xorBpp(2) cache(2) hotX(2) hotY(2) w(2) h(2)
///              andLen(4) xorLen(4) + XOR + AND,最大 384×384。
/// 掩码顺序都是 **XOR 在前、AND 在后**(FreeRDP update.c 先读 xor 再读 and),
/// 两种掩码每行都 padded 到 2 字节边界。
/// 合成规则(不是 AND=1 就全透明):
///   单色: 00=黑 10=白 01=透明 11=反色(棋盘黑白,Excel 文本光标就靠它);
///   24bpp: AND=0 不透明;AND=1 时 XOR 白=反色,其余=透明;
///   32/16bpp: AND=0 不透明;AND=1 时黑=透明、白=反色、彩色保留原色。
/// 之前 AND=1 一律透明 —— 白色反色光标在白底 Excel 上直接隐身。
/// 行翻转只对多色生效(xorBpp!=1 才 bottom-up),单色不翻(FreeRDP vFlip 规则)。
/// </summary>
public static class RdpPointerCodec
{
    /// <summary>解一条 Color/New/Large 形状。返回 false = 载荷对不上,调用方丢弃并记日志。</summary>
    public static bool TryParseShape(byte[] data, int updateCode, out RemotePointerShape shape, out ushort cacheIndex)
    {
        shape = null!;
        cacheIndex = 0;

        var headerLen = updateCode switch
        {
            RdpFastPath.UpdateTypeColorPointer => 14,
            RdpFastPath.UpdateTypeNewPointer => 16,
            RdpFastPath.UpdateTypeLargePointer => 20,
            _ => 0,
        };
        if (headerLen == 0 || data.Length < headerLen)
            return false;

        int bpp;
        int pos;
        if (updateCode == RdpFastPath.UpdateTypeColorPointer)
        {
            bpp = 24;
            pos = 0;
        }
        else
        {
            bpp = ReadU16(data, 0);
            if (bpp is not (1 or 8 or 16 or 24 or 32))
                return false;
            pos = 2;
        }

        cacheIndex = ReadU16(data, pos);
        var hotspotX = ReadU16(data, pos + 2);
        var hotspotY = ReadU16(data, pos + 4);
        var width = ReadU16(data, pos + 6);
        var height = ReadU16(data, pos + 8);
        long andLen, xorLen;
        if (updateCode == RdpFastPath.UpdateTypeLargePointer)
        {
            andLen = ReadU32(data, pos + 10);
            xorLen = ReadU32(data, pos + 14);
        }
        else
        {
            andLen = ReadU16(data, pos + 10);
            xorLen = ReadU16(data, pos + 12);
        }

        if (width == 0 || height == 0 || width > 384 || height > 384)
            return false;

        // 尾部允许多 1 字节 pad(规范明确说要忽略)。
        var bodyLen = (long)data.Length - headerLen;
        if (bodyLen != andLen + xorLen && bodyLen != andLen + xorLen + 1)
            return false;
        if (headerLen + xorLen > data.Length)
            return false;

        // 掩码顺序:XOR 在前,AND 在后。
        var xor = data.AsSpan(headerLen, (int)xorLen);
        var and = data.AsSpan(headerLen + (int)xorLen, (int)Math.Min(andLen, bodyLen - xorLen));

        // 每行 2 字节对齐(规范原话,3×3@24bpp 每行 10 字节就是这么来的)。
        var xorRowBytes = (((long)width * bpp + 7) / 8 + 1) & ~1L;
        var andRowBytes = (((long)width + 7) / 8 + 1) & ~1L;
        if (xorLen != xorRowBytes * height || andLen != andRowBytes * height)
            return false;

        var bgra = new byte[width * height * 4];
        // 单色不翻转,多色 bottom-up 翻转(FreeRDP vFlip = xorBpp != 1)。
        var flip = bpp != 1;
        for (var y = 0; y < height; y++)
        {
            // 行序:多色自下而上,单色自上而下。
            var srcY = flip ? height - 1 - y : y;
            var srcXorRow = srcY * (int)xorRowBytes;
            var srcAndRow = srcY * (int)andRowBytes;
            var dstRow = y * width * 4;

            for (var x = 0; x < width; x++)
            {
                var andBit = (and[srcAndRow + (x >> 3)] & (0x80 >> (x & 7))) != 0;

                int b, g, r;
                byte a;
                var isWhite = false;
                var isBlack = false;
                switch (bpp)
                {
                    case 32:
                    {
                        var p = srcXorRow + x * 4;
                        b = xor[p]; g = xor[p + 1]; r = xor[p + 2]; a = xor[p + 3];
                        isBlack = b == 0 && g == 0 && r == 0;
                        isWhite = b == 255 && g == 255 && r == 255;
                        if (!andBit && a == 0)
                        {
                            // XRGB(alpha 恒 0):不透明点不能变全透明,否则光标隐身。
                            a = 255;
                        }
                        else if (andBit)
                        {
                            if (isBlack)
                                a = 0;
                            else if (isWhite)
                                (b, g, r, a) = Inverted(x, y);
                            else if (a == 0)
                                a = 255;
                        }
                        break;
                    }
                    case 24:
                    {
                        var p = srcXorRow + x * 3;
                        b = xor[p]; g = xor[p + 1]; r = xor[p + 2];
                        isBlack = b == 0 && g == 0 && r == 0;
                        isWhite = b == 255 && g == 255 && r == 255;
                        if (!andBit)
                        {
                            a = 255;
                        }
                        else if (isWhite)
                        {
                            (b, g, r, a) = Inverted(x, y);
                        }
                        else
                        {
                            // AND=1 且非白:XOR 黑一律透明,彩色也透明(Excel 白底细光标就长这样)。
                            a = 0;
                        }
                        break;
                    }
                    case 16:
                    {
                        // RGB555(FreeRDP PIXEL_FORMAT_RGB15),不是 R5G6B5。
                        var v = (ushort)(xor[srcXorRow + x * 2] | (xor[srcXorRow + x * 2 + 1] << 8));
                        var raw = v & 0x7FFF;
                        isBlack = raw == 0;
                        isWhite = raw == 0x7FFF;
                        b = (v & 0x1F) << 3;
                        g = ((v >> 5) & 0x1F) << 3;
                        r = ((v >> 10) & 0x1F) << 3;
                        if (!andBit)
                        {
                            a = 255;
                        }
                        else if (isBlack)
                        {
                            a = 0;
                        }
                        else if (isWhite)
                        {
                            (b, g, r, a) = Inverted(x, y);
                        }
                        else
                        {
                            a = 255;
                        }
                        break;
                    }
                    case 8:
                    {
                        // 8bpp 是调色板索引,本端没调色板,按灰度兜底,总比黑块强。
                        var v = xor[srcXorRow + x];
                        b = g = r = v;
                        isBlack = v == 0;
                        isWhite = v == 255;
                        if (!andBit)
                        {
                            a = 255;
                        }
                        else if (isBlack)
                        {
                            a = 0;
                        }
                        else if (isWhite)
                        {
                            (b, g, r, a) = Inverted(x, y);
                        }
                        else
                        {
                            a = 255;
                        }
                        break;
                    }
                    default:
                    {
                        // 单色四态:00黑 10白 01透明 11反色(棋盘)。
                        var bit = (xor[srcXorRow + (x >> 3)] & (0x80 >> (x & 7))) != 0;
                        if (!andBit)
                        {
                            b = g = r = bit ? (byte)255 : (byte)0;
                            a = 255;
                        }
                        else if (!bit)
                        {
                            b = g = r = 0;
                            a = 0;
                        }
                        else
                        {
                            (b, g, r, a) = Inverted(x, y);
                        }
                        break;
                    }
                }

                var o = dstRow + x * 4;
                bgra[o] = (byte)b;
                bgra[o + 1] = (byte)g;
                bgra[o + 2] = (byte)r;
                bgra[o + 3] = a;
            }
        }

        shape = new RemotePointerShape(bgra, width, height, hotspotX, hotspotY);
        return true;
    }

    /// <summary>兼容旧调用(测试/工具):默认按 New(0xB)解。</summary>
    public static bool TryParseShape(byte[] data, out RemotePointerShape shape, out ushort cacheIndex) =>
        TryParseShape(data, RdpFastPath.UpdateTypeNewPointer, out shape, out cacheIndex);

    /// <summary>反色像素:FreeRDP 棋盘黑白,白底黑字都看得见。</summary>
    private static (int B, int G, int R, byte A) Inverted(int x, int y)
    {
        var v = ((x + y) & 1) == 0 ? 255 : 0;
        return (v, v, v, 255);
    }

    private static ushort ReadU16(byte[] data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadU32(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
}
