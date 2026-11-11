using TalosDesk.Remote;

namespace TalosDesk.Rdp;

/// <summary>
/// FastPath 指针更新(0x5~0xC)的载荷解码。
///
/// 对照 MS-RDPBCGR 2.2.9.1.2.1.7/8/11(实测服务端三种都发):
///   0x5 Hidden / 0x6 Default : 0 字节;
///   0x8 Position             : x(2) y(2);
///   0xA Cached               : cacheIndex(2);
///   0x9 Color: cache(2) hotX(2) hotY(2) w(2) h(2) andLen(2) xorLen(2)
///              + XOR(xorLen) + AND(andLen),XOR 固定 24bpp;
///   0xB New  : xorBpp(2) + 上面 14 字节 + XOR + AND,XOR 位深由 xorBpp 定(1/8/16/24/32);
///   0xC Large: xorBpp(2) cache(2) hotX(2) hotY(2) w(2) h(2)
///              andLen(4) xorLen(4) + XOR + AND,最大 384×384。
/// 掩码顺序都是 **XOR 在前、AND 在后**(和慢路径 TS_COLORPOINTERATTRIBUTE 一致),
/// 行序自下而上,两种掩码每行都 padded 到 2 字节边界(不是 4 字节)。
/// 之前解码器把 AND/XOR 顺序弄反、AND 按 4 字节对齐、三种类型共用 16 字节头,
/// 透明背景被画成不透明黑色 —— Excel 表格里的细光标(窄宽/单色)直接变黑块。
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
        for (var y = 0; y < height; y++)
        {
            // 行序自下而上:目的行 y 取源行 (height-1-y)。
            var srcY = height - 1 - y;
            var srcXorRow = srcY * (int)xorRowBytes;
            var srcAndRow = srcY * (int)andRowBytes;
            var dstRow = y * width * 4;

            for (var x = 0; x < width; x++)
            {
                var andBit = (and[srcAndRow + (x >> 3)] & (0x80 >> (x & 7))) != 0;

                int b, g, r;
                byte a;
                switch (bpp)
                {
                    case 32:
                    {
                        var p = srcXorRow + x * 4;
                        b = xor[p]; g = xor[p + 1]; r = xor[p + 2]; a = xor[p + 3];
                        // 有些服务端发的是 XRGB(alpha 恒 0):不透明点不能变全透明,
                        // 否则光标直接隐身。这里只在 AND 说不透明时把 0 抬成 255。
                        if (a == 0 && !andBit)
                            a = 255;
                        break;
                    }
                    case 24:
                    {
                        var p = srcXorRow + x * 3;
                        b = xor[p]; g = xor[p + 1]; r = xor[p + 2]; a = 255;
                        break;
                    }
                    case 16:
                    {
                        // R5G6B5。
                        var v = (ushort)(xor[srcXorRow + x * 2] | (xor[srcXorRow + x * 2 + 1] << 8));
                        b = (v & 0x1F) << 3;
                        g = ((v >> 5) & 0x3F) << 2;
                        r = ((v >> 11) & 0x1F) << 3;
                        a = 255;
                        break;
                    }
                    case 8:
                    {
                        // 8bpp 是调色板索引,本端没调色板,按灰度兜底,总比黑块强。
                        var v = xor[srcXorRow + x];
                        b = g = r = v;
                        a = 255;
                        break;
                    }
                    default:
                    {
                        // 单色:XOR 位 1 = 白,0 = 黑;透明完全交给 AND。
                        var bit = (xor[srcXorRow + (x >> 3)] & (0x80 >> (x & 7))) != 0;
                        b = g = r = bit ? (byte)255 : (byte)0;
                        a = 255;
                        break;
                    }
                }

                // AND 位 1 = 该点透明(经典 Win32 光标规则),盖过 alpha。
                if (andBit)
                    a = 0;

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

    private static ushort ReadU16(byte[] data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadU32(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
}
