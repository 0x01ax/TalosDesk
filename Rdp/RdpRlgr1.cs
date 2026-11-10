using System;

namespace TalosDesk.Rdp;

/// <summary>
/// RLGR1 解码停下来的原因。除了 <see cref="OutputFull"/> 之外都是「没解满」,
/// 但性质不同:有的是正常收尾,有的是位流真的歪了。排查时就靠它定位。
/// </summary>
public enum RlgrStop
{
    /// <summary>系数凑满了 output。</summary>
    OutputFull,

    /// <summary>上一个游程收尾后位流就空了(服务端没写尾部全零游程)。</summary>
    StreamEmpty,

    /// <summary>游程的终止位读不到。</summary>
    RunTerminator,

    /// <summary>游程的低 k 位读不到 —— 最常见的「差几位」就是这种。</summary>
    RunLowBits,

    /// <summary>游程末尾那个非零值的符号位读不到。</summary>
    RunSign,

    /// <summary>游程末尾那个非零值的 Golomb-Rice 码读不到。</summary>
    RunValue,

    /// <summary>Golomb-Rice 模式的码字读不到。</summary>
    Golomb,
}

/// <summary>
/// RLGR1 熵解码(MS-RDPRFX 3.1.8.1.7 / 3.1.8.2.1)。
///
/// CA_PROGRESSIVE 的 **首遍**(WBT_TILE_PROGRESSIVE_FIRST)里,Y/Cb/Cr 三个分量
/// 各是一段 RLGR1 位流,解出来正好是 64×64 = 4096 个整数(三级 DWT 的系数)。
/// 这个「必须恰好 4096 个」就是最好的自校验:算法错一位,系数个数或消耗的字节数就对不上。
///
/// 状态机要点(照着参考实现固定下来,别「化简」):
/// <code>
///   k=1 kr=1 kp=8 krp=8;kpMax=80,LS_GR=3,UP_GR=4,DN_GR=6,UQ_GR=3,DQ_GR=3
///   k != 0 → 游程模式; k == 0 → Golomb-Rice 模式(逐系数)
///   游程模式里「0 位」是继续、「1 位」是终止 —— 与直觉相反,写成 1 是继续就全错
/// </code>
///
/// 两边收尾的实测结论(192 tile × 3 分量 × 3 帧真机抓包):
/// 1) 服务端**会省略尾部全零游程** —— 位流直接在零里用尽,连终止位都没有。
///    所以扫游程时读不到终止位就是正常收尾,剩下的系数就是零。
/// 2) 分量长度会多给整字节 padding(内容只占 31 位也给 5 字节),那些字节全是 0。
///
/// 把解出的 4096 个系数重新编码回去,576/576 个分量都和服务端字节逐字节对上 ——
/// 这就是这个解码器「零偏差」的证据。
/// </summary>
public static class RdpRlgr1
{
    private const int KpMax = 80;
    private const int LsGr = 3;
    private const int UpGr = 4;
    private const int DnGr = 6;
    private const int UqGr = 3;
    private const int DqGr = 3;

    /// <summary>
    /// 解一段 RLGR1 位流。返回产出的系数个数 —— 正常应恰好等于 <paramref name="output"/> 的长度;
    /// 位流在中途断掉时剩下的补 0,返回的个数会偏小,那才是真出问题。
    /// <paramref name="bitsUsed"/> 是消耗的位数,和 <paramref name="data"/> 的位数一比,
    /// 就知道有没有把这段字节读歪(收尾不足一个字节的 0 padding 是正常的)。
    /// </summary>
    public static int Decode(ReadOnlySpan<byte> data, Span<short> output, out int bitsUsed, out RlgrStop stop)
    {
        var k = 1;
        var kr = 1;
        var kp = k << LsGr;
        var krp = kr << LsGr;

        var bits = new BitWalker(data);
        var produced = 0;
        stop = RlgrStop.StreamEmpty;

        while (!bits.IsEmpty && produced < output.Length)
        {
            if (k != 0)
            {
                // 游程:数连续的 0 位(每位代表一段 2^k 的零),读到 1 为止。
                var zeros = bits.SkipLeading(0);
                if (!bits.TryRead(1, out _))
                {
                    stop = RlgrStop.RunTerminator;
                    break;
                }

                var run = CountRun(zeros, ref k, ref kp);
                if (!bits.TryRead(k, out var runLow))
                {
                    stop = RlgrStop.RunLowBits;
                    break;
                }
                run += (int)runLow;

                // 先把这段零落盘,再读游程末尾那个非零值。这样「产出个数」才是对的:
                // 游程模式编的是「幅值-1」,编不出 0,所以输入尾部全是零时服务端干脆
                // 不写这段收尾游程(实测如此),位流在零里用尽 —— 此时剩下的系数
                // 正好就是这段零,按产出个数算上它们才对得上 4096。
                var size = Math.Min(run, output.Length - produced);
                output.Slice(produced, size).Fill(0);
                produced += size;
                if (produced >= output.Length)
                {
                    stop = RlgrStop.OutputFull;
                    break;
                }

                if (!bits.TryRead(1, out var signBit))
                {
                    stop = RlgrStop.RunSign;
                    break;
                }

                var ones = bits.SkipLeading(1);
                if (!bits.TryRead(1, out _) || !bits.TryRead(kr, out var remainder))
                {
                    stop = RlgrStop.RunValue;
                    break;
                }

                var codeRemainder = (int)remainder + (ones << kr);
                UpdateKr(ones, ref kr, ref krp);
                kp = Math.Max(0, kp - DnGr);
                k = kp >> LsGr;

                // 游程模式最后那个值编的是「幅值 - 1」,所以要 +1。
                var magnitude = (short)(codeRemainder + 1);
                if (signBit != 0)
                    magnitude = (short)-magnitude;

                output[produced++] = magnitude;
            }
            else
            {
                // Golomb-Rice:每个码字就是一个系数。奇负偶正(含符号的 2×幅值编码)。
                var ones = bits.SkipLeading(1);
                if (!bits.TryRead(1, out _) || !bits.TryRead(kr, out var remainder))
                {
                    stop = RlgrStop.Golomb;
                    break;
                }

                var codeRemainder = (int)remainder + (ones << kr);
                UpdateKr(ones, ref kr, ref krp);

                if (codeRemainder == 0)
                {
                    kp = Math.Min(kp + UqGr, KpMax);
                    k = kp >> LsGr;
                    output[produced++] = 0;
                }
                else
                {
                    kp = Math.Max(0, kp - DqGr);
                    k = kp >> LsGr;
                    output[produced++] = (codeRemainder & 1) != 0
                        ? (short)-((codeRemainder + 1) >> 1)
                        : (short)(codeRemainder >> 1);
                }
            }
        }

        // 位流读完但系数没凑够:剩下的按 0 补,和参考实现的收尾一致。
        // 注意「游程扫到一半位流就用完」是**正常**收尾:服务端在输入尾部全是零时
        // 不会写那个收尾游程(RL 模式编的是「幅值-1」,编不出 0),参考实现同样就读到哪算到哪。
        if (produced == output.Length)
            stop = RlgrStop.OutputFull;

        output[produced..].Fill(0);
        bitsUsed = bits.Position;
        return produced;
    }

    /// <summary>每段零的长度是 2^k,而且 k 在每段之后才增长 —— 顺序不能颠倒。</summary>
    private static int CountRun(int zeros, ref int k, ref int kp)
    {
        var run = 0;
        for (var i = 0; i < zeros; i++)
        {
            run += 1 << k;
            kp = Math.Min(kp + UpGr, KpMax);
            k = kp >> LsGr;
        }

        return run;
    }

    private static void UpdateKr(int ones, ref int kr, ref int krp)
    {
        if (ones == 0)
        {
            krp = Math.Max(0, krp - 2);
            kr = krp >> LsGr;
        }
        else if (ones > 1)
        {
            krp = Math.Min(krp + ones, KpMax);
            kr = krp >> LsGr;
        }
    }

    /// <summary>MSB 优先的位游标。<see cref="SkipLeading"/> 只吃掉相同的位,停在第一个不同的位上。</summary>
    private ref struct BitWalker
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _bit;

        public BitWalker(ReadOnlySpan<byte> data)
        {
            _data = data;
            _bit = 0;
        }

        public int Position => _bit;

        public bool IsEmpty => _bit >= _data.Length * 8;

        public int SkipLeading(int value)
        {
            var count = 0;
            while (!IsEmpty && ((_data[_bit >> 3] >> (7 - (_bit & 7))) & 1) == value)
            {
                _bit++;
                count++;
            }

            return count;
        }

        public bool TryRead(int count, out uint value)
        {
            value = 0;
            if (count < 0 || count > 31 || _bit + count > _data.Length * 8)
                return false;

            for (var i = 0; i < count; i++)
            {
                value = (value << 1) | (uint)((_data[_bit >> 3] >> (7 - (_bit & 7))) & 1);
                _bit++;
            }

            return true;
        }
    }
}
