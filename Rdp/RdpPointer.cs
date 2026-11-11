using TalosDesk.Remote;

namespace TalosDesk.Rdp;

/// <summary>
/// FastPath 指针更新(0x5~0xC)的载荷解码。
///
/// 格式不是照抄慢路径 TS_POINTER_* —— 用 --ptrdump 在 192.0.2.10 和
/// 198.51.100.59 实连抓过字节钉死:
///   0x5 Hidden / 0x6 Default : 0 字节;
///   0x8 Position             : x(2) y(2) —— 这两台服务端从不发,光标位置
///                              跟着本端鼠标走(mstsc 同逻辑),但照单支持;
///   0xA Cached               : cacheIndex(2);
///   0xB New / 0x9 Color / 0xC Large:
///        width(2) cacheIndex(2) hotspotX(2) hotspotY(2)
///        xorWidth(2) xorHeight(2) andLength(2) xorLength(2)
///        + AND(1bpp,行长 4 字节对齐) + XOR(xorLength 字节)
///      实测 32×32 彩色:16 + 128 + 4096 = 4240 字节,AND 全 0、透明靠
///      XOR 自带的 alpha 通道。XOR 位图行序自下而上(实测箭头朝下,翻过来才对)。
/// </summary>
public static class RdpPointerCodec
{
    /// <summary>解一条 New/Color/Large 形状。返回 false = 载荷对不上,调用方丢弃并记日志。</summary>
    public static bool TryParseShape(byte[] data, out RemotePointerShape shape, out ushort cacheIndex)
    {
        shape = null!;
        cacheIndex = 0;

        if (data.Length < 16)
            return false;

        var width = ReadU16(data, 0);
        cacheIndex = ReadU16(data, 2);
        var hotspotX = ReadU16(data, 4);
        var hotspotY = ReadU16(data, 6);
        var xorW = ReadU16(data, 8);
        var xorH = ReadU16(data, 10);
        var andLen = ReadU16(data, 12);
        var xorLen = ReadU16(data, 14);

        // 头部字段和总长必须自洽,否则后面全按错位解,宁可丢。
        if (xorW == 0 || xorH == 0 || width == 0 ||
            16 + (long)andLen + xorLen != data.Length)
            return false;

        var and = data.AsSpan(16, andLen);
        var xor = data.AsSpan(16 + andLen, xorLen);

        // 32bpp BGRA 最常见;16bpp 和单色是降级路,按 xorLen 反推是哪一种。
        //
        // 【24bpp 也要认】实测这台服务端在某些会话里发的是 24bpp(BGR,无 alpha):
        //   32×32 光标 → AND 128 字节 + XOR 3072 字节 + 16 字节头 = 3216 字节。
        // 之前只认 4/2/1 字节每像素,24bpp 一律落到「解不开,丢弃」,
        // 于是远端光标形状永远拿不到,只能退回本端箭头镜像 —— 表现就是
        // 「远端的光标形状不对,而且不跟手」。
        var bytesPerPixel = xorLen switch
        {
            var n when n == xorW * xorH * 4 => 4,
            var n when n == xorW * xorH * 3 => 3,
            var n when n == xorW * xorH * 2 => 2,
            var n when n == XorRowBytes1bpp(xorW) * xorH => 1,
            _ => 0,
        };
        if (bytesPerPixel == 0)
            return false;

        // AND 掩码的行宽按 **xorWidth** 算(规范:TS_COLORATTRIBUTE 的 andMask
        // 每行 ceil(xorWidth/8) 字节,再对齐到 4 字节)。不是 width ——
        // width 是光标的逻辑宽度,掩码是按位图的 xorWidth 逐行铺的。
        var andRowBytes = ((xorW + 7) / 8 + 3) & ~3;

        var bgra = new byte[xorW * xorH * 4];
        for (var y = 0; y < xorH; y++)
        {
            // 行序自下而上:目的行 y 取源行 (xorH-1-y),AND 和 XOR 同一方向。
            var srcY = xorH - 1 - y;
            var srcRow = srcY * (bytesPerPixel == 1 ? XorRowBytes1bpp(xorW) : xorW * bytesPerPixel);
            var dstRow = y * xorW * 4;

            for (var x = 0; x < xorW; x++)
            {
                var andBit = (and[srcY * andRowBytes + (x >> 3)] & (0x80 >> (x & 7))) != 0;

                int b, g, r;
                byte a;
                if (bytesPerPixel == 4)
                {
                    var p = srcRow + x * 4;
                    b = xor[p]; g = xor[p + 1]; r = xor[p + 2]; a = xor[p + 3];
                }
                else if (bytesPerPixel == 3)
                {
                    // 24bpp BGR,没有 alpha 通道 —— 透明度完全交给 AND 位。
                    var p = srcRow + x * 3;
                    b = xor[p]; g = xor[p + 1]; r = xor[p + 2]; a = 255;
                }
                else if (bytesPerPixel == 2)
                {
                    // 15bpp 高位入(R5G5B5)。
                    var v = (ushort)(xor[srcRow + x * 2] | (xor[srcRow + x * 2 + 1] << 8));
                    b = (v & 0x1F) << 3;
                    g = ((v >> 5) & 0x1F) << 3;
                    r = ((v >> 10) & 0x1F) << 3;
                    a = 255;
                }
                else
                {
                    // 单色:XOR 位 1 = 白,0 = 黑;透明完全交给 AND。
                    var bit = (xor[srcRow + (x >> 3)] & (0x80 >> (x & 7))) != 0;
                    b = g = r = bit ? (byte)255 : (byte)0;
                    a = 255;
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

        // 服务端抓光标的 bug:两台的每一帧形状里,wire 最后一行(翻转后是
        // 顶行)都是整行不透明的彩色渐变垃圾,画出来就是箭头旁边那条"小彩条"
        // (--ptrdump 实连抓包 + analyze_ptr.ps1 逐行统计钉死:8.10 的箭头、
        // 59 的忙碌圈 6 帧全中)。mstsc 不画它,客户端侧直接丢掉顶行。
        for (var x = 0; x < xorW; x++)
            bgra[x * 4 + 3] = 0;

        shape = new RemotePointerShape(bgra, xorW, xorH, hotspotX, hotspotY);
        return true;
    }

    private static int XorRowBytes1bpp(int width) => (width + 7) / 8;

    private static ushort ReadU16(byte[] data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));
}
