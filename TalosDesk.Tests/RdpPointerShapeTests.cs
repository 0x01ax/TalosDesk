using System;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// FastPath 指针形状解码。
///
/// 【为什么单独钉】远端光标形状一直不对,根因是解码器只认 4/2/1 字节每像素,
/// 漏了 24bpp(BGR)。实测服务端发的就是 24bpp:
///   32×32 光标 → 16 字节头 + AND 128 字节 + XOR 3072 字节 = 3216 字节。
/// 解不开就直接丢弃,于是远端光标形状永远拿不到,只能退回本端箭头镜像。
///
/// 这些用例的载荷是按真机字节构造的(头字段与 3216/4240 两种长度都对得上)。
/// </summary>
public class RdpPointerShapeTests
{
    /// <summary>
    /// 造一条 NewPointer(ColorPointer) 形状载荷。
    ///
    /// 头部 16 字节:
    ///   width(2) cacheIndex(2) hotspotX(2) hotspotY(2) xorW(2) xorH(2) andLen(2) xorLen(2)
    /// 之后 AND 掩码(每行 4 字节对齐,末行不用补满 —— 规范里掩码按整幅宽铺),
    /// 再之后 XOR 位图(行序自下而上)。
    /// </summary>
    private static byte[] BuildShape(
        int width, int height, int cacheIndex, int hotspotX, int hotspotY,
        int bytesPerPixel, bool transparentTopRow = false)
    {
        var xorW = width;
        var xorH = height;
        var andRowBytes = ((xorW + 7) / 8 + 3) & ~3;
        var andLen = andRowBytes * xorH;
        var xorLen = xorW * xorH * bytesPerPixel;

        var data = new byte[16 + andLen + xorLen];
        var p = 0;
        void Put16(int value)
        {
            data[p++] = (byte)(value & 0xFF);
            data[p++] = (byte)((value >> 8) & 0xFF);
        }

        Put16(width);
        Put16(cacheIndex);
        Put16(hotspotX);
        Put16(hotspotY);
        Put16(xorW);
        Put16(xorH);
        Put16(andLen);
        Put16(xorLen);

        // AND 掩码全 0 = 没有透明点。
        // XOR 位图:填一个可辨认的渐变,方便断言像素读回来对不对。
        for (var row = 0; row < xorH; row++)
        {
            for (var x = 0; x < xorW; x++)
            {
                var o = 16 + andLen + (row * xorW + x) * bytesPerPixel;
                var b = (byte)(x * 8);
                var g = (byte)(row * 8);
                var r = (byte)(x + row);
                switch (bytesPerPixel)
                {
                    case 4:
                        data[o] = b; data[o + 1] = g; data[o + 2] = r; data[o + 3] = 255;
                        break;
                    case 3:
                        data[o] = b; data[o + 1] = g; data[o + 2] = r;
                        break;
                    case 2:
                        var v = (ushort)(((r >> 3) & 0x1F) << 10 | ((g >> 3) & 0x1F) << 5 | ((b >> 3) & 0x1F));
                        data[o] = (byte)(v & 0xFF);
                        data[o + 1] = (byte)((v >> 8) & 0xFF);
                        break;
                }
            }
        }

        // 服务端抓光标的 bug:顶行是整行彩色垃圾,客户端要丢掉(见 RdpPointerCodec 注释)。
        // 这里让 AND 掩码的顶行全 1(全透明),验证解码后顶行确实被清掉。
        if (transparentTopRow)
        {
            for (var x = 0; x < xorW; x++)
                data[16 + (xorH - 1) * andRowBytes + (x >> 3)] |= (byte)(0x80 >> (x & 7));
        }

        return data;
    }

    /// <summary>
    /// 24bpp(BGR)光标必须能解开 —— 这是本次修复的正题。
    /// 载荷长度 3216,与真机日志里那句「指针形状载荷对不上(3216 字节)」对得上。
    /// </summary>
    [Fact]
    public void Bgr24PointerShapeIsParsed()
    {
        var data = BuildShape(32, 32, cacheIndex: 3, hotspotX: 16, hotspotY: 16, bytesPerPixel: 3);

        Assert.Equal(3216, data.Length);
        Assert.True(RdpPointerCodec.TryParseShape(data, out var shape, out var cacheIndex),
            "24bpp 光标应该能解开");
        Assert.Equal(3, cacheIndex);
        Assert.Equal(32, shape.Width);
        Assert.Equal(32, shape.Height);
        Assert.Equal(16, shape.HotspotX);
        Assert.Equal(16, shape.HotspotY);
    }

    /// <summary>32bpp(BGRA)是常见路径,不能被这次改动弄坏。</summary>
    [Fact]
    public void Bgra32PointerShapeIsParsed()
    {
        var data = BuildShape(32, 32, cacheIndex: 1, hotspotX: 2, hotspotY: 3, bytesPerPixel: 4);

        Assert.Equal(16 + 128 + 4096, data.Length);
        Assert.True(RdpPointerCodec.TryParseShape(data, out var shape, out var cacheIndex));
        Assert.Equal(1, cacheIndex);
        Assert.Equal(32, shape.Width);
    }

    /// <summary>16bpp(15bpp 真彩)是降级路径,也要认。</summary>
    [Fact]
    public void Bgr16PointerShapeIsParsed()
    {
        var data = BuildShape(32, 32, cacheIndex: 7, hotspotX: 0, hotspotY: 0, bytesPerPixel: 2);

        Assert.True(RdpPointerCodec.TryParseShape(data, out var shape, out var cacheIndex));
        Assert.Equal(7, cacheIndex);
        Assert.Equal(32, shape.Width);
    }

    /// <summary>
    /// AND 位为 1 的点必须透明 —— 这是 Win32 光标掩码规则,
    /// 也是「光标边缘锯齿/黑边」的来源,反了就会看到一圈脏边。
    /// </summary>
    [Fact]
    public void AndMaskBitMakesPixelTransparent()
    {
        var data = BuildShape(8, 8, cacheIndex: 0, hotspotX: 0, hotspotY: 0, bytesPerPixel: 4);

        // AND 掩码第 0 行第 0 个点置 1 → 该点透明。
        data[16] |= 0x80;

        Assert.True(RdpPointerCodec.TryParseShape(data, out var shape, out _));

        // 行序自下而上:源第 0 行落在目的的最后一行。
        var lastRow = (8 - 1) * 8;
        Assert.Equal(0, shape.Bgra[(lastRow + 0) * 4 + 3]);
        // 同一个源行的第二个点没被置位 → 不透明。
        Assert.Equal(255, shape.Bgra[(lastRow + 1) * 4 + 3]);
    }

    /// <summary>
    /// 顶行(源数据的最后一行)是服务端的垃圾行,解码后必须整行透明。
    /// 不清掉的话,光标旁边会多一条彩色小条。
    /// </summary>
    [Fact]
    public void TopRowGarbageIsCleared()
    {
        var data = BuildShape(16, 16, cacheIndex: 0, hotspotX: 0, hotspotY: 0, bytesPerPixel: 4);

        Assert.True(RdpPointerCodec.TryParseShape(data, out var shape, out _));

        for (var x = 0; x < 16; x++)
            Assert.Equal(0, shape.Bgra[x * 4 + 3]);
    }

    /// <summary>
    /// 头部与总长不自洽时必须解不开 —— 宁可丢掉,也不能按错位的布局画出垃圾。
    /// </summary>
    [Fact]
    public void InconsistentPayloadIsRejected()
    {
        var data = BuildShape(32, 32, cacheIndex: 0, hotspotX: 0, hotspotY: 0, bytesPerPixel: 4);

        // 把 xorLen 改大 1 字节 → 长度对不上。
        data[14]++;
        Assert.False(RdpPointerCodec.TryParseShape(data, out _, out _));
    }

    /// <summary>载荷太短(连 16 字节头都不够)时解不开。</summary>
    [Fact]
    public void TooShortPayloadIsRejected()
    {
        Assert.False(RdpPointerCodec.TryParseShape(new byte[8], out _, out _));
    }

    /// <summary>
    /// 不认识的位深(比如 5 字节每像素)必须解不开,而不是猜着画。
    /// </summary>
    [Fact]
    public void UnknownBitDepthIsRejected()
    {
        var data = BuildShape(32, 32, cacheIndex: 0, hotspotX: 0, hotspotY: 0, bytesPerPixel: 4);

        // 把 xorLen 改成 5 字节每像素的大小,长度同时补齐 —— 头部自洽但位深不认识。
        var xorLen = 32 * 32 * 5;
        var extra = xorLen - 32 * 32 * 4;
        var bigger = new byte[data.Length + extra];
        data.CopyTo(bigger, 0);
        bigger[14] = (byte)(xorLen & 0xFF);
        bigger[15] = (byte)(xorLen >> 8);

        Assert.False(RdpPointerCodec.TryParseShape(bigger, out _, out _));
    }
}
