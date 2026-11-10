using System;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// UPGRADE 遍(Simplified-RL + 位平面精化)的回归测试。
///
/// 位流的构造对着一件事:两位流(RAW / SRL)是**各自独立**的,一个分量一对,
/// 各自从第 0 位开始走。所以这里的用例都用极短的合成位流,只钉下面四条口径:
///
/// 1. 每个系数读多少位 = <c>numBits</c>,为 0 的子带连位流都不碰;
/// 2. LL3 无视 sign,整段 81 个都从 RAW 读;
/// 3. 其余子带按 **sign** 分流 —— sign 非零走 RAW(符号取自 sign),sign 为零走 SRL,
///    且 SRL 读到的值写回 sign。这里必须用 sign 而不是当前系数:增量 tile 累加之后
///    两者会不一样,用错就会把 RAW 读超(真机上表现为「raw 剩 −46 位」);
/// 4. 收尾自校验:raw 剩 [0,8) 位、SRL 剩 [0,16) 位才算对齐。
///
/// 拿真机整条链路验的是 <c>RdpGfxProgressiveTests.GoldenCaptureReplaysThroughRenderer</c>。
/// </summary>
public class RdpProgressiveUpgradeTests
{
    /// <summary>十个子带都给同一个值 —— 只关心 numBits 的形状时用它。</summary>
    private static RdpProgressivePixel.QuantTable Flat(int value) =>
        new(value, value, value, value, value, value, value, value, value, value);

    /// <summary>只有一个子带有 numBits,其余全 0。</summary>
    private static RdpProgressivePixel.QuantTable Only(RdpProgressivePixel.Band band, int value)
    {
        var builder = Flat(0);
        return band switch
        {
            RdpProgressivePixel.Band.HL1 => builder with { Hl1 = value },
            RdpProgressivePixel.Band.LH1 => builder with { Lh1 = value },
            RdpProgressivePixel.Band.HH1 => builder with { Hh1 = value },
            RdpProgressivePixel.Band.LL3 => builder with { Ll3 = value },
            _ => throw new ArgumentOutOfRangeException(nameof(band)),
        };
    }

    /// <summary>
    /// numBits 全零:一个位都不该读,系数原地不动,两个位流都算对齐。
    ///
    /// 这一条对应「这一遍的位深和上一遍一样」—— 服务器也可能发这种空 UPGRADE,
    /// 解成「什么都没补」比解成失败好。
    /// </summary>
    [Fact]
    public void AllZeroNumBitsTouchesNothing()
    {
        var coeffs = new short[RdpProgressivePixel.CoefficientCount];
        var sign = new short[RdpProgressivePixel.CoefficientCount];
        coeffs[100] = 7;
        sign[100] = 1;

        Assert.True(RdpProgressiveUpgrade.TryDecode(
            [], [], coeffs, sign, Flat(9), Flat(0), out var stats), stats.Note);

        Assert.Equal(0, stats.RawBits);
        Assert.Equal(0, stats.SrlBits);
        Assert.Equal("", stats.Note);
        Assert.Equal(7, coeffs[100]);
        Assert.Equal(1, sign[100]);
    }

    /// <summary>
    /// LL3 是唯一「无视 sign、整段走 RAW」的子带:81 个系数不论 sign 都给 1 位,
    /// 增量按 <c>1 &lt;&lt; shift</c> 加进去(<c>shift</c> 已经是「位深 − 1」,由调用方算)。
    ///
    /// 11 字节 = 88 位,用掉 81 位,剩 7 位正好在字节 padding 之内 —— 这是对齐判据
    /// 上界 8 的来源。
    /// </summary>
    [Fact]
    public void Ll3ReadsRawForEveryCoefficient()
    {
        var coeffs = new short[RdpProgressivePixel.CoefficientCount];
        var sign = new short[RdpProgressivePixel.CoefficientCount];
        var raw = new byte[11];
        Array.Fill(raw, (byte)0xFF);

        Assert.True(RdpProgressiveUpgrade.TryDecode(
            [], raw, coeffs, sign, Flat(5), Only(RdpProgressivePixel.Band.LL3, 1),
            out var stats), stats.Note);

        Assert.Equal(81, stats.RawBits);
        Assert.Equal("", stats.Note);

        // 1 << 5 = 32,LL3 的 81 个系数全都加了同一个量。
        for (var i = 4015; i < 4096; i++)
            Assert.Equal(32, coeffs[i]);

        // sign 对 LL3 不起作用,高频子带 numBits 是 0,一个都不该被动到。
        Assert.Equal(0, coeffs[0]);
        Assert.Equal(0, coeffs[3807]);
    }

    /// <summary>
    /// 前九个子带按 sign 分流:sign 为正从 RAW 读到正增量,sign 为负读到负增量,
    /// sign 为零改走 SRL,并把 SRL 读到的值写回 sign(下一遍它就走 RAW 了)。
    ///
    /// srl 的头三位 1 0 0 是手算的:kp=8 → k=1;'1' 表示剩余零个数不足 2^k,
    /// 再读 1 位得 nz=0,于是紧接着读一元码 —— 符号位 '0' 为正,numBits=1 直接给 +1。
    /// </summary>
    [Fact]
    public void SignDecidesRawOrSrl()
    {
        var coeffs = new short[RdpProgressivePixel.CoefficientCount];
        var sign = new short[RdpProgressivePixel.CoefficientCount];

        sign[0] = 5;
        sign[1] = -5;

        // 0xC0 = 1100 0000:前两个 "1" 位,正好给 sign[0]、sign[1] 各读一个。
        var raw = new[] { (byte)0xC0 };
        // 0x80 = 1 0 0 0 0000:前三位的用处见上面注释里的手算。
        var srl = new byte[8];
        srl[0] = 0x80;

        Assert.True(RdpProgressiveUpgrade.TryDecode(
            srl, raw, coeffs, sign, Flat(4), Only(RdpProgressivePixel.Band.HL1, 1),
            out var stats), stats.Note);

        Assert.Equal(2, stats.RawBits);

        // sign 非零的两个:符号保持,幅值来自 RAW,1 << 4 = 16。
        Assert.Equal(16, coeffs[0]);
        Assert.Equal(-16, coeffs[1]);
        Assert.Equal(5, sign[0]);
        Assert.Equal(-5, sign[1]);

        // sign 为零的第一个:走 SRL,读到 +1 并写回 sign。
        Assert.Equal(16, coeffs[2]);
        Assert.Equal(1, sign[2]);

        // 后面全是零游程,系数保持 0。
        Assert.Equal(0, coeffs[3]);
        Assert.Equal(0, sign[3]);
    }

    /// <summary>numBits 出现负数说明调用方把两遍的位深减反了 —— 直接判失败,别硬解。</summary>
    [Fact]
    public void NegativeNumBitsFails()
    {
        Assert.False(RdpProgressiveUpgrade.TryDecode(
            [], [], new short[RdpProgressivePixel.CoefficientCount],
            new short[RdpProgressivePixel.CoefficientCount],
            Flat(9), Flat(-1), out var stats));
        Assert.NotEqual("", stats.Note);
    }

    /// <summary>
    /// 位深表的三则运算:相加(这一遍的位深)、相减(要补的位数)、减一(位移)。
    /// 相减时任一子带为负就要整体失败 —— 参考实现的 <c>progressive_rfx_quant_sub</c> 同样返回 FALSE。
    /// </summary>
    [Fact]
    public void QuantTableArithmeticFollowsBitposRules()
    {
        var coarse = new RdpProgressivePixel.QuantTable(6, 6, 6, 7, 8, 8, 9, 9, 9, 10);
        var fine = new RdpProgressivePixel.QuantTable(0, 1, 1, 1, 1, 1, 1, 0, 0, 0);

        var bitPos = coarse.Plus(fine);
        Assert.Equal(6, bitPos.Ll3);
        Assert.Equal(7, bitPos.Hl3);
        Assert.Equal(9, bitPos.Hl2);
        Assert.Equal(9, bitPos.Hl1);
        Assert.Equal(10, bitPos.Hh1);

        // 位深 = 量化表 + 渐进表,位移 = 位深 − 1:这两条是「逆量化」和「精化」共用的。
        Assert.True(bitPos.TryMinusOne(out var shift));
        Assert.Equal(5, shift.Ll3);
        Assert.Equal(8, shift.Hl2);

        Assert.True(bitPos.TryMinus(coarse, out var numBits));
        Assert.Equal(1, numBits.Hl3);
        Assert.Equal(0, numBits.Hl1);
        Assert.Equal(0, numBits.Hh1);

        // 反着减(这一遍更粗)必须报错,不能当成 0。
        Assert.False(coarse.TryMinus(bitPos, out _));
    }
}
