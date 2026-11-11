using System;

namespace TalosDesk.Rdp;

/// <summary>
/// CA_PROGRESSIVE **首遍**(WBT_TILE_PROGRESSIVE_FIRST)的像素重建:
/// RLGR1 系数 → 逆量化 → 三级逆 DWT → YCbCr→BGRA。
///
/// 口径逐条对着 FreeRDP 的实现抄,不靠猜:
///   libfreerdp/codec/progressive.c  progressive_rfx_decode_component /
///                                   progressive_rfx_dwt_2d_decode_block / idwt_x / idwt_y
///   libfreerdp/codec/rfx_quantization.c  rfx_quantization_decode
///
/// 子带布局(region flags 含 RFX_DWT_REDUCE_EXTRAPOLATE 时低带比高带多一个系数,
/// 是 33/31 而不是 32/32,整块仍然正好 4096):
/// <code>
///   HL1    0     31×33  1023
///   LH1    1023  33×31  1023
///   HH1    2046  31×31   961
///   HL2    3007  16×17   272
///   LH2    3279  17×16   272
///   HH2    3551  16×16   256
///   HL3    3807   8×9     72
///   LH3    3879   9×8     72
///   HH3    3951   8×8     64
///   LL3    4015   9×9     81   ← 先做一维差分累加,再一起逆量化
/// </code>
///
/// 逆量化是左移:coefficient &lt;&lt;= (分量量化表[子带] + 渐进量化表[子带] − 1)。
/// 经典 RFX 没有渐进表(当 0 看),等价于「quant − 1」;渐进表多给的那几位是**精度余量**,
/// 编码端也多移了同样多,两边抵消,解出来的系数始终是 11.5 定点(×32)。
/// 真机实测(quality 50 那张表):分量 LL3=6、渐进 LL3=1 → 移 6 位。
///
/// 真机验证:把 gfxdump 里三帧的首遍完整解出来拼成 1024×768,192/192 个 tile 铺满全屏,
/// 画面就是那台机器的锁屏(Administrator / 欢迎),无错位无色偏。
/// </summary>
public static class RdpProgressivePixel
{
    public const int TileSize = 64;

    /// <summary>一个 64×64 tile、单个分量的系数个数 = 像素数。</summary>
    public const int CoefficientCount = TileSize * TileSize;

    /// <summary>子带,顺序就是系数在缓冲区里的先后顺序。</summary>
    public enum Band
    {
        HL1,
        LH1,
        HH1,
        HL2,
        LH2,
        HH2,
        HL3,
        LH3,
        HH3,
        LL3,
    }

    /// <summary>十个子带在 4096 个系数里的起点。顺序与 <see cref="Band"/> 一致。</summary>
    public static readonly int[] BandOffsets =
    [
        0, 1023, 2046, 3007, 3279, 3551, 3807, 3879, 3951, 4015,
    ];

    /// <summary>
    /// 十个子带各自的系数个数。UPGRADE 遍按同一张表逐段精化,
    /// 前九个用 raw 位流、最后那个 LL3 用 Simplified-RL —— 这个分界就是「nonLL」。
    /// </summary>
    public static readonly int[] BandLengths =
    [
        1023, 1023, 961, 272, 272, 256, 72, 72, 64, 81,
    ];

    /// <summary>LL3 的起点与长度 —— 只有这一个子带要先做差分累加。</summary>
    private const int Ll3Offset = 4015;
    private const int Ll3Length = 81;

    /// <summary>
    /// RFX_COMPONENT_CODEC_QUANT:十个子带的量化值各 4 位,共 5 字节。
    /// 位序是**低半字节在前**:b0 低=LL3、b0 高=HL3、b1 低=LH3 …… b4 高=HH1。
    /// </summary>
    public readonly record struct QuantTable(
        int Ll3, int Hl3, int Lh3, int Hh3,
        int Hl2, int Lh2, int Hh2,
        int Hl1, int Lh1, int Hh1)
    {
        public int this[Band band] => band switch
        {
            Band.HL1 => Hl1,
            Band.LH1 => Lh1,
            Band.HH1 => Hh1,
            Band.HL2 => Hl2,
            Band.LH2 => Lh2,
            Band.HH2 => Hh2,
            Band.HL3 => Hl3,
            Band.LH3 => Lh3,
            Band.HH3 => Hh3,
            _ => Ll3,
        };

        /// <summary>从 5 字节量化表里读一张分量表。</summary>
        public static bool TryRead(ReadOnlySpan<byte> data, out QuantTable table)
        {
            table = default;
            if (data.Length < 5)
                return false;

            table = new QuantTable(
                data[0] & 0x0F,     // LL3
                data[0] >> 4,       // HL3
                data[1] & 0x0F,     // LH3
                data[1] >> 4,       // HH3
                data[2] & 0x0F,     // HL2
                data[2] >> 4,       // LH2
                data[3] & 0x0F,     // HH2
                data[3] >> 4,       // HL1 —— 注意这一对跨在字节 3、4 之间
                data[4] & 0x0F,     // LH1
                data[4] >> 4);      // HH1
            return true;
        }

        /// <summary>
        /// 逐子带相加。CA_PROGRESSIVE 的「位深」= 分量量化表 + 渐进量化表,
        /// 上一遍存的位深减去这一遍的,就是 UPGRADE 每个系数要读的位数。
        /// </summary>
        public QuantTable Plus(QuantTable other) => new(
            Ll3 + other.Ll3, Hl3 + other.Hl3, Lh3 + other.Lh3, Hh3 + other.Hh3,
            Hl2 + other.Hl2, Lh2 + other.Lh2, Hh2 + other.Hh2,
            Hl1 + other.Hl1, Lh1 + other.Lh1, Hh1 + other.Hh1);

        /// <summary>
        /// 十个子带的位深之和,当作「这一份位流的整体精度」的一个标量。
        ///
        /// 【为什么需要它】逐子带比较没法回答「这一遍比上一遍更清晰吗」——
        /// 有的子带变细、有的变粗,逐个比出来的结论互相打架。
        /// 求和是够用的近似:服务端整套量化表一起换档,总和的变化方向跟画面的清晰度一致。
        /// 实测用它判定「FIRST 把画面打回模糊」,13,890 遍 FIRST 里有 9,923 遍是总和下降。
        /// </summary>
        public int DepthSum =>
            Ll3 + Hl3 + Lh3 + Hh3 + Hl2 + Lh2 + Hh2 + Hl1 + Lh1 + Hh1;

        /// <summary>
        /// 逐子带相减。任一子带为负说明两遍的位深反了(这一遍反而更粗),
        /// 参考实现直接判这一段失败,这里同样返回 false。
        /// </summary>
        public bool TryMinus(QuantTable other, out QuantTable result)
        {
            var ll3 = Ll3 - other.Ll3;
            var hl3 = Hl3 - other.Hl3;
            var lh3 = Lh3 - other.Lh3;
            var hh3 = Hh3 - other.Hh3;
            var hl2 = Hl2 - other.Hl2;
            var lh2 = Lh2 - other.Lh2;
            var hh2 = Hh2 - other.Hh2;
            var hl1 = Hl1 - other.Hl1;
            var lh1 = Lh1 - other.Lh1;
            var hh1 = Hh1 - other.Hh1;

            result = default;
            if (ll3 < 0 || hl3 < 0 || lh3 < 0 || hh3 < 0 || hl2 < 0 || lh2 < 0 ||
                hh2 < 0 || hl1 < 0 || lh1 < 0 || hh1 < 0)
                return false;

            result = new QuantTable(ll3, hl3, lh3, hh3, hl2, lh2, hh2, hl1, lh1, hh1);
            return true;
        }

        /// <summary>
        /// 逐子带减一:逆量化的位移 = 位深 − 1。任一子带不足 1,说明量化表本身不合规。
        /// </summary>
        public bool TryMinusOne(out QuantTable result) =>
            TryMinus(new QuantTable(1, 1, 1, 1, 1, 1, 1, 1, 1, 1), out result);

        /// <summary>调试用:十个子带一行打印出来。</summary>
        public override string ToString() =>
            $"LL3={Ll3} HL3={Hl3} LH3={Lh3} HH3={Hh3} HL2={Hl2} LH2={Lh2} HH2={Hh2} " +
            $"HL1={Hl1} LH1={Lh1} HH1={Hh1}";
    }

    /// <summary>
    /// tile 头里的 RFX_TILE_DIFFERENCE:置位表示这一份系数是**增量**,
    /// 要加上该 tile 上一帧留在屏幕上的系数,而不是直接覆盖。
    /// 参考实现里叫 coeffDiff,累加发生在逆 DWT **之前**,累加的是已逆量化的系数。
    /// </summary>
    public const int TileDifferenceFlag = 0x01;

    /// <summary>
    /// 一个 tile 分量解码器。内部缓冲区复用 —— 一屏 1024×768 就是 192 个 tile,
    /// 每 tile 三个分量都要过一遍,别在这些地方反复分配。
    /// </summary>
    public sealed class Decoder
    {
        private readonly short[] _y = new short[CoefficientCount];
        private readonly short[] _cb = new short[CoefficientCount];
        private readonly short[] _cr = new short[CoefficientCount];
        private readonly short[] _temp = new short[CoefficientCount];

        /// <summary>
        /// 解一个 64×64 tile,输出 BGRA(每像素 4 字节,行距 <paramref name="stride"/> 字节)。
        /// 三个分量的量化表都要给:分量表按 tile 头里的 quantIdx 选,渐进表按 progressiveQuality 选。
        /// </summary>
        public bool TryDecodeTile(
            ReadOnlySpan<byte> yData,
            ReadOnlySpan<byte> cbData,
            ReadOnlySpan<byte> crData,
            QuantTable quantY,
            QuantTable quantCb,
            QuantTable quantCr,
            QuantTable progY,
            QuantTable progCb,
            QuantTable progCr,
            Span<byte> bgra,
            int stride)
        {
            if (bgra.Length < (TileSize - 1) * stride + TileSize * 4)
                return false;

            if (!TryReadCoefficients(yData, quantY, progY, _y) ||
                !TryReadCoefficients(cbData, quantCb, progCb, _cb) ||
                !TryReadCoefficients(crData, quantCr, progCr, _cr))
                return false;

            RenderCoefficients(_y, _cb, _cr, bgra, stride);
            return true;
        }

        /// <summary>
        /// 只解系数,不重建像素:熵解码 → LL3 差分还原 → 逆量化。
        /// 跨帧累加(<see cref="TileDifferenceFlag"/>)要由调用方在这之后做,
        /// 所以这里不碰 DWT —— 逆 DWT 会把系数就地改掉。
        /// </summary>
        public static bool TryReadCoefficients(
            ReadOnlySpan<byte> data, QuantTable quant, QuantTable progressive, Span<short> coefficients) =>
            TryReadCoefficients(data, quant, progressive, coefficients, Span<short>.Empty);

        /// <summary>
        /// 同上,外加把 <paramref name="sign"/> 填成**熵解码原样输出**(还没做 LL3 差分还原、
        /// 还没逆量化、也没跨帧累加)。
        ///
        /// 这份东西是 UPGRADE 遍的判据,不是「系数的样子」而已 —— 参考实现里它是 tile 上一个
        /// 独立的 <c>INT16* sign</c> 缓冲区,首遍时 <c>CopyMemory(sign, buffer, 4096*2)</c> 直接抄
        /// 熵解码结果(progressive.c:881),之后**只在 SRL 分支被改写**(upgrade_block)。
        /// 所以增量 tile(<see cref="TileDifferenceFlag"/>)累加后 <paramref name="coefficients"/> 会变多,而
        /// <paramref name="sign"/> 只留这一份增量的非零位置 —— 两者不能互相代替。
        /// </summary>
        public static bool TryReadCoefficients(
            ReadOnlySpan<byte> data, QuantTable quant, QuantTable progressive,
            Span<short> coefficients, Span<short> sign)
        {
            if (coefficients.Length < CoefficientCount)
                return false;

            RdpRlgr1.Decode(data, coefficients[..CoefficientCount], out _, out _);

            if (sign.Length >= CoefficientCount)
                coefficients[..CoefficientCount].CopyTo(sign);

            if (!TryDifferentialDecode(coefficients[..CoefficientCount]))
                return false;

            return TryDequantize(coefficients[..CoefficientCount], quant, progressive);
        }

        /// <summary>系数 → 64×64 BGRA。内部先拷贝，调用方的系数不受影响(下一帧还要拿它做累加)。</summary>
        public void RenderCoefficients(
            ReadOnlySpan<short> y, ReadOnlySpan<short> cb, ReadOnlySpan<short> cr,
            Span<byte> bgra, int stride) =>
            RenderCoefficients(y, cb, cr, bgra, stride, _y, _cb, _cr, _temp);

        /// <summary>
        /// 同上，但临时缓冲由调用方给。
        ///
        /// 【为什么要这个重载】实例那份临时缓冲(_y/_cb/_cr/_temp)只能被一个线程占，
        /// 而一帧整屏有 322 个 tile —— 串行解要 50~130ms，画面就是「先半透明、再慢慢清晰」的
        /// 渐入感。tile 之间互不相关，拿来并行是唯一能一次拿到数倍收益的地方，
        /// 所以临时缓冲必须能跟着线程走。
        /// </summary>
        public static void RenderCoefficients(
            ReadOnlySpan<short> y, ReadOnlySpan<short> cb, ReadOnlySpan<short> cr,
            Span<byte> bgra, int stride,
            short[] yTmp, short[] cbTmp, short[] crTmp, short[] temp)
        {
            y[..CoefficientCount].CopyTo(yTmp);
            cb[..CoefficientCount].CopyTo(cbTmp);
            cr[..CoefficientCount].CopyTo(crTmp);

            // 从最粗的第三级往第一级重建:3 → 2 → 1,每级把四带合成一块更大的空间域。
            InverseDwtBlock(yTmp, 3807, 3, temp);
            InverseDwtBlock(yTmp, 3007, 2, temp);
            InverseDwtBlock(yTmp, 0, 1, temp);

            InverseDwtBlock(cbTmp, 3807, 3, temp);
            InverseDwtBlock(cbTmp, 3007, 2, temp);
            InverseDwtBlock(cbTmp, 0, 1, temp);

            InverseDwtBlock(crTmp, 3807, 3, temp);
            InverseDwtBlock(crTmp, 3007, 2, temp);
            InverseDwtBlock(crTmp, 0, 1, temp);

            ToBgra(yTmp, cbTmp, crTmp, bgra, stride);
        }
    }

    /// <summary>
    /// LL3 的一维差分累加(MS-RDPRFX 3.1.8.1.5)。整段 81 个系数**不分行**地累加,
    /// 参考实现就是一根直线扫到底,分行做反而对不上。
    /// </summary>
    public static bool TryDifferentialDecode(Span<short> coeffs)
    {
        for (var i = 1; i < Ll3Length; i++)
        {
            var index = Ll3Offset + i;
            var sum = coeffs[index] + coeffs[index - 1];
            if (sum > short.MaxValue || sum < short.MinValue)
                return false;
            coeffs[index] = (short)sum;
        }

        return true;
    }

    /// <summary>逐子带左移还原量级。shift 为 0 就是没量化,直接跳过。</summary>
    public static bool TryDequantize(Span<short> coeffs, QuantTable quant, QuantTable progressive)
    {
        for (var i = 0; i < BandOffsets.Length; i++)
        {
            var band = (Band)i;
            var shift = quant[band] + progressive[band] - 1;
            if (shift < 0)
                return false;
            if (shift == 0)
                continue;

            var offset = BandOffsets[i];
            var length = BandLengths[i];
            for (var j = 0; j < length; j++)
            {
                var index = offset + j;
                var value = (long)coeffs[index] << shift;
                coeffs[index] = value > short.MaxValue ? short.MaxValue
                    : value < short.MinValue ? short.MinValue
                    : (short)value;
            }
        }

        return true;
    }

    /// <summary>
    /// 一级二维逆小波:把 baseOffset 处的 HL/LH/HH/LL 四带合成
    /// (低带数 + 高带数)² 的空间域,结果就地写回 baseOffset 起。
    ///
    /// 低带数 = (64 &gt;&gt; level) + 1,高带数 = level==1 ? 31 : (64 + 2^(level−1)) &gt;&gt; level
    /// —— 这两个 +1 就是「extrapolate」的痕迹,写成 32/32 会整体错位。
    /// </summary>
    public static void InverseDwtBlock(short[] buffer, int baseOffset, int level, short[] temp)
    {
        var bandL = (TileSize >> level) + 1;
        var bandH = level == 1 ? (TileSize >> 1) - 1 : (TileSize + (1 << (level - 1))) >> level;
        var width = bandL + bandH;

        var hl = baseOffset;
        var lh = hl + bandH * bandL;
        var hh = lh + bandL * bandH;
        var ll = hh + bandH * bandH;

        var lOffset = 0;
        var hOffset = bandL * width;

        // 横向:LL+HL → L,LH+HH → H
        IdwtX(buffer, ll, bandL, buffer, hl, bandH, temp, lOffset, width, bandL, bandH, bandL);
        IdwtX(buffer, lh, bandL, buffer, hh, bandH, temp, hOffset, width, bandL, bandH, bandH);

        // 纵向:L+H → 整块
        IdwtY(temp, lOffset, width, temp, hOffset, width, buffer, baseOffset, width, bandL, bandH, width);
    }

    /// <summary>横向逆变换:每次处理一行,输出 2×高带数 个样本。</summary>
    private static void IdwtX(
        short[] low, int lowStart, int lowStep,
        short[] high, int highStart, int highStep,
        short[] dst, int dstStart, int dstStep,
        int lowCount, int highCount, int dstCount)
    {
        for (var i = 0; i < dstCount; i++)
        {
            var pL = lowStart + i * lowStep;
            var pH = highStart + i * highStep;
            var pX = dstStart + i * dstStep;

            var h0 = high[pH++];
            var l0 = low[pL++];
            var x0 = Clamp(l0 - h0);
            var x2 = Clamp(l0 - h0);

            for (var j = 0; j < highCount - 1; j++)
            {
                var h1 = high[pH++];
                l0 = low[pL++];
                x2 = Clamp(l0 - (h0 + h1) / 2);
                var x1 = Clamp((x0 + x2) / 2 + 2 * h0);
                dst[pX++] = x0;
                dst[pX++] = x1;
                x0 = x2;
                h0 = h1;
            }

            if (lowCount <= highCount + 1)
            {
                if (lowCount <= highCount)
                {
                    dst[pX++] = x2;
                    dst[pX] = Clamp(x2 + 2 * h0);
                }
                else
                {
                    l0 = low[pL++];
                    x0 = Clamp(l0 - h0);
                    dst[pX++] = x2;
                    dst[pX++] = Clamp((x0 + x2) / 2 + 2 * h0);
                    dst[pX] = x0;
                }
            }
            else
            {
                l0 = low[pL++];
                x0 = Clamp(l0 - h0 / 2);
                dst[pX++] = x2;
                dst[pX++] = Clamp((x0 + x2) / 2 + 2 * h0);
                dst[pX++] = x0;
                l0 = low[pL++];
                dst[pX] = Clamp((x0 + l0) / 2);
            }
        }
    }

    /// <summary>纵向逆变换:每次处理一列,输入是已经横向重建过的 L、H 两片。</summary>
    private static void IdwtY(
        short[] low, int lowStart, int lowStep,
        short[] high, int highStart, int highStep,
        short[] dst, int dstStart, int dstStep,
        int lowCount, int highCount, int dstCount)
    {
        for (var i = 0; i < dstCount; i++)
        {
            var pL = lowStart + i;
            var pH = highStart + i;
            var pX = dstStart + i;

            var h0 = high[pH];
            pH += highStep;
            var l0 = low[pL];
            pL += lowStep;
            var x0 = Clamp(l0 - h0);
            var x2 = Clamp(l0 - h0);

            for (var j = 0; j < highCount - 1; j++)
            {
                var h1 = high[pH];
                pH += highStep;
                l0 = low[pL];
                pL += lowStep;
                x2 = Clamp(l0 - (h0 + h1) / 2);
                var x1 = Clamp((x0 + x2) / 2 + 2 * h0);
                dst[pX] = x0;
                pX += dstStep;
                dst[pX] = x1;
                pX += dstStep;
                x0 = x2;
                h0 = h1;
            }

            if (lowCount <= highCount + 1)
            {
                if (lowCount <= highCount)
                {
                    dst[pX] = x2;
                    pX += dstStep;
                    dst[pX] = Clamp(x2 + 2 * h0);
                }
                else
                {
                    l0 = low[pL];
                    x0 = Clamp(l0 - h0);
                    dst[pX] = x2;
                    pX += dstStep;
                    dst[pX] = Clamp((x0 + x2) / 2 + 2 * h0);
                    pX += dstStep;
                    dst[pX] = x0;
                }
            }
            else
            {
                l0 = low[pL];
                pL += lowStep;
                x0 = Clamp(l0 - h0 / 2);
                dst[pX] = x2;
                pX += dstStep;
                dst[pX] = Clamp((x0 + x2) / 2 + 2 * h0);
                pX += dstStep;
                dst[pX] = x0;
                pX += dstStep;
                l0 = low[pL];
                dst[pX] = Clamp((x0 + l0) / 2);
            }
        }
    }

    // YCbCr→RGB 的定点系数:参考实现是 1.402525 / 0.714401 / 0.343730 / 1.769905
    // 各乘 2^16 取整,最后整体 >>11(2^16 × 2^5,其中 2^5 是系数的 5 位小数)。
    private const long CrToR = 91919;
    private const long CrToG = 46829;
    private const long CbToG = 22527;
    private const long CbToB = 116012;

    /// <summary>
    /// 三分量拼成 BGRA。系数是 11.5 定点,所以 Y 先补 128&lt;&lt;5 = 4096 再整体放大 2^16,
    /// 最后一次 >>21 把 2^16 和 2^5 一起去掉。Cb/Cr 以 0 为中心,不用加偏移。
    /// </summary>
    private static void ToBgra(short[] y, short[] cb, short[] cr, Span<byte> bgra, int stride)
    {
        for (var row = 0; row < TileSize; row++)
        {
            for (var col = 0; col < TileSize; col++)
            {
                var i = row * TileSize + col;
                var luminance = ((long)y[i] + 4096) << 16;
                var r = (luminance + cr[i] * CrToR) >> 21;
                var g = (luminance - cb[i] * CbToG - cr[i] * CrToG) >> 21;
                var b = (luminance + cb[i] * CbToB) >> 21;

                var o = row * stride + col * 4;
                bgra[o] = ClipByte(b);
                bgra[o + 1] = ClipByte(g);
                bgra[o + 2] = ClipByte(r);
                bgra[o + 3] = 255;
            }
        }
    }

    /// <summary>和 C 的 clampi16 一致:夹到 int16 范围后再截断。</summary>
    private static short Clamp(int value) =>
        value < short.MinValue ? short.MinValue : value > short.MaxValue ? short.MaxValue : (short)value;

    private static byte ClipByte(long value) =>
        value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;
}
