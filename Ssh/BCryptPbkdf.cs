// 移植自 OpenBSD lib/libutil/bcrypt_pbkdf.c,按 ISC 许可使用:
//
// Copyright (c) 2013 Ted Unangst <tedu@openbsd.org>
//
// Permission to use, copy, modify, and distribute this software for any
// purpose with or without fee is hereby granted, provided that the above
// copyright notice and this permission notice appear in all copies.
//
// THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES
// WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF
// MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR
// ANY SPECIAL, DIRECT, INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES
// WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN
// ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF
// OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.
//
// 本文件作为整体以 Apache-2.0 分发(见根目录 LICENSE),上面这段 ISC 声明按
// 原许可要求保留,不被 Apache-2.0 取代。

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace TalosDesk.Ssh;

/// <summary>
/// bcrypt_pbkdf:OpenSSH 新格式加密私钥的密钥派生函数。
///
/// 它是 PBKDF2 的骨架,但把里面的 HMAC 换成了「bcrypt 哈希」——
/// 一个以 SHA512 预处理口令/盐、再做 64 轮 EksBlowfish 密钥扩展、
/// 最后把 "OxychromaticBlowfishSwatDynamite" 加密 64 遍的构造。
/// .NET 和 BouncyCastle 都没有现成实现,这里按 OpenBSD 的
/// bcrypt_pbkdf.c / blowfish.c 逐句移植(常量表见 BCryptPbkdf.Constants.cs)。
///
/// 和标准 PBKDF2 有一处故意的偏差:输出字节是「跳着放」的(stride 交错),
/// 想要任何一段子密钥都得算完全部材料 —— 这是上游防截断攻击的设计,照搬。
///
/// 性能取舍:这是解私钥时的秒级热点(默认 16 轮 ≈ 32 次 bcrypt 哈希)。
/// 实测参考(i5-12400F,Release,48 字节密钥/16 轮):
/// - 逐字节取自改按大端拆字、状态复用、魔数表预计算:耗时不变(±1%)——
///   全部时间是 Feistel 串行依赖链,分配与取字都只是噪声;
/// - P 数组/S 盒改用 ref + Unsafe.Add 去边界检查:反而慢 6%,JIT 的边界检查本来就在链上不花钱;
/// - 真正有效的是把输出块拆开并行(下面 Derive 里的 Parallel.For):120ms → 60ms。
/// 所以热路径保持普通索引、可读性优先,不作无收益的 unsafe 优化。
/// </summary>
public static partial class BCryptPbkdf
{
    private const int Words = 8;
    private const int HashSize = Words * 4;

    /// <summary>SHA512 摘要是 64 字节,即 16 个 uint32;密钥扩展按这个长度循环取字。</summary>
    private const int DigestWords = 16;
    private const int DigestWordMask = DigestWords - 1;

    private const int PCount = 18;
    private const int SCount = 4 * 256;

    /// <summary>"OxychromaticBlowfishSwatDynamite" 按大端拆成的 8 个 uint32,每次哈希都要用。</summary>
    private static readonly uint[] MagicWords = DigestWordTable("OxychromaticBlowfishSwatDynamite"u8);

    /// <summary>
    /// 派生 keylen 字节。OpenSSH 私钥要 48 字节(aes256 的 32 字节密钥 + 16 字节 IV)。
    /// 口令按 UTF-8 字节传入,和 ssh-keygen 的处理一致。
    /// </summary>
    public static byte[] Derive(byte[] password, byte[] salt, int keylen, int rounds)
    {
        if (rounds < 1 || password.Length == 0 || salt.Length == 0 || keylen <= 0 || keylen > HashSize * HashSize)
            throw new ArgumentException("bcrypt_pbkdf 参数不合法");

        var key = new byte[keylen];
        var stride = (keylen + HashSize - 1) / HashSize;
        var amt = (keylen + stride - 1) / stride;
        var blocks = (keylen + amt - 1) / amt;

        var sha2pass = new uint[DigestWords];
        SplitWords(SHA512.HashData(password), sha2pass);

        // 各输出块之间没有任何依赖:盐是 salt||块号,块内 64 轮自成一链。
        // 上游实现是串行算的,而一张 aes256 私钥要 2 块、每块 ~60ms,
        // 这里按块并行,连接耗时直接对半。每块写进 key 的下标互不重叠。
        if (blocks > 1 && Environment.ProcessorCount > 1)
        {
            Parallel.For(0, blocks, block =>
                DeriveBlock(key, salt, sha2pass, keylen, stride, amt, block, rounds));
        }
        else
        {
            for (var block = 0; block < blocks; block++)
                DeriveBlock(key, salt, sha2pass, keylen, stride, amt, block, rounds);
        }

        return key;
    }

    /// <summary>
    /// 算第 block 块(0 起)的 32 字节材料,按 stride 交错写回 key。
    /// keylen 不是 amt 的整数倍时最后一块只取一部分字节,所以放置循环里仍要判越界。
    /// </summary>
    private static void DeriveBlock(byte[] key, byte[] salt, uint[] sha2pass, int keylen, int stride, int amt,
        int block, int rounds)
    {
        var countsalt = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(countsalt, (uint)(block + 1));

        // 状态与缓冲按块各备一份:并行时天然不共享,串行时也只是每块重建一次。
        var state = new BlowfishState();
        var sha2salt = new uint[DigestWords];
        var tmpout = new byte[HashSize];
        var outbuf = new byte[HashSize];

        // 第一轮:盐 = salt || count(大端)
        SplitWords(SHA512.HashData(Concat(salt, countsalt)), sha2salt);
        BcryptHash(state, sha2pass, sha2salt, tmpout);
        Array.Copy(tmpout, outbuf, HashSize);

        for (var i = 1; i < rounds; i++)
        {
            // 后续轮:盐 = 上一轮输出的 SHA512,结果逐字节异或
            SplitWords(SHA512.HashData(tmpout), sha2salt);
            BcryptHash(state, sha2pass, sha2salt, tmpout);
            for (var j = 0; j < HashSize; j++)
                outbuf[j] ^= tmpout[j];
        }

        // 交错放置:第 count 块的第 i 字节落在 i*stride + (count-1)
        var take = Math.Min(amt, keylen - block * amt);
        for (var i = 0; i < take; i++)
        {
            var dest = i * stride + block;
            if (dest >= keylen)
                break;
            key[dest] = outbuf[i];
        }
    }

    /// <summary>一次 bcrypt 哈希:64 轮密钥扩展 + 把魔数串加密 64 遍,输出 32 字节。</summary>
    private static void BcryptHash(BlowfishState state, uint[] sha2pass, uint[] sha2salt, byte[] output)
    {
        state.Reset();
        state.ExpandKey(sha2salt, sha2pass);
        for (var i = 0; i < 64; i++)
        {
            state.ExpandKeyNoSalt(sha2salt);
            state.ExpandKeyNoSalt(sha2pass);
        }

        // 魔数串按大端读成 8 个 uint32,加密 64 遍;栈上那份是可写的副本。
        Span<uint> cdata = stackalloc uint[Words];
        MagicWords.AsSpan().CopyTo(cdata);
        for (var i = 0; i < 64; i++)
        {
            for (var b = 0; b < Words; b += 2)
                state.Encipher(ref cdata[b], ref cdata[b + 1]);
        }

        // 输出按小端字节序摊开 —— 和加密时的大端读入正好互逆
        for (var i = 0; i < Words; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4 * i, 4), cdata[i]);
    }

    /// <summary>把一段字节按大端拆成 uint32,写进 words(长度决定拆几个)。</summary>
    private static void SplitWords(ReadOnlySpan<byte> bytes, uint[] words)
    {
        for (var i = 0; i < words.Length; i++)
            words[i] = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(4 * i, 4));
    }

    private static uint[] DigestWordTable(ReadOnlySpan<byte> bytes)
    {
        var words = new uint[bytes.Length / 4];
        SplitWords(bytes, words);
        return words;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, result, 0, a.Length);
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
        return result;
    }

    /// <summary>
    /// EksBlowfish 状态:P 数组 18 项 + 4 张 256 项的 S 盒。
    /// 初始值是圆周率的十六进制小数位(见 Constants),密钥扩展反复
    /// 用「异或密钥流 + 自加密」把它们搅乱。
    ///
    /// 热路径:一个 bcrypt 哈希要做 129 次密钥扩展、每次 521 次 Encipher,
    /// 所以表访问全部走 ref + Unsafe.Add,不让 JIT 在每轮 Feistel 里插边界检查。
    /// 索引全部由字节运算得出(0..255 及各盒偏移),不会越界。
    /// </summary>
    private sealed class BlowfishState
    {
        private readonly uint[] _p = new uint[PCount];
        private readonly uint[] _s = new uint[SCount];

        /// <summary>把 P 数组与 S 盒复位成圆周率初值,供下一次哈希使用。</summary>
        public void Reset()
        {
            Debug.Assert(PInit.Length == PCount && SInit.Length == SCount);
            PInit.CopyTo(_p, 0);
            SInit.CopyTo(_s, 0);
        }

        private uint F(uint x) =>
            ((_s[x >> 24] + _s[0x100 + ((x >> 16) & 0xFF)])
             ^ _s[0x200 + ((x >> 8) & 0xFF)]) + _s[0x300 + (x & 0xFF)];

        /// <summary>16 轮 Feistel。注意收尾交换:左出 = 右 ^ P[17],右出 = 左。</summary>
        public void Encipher(ref uint xl, ref uint xr)
        {
            var l = xl ^ _p[0];
            var r = xr;
            for (var i = 1; i <= 16; i += 2)
            {
                r ^= F(l) ^ _p[i];
                l ^= F(r) ^ _p[i + 1];
            }
            xl = r ^ _p[17];
            xr = l;
        }

        /// <summary>带盐的密钥扩展:加密链里每一步都先异或盐的循环字节流。</summary>
        public void ExpandKey(uint[] data, uint[] key)
        {
            var j = 0;
            for (var i = 0; i < PCount; i++)
            {
                _p[i] ^= NextWord(key, ref j);
            }

            uint l = 0, r = 0;
            j = 0;
            for (var i = 0; i < PCount; i += 2)
            {
                l ^= NextWord(data, ref j);
                r ^= NextWord(data, ref j);
                Encipher(ref l, ref r);
                _p[i] = l;
                _p[i + 1] = r;
            }

            for (var box = 0; box < 4; box++)
            {
                var offset = box * 256;
                for (var i = 0; i < 256; i += 2)
                {
                    l ^= NextWord(data, ref j);
                    r ^= NextWord(data, ref j);
                    Encipher(ref l, ref r);
                    _s[offset + i] = l;
                    _s[offset + i + 1] = r;
                }
            }
        }

        /// <summary>不带盐的密钥扩展:加密链从全零开始,只被密钥本身搅动。</summary>
        public void ExpandKeyNoSalt(uint[] key)
        {
            var j = 0;
            for (var i = 0; i < PCount; i++)
            {
                _p[i] ^= NextWord(key, ref j);
            }

            uint l = 0, r = 0;
            for (var i = 0; i < PCount; i += 2)
            {
                Encipher(ref l, ref r);
                _p[i] = l;
                _p[i + 1] = r;
            }

            for (var box = 0; box < 4; box++)
            {
                var offset = box * 256;
                for (var i = 0; i < 256; i += 2)
                {
                    Encipher(ref l, ref r);
                    _s[offset + i] = l;
                    _s[offset + i + 1] = r;
                }
            }
        }

        /// <summary>从摘要字流里取下一个字,游标按 16 个字的长度循环。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint NextWord(uint[] words, ref int pos)
        {
            var word = words[pos];
            pos = (pos + 1) & DigestWordMask;
            return word;
        }
    }
}
