using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TalosDesk.Ssh;

/// <summary>
/// 把 <see cref="Umac"/> 包成 SSH 的 ISshMac。SSH 里 nonce = 包序号写成 8 字节大端
/// (对齐 mac.c 的 put_u64(nonce, seqno)),MAC 覆盖的消息区由传输层按 classic/ETM 分帧决定,
/// 与 HMAC 拿到的是同一段 data —— 区别只在于序号进 nonce 而非拼进消息头。
/// *-etm@openssh.com 与基础算法密钥/标签完全一致,剥后缀照基础名建。
/// </summary>
internal sealed class UmacMac : ISshMac
{
    private readonly Umac _umac;

    public UmacMac(string name, byte[] key)
    {
        // umac 的基础名自带 @openssh.com:"-etm@openssh.com" 变体只多一个 "-etm" 中缀,
        // 剥掉它保留域名,才能落回 "umac-64@openssh.com"/"umac-128@openssh.com" 这两个基础名。
        var baseName = name.Replace("-etm@openssh.com", "@openssh.com");
        var tagLen = baseName switch
        {
            "umac-64@openssh.com" => 8,
            "umac-128@openssh.com" => 16,
            _ => throw new NotSupportedException($"不支持的 MAC: {name}"),
        };
        _umac = new Umac(tagLen, key);
        Size = tagLen;
    }

    public int Size { get; }

    public byte[] Compute(uint sequence, byte[] data, int offset, int count)
    {
        Span<byte> nonce = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(nonce, sequence);   // 高 4 字节恒为 0
        return _umac.Compute(data.AsSpan(offset, count), nonce);
    }
}


/// <summary>
/// UMAC(RFC 4285)—— 逐字节对齐 OpenSSH 的 umac.c / mac.c,用于
/// umac-64@openssh.com / umac-128@openssh.com(及 *-etm 变体,分帧由传输层负责,这里照基础名算)。
///
/// 结构 = 多流 UHASH(NH → 多项式 → 内积)再与一个 AES 伪随机函数(PDF)按 nonce 异或。
/// OpenSSH 里 STREAMS = 标签字节数 / 4(umac-64 为 2 流、umac-128 为 4 流),
/// NH 每次最多处理 1024 字节(L1_KEY_LEN),超过则把每个 NH 结果喂进 mod 2^64-59 的多项式累加。
///
/// 密钥一律按大端语义读(KDF 输出字节直读为 BE,等价于参考实现在小端机上对密钥做 endian_convert);
/// 而 NH 的消息数据按小端读(RFC 4418 §5.2.1 先对数据 ENDIAN-SWAP 再按 BE 解释,合起来就是直接按 LE 读原始字节)。
/// 密钥由外部 16 字节经 AES-CTR 型 KDF 扩展。
/// </summary>
internal sealed class Umac
{
    private const int KeyLen = 16;        // 外部密钥固定 16 字节(umac-64/128 都是)
    private const int Block = 16;         // AES 分组
    private const int L1KeyLen = 1024;    // NH 单次最大处理字节数
    private const int L1Pad = 32;         // NH 分块边界
    private const int L1KeyShift = 16;    // 流之间 NH 密钥的 Toeplitz 偏移
    private const ulong P64 = 0xFFFFFFFFFFFFFFC5UL; // 2^64 - 59
    private const ulong P36 = 0x0000000FFFFFFFFBUL;  // 2^36 - 5
    private const ulong M36 = 0x0000000FFFFFFFFFUL;  // 低 36 位掩码

    private readonly int _streams;
    private readonly int _tagLen;
    private readonly uint[] _nhKey;       // 大端 uint32,长度 L1_KEY_LEN/4 + (STREAMS-1)*4
    private readonly ulong[] _polyKey;    // 每流一个 mod 2^64-59 域密钥
    private readonly ulong[] _ipKey;      // 每流 4 个大端 36 位密钥
    private readonly uint[] _ipTrans;     // 每流一个平移常数
    private readonly byte[] _pdfKey;      // PDF 用的 16 字节 AES 密钥

    public Umac(int tagLenBytes, byte[] key)
    {
        if (tagLenBytes is not (4 or 8 or 12 or 16))
            throw new NotSupportedException($"不支持的 UMAC 标签长度: {tagLenBytes}");
        if (key.Length != KeyLen)
            throw new NotSupportedException($"UMAC 外部密钥应为 {KeyLen} 字节,收到 {key.Length}");

        _tagLen = tagLenBytes;
        _streams = tagLenBytes / 4;

        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();

        var prf = key;   // 外部密钥即 KDF 主密钥

        // NH 密钥(index 1)
        var nh = Kdf(enc, prf, 1, L1KeyLen + L1KeyShift * (_streams - 1));
        _nhKey = new uint[nh.Length / 4];
        for (var i = 0; i < _nhKey.Length; i++)
            _nhKey[i] = BinaryPrimitives.ReadUInt32BigEndian(nh.AsSpan(i * 4));

        // 多项式密钥(index 2):每流取 buf[24*i .. +8],大端 64 位,再掩进特殊域
        var buf = Kdf(enc, prf, 2, (8 * _streams + 4) * 8);
        _polyKey = new ulong[_streams];
        for (var i = 0; i < _streams; i++)
            _polyKey[i] = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(24 * i))
                          & ((0x01ffffffUL << 32) | 0x01ffffffUL);

        // 内积密钥(index 3):每流 4 个大端 64 位,mod p36。
        // 对齐 uhash_init:流 i 的 4 个密钥取自 buf 字 (8*i+4 .. 8*i+7),不是扁平的 4*i。
        buf = Kdf(enc, prf, 3, (8 * _streams + 4) * 8);
        _ipKey = new ulong[_streams * 4];
        for (var s = 0; s < _streams; s++)
            for (var j = 0; j < 4; j++)
                _ipKey[s * 4 + j] =
                    BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan((8 * s + 4 + j) * 8)) % P36;

        // 内积平移(index 4):每流一个大端 32 位
        var tr = Kdf(enc, prf, 4, _streams * 4);
        _ipTrans = new uint[_streams];
        for (var i = 0; i < _streams; i++)
            _ipTrans[i] = BinaryPrimitives.ReadUInt32BigEndian(tr.AsSpan(i * 4));

        // PDF 密钥:用 index 0 流派生 16 字节,再作为独立 AES 密钥
        _pdfKey = Kdf(enc, prf, 0, 16);
    }

    /// <summary>对整段消息算 UMAC 标签;nonce 为 8 字节(SSH 里是包序号的大端 64 位)。</summary>
    public byte[] Compute(ReadOnlySpan<byte> msg, ReadOnlySpan<byte> nonce)
    {
        Span<ulong> nhRes = stackalloc ulong[_streams];
        var hash = new byte[_streams * 4];

        if (msg.Length <= L1KeyLen)
        {
            Nh(msg, nhRes);
            for (var s = 0; s < _streams; s++)
            {
                var t = IpAux(0, s * 4, nhRes[s]);
                WriteI32(hash, s, ReduceP36(t) ^ _ipTrans[s]);
            }
        }
        else
        {
            Span<ulong> poly = stackalloc ulong[_streams];
            poly.Fill(1);   // 多项式哈希预先注入一个非零字
            var pos = 0;
            while (msg.Length - pos >= L1KeyLen)
            {
                Nh(msg.Slice(pos, L1KeyLen), nhRes);
                PolyHash(nhRes, poly);
                pos += L1KeyLen;
            }

            if (msg.Length - pos > 0)
            {
                Nh(msg.Slice(pos), nhRes);
                PolyHash(nhRes, poly);
            }

            for (var s = 0; s < _streams; s++)
            {
                if (poly[s] >= P64)
                    poly[s] -= P64;
                var t = IpAux(0, s * 4, poly[s]);
                WriteI32(hash, s, ReduceP36(t) ^ _ipTrans[s]);
            }
        }

        // PDF:把 UHASH 结果按 nonce 做一次性掩码(SSH 每包 nonce 都变,直接现算不缓存)。
        // 对齐 umac.c pdf_gen_xor:LOW_BIT_MASK = (4→3, 8→1, 12/16→0);
        // AES 输入块 = nonce[0..8](末字节清掉低位掩码位)‖ 8 字节零。
        // 4/8 字节标签按 nonce 低位在 16 字节缓存里选半块对齐(与 OpenSSH 的缓存复用等价);
        // 12/16 字节标签直接异或缓存前 _tagLen 字节。
        int lowBitMask = _tagLen switch { 4 => 3, 8 => 1, _ => 0 };
        var block = new byte[Block];
        nonce[..8].CopyTo(block);
        block[7] = (byte)(nonce[7] & (byte)~lowBitMask);
        using var aes = Aes.Create();
        aes.Key = _pdfKey;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();
        var pad = new byte[Block];
        enc.TransformBlock(block, 0, Block, pad, 0);

        int offset;
        int len;
        if (lowBitMask != 0)
        {
            var ndx = nonce[7] & lowBitMask;   // 4 字节:0..3,8 字节:0..1
            offset = ndx * _tagLen;
            len = _tagLen;
        }
        else
        {
            offset = 0;
            len = _tagLen;
        }

        for (var i = 0; i < len; i++)
            hash[i] ^= pad[offset + i];

        return hash;
    }

    // NH:一次最多 1024 字节。尾部不足 32 字节的倍数用 0 补齐参与哈希,但"位数"只按真实字节数计。
    private void Nh(ReadOnlySpan<byte> msg, Span<ulong> result)
    {
        var nhLen = msg.Length == 0
            ? L1Pad
            : (msg.Length + (L1Pad - 1)) & ~(L1Pad - 1);
        var padded = new byte[nhLen];
        msg.CopyTo(padded.AsSpan(0, msg.Length));
        var blocks = nhLen / L1Pad;
        var nbits = (ulong)(msg.Length * 8);

        for (var s = 0; s < _streams; s++)
        {
            var acc = nbits;
            for (var b = 0; b < blocks; b++)
            {
                var kb = s * (L1KeyShift / 4) + b * 8;
                var db = b * 8;
                acc += Mul((uint)Read32(padded, db + 0) + _nhKey[kb + 0],
                           (uint)Read32(padded, db + 4) + _nhKey[kb + 4]);
                acc += Mul((uint)Read32(padded, db + 1) + _nhKey[kb + 1],
                           (uint)Read32(padded, db + 5) + _nhKey[kb + 5]);
                acc += Mul((uint)Read32(padded, db + 2) + _nhKey[kb + 2],
                           (uint)Read32(padded, db + 6) + _nhKey[kb + 6]);
                acc += Mul((uint)Read32(padded, db + 3) + _nhKey[kb + 3],
                           (uint)Read32(padded, db + 7) + _nhKey[kb + 7]);
            }

            result[s] = acc;
        }
    }

    // 把每流 NH 的两个 32 位大端字拼成 64 位值,喂进 mod 2^64-59 的多项式(Horner)。
    private void PolyHash(ReadOnlySpan<ulong> nhRes, Span<ulong> poly)
    {
        for (var s = 0; s < poly.Length; s++)
        {
            var data = nhRes[s];
            if ((uint)(data >> 32) == 0xFFFFFFFFu)
            {
                poly[s] = Poly64(poly[s], s, P64 - 1);
                poly[s] = Poly64(poly[s], s, data - 59);
            }
            else
            {
                poly[s] = Poly64(poly[s], s, data);
            }
        }
    }

    // 对齐 umac.c poly64:cur*key + data (mod 2^64-59),分 32 位半字做乘,溢出用 *59 回卷。
    private ulong Poly64(ulong cur, int stream, ulong data)
    {
        var key = _polyKey[stream];
        uint keyHi = (uint)(key >> 32), keyLo = (uint)key;
        uint curHi = (uint)(cur >> 32), curLo = (uint)cur;
        var x = Mul(keyHi, curLo) + Mul(curHi, keyLo);
        uint xLo = (uint)x, xHi = (uint)(x >> 32);

        var res = (Mul(keyHi, curHi) + xHi) * 59 + Mul(keyLo, curLo);
        var t = (ulong)xLo << 32;
        res += t;
        if (res < t)
            res += 59;
        res += data;
        if (res < data)
            res += 59;
        return res;
    }

    private ulong IpAux(ulong acc, int kpOff, ulong data)
    {
        acc += _ipKey[kpOff + 0] * (data >> 48 & 0xFFFF);
        acc += _ipKey[kpOff + 1] * (data >> 32 & 0xFFFF);
        acc += _ipKey[kpOff + 2] * (data >> 16 & 0xFFFF);
        acc += _ipKey[kpOff + 3] * (data & 0xFFFF);
        return acc;
    }

    private static uint ReduceP36(ulong t)
    {
        var ret = (t & M36) + 5 * (t >> 36);
        if (ret >= P36)
            ret -= P36;
        return (uint)ret;
    }

    private static uint Read32(byte[] b, int wordIndex) =>
        BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(wordIndex * 4));

    private static void WriteI32(byte[] b, int wordIndex, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(wordIndex * 4), value);

    private static ulong Mul(uint a, uint b) => (ulong)a * b;

    // UMAC 的 KDF:用 AES-ECB 出一个按大端计数自增的密钥流。初始块 = 全零 ‖ ndx(第 7 字节) ‖ ... ‖ i(第 15 字节,从 1 起)。
    private static byte[] Kdf(ICryptoTransform enc, byte[] key, byte ndx, int nbytes)
    {
        var outp = new byte[nbytes];
        var inBlk = new byte[Block];
        inBlk[7] = ndx;
        var dst = 0;
        byte counter = 1;
        while (nbytes >= Block)
        {
            inBlk[15] = counter++;
            enc.TransformBlock(inBlk, 0, Block, outp, dst);
            dst += Block;
            nbytes -= Block;
        }

        if (nbytes > 0)
        {
            inBlk[15] = counter;
            var tmp = new byte[Block];
            enc.TransformBlock(inBlk, 0, Block, tmp, 0);
            Buffer.BlockCopy(tmp, 0, outp, dst, nbytes);
        }

        return outp;
    }
}
