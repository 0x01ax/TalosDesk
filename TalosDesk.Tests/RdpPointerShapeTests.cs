using System;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// FastPath 指针形状解码(MS-RDPBCGR 2.2.9.1.2.1.7/8/11)。
/// 掩码顺序 XOR 在前、AND 在后,每行 2 字节对齐,和之前写反的版本做对照。
/// </summary>
public class RdpPointerShapeTests
{
    private static byte[] BuildShape(
        int updateCode, int bpp, int width, int height,
        int cacheIndex, int hotspotX, int hotspotY, bool andFirstPixel = false)
    {
        var xorRowBytes = (int)((((long)width * bpp + 7) / 8 + 1) & ~1L);
        var andRowBytes = (int)((((long)width + 7) / 8 + 1) & ~1L);
        var xorLen = xorRowBytes * height;
        var andLen = andRowBytes * height;

        int headerLen = updateCode switch
        {
            RdpFastPath.UpdateTypeColorPointer => 14,
            RdpFastPath.UpdateTypeNewPointer => 16,
            RdpFastPath.UpdateTypeLargePointer => 20,
            _ => throw new ArgumentOutOfRangeException(nameof(updateCode)),
        };
        var data = new byte[headerLen + xorLen + andLen];
        var p = 0;
        void Put16(int value)
        {
            data[p++] = (byte)(value & 0xFF);
            data[p++] = (byte)((value >> 8) & 0xFF);
        }
        void Put32(long value)
        {
            data[p++] = (byte)(value & 0xFF);
            data[p++] = (byte)((value >> 8) & 0xFF);
            data[p++] = (byte)((value >> 16) & 0xFF);
            data[p++] = (byte)((value >> 24) & 0xFF);
        }

        if (updateCode != RdpFastPath.UpdateTypeColorPointer)
            Put16(bpp);
        Put16(cacheIndex);
        Put16(hotspotX);
        Put16(hotspotY);
        Put16(width);
        Put16(height);
        if (updateCode == RdpFastPath.UpdateTypeLargePointer)
        {
            Put32(andLen);
            Put32(xorLen);
        }
        else
        {
            Put16(andLen);
            Put16(xorLen);
        }

        // XOR 在前:填渐变;AND 在后:默认全 0(不透明)。
        var xorOff = headerLen;
        var andOff = headerLen + xorLen;
        for (var row = 0; row < height; row++)
        {
            for (var x = 0; x < width; x++)
            {
                var b = (byte)(x * 8);
                var g = (byte)(row * 8);
                var r = (byte)(x + row);
                var o = xorOff + row * xorRowBytes;
                switch (bpp)
                {
                    case 32:
                        o += x * 4;
                        data[o] = b; data[o + 1] = g; data[o + 2] = r; data[o + 3] = 255;
                        break;
                    case 24:
                        o += x * 3;
                        data[o] = b; data[o + 1] = g; data[o + 2] = r;
                        break;
                    case 16:
                        o += x * 2;
                        // RGB555(FreeRDP PIXEL_FORMAT_RGB15)。
                        var v = (ushort)((((r >> 3) & 0x1F) << 10) | (((g >> 3) & 0x1F) << 5) | ((b >> 3) & 0x1F));
                        data[o] = (byte)(v & 0xFF);
                        data[o + 1] = (byte)(v >> 8);
                        break;
                    case 1:
                        if (((x + row) & 1) == 0)
                            data[o + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                        break;
                }
            }
        }

        if (andFirstPixel)
            data[andOff] |= 0x80;

        return data;
    }

    [Fact]
    public void NewPointer24IsParsed_XorFirst()
    {
        var data = BuildShape(RdpFastPath.UpdateTypeNewPointer, 24, 32, 32, cacheIndex: 3, hotspotX: 16, hotspotY: 16);
        Assert.Equal(16 + 3072 + 128, data.Length);
        Assert.True(RdpPointerCodec.TryParseShape(data, RdpFastPath.UpdateTypeNewPointer, out var shape, out var cacheIndex));
        Assert.Equal(3, cacheIndex);
        Assert.Equal(32, shape.Width);
        Assert.Equal(32, shape.Height);
        Assert.Equal(16, shape.HotspotX);
        Assert.Equal(16, shape.HotspotY);
        // 不透明点 alpha 必须 255(之前 AND/XOR 弄反会全黑)。
        Assert.Equal(255, shape.Bgra[3]);
    }

    [Fact]
    public void ColorPointer24IsParsed()
    {
        var data = BuildShape(RdpFastPath.UpdateTypeColorPointer, 24, 32, 32, cacheIndex: 1, hotspotX: 2, hotspotY: 3);
        Assert.Equal(14 + 3072 + 128, data.Length);
        Assert.True(RdpPointerCodec.TryParseShape(data, RdpFastPath.UpdateTypeColorPointer, out var shape, out var cacheIndex));
        Assert.Equal(1, cacheIndex);
        Assert.Equal(32, shape.Width);
    }

    [Fact]
    public void LargePointer32IsParsed()
    {
        var data = BuildShape(RdpFastPath.UpdateTypeLargePointer, 32, 64, 64, cacheIndex: 5, hotspotX: 0, hotspotY: 0);
        Assert.Equal(20 + 64 * 64 * 4 + 8 * 64, data.Length);
        Assert.True(RdpPointerCodec.TryParseShape(data, RdpFastPath.UpdateTypeLargePointer, out var shape, out _));
        Assert.Equal(64, shape.Width);
        Assert.Equal(64, shape.Height);
    }

    [Fact]
    public void NewPointer32XrgbAlphaZeroIsOpaque()
    {
        var data = BuildShape(RdpFastPath.UpdateTypeNewPointer, 32, 8, 8, 0, 0, 0);
        // XRGB:alpha 全 0,但 AND 全 0(不透明) → 必须抬成 255,否则光标隐身。
        var xorRowBytes = 8 * 4;
        for (var row = 0; row < 8; row++)
            for (var x = 0; x < 8; x++)
                data[16 + row * xorRowBytes + x * 4 + 3] = 0;
        Assert.True(RdpPointerCodec.TryParseShape(data, RdpFastPath.UpdateTypeNewPointer, out var shape, out _));
        Assert.Equal(255, shape.Bgra[3]);
    }

    [Fact]
    public void AndMaskBitMakesPixelTransparent()
    {
        var data = BuildShape(RdpFastPath.UpdateTypeNewPointer, 32, 8, 8, 0, 0, 0, andFirstPixel: true);
        Assert.True(RdpPointerCodec.TryParseShape(data, RdpFastPath.UpdateTypeNewPointer, out var shape, out _));
        // AND 首字节 bit7 置 1 → 源第 0 行第 0 列透明 → 目的最后一行首像素。
        var lastRow = (8 - 1) * 8;
        Assert.Equal(0, shape.Bgra[(lastRow + 0) * 4 + 3]);
        Assert.Equal(255, shape.Bgra[(lastRow + 1) * 4 + 3]);
    }

    [Fact]
    public void MonochromeNarrowCursorIsParsed()
    {
        // Excel 文本光标这类窄单色形状:之前按 4 字节对齐直接拒掉/错位变黑块。
        var data = BuildShape(RdpFastPath.UpdateTypeNewPointer, 1, 13, 24, 0, 6, 12);
        Assert.True(RdpPointerCodec.TryParseShape(data, RdpFastPath.UpdateTypeNewPointer, out var shape, out _));
        Assert.Equal(13, shape.Width);
        Assert.Equal(24, shape.Height);
        Assert.Equal(6, shape.HotspotX);
        Assert.Equal(12, shape.HotspotY);
    }

    [Fact]
    public void MonochromeInvisibleComboIsInverted()
    {
        // 单色 11(AND=1 XOR=1)=反色:Excel 文本光标就靠它,之前按全透明直接隐身。
        var data = BuildShape(RdpFastPath.UpdateTypeNewPointer, 1, 8, 8, 0, 0, 0);
        var headerLen = 16;
        var xorRowBytes = 2;
        var andOff = headerLen + xorRowBytes * 8;
        data[andOff] |= 0x80; // 源第 0 行第 0 列 AND=1
        // 源第 0 行第 0 列 XOR=1(BuildShape 棋盘 (0+0)&1==0 已置 1)。
        Assert.True(RdpPointerCodec.TryParseShape(data, RdpFastPath.UpdateTypeNewPointer, out var shape, out _));
        // 单色不翻转:目的第 0 行首像素就是反色棋盘(0+0 白)。
        Assert.Equal(255, shape.Bgra[0 + 3]);
        Assert.Equal(255, shape.Bgra[0]);
        // 同行第 2 列 XOR=1 AND=0 → 白不透明。
        Assert.Equal(255, shape.Bgra[2 * 4 + 3]);
    }

    [Fact]
    public void ColorWhiteWithAndIsInvertedNotTransparent()
    {
        // 24bpp 白 + AND=1 = 反色,不能透明,否则白底上光标隐身。
        var data = BuildShape(RdpFastPath.UpdateTypeNewPointer, 24, 8, 8, 0, 0, 0);
        var xorRowBytes = 24;
        // 源第 0 行第 0 列刷白。
        data[16] = 255; data[17] = 255; data[18] = 255;
        var andOff = 16 + xorRowBytes * 8;
        data[andOff] |= 0x80;
        Assert.True(RdpPointerCodec.TryParseShape(data, RdpFastPath.UpdateTypeNewPointer, out var shape, out _));
        // 24bpp 翻转:源第 0 行落在目的最后一行,反色棋盘(7+0 奇 → 黑)。
        var o = (7 * 8 + 0) * 4;
        Assert.Equal(255, shape.Bgra[o + 3]);
        Assert.Equal(0, shape.Bgra[o]);
    }

    [Fact]
    public void XorAndOrderMatters()
    {
        // 把 AND/XOR 顺序调反(旧解码器的错法)解出来必须是另一幅图,
        // 证明顺序不能搞错:正确顺序下底行第 2 个像素 B=8,调反后是 AND 零字节。
        var good = BuildShape(RdpFastPath.UpdateTypeNewPointer, 24, 32, 32, 0, 0, 0);
        Assert.True(RdpPointerCodec.TryParseShape(good, RdpFastPath.UpdateTypeNewPointer, out var goodShape, out _));
        Assert.Equal(8, goodShape.Bgra[(31 * 32 + 1) * 4]);

        var xorLen = 32 * 32 * 3;
        var andLen = 4 * 32;
        var bad = new byte[good.Length];
        Buffer.BlockCopy(good, 0, bad, 0, 16);
        Buffer.BlockCopy(good, 16 + xorLen, bad, 16, andLen);
        Buffer.BlockCopy(good, 16, bad, 16 + andLen, xorLen);
        Assert.True(RdpPointerCodec.TryParseShape(bad, RdpFastPath.UpdateTypeNewPointer, out var badShape, out _));
        Assert.NotEqual(
            BitConverter.ToString(goodShape.Bgra, 0, 64),
            BitConverter.ToString(badShape.Bgra, 0, 64));
    }

    [Fact]
    public void InconsistentPayloadIsRejected()
    {
        var data = BuildShape(RdpFastPath.UpdateTypeNewPointer, 24, 32, 32, 0, 0, 0);
        data[14]++;
        Assert.False(RdpPointerCodec.TryParseShape(data, RdpFastPath.UpdateTypeNewPointer, out _, out _));
    }

    [Fact]
    public void TooShortPayloadIsRejected()
    {
        Assert.False(RdpPointerCodec.TryParseShape(new byte[8], RdpFastPath.UpdateTypeNewPointer, out _, out _));
    }

    [Fact]
    public void UnknownBitDepthIsRejected()
    {
        var data = BuildShape(RdpFastPath.UpdateTypeNewPointer, 24, 8, 8, 0, 0, 0);
        data[0] = 5; data[1] = 0; // xorBpp=5 不认识
        Assert.False(RdpPointerCodec.TryParseShape(data, RdpFastPath.UpdateTypeNewPointer, out _, out _));
    }
}
