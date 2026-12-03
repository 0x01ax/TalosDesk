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

using System.IO;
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
/// </summary>
public static partial class BCryptPbkdf
{
    private const int Words = 8;
    private const int HashSize = Words * 4;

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

        var sha2pass = SHA512.HashData(password);
        var tmpout = new byte[HashSize];
        var outbuf = new byte[HashSize];
        var countsalt = new byte[4];
        var remaining = keylen;

        for (uint count = 1; remaining > 0; count++)
        {
            countsalt[0] = (byte)(count >> 24);
            countsalt[1] = (byte)(count >> 16);
            countsalt[2] = (byte)(count >> 8);
            countsalt[3] = (byte)count;

            // 第一轮:盐 = salt || count(大端)
            var sha2salt = SHA512.HashData(Concat(salt, countsalt));
            BcryptHash(sha2pass, sha2salt, tmpout);
            Array.Copy(tmpout, outbuf, HashSize);

            for (var i = 1; i < rounds; i++)
            {
                // 后续轮:盐 = 上一轮输出的 SHA512,结果逐字节异或
                sha2salt = SHA512.HashData(tmpout);
                BcryptHash(sha2pass, sha2salt, tmpout);
                for (var j = 0; j < HashSize; j++)
                    outbuf[j] ^= tmpout[j];
            }

            // 交错放置:第 count 块的第 i 字节落在 i*stride + (count-1)
            var take = Math.Min(amt, remaining);
            for (var i = 0; i < take; i++)
            {
                var dest = i * stride + (count - 1);
                if (dest >= keylen)
                    break;
                key[dest] = outbuf[i];
            }
            remaining -= take;
        }

        return key;
    }

    /// <summary>一次 bcrypt 哈希:64 轮密钥扩展 + 把魔数串加密 64 遍,输出 32 字节。</summary>
    private static void BcryptHash(byte[] sha2pass, byte[] sha2salt, byte[] output)
    {
        var state = new BlowfishState();
        state.ExpandKey(sha2salt, sha2pass);
        for (var i = 0; i < 64; i++)
        {
            state.ExpandKeyNoSalt(sha2salt);
            state.ExpandKeyNoSalt(sha2pass);
        }

        // "OxychromaticBlowfishSwatDynamite" 恰好 32 字节,按大端读成 8 个 uint32
        var cdata = new uint[Words];
        var magic = "OxychromaticBlowfishSwatDynamite"u8;
        var pos = 0;
        for (var i = 0; i < Words; i++)
            cdata[i] = Stream2Word(magic, ref pos);

        for (var i = 0; i < 64; i++)
        {
            for (var b = 0; b < Words; b += 2)
                state.Encipher(ref cdata[b], ref cdata[b + 1]);
        }

        // 输出按小端字节序摊开 —— 和加密时的大端读入正好互逆
        for (var i = 0; i < Words; i++)
        {
            output[4 * i + 0] = (byte)cdata[i];
            output[4 * i + 1] = (byte)(cdata[i] >> 8);
            output[4 * i + 2] = (byte)(cdata[i] >> 16);
            output[4 * i + 3] = (byte)(cdata[i] >> 24);
        }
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
    /// </summary>
    private sealed class BlowfishState
    {
        private readonly uint[] _p = (uint[])PInit.Clone();
        private readonly uint[] _s = (uint[])SInit.Clone();

        private uint F(uint x) =>
            ((_s[x >> 24] + _s[0x100 + ((x >> 16) & 0xFF)]) ^ _s[0x200 + ((x >> 8) & 0xFF)]) + _s[0x300 + (x & 0xFF)];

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
        public void ExpandKey(byte[] data, byte[] key)
        {
            var j = 0;
            for (var i = 0; i < 18; i++)
                _p[i] ^= Stream2Word(key, ref j);

            uint l = 0, r = 0;
            j = 0;
            for (var i = 0; i < 18; i += 2)
            {
                l ^= Stream2Word(data, ref j);
                r ^= Stream2Word(data, ref j);
                Encipher(ref l, ref r);
                _p[i] = l;
                _p[i + 1] = r;
            }

            for (var box = 0; box < 4; box++)
            {
                for (var k = 0; k < 256; k += 2)
                {
                    l ^= Stream2Word(data, ref j);
                    r ^= Stream2Word(data, ref j);
                    Encipher(ref l, ref r);
                    _s[box * 256 + k] = l;
                    _s[box * 256 + k + 1] = r;
                }
            }
        }

        /// <summary>不带盐的密钥扩展:加密链从全零开始,只被密钥本身搅动。</summary>
        public void ExpandKeyNoSalt(byte[] key)
        {
            var j = 0;
            for (var i = 0; i < 18; i++)
                _p[i] ^= Stream2Word(key, ref j);

            uint l = 0, r = 0;
            for (var i = 0; i < 18; i += 2)
            {
                Encipher(ref l, ref r);
                _p[i] = l;
                _p[i + 1] = r;
            }

            for (var box = 0; box < 4; box++)
            {
                for (var k = 0; k < 256; k += 2)
                {
                    Encipher(ref l, ref r);
                    _s[box * 256 + k] = l;
                    _s[box * 256 + k + 1] = r;
                }
            }
        }
    }

    /// <summary>从循环字节流里读 4 字节拼成大端 uint32,游标跨调用保持。</summary>
    private static uint Stream2Word(ReadOnlySpan<byte> data, ref int pos)
    {
        uint word = 0;
        for (var i = 0; i < 4; i++)
        {
            if (pos >= data.Length)
                pos = 0;
            word = (word << 8) | data[pos++];
        }
        return word;
    }
}