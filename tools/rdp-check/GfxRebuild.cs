using System;
using System.Collections.Generic;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// RLGR1 编码 + 回放校验。
///
/// 这是「熵解码到底对不对」的**证伪实验**:把 <see cref="RdpRlgr1"/> 解出来的
/// 4096 个系数按参考实现重新编码一遍,再和服务端发来的那段字节逐字节比。
///
/// 三种结果,含义完全不同:
/// <list type="bullet">
/// <item>完全一致 —— 解出来的系数就是服务端编码的系数,解码器零偏差。</item>
/// <item>服务端是我们结果的前缀 —— 只差最后一个「尾部全零游程」没被编码。
///       参考解码器遇到位流用尽也是直接补零,所以系数依然是对的。</item>
/// <item>中间某个字节起不同 —— 解码器真的歪了,系数不可用。</item>
/// </list>
///
/// 编码逻辑逐条对齐 IronRDP 的 crates/ironrdp-graphics/src/rlgr.rs,
/// 包括「游程末尾那个值编的是幅值-1」和 kp/kr 的更新时机。
/// </summary>
internal static class GfxRebuild
{
    private const int KpMax = 80;
    private const int LsGr = 3;
    private const int UpGr = 4;
    private const int DnGr = 6;
    private const int UqGr = 3;
    private const int DqGr = 3;

    /// <summary>重新编码 <paramref name="coeffs"/> 得到的位流(末尾不足一字节补 0)。</summary>
    /// <param name="trailingRun">
    /// 末尾全是零时要不要把那段游程写出来。解码方知道要出 4096 个数,
    /// 所以服务端有可能直接省掉这段冗余 —— 这个开关就是为了验证这件事。
    /// </param>
    public static byte[] Encode(ReadOnlySpan<short> coeffs, bool trailingRun = true)
    {
        var bits = new BitWriter();
        var k = 1;
        var kr = 1;
        var kp = k << LsGr;
        var krp = kr << LsGr;

        var i = 0;
        while (i < coeffs.Length)
        {
            if (k != 0)
            {
                var val = coeffs[i++];
                var nz = 0;
                var runToEnd = false;

                // 数零。零一直数到输入末尾时,后面没有那个「非零值」——
                // RL 模式编的是「幅值-1」,编不出 0,所以这种情况只写游程。
                while (val == 0)
                {
                    nz++;
                    if (i < coeffs.Length)
                    {
                        val = coeffs[i++];
                    }
                    else
                    {
                        runToEnd = true;
                        break;
                    }
                }

                var runMax = 1 << k;
                if (runToEnd && !trailingRun)
                    return bits.ToArray();

                while (nz >= runMax)
                {
                    bits.WriteBit(false);
                    nz -= runMax;
                    kp = Math.Min(kp + UpGr, KpMax);
                    k = kp >> LsGr;
                    runMax = 1 << k;
                }

                bits.WriteBit(true);
                bits.WriteBits(k, (uint)nz);

                if (!runToEnd)
                {
                    var magnitude = (uint)Math.Abs((int)val);
                    bits.WriteBit(val < 0);
                    CodeGr(bits, ref krp, magnitude - 1);
                }

                kp = Math.Max(0, kp - DnGr);
                k = kp >> LsGr;
            }
            else
            {
                var val = coeffs[i++];
                var twoMagSign = Get2MagSign(val);
                CodeGr(bits, ref krp, twoMagSign);

                if (twoMagSign == 0)
                {
                    kp = Math.Min(kp + UqGr, KpMax);
                    k = kp >> LsGr;
                }
                else
                {
                    kp = Math.Max(0, kp - DqGr);
                    k = kp >> LsGr;
                }
            }
        }

        return bits.ToArray();
    }

    /// <summary>
    /// 把服务端那段字节和「按解出的系数重建的字节」比一遍。
    ///
    /// 比较规则不是「长度相等」而是「服务端以重建结果为前缀、多出来的全是 0」——
    /// 实测服务端会把长度凑到字节边界之外再多给一字节,那些字节就是全 0 的 padding,不影响内容。
    /// </summary>
    public static (Verdict Verdict, string Text) Compare(
        ReadOnlySpan<byte> server, ReadOnlySpan<short> coeffs, out byte[] rebuilt)
    {
        var withRun = Encode(coeffs, trailingRun: true);
        var noRun = Encode(coeffs, trailingRun: false);
        rebuilt = withRun;

        if (MatchesPadded(server, withRun))
        {
            return server.Length == withRun.Length
                ? (Verdict.Identical, "逐字节一致")
                : (Verdict.IdenticalPadded, $"逐字节一致,服务端尾部多 {server.Length - withRun.Length} 字节 0 padding");
        }

        if (MatchesPadded(server, noRun))
        {
            var extra = server.Length - noRun.Length;
            return (Verdict.IdenticalNoTrailingRun,
                $"逐字节一致(服务端省略了尾部全零游程,再多 {extra} 字节 0 padding)");
        }

        var common = Math.Min(server.Length, withRun.Length);
        for (var i = 0; i < common; i++)
        {
            if (server[i] != withRun[i])
                return (Verdict.Differ, $"第 {i} 字节起不同(服务端 0x{server[i]:X2} / 重建 0x{withRun[i]:X2})");
        }

        return (Verdict.Shorter, $"重建比服务端长 {withRun.Length - server.Length} 字节");
    }

    /// <summary>
    /// 服务端字节是否「以 <paramref name="mine"/> 为前缀、余下的字节全是 0」。
    /// 最后不足一字节的 0 padding 天然包含在这个规则里,不用单独处理。
    /// </summary>
    private static bool MatchesPadded(ReadOnlySpan<byte> server, ReadOnlySpan<byte> mine)
    {
        if (server.Length < mine.Length)
            return false;

        for (var i = 0; i < mine.Length; i++)
        {
            if (server[i] != mine[i])
                return false;
        }

        for (var i = mine.Length; i < server.Length; i++)
        {
            if (server[i] != 0)
                return false;
        }

        return true;
    }

    /// <summary>Golomb-Rice:写 vk 个 1、一个 0,再写 kr 位余数;并更新 krp。</summary>
    private static void CodeGr(BitWriter bits, ref int krp, uint value)
    {
        var kr = krp >> LsGr;
        var vk = value >> kr;

        for (var i = 0u; i < vk; i++)
            bits.WriteBit(true);
        bits.WriteBit(false);

        if (kr != 0)
            bits.WriteBits(kr, value & ((1u << kr) - 1));

        if (vk == 0)
            krp = Math.Max(0, krp - 2);
        else if (vk > 1)
            krp = Math.Min(krp + (int)vk, KpMax);
    }

    /// <summary>含符号的 2×幅值:正数 → 2|v|,负数 → 2|v|-1。</summary>
    private static uint Get2MagSign(short value) =>
        (uint)Math.Abs((int)value) * 2 - (value < 0 ? 1u : 0u);

    /// <summary>MSB 优先的位写入器;每次写完自动按字节补 0。</summary>
    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = new();
        private int _bit;

        public void WriteBit(bool one)
        {
            if (_bit == 0)
                _bytes.Add(0);
            if (one)
                _bytes[^1] |= (byte)(0x80 >> _bit);
            _bit = (_bit + 1) & 7;
        }

        public void WriteBits(int count, uint value)
        {
            for (var i = count - 1; i >= 0; i--)
                WriteBit(((value >> i) & 1) != 0);
        }

        public byte[] ToArray() => _bytes.ToArray();
    }
}

/// <summary>回放校验的结论。</summary>
internal enum Verdict
{
    /// <summary>逐字节相同(含尾部游程)—— 解码器零偏差。</summary>
    Identical,

    /// <summary>逐字节相同,但服务端省了尾部全零游程 —— 同样零偏差。</summary>
    IdenticalNoTrailingRun,

    /// <summary>逐字节相同,服务端尾部多出整字节的 0 padding。</summary>
    IdenticalPadded,

    /// <summary>服务端字节是重建结果的前缀。</summary>
    Prefix,

    /// <summary>重建比服务端还短 —— 不该发生。</summary>
    Shorter,

    /// <summary>中间就开始不同 —— 解码器歪了。</summary>
    Differ,
}
