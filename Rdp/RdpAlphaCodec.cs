using System;

namespace TalosDesk.Rdp;

/// <summary>
/// ALPHACODEC(MS-RDPEGFX 2.2.4.3)解压:只解 alpha 平面,RGB 不动。
///
/// 线上口径:
/// <code>
/// ALPHACODEC_BITMAP_STREAM = alphaSig(2, 必须 0x414C) | compressed(2) | segments
/// compressed == 0        → segments 是 width×height 个原始 alpha 字节(左上→右下)
/// compressed != 0        → segments 是一串 CLEARCODEC_ALPHA_RLE_SEGMENT:
///   runValue(1) | runLengthFactor1(1) [| runLengthFactor2(2) [| runLengthFactor3(4)]]
///   factor1 &lt; 0xFF → 游程 = factor1
///   factor1 == 0xFF → 看 factor2; factor2 &lt; 0xFFFF → 游程 = factor2
///   factor2 == 0xFFFF → 游程 = factor3
///   把 runValue 铺到接下来的「游程」个像素
/// 铺满总数必须正好 = width×height,否则算坏流(宁可整块丢,别贴一半)。
/// </code>
///
/// 用处:菜单阴影/半透明窗口。服务端先发彩色块(RGB),再发一块 ALPHA 只改 A 通道。
/// 以前 codec 0x000C 直接 SkipCodec,阴影区就停在旧 alpha(白底)上 ——
/// 右键菜单关掉后那块半透明阴影就「焊」在桌面上,正是截图里那块发白残留。
/// </summary>
public static class RdpAlphaCodec
{
    private const ushort AlphaSig = 0x414C;

    public static bool TryDecompress(
        ReadOnlySpan<byte> blob, int width, int height, out byte[] alpha, out string note)
    {
        alpha = [];
        note = "";

        if (width <= 0 || height <= 0)
        {
            note = $"尺寸非法 {width}x{height}";
            return false;
        }

        long total;
        try
        {
            total = (long)width * height;
        }
        catch (OverflowException)
        {
            note = $"尺寸溢出 {width}x{height}";
            return false;
        }

        if (total > int.MaxValue)
        {
            note = $"尺寸过大 {width}x{height}";
            return false;
        }

        if (blob.Length < 4)
        {
            note = $"数据只有 {blob.Length} 字节,不够头";
            return false;
        }

        var sig = (ushort)(blob[0] | (blob[1] << 8));
        if (sig != AlphaSig)
        {
            note = $"alphaSig 0x{sig:X4} 不是 0x{AlphaSig:X4}";
            return false;
        }

        var compressed = (ushort)(blob[2] | (blob[3] << 8));
        var count = (int)total;

        if (compressed == 0)
        {
            if (blob.Length - 4 < count)
            {
                note = $"原始 alpha 要 {count} 字节,只剩 {blob.Length - 4}";
                return false;
            }

            alpha = new byte[count];
            blob.Slice(4, count).CopyTo(alpha);
            return true;
        }

        alpha = new byte[count];
        var dst = 0;
        var offset = 4;

        while (offset + 2 <= blob.Length)
        {
            var value = blob[offset];
            var factor1 = blob[offset + 1];
            offset += 2;

            int run;
            if (factor1 < 0xFF)
            {
                run = factor1;
            }
            else
            {
                if (offset + 2 > blob.Length)
                {
                    note = $"16 位游程被截断(@{offset}/{blob.Length})";
                    return false;
                }

                var factor2 = (ushort)(blob[offset] | (blob[offset + 1] << 8));
                offset += 2;

                if (factor2 < 0xFFFF)
                {
                    run = factor2;
                }
                else
                {
                    if (offset + 4 > blob.Length)
                    {
                        note = $"32 位游程被截断(@{offset}/{blob.Length})";
                        return false;
                    }

                    var factor3 = (int)((uint)blob[offset] | ((uint)blob[offset + 1] << 8) |
                        ((uint)blob[offset + 2] << 16) | ((uint)blob[offset + 3] << 24));
                    offset += 4;

                    if (factor3 < 0)
                    {
                        note = "32 位游程为负";
                        return false;
                    }

                    run = factor3;
                }
            }

            if (run <= 0)
            {
                note = $"游程 {run} 非法";
                return false;
            }

            if ((long)dst + run > count)
            {
                note = $"游程 {run} 越界(已有 {dst}/{count})";
                return false;
            }

            alpha.AsSpan(dst, run).Fill(value);
            dst += run;
        }

        if (dst != count)
        {
            note = $"alpha 只铺了 {dst}/{count} 像素";
            return false;
        }

        return true;
    }
}
