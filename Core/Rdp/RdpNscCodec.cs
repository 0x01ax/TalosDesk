using System;

namespace TalosDesk.Rdp;

/// <summary>
/// NSCodec(MS-RDPNSC)解压。ClearCodec 的 subCodecId=0x01 就是它 —— 实测这台服务端的
/// CLEARCODEC 块**几乎全是 NSCodec**(7765/16610/11070… 字节的块,subcodec 头里 id 一律是 1),
/// 不实现它,这些矩形就只能整块丢掉。
///
/// 数据口径(MS-RDPNSC 2.2.2 + 3.1.8,与 FreeRDP nsc.c 对读确认):
/// <code>
/// NSC_PAYLOAD = planeByteCount[4](各 4 字节) | colorLossLevel(1) | chromaSubsampling(1)
///             | reserved(2) | planes[Y, Co, Cg, A]
/// </code>
///
/// 平面 RLE 只有两种动作,和普通 RLE 最大的不同是**最后 4 字节永远是字面量**:
/// <list type="bullet">
/// <item>字面量:1 字节,直接产出;</item>
/// <item>游程:两个相同字节,后面跟长度 —— 小于 0xFF 是 1 字节(实际游程 = 值 + 2),
/// 等于 0xFF 再读 4 字节。</item>
/// </list>
///
/// 平面尺寸按色度抽样开关算:Y 按 8 对齐、Co/Cg 是 2×2 抽样;A 永远是 width×height。
/// 颜色还原是 YCoCg-R 的逆:r = y + co - cg、g = y + cg、b = y - co - cg,
/// 其中 co/cg 要先左移 (colorLossLevel-1) 位再当**有符号字节**取。
/// </summary>
public sealed class RdpNscCodec
{
    /// <summary>固定 20 字节头:四个平面字节数 + colorLoss + 抽样标志 + 2 字节保留。</summary>
    private const int HeaderSize = 20;

    /// <summary>四个平面(Y/Co/Cg/A)的解压缓冲。按最大的平面一次分配,跨块复用。</summary>
    private readonly byte[][] _planes = [[], [], [], []];

    private int _planeLength;

    /// <summary>
    /// 把一段 NSCodec 数据解成 BGRA(自上而下、行距 width×4)。
    /// 失败时 <paramref name="note"/> 说明卡在哪一步,成功时为空。
    /// </summary>
    public bool TryDecompress(
        ReadOnlySpan<byte> data, int width, int height, byte[] bgra, out string note)
    {
        note = "";
        if (width <= 0 || height <= 0)
        {
            note = $"尺寸非法 {width}x{height}";
            return false;
        }

        if (data.Length < HeaderSize)
        {
            note = $"NSC 头只有 {data.Length} 字节";
            return false;
        }

        if (bgra.Length < width * height * 4)
        {
            note = $"输出缓冲 {bgra.Length} 字节,不够 {width}x{height}";
            return false;
        }

        var planeBytes = new int[4];
        for (var i = 0; i < 4; i++)
            planeBytes[i] = (int)ReadUInt32(data, i * 4);

        var colorLoss = data[16];
        var subsampling = data[17] != 0;
        if (colorLoss is < 1 or > 7)
        {
            note = $"colorLossLevel={colorLoss} 越界(应为 1..7)";
            return false;
        }

        // 色度抽样开着时 Y 平面按 8 像素对齐,Co/Cg 是 2×2 抽样;A 平面不受影响。
        var rowWidth = subsampling ? (width + 7) & ~7 : width;
        var planeLength = rowWidth * ((height + 1) & ~1);
        if (!EnsurePlanes(planeLength))
        {
            note = $"平面缓冲分配失败({planeLength} 字节)";
            return false;
        }

        var original = new int[4];
        for (var i = 0; i < 4; i++)
            original[i] = width * height;

        if (subsampling)
        {
            original[0] = rowWidth * height;
            original[1] = (rowWidth >> 1) * (((height + 1) & ~1) >> 1);
            original[2] = original[1];
        }

        var offset = HeaderSize;
        for (var i = 0; i < 4; i++)
        {
            var size = planeBytes[i];
            if (size < 0 || offset + size > data.Length)
            {
                note = $"平面 {i} 声明 {size} 字节,数据只剩 {data.Length - offset}";
                return false;
            }

            if (!DecodePlane(data.Slice(offset, size), _planes[i], original[i], out var why))
            {
                note = $"平面 {i}({size} 字节): {why}";
                return false;
            }

            offset += size;
        }

        Compose(bgra, width, height, rowWidth, subsampling, colorLoss - 1);
        return true;
    }

    private bool EnsurePlanes(int length)
    {
        if (_planeLength >= length && _planes[0].Length >= length)
            return true;

        for (var i = 0; i < 4; i++)
            _planes[i] = new byte[length];

        _planeLength = length;
        return true;
    }

    /// <summary>
    /// 解一个平面。三种情形(与 FreeRDP nsc_rle_decompress_data 一致):
    /// 0 字节 = 整个平面都是 0xFF(服务端用这个表示「这个分量全白/无差别」);
    /// 少于原始长度 = RLE;不小于原始长度 = 原样。
    /// </summary>
    private static bool DecodePlane(ReadOnlySpan<byte> src, byte[] dst, int originalSize, out string note)
    {
        note = "";
        if (originalSize <= 0 || originalSize > dst.Length)
        {
            note = $"原始长度 {originalSize} 超出平面缓冲 {dst.Length}";
            return false;
        }

        if (src.Length == 0)
        {
            dst.AsSpan(0, originalSize).Fill(0xFF);
            return true;
        }

        if (src.Length >= originalSize)
        {
            src[..originalSize].CopyTo(dst);
            return true;
        }

        var input = 0;
        var output = 0;
        var left = originalSize;

        while (left > 4)
        {
            if (input >= src.Length)
            {
                note = $"RLE 在第 {input} 字节断掉(还差 {left} 像素)";
                return false;
            }

            var value = src[input++];

            if (left == 5)
            {
                // 只剩 5 个:一个字节走 RLE,最后 4 个归尾部字面量。
                dst[output++] = value;
                left--;
                continue;
            }

            if (input >= src.Length)
            {
                note = $"RLE 在第 {input} 字节断掉(还差 {left} 像素)";
                return false;
            }

            if (value != src[input])
            {
                dst[output++] = value;
                left--;
                continue;
            }

            input++;                            // 第二个相同字节只是游程标记
            if (input >= src.Length)
            {
                note = "游程长度缺失";
                return false;
            }

            int run;
            if (src[input] < 0xFF)
            {
                run = src[input++] + 2;
            }
            else
            {
                input++;                        // 跳过 0xFF
                if (input + 4 > src.Length)
                {
                    note = "32 位游程长度被截断";
                    return false;
                }

                run = (int)ReadUInt32(src, input);
                input += 4;
            }

            if (run <= 0 || run > left || output + run > dst.Length)
            {
                note = $"游程 {run} 越界(剩 {left} 像素)";
                return false;
            }

            dst.AsSpan(output, run).Fill(value);
            output += run;
            left -= run;
        }

        if (input + left > src.Length || output + left > dst.Length)
        {
            note = "尾部字面量被截断";
            return false;
        }

        src.Slice(input, left).CopyTo(dst.AsSpan(output));
        return true;
    }

    /// <summary>YCoCg-R 逆变换 + 色度上采样,一步出 BGRA。</summary>
    private void Compose(
        byte[] bgra, int width, int height, int rowWidth, bool subsampling, int shift)
    {
        var y = _planes[0];
        var co = _planes[1];
        var cg = _planes[2];
        var a = _planes[3];
        var target = 0;

        for (var row = 0; row < height; row++)
        {
            var yRow = subsampling ? row * rowWidth : row * width;
            var cRow = subsampling ? (row >> 1) * (rowWidth >> 1) : row * width;
            var aRow = row * width;

            for (var x = 0; x < width; x++)
            {
                // (byte)(v << shift) 再当有符号字节 —— 这一步是 FreeRDP 的原样口径,
                // 直接按无符号算会把色度搞反(蓝红互换、边缘发绿)。
                var coValue = (sbyte)(byte)(co[cRow + (subsampling ? x >> 1 : x)] << shift);
                var cgValue = (sbyte)(byte)(cg[cRow + (subsampling ? x >> 1 : x)] << shift);
                var luma = y[yRow + x];

                bgra[target] = Clamp(luma - coValue - cgValue);
                bgra[target + 1] = Clamp(luma + cgValue);
                bgra[target + 2] = Clamp(luma + coValue - cgValue);
                bgra[target + 3] = a[aRow + x];
                target += 4;
            }
        }
    }

    private static byte Clamp(int value) => value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
}
