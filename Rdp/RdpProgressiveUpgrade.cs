using System;
using System.Collections.Generic;

namespace TalosDesk.Rdp;

/// <summary>
/// CA_PROGRESSIVE **UPGRADE 遍**(WBT_TILE_PROGRESSIVE_UPGRADE)的解码:
/// 在首遍已经逆量化好的系数上「补低位精度」,不重算整块。
///
/// 口径全对着 libfreerdp/codec/progressive.c:
///   progressive_decompress_tile_upgrade / progressive_rfx_upgrade_component /
///   progressive_rfx_upgrade_block / progressive_rfx_srl_read / rawShift
///
/// 三层含义,别混:
/// 1. **每位读多少位**:<c>numBits = 上一遍的位深 − 这一遍的位深</c>,位深 = 分量量化表 + 渐进量化表
///    (逐子带)。所以 QUALITY 越高,渐进表越小,numBits 越大 —— 精化就是把这些位补回去。
///    上一遍的位深由调用方按 tile 记住(参考实现存在 RFX_PROGRESSIVE_TILE::yBitPos 里)。
/// 2. **加多少**:<c>系数 += 增量 &lt;&lt; (这一遍位深 − 1)</c>。这个位移和首遍的逆量化完全一样,
///    所以补进去的正好是上一遍被截掉的那几位。
/// 3. **增量从哪来**:LL3 只有一个 raw 位流;其余九个子带按 <c>sign</c> 的符号分流 ——
///    非零进 raw(读幅值增量,符号保持),零则改用 Simplified-RL(SRL)。
///    这就是「位平面精化」:屏幕上绝大多数高频系数是 0,SRL 用零游程把它们一位带过。
///    注意 <c>sign</c> **不是当前系数**:它是首遍熵解码的原样输出(progressive.c:881 的
///    <c>CopyMemory(sign, buffer, ...)</c>),增量 tile 累加后两者会分道扬镳;
///    SRL 读到的值会写回 <c>sign</c>,所以下一遍它就走 raw 了。
///
/// 两个位流都是**独立的**:每个分量一对(SRL + raw),各自从头走,所以调用方按分量调一次。
/// 位流尾部按字节对齐,多余的那几位是 0 padding。
/// </summary>
public static class RdpProgressiveUpgrade
{
    /// <summary>SRL 的 kp 上限(参考实现写死 80)。</summary>
    private const int KpMax = 80;

    /// <summary>
    /// <c>TALOS_UPGRADE_TRACE=1</c> 时,把「位流没对齐」的前几例的逐子带消耗打到 stderr。
    /// 只在调参(numBits / 子带表对歪)时用,平时不开。
    /// </summary>
    private static readonly bool Trace =
        Environment.GetEnvironmentVariable("TALOS_UPGRADE_TRACE") == "1";

    private const int TraceLimit = 3;

    private static int _traced;

    /// <summary>
    /// 一段 UPGRADE 位流的消耗情况。调用方拿它做**自校验**:
    /// 正常收尾时 raw 最多剩 7 位、SRL 最多剩 15 位(参考实现在收尾时会额外丢一个字节),
    /// 落不进这个范围就说明 numBits 或子带表对歪了。<see cref="Note"/> 为空表示对齐。
    /// </summary>
    public readonly record struct Stats(int RawBits, int SrlBits, string Note);

    /// <summary>
    /// 精化**一个分量**的 4096 个系数(就地改 <paramref name="coefficients"/>)。
    /// <paramref name="shift"/> 是这一遍的位移(位深 − 1),
    /// <paramref name="numBits"/> 是每个子带每个系数要读的位数(可以是 0,那一段就跳过)。
    /// <paramref name="sign"/> 决定每个系数走 raw 还是 SRL,并在走 SRL 时被改写。
    /// </summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> srl, ReadOnlySpan<byte> raw,
        Span<short> coefficients, Span<short> sign,
        RdpProgressivePixel.QuantTable shift,
        RdpProgressivePixel.QuantTable numBits,
        out Stats stats)
    {
        stats = new Stats(0, 0, "系数缓冲区不足 4096");
        if (coefficients.Length < RdpProgressivePixel.CoefficientCount ||
            sign.Length < RdpProgressivePixel.CoefficientCount)
            return false;

        var state = new State
        {
            Raw = new BitReader(raw),
            Srl = new BitReader(srl),
            Kp = 8,
            Nz = 0,
            Unary = false,
        };

        var ll3 = (int)RdpProgressivePixel.Band.LL3;
        var trace = Trace ? new List<string>() : null;
        for (var band = 0; band <= ll3; band++)
        {
            var bits = numBits[(RdpProgressivePixel.Band)band];
            if (bits < 0)
            {
                stats = new Stats(state.Raw.Position, state.Srl.Position, $"子带 {band} 的 numBits 为负");
                return false;
            }

            if (bits == 0)
                continue;

            Refine(
                ref state, coefficients, sign,
                RdpProgressivePixel.BandOffsets[band], RdpProgressivePixel.BandLengths[band],
                shift[(RdpProgressivePixel.Band)band], bits, nonLL: band < ll3);

            if (trace is not null)
            {
                var offset = RdpProgressivePixel.BandOffsets[band];
                var length = RdpProgressivePixel.BandLengths[band];
                var positive = 0;
                var negative = 0;
                var zeros = 0;
                for (var i = 0; i < length; i++)
                {
                    if (coefficients[offset + i] > 0) positive++;
                    else if (coefficients[offset + i] < 0) negative++;
                    if (sign[offset + i] == 0) zeros++;
                }

                trace.Add($"  band{band} bits={bits} shift={shift[(RdpProgressivePixel.Band)band]} " +
                    $"len={length} +{positive}/-{negative} sign0={zeros} " +
                    $"raw={state.Raw.Position} srl={state.Srl.Position}");
            }
        }

        // 参考实现在这里把两个位流补齐到字节边界(SRL 恰好剩一整个字节时再丢一个字节)。
        // 输出已经定了,不用真补 —— 但「还剩多少位」正好是最好的自校验。
        var rawSlack = state.Raw.Length - state.Raw.Position;
        var srlSlack = state.Srl.Length - state.Srl.Position;
        var aligned = rawSlack is >= 0 and < 8 && srlSlack is >= 0 and < 16;
        stats = new Stats(
            state.Raw.Position, state.Srl.Position,
            aligned ? "" : $"位流没对齐: raw 剩 {rawSlack} 位(给 {state.Raw.Length})," +
                $"SRL 剩 {srlSlack} 位(给 {state.Srl.Length})");

        if (trace is not null && !aligned && _traced < TraceLimit)
        {
            _traced++;
            foreach (var line in trace)
                Console.Error.WriteLine(line);
            Console.Error.WriteLine($"  {stats.Note}");
        }

        return true;
    }

    /// <summary>
    /// 一个子带的精化。前九个子带按 <paramref name="sign"/> 的符号分流(raw / SRL),LL3 整段走 raw。
    /// 位移为 0 也照算 —— 那是「这一遍不加低位,只补幅值」的退化情形。
    /// </summary>
    private static void Refine(
        ref State state, Span<short> coefficients, Span<short> sign,
        int offset, int length, int shift, int bits, bool nonLL)
    {
        for (var i = 0; i < length; i++)
        {
            var index = offset + i;
            int value;

            if (!nonLL)
            {
                value = (int)state.Raw.ReadBits(bits);
            }
            else if (sign[index] > 0)
            {
                value = (int)state.Raw.ReadBits(bits);
            }
            else if (sign[index] < 0)
            {
                // 负号取自 sign:raw 里只有幅值增量。
                value = -(int)state.Raw.ReadBits(bits);
            }
            else
            {
                // sign 为 0:低位有没有值还不确定,走 SRL。读出来的值同时写回 sign,
                // 下一遍它就不为 0,自然转去 raw —— 参考实现就是这么做的。
                value = ReadSrl(ref state, bits);
                sign[index] = (short)value;
            }

            // 参考实现是 int32 算完直接截成 int16(不是饱和),这里跟着截断。
            coefficients[index] = unchecked((short)(coefficients[index] + (value << shift)));
        }
    }

    /// <summary>
    /// Simplified-RL 一个值。状态机照 progressive_rfx_srl_read 走,别化简:
    /// <code>
    ///   nz &gt; 0            → 直接吐 0(上一段零游程的余量)
    ///   零编码模式读 1 位:
    ///     '0' → 后面还有 2^k 个零,kp += 4(封顶 80)
    ///     '1' → 再读 k 位,那就是剩余零的个数(k = kp/8);零个数为 0 就紧接着读一个非零值
    ///   一元模式:符号位 + 从 1 开始逐位累加的幅值,kp -= 6(封底 0)
    /// </code>
    /// 位流用尽之后读到的全是 0 位,一元码永远收不了尾 —— 参考实现就地截到最大值。
    /// </summary>
    private static int ReadSrl(ref State state, int numBits)
    {
        if (state.Nz > 0)
        {
            state.Nz--;
            return 0;
        }

        var k = state.Kp / 8;

        if (!state.Unary)
        {
            if (state.Srl.ReadBits(1) == 0)
            {
                // '0':2^k 个零,一个位带过去。这里先把当前这个零扣掉。
                state.Nz = (1 << k) - 1;
                state.Kp = Math.Min(state.Kp + 4, KpMax);
                return 0;
            }

            state.Unary = true;
            state.Nz = k == 0 ? 0 : (int)state.Srl.ReadBits(k);
            if (state.Nz > 0)
            {
                state.Nz--;
                return 0;
            }
        }

        state.Unary = false;

        var negative = state.Srl.ReadBits(1) != 0;
        state.Kp = state.Kp < 6 ? 0 : state.Kp - 6;

        var magnitude = 1;
        if (numBits > 1)
        {
            var max = (1 << numBits) - 1;
            while (magnitude < max)
            {
                if (state.Srl.Position >= state.Srl.Length)
                {
                    magnitude = max;
                    break;
                }

                if (state.Srl.ReadBits(1) != 0)
                    break;

                magnitude++;
            }
        }

        return negative ? -magnitude : magnitude;
    }

    /// <summary>一对位流 + SRL 状态。一个分量一份,三个分量之间不共享。</summary>
    private ref struct State
    {
        public BitReader Raw;

        public BitReader Srl;

        /// <summary>SRL 的 k 参数(乘 8),初值 8。</summary>
        public int Kp;

        /// <summary>零游程还没吐完的个数。</summary>
        public int Nz;

        /// <summary>下一次读的是「零编码」还是「一元编码」。</summary>
        public bool Unary;
    }

    /// <summary>
    /// MSB 优先的位游标。越界读到的位按 0 算、位置照走 —— 这正是参考实现
    /// (winpr wBitStream 装不满就当 0)的行为,SRL 的一元码收尾就靠它。
    ///
    /// 窗口按「低位是未来位」装,一次最多装到 39 位,离 64 位还有富余,不会溢出。
    /// </summary>
    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private ulong _window;
        private int _next;
        private int _bits;

        public BitReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _window = 0;
            _next = 0;
            _bits = 0;
        }

        /// <summary>已经消费的位数,可以超过 <see cref="Length"/>。</summary>
        public int Position => _next * 8 - _bits;

        /// <summary>这一段位流的位数。</summary>
        public int Length => _data.Length * 8;

        public uint ReadBits(int count)
        {
            if (count <= 0)
                return 0;

            while (_bits < count)
            {
                _window = (_window << 8) | (_next < _data.Length ? _data[_next] : (byte)0);
                _next++;
                _bits += 8;
            }

            _bits -= count;
            var value = (uint)((_window >> _bits) & ((1UL << count) - 1));
            _window &= (1UL << _bits) - 1;
            return value;
        }
    }
}
