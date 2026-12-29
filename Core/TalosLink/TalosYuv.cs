using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace TalosDesk.TalosLink;

/// <summary>紧凑 NV12，BT.709 limited；会话复用目标缓冲，不调用 RDP 的色彩路径。</summary>
internal static class TalosYuv
{
    private static readonly Vector128<short> LumaBase = Vector128.Create((short)16);
    private static readonly Vector128<short> Neutral = Vector128.Create((short)128);
    private static readonly Vector128<short> AlphaByte = Vector128.Create((short)255);
    private static readonly Vector128<short> Gain42 = Vector128.Create((short)42);
    private static readonly Vector128<short> GainBlue29 = Vector128.Create((short)29);
    private static readonly Vector128<short> GainGreen55 = Vector128.Create((short)55);
    private static readonly Vector128<short> GainGreen120 = Vector128.Create((short)120);
    private static readonly Vector128<short> GainRed53 = Vector128.Create((short)53);
    private static readonly Vector128<byte> UIndex = Vector128.Create((byte)0, 0, 2, 2, 4, 4, 6, 6, 8, 8, 10, 10, 12, 12, 14, 14);
    private static readonly Vector128<byte> VIndex = Vector128.Create((byte)1, 1, 3, 3, 5, 5, 7, 7, 9, 9, 11, 11, 13, 13, 15, 15);
    private static readonly Vector128<byte> BlueLow = Vector128.Create((byte)0, 4, 8, 12, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128);
    private static readonly Vector128<byte> GreenLow = Vector128.Create((byte)1, 5, 9, 13, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128);
    private static readonly Vector128<byte> RedLow = Vector128.Create((byte)2, 6, 10, 14, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128);
    private static readonly Vector128<byte> BlueHigh = Vector128.Create((byte)128, 128, 128, 128, 0, 4, 8, 12, 128, 128, 128, 128, 128, 128, 128, 128);
    private static readonly Vector128<byte> GreenHigh = Vector128.Create((byte)128, 128, 128, 128, 1, 5, 9, 13, 128, 128, 128, 128, 128, 128, 128, 128);
    private static readonly Vector128<byte> RedHigh = Vector128.Create((byte)128, 128, 128, 128, 2, 6, 10, 14, 128, 128, 128, 128, 128, 128, 128, 128);
    private static readonly Vector128<ushort> CoeffRed47 = Vector128.Create((ushort)47);
    private static readonly Vector128<ushort> CoeffGreen157 = Vector128.Create((ushort)157);
    private static readonly Vector128<ushort> CoeffBlue16 = Vector128.Create((ushort)16);
    private static readonly Vector128<ushort> Round128 = Vector128.Create((ushort)128);
    private static readonly Vector128<int> ChromaBias128 = Vector128.Create(128);
    private static readonly Vector128<short> One16 = Vector128.Create((short)1);
    private static readonly Vector128<short> GainBlueU = Vector128.Create((short)-26, -86, -26, -86, -26, -86, -26, -86);
    private static readonly Vector128<short> BaseBlueU = Vector128.Create((short)112, 512, 112, 512, 112, 512, 112, 512);
    private static readonly Vector128<short> GainBlueV = Vector128.Create((short)112, -102, 112, -102, 112, -102, 112, -102);
    private static readonly Vector128<short> BaseBlueV = Vector128.Create((short)-10, 512, -10, 512, -10, 512, -10, 512);
    private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);
    private static byte Luma(byte b, byte g, byte r) => Clamp(16 + ((47 * r + 157 * g + 16 * b + 128) >> 8));
    /// <summary>8 个像素的 B/G/R（ushort）→ 8 个 Y（低 8 字节）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LumaPack(Vector128<ushort> blue, Vector128<ushort> green, Vector128<ushort> red)
    {
        var sum = Sse2.Add(Sse2.Add(Sse2.Add(Sse2.MultiplyLow(red, CoeffRed47), Sse2.MultiplyLow(green, CoeffGreen157)),
            Sse2.MultiplyLow(blue, CoeffBlue16)), Round128);
        var luma = Sse2.Add(Sse2.ShiftRightLogical(sum, 8), CoeffBlue16);
        return Sse2.PackUnsignedSaturate(luma.AsInt16(), Vector128<short>.Zero);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Gather8(Vector128<byte> first, Vector128<byte> second, Vector128<byte> low, Vector128<byte> high)
        => Sse2.UnpackLow(Sse2.Or(Ssse3.Shuffle(first, low), Ssse3.Shuffle(second, high)), Vector128<byte>.Zero).AsUInt16();
    public static unsafe void ToNv12(ReadOnlySpan<byte> bgra, Span<byte> nv12, int width, int height)
    {
        Validate(bgra.Length, nv12.Length, width, height);
        fixed (byte* source = bgra)
        fixed (byte* target = nv12)
        {
            var stride = (long)width * 4;
            var chromaBase = target + (long)width * height;
            for (var y = 0; y < height; y += 2)
            {
                var top = source + y * stride; var bottom = top + stride;
                var lumaTop = target + (long)y * width; var lumaBottom = lumaTop + width;
                var chroma = chromaBase + (long)(y >> 1) * width;
                // 每条向量处理 8 像素 × 2 行（4 个 2×2 色度块），非 SSE2/SSSE3 或不足 8 列时走标量。
                var vectorWidth = Sse2.IsSupported && Ssse3.IsSupported && width >= 8 ? width & ~7 : 0;
                for (var x = 0; x < vectorWidth; x += 8)
                {
                    var top0 = Vector128.Load(top + x * 4); var top1 = Vector128.Load(top + x * 4 + 16);
                    var bot0 = Vector128.Load(bottom + x * 4); var bot1 = Vector128.Load(bottom + x * 4 + 16);
                    var topB = Gather8(top0, top1, BlueLow, BlueHigh); var botB = Gather8(bot0, bot1, BlueLow, BlueHigh);
                    var topG = Gather8(top0, top1, GreenLow, GreenHigh); var botG = Gather8(bot0, bot1, GreenLow, GreenHigh);
                    var topR = Gather8(top0, top1, RedLow, RedHigh); var botR = Gather8(bot0, bot1, RedLow, RedHigh);
                    *(ulong*)(lumaTop + x) = LumaPack(topB, topG, topR).AsUInt64().ToScalar();
                    *(ulong*)(lumaBottom + x) = LumaPack(botB, botG, botR).AsUInt64().ToScalar();
                    var vb = Sse2.Add(topB, botB); var vg = Sse2.Add(topG, botG); var vr = Sse2.Add(topR, botR);
                    // HorizontalAdd 低 4 个 ushort 即 4 个 2×2 块的 R/G/B 和（≤1020）。
                    var red4 = Ssse3.HorizontalAdd(vr.AsInt16(), vr.AsInt16()).AsUInt16();
                    var green4 = Ssse3.HorizontalAdd(vg.AsInt16(), vg.AsInt16()).AsUInt16();
                    var blue4 = Ssse3.HorizontalAdd(vb.AsInt16(), vb.AsInt16()).AsUInt16();
                    var rg = Sse2.UnpackLow(red4, green4).AsInt16();
                    var b1 = Sse2.UnpackLow(blue4, One16.AsUInt16()).AsInt16();
                    var u32 = Sse2.Add(Sse2.MultiplyAddAdjacent(rg, GainBlueU), Sse2.MultiplyAddAdjacent(b1, BaseBlueU));
                    var v32 = Sse2.Add(Sse2.MultiplyAddAdjacent(rg, GainBlueV), Sse2.MultiplyAddAdjacent(b1, BaseBlueV));
                    var u16 = Sse2.PackSignedSaturate(Sse2.Add(Sse2.ShiftRightArithmetic(u32, 10), ChromaBias128), Vector128<int>.Zero);
                    var v16 = Sse2.PackSignedSaturate(Sse2.Add(Sse2.ShiftRightArithmetic(v32, 10), ChromaBias128), Vector128<int>.Zero);
                    var ub = Sse2.PackUnsignedSaturate(u16, Vector128<short>.Zero);
                    var vb8 = Sse2.PackUnsignedSaturate(v16, Vector128<short>.Zero);
                    *(ulong*)(chroma + x) = Sse2.UnpackLow(ub, vb8).AsUInt64().ToScalar();
                }
                for (var x = vectorWidth; x < width; x += 2)
                {
                    var p0 = top + x * 4; var p1 = p0 + 4; var p2 = bottom + x * 4; var p3 = p2 + 4;
                    var blue = p0[0] + p1[0] + p2[0] + p3[0];
                    var green = p0[1] + p1[1] + p2[1] + p3[1];
                    var red = p0[2] + p1[2] + p2[2] + p3[2];
                    lumaTop[x] = Luma(p0[0], p0[1], p0[2]); lumaTop[x + 1] = Luma(p1[0], p1[1], p1[2]);
                    lumaBottom[x] = Luma(p2[0], p2[1], p2[2]); lumaBottom[x + 1] = Luma(p3[0], p3[1], p3[2]);
                    chroma[x] = Clamp(128 + ((-26 * red - 86 * green + 112 * blue + 512) >> 10));
                    chroma[x + 1] = Clamp(128 + ((112 * red - 102 * green - 10 * blue + 512) >> 10));
                }
            }
        }
    }
    public static unsafe void ToBgra(ReadOnlySpan<byte> nv12, Span<byte> bgra, int width, int height)
    {
        Validate(bgra.Length, nv12.Length, width, height);
        fixed (byte* source = nv12) fixed (byte* target = bgra)
            ToBgraCore(source, target, width, height, width, height);
    }

    /// <summary>MFT 输出常为带 stride 与 16 宏块对齐高度的 NV12：直接从锁定的输出缓冲转 BGRA，省掉两次全屏拷贝。</summary>
    public static unsafe void ToBgra(ReadOnlySpan<byte> nv12, Span<byte> bgra, int width, int height, int stride, int alignedHeight)
    {
        Validate(bgra.Length, width, height);
        ValidateStride(nv12.Length, width, height, stride, alignedHeight);
        fixed (byte* source = nv12) fixed (byte* target = bgra)
            ToBgraCore(source, target, width, height, stride, alignedHeight);
    }

    public static unsafe void ToBgra(nint nv12Pointer, Span<byte> bgra, int width, int height, int stride, int alignedHeight)
    {
        Validate(bgra.Length, width, height);
        if (nv12Pointer == 0) throw new InvalidDataException("MFT NV12 指针为空");
        fixed (byte* target = bgra)
            ToBgraCore((byte*)nv12Pointer, target, width, height, stride, alignedHeight);
    }

    private static void ValidateStride(int nv12Length, int width, int height, int stride, int alignedHeight)
    {
        if (stride < width || alignedHeight < height || (stride & 1) != 0 || (alignedHeight & 1) != 0
            || (long)stride * alignedHeight * 3 / 2 > nv12Length)
            throw new InvalidDataException("TalosLink NV12 行跨度非法");
    }

    private static unsafe void ToBgraCore(byte* source, byte* target, int width, int height, int stride, int alignedHeight)
    {
        {
            // 打包/解包的跨平台 API 不饱和，这里只在 SSE2（x64）走向量路径，其余架构保持标量。
            var vectorWidth = Sse2.IsSupported && width >= 16 ? width & ~15 : 0;
            var chromaBase = source + (long)stride * alignedHeight;
            for (var row = 0; row < height; row += 2)
            {
                var chroma = chromaBase + (long)(row >> 1) * stride;
                for (var dy = 0; dy < 2; dy++)
                {
                    var luma = source + (long)(row + dy) * stride;
                    var output = target + (long)(row + dy) * width * 4;
                    for (var x = 0; x < vectorWidth; x += 16)
                    {
                        var uv = Vector128.Load(chroma + x);
                        var yv = Vector128.Load(luma + x);
                        var u = Vector128.Shuffle(uv, UIndex);
                        var v = Vector128.Shuffle(uv, VIndex);
                        var first = Pixels8(Vector128.WidenLower(yv), Vector128.WidenLower(u), Vector128.WidenLower(v));
                        var second = Pixels8(Vector128.WidenUpper(yv), Vector128.WidenUpper(u), Vector128.WidenUpper(v));
                        first.First.Store(output + x * 4); first.Second.Store(output + x * 4 + 16);
                        second.First.Store(output + x * 4 + 32); second.Second.Store(output + x * 4 + 48);
                    }
                    for (var x = vectorWidth; x < width; x++)
                    {
                        var c = chroma + (x & ~1);
                        var u = c[0] - 128; var v = c[1] - 128;
                        var l = Math.Max(0, luma[x] - 16) * 298;
                        var p = output + x * 4;
                        p[0] = Clamp((l + 541 * u + 128) >> 8);
                        p[1] = Clamp((l - 55 * u - 136 * v + 128) >> 8);
                        p[2] = Clamp((l + 459 * v + 128) >> 8); p[3] = 255;
                    }
                }
            }
        }
    }
    /// <summary>
    /// 8 像素 YUV→BGRA。逐项拆为 256 进制高位与 16 位短整数内的小余数，保证与标量
    /// (luma + k·u + 128) >> 8 完全一致且所有中间值不溢出有符号 16 位。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector128<byte> First, Vector128<byte> Second) Pixels8(Vector128<ushort> y, Vector128<ushort> rawU, Vector128<ushort> rawV)
    {
        var ys = Vector128.Max(y.AsInt16() - LumaBase, Vector128<short>.Zero);
        var u = rawU.AsInt16() - Neutral;
        var v = rawV.AsInt16() - Neutral;
        var y42 = Vector128.Multiply(ys, Gain42);
        // B = ys + 2u + ((ys·42 + 29u + 128) >> 8)，因 298·ys + 541u = 256(ys + 2u) + (42ys + 29u)。
        var blue = ys + (u + u) + ((y42 + Vector128.Multiply(u, GainBlue29) + Neutral) >> 8);
        // G = ys - v + ((ys·42 - 55u + 120v + 128) >> 8)，因 -55u - 136v = -256v - 55u + 120v。
        var green = ys - v + ((y42 - Vector128.Multiply(u, GainGreen55) + Vector128.Multiply(v, GainGreen120) + Neutral) >> 8);
        // R = ys + 2v + ((ys·42 - 53v + 128) >> 8)，因 459v = 512v - 53v。
        var red = ys + (v + v) + ((y42 - Vector128.Multiply(v, GainRed53) + Neutral) >> 8);
        var packed = Sse2.PackUnsignedSaturate(blue, red);
        var alpha = Sse2.PackUnsignedSaturate(green, AlphaByte);
        var bg = Sse2.UnpackLow(packed, alpha);
        var ra = Sse2.UnpackHigh(packed, alpha);
        return (Sse2.UnpackLow(bg.AsUInt16(), ra.AsUInt16()).AsByte(),
                Sse2.UnpackHigh(bg.AsUInt16(), ra.AsUInt16()).AsByte());
    }
    private static void Validate(int bgra, int nv12, int width, int height)
    {
        Validate(bgra, width, height);
        if (nv12 != width * height * 3 / 2) throw new InvalidDataException("TalosLink NV12 像素长度非法");
    }
    private static void Validate(int bgra, int width, int height)
    {
        TalosFrames.ValidateSize(width, height);
        if (((width | height) & 1) != 0 || bgra != (long)width * height * 4)
            throw new InvalidDataException("TalosLink NV12 像素长度非法");
    }
}
