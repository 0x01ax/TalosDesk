using System;
using System.Collections.Generic;

namespace TalosDesk.Rdp;

/// <summary>
/// RDP 8.0 bulk 解压(MS-RDPEGFX 3.1.9.1),只解压不压缩。
///
/// 为什么要它:服务端挂在 <c>Microsoft::Windows::RDS::Graphics</c> 通道上的每条报文,
/// 外面都套了一层 RDP_SEGMENTED_DATA(2.2.5.1),里面的字节是 RDP8 压缩过的。
/// 不解这一层,连 CAPS_CONFIRM 的版本号都读不出来。
///
/// 编码口径(3.1.9.1.2.4):
///   - 位流从每字节最高位开始读;
///   - 末字节的值 = 末尾没用上的位数,真正要解的位数 = (字节数-1)*8 - 末字节;
///   - 字面量:前缀 0 + 8 位;常用字面量走 11 开头的短码;
///   - 匹配:距离前缀 + 值位,距离 = 基准 + 值;距离 0 表示「后面有一段未编码字节」,
///     这时紧跟 15 位长度,然后对齐字节边界原样搬;
///   - 匹配后面的长度前缀是「一串 1 再一个 0」:1 的个数为 n 时读 n+1 位值,长度 = 2^(n+1) + 值;
///     前缀直接是 0 时长度就是 3。
///
/// 历史缓冲是个环。匹配的「距离」指往回多少个已输出字节,所以每输出一个字节都要记进去,
/// 包括未编码段搬过来的那些,也包括整段没压缩就发过来的报文数据(<see cref="Append"/>)。
///
/// 注意:历史是**跨报文连续**的。服务端把同一路 GFX 数据流一路压下来,后一条报文的匹配
/// 会指向前一条输出的内容 —— 所以同一个通道必须用同一个实例,不能每条报文 new 一个。
/// </summary>
public sealed class Rdp8BulkDecompressor
{
    /// <summary>最大回溯距离 2500000(规范给的上限)。</summary>
    private const int HistorySize = 2_500_000;

    /// <summary>单条报文解压后的上限,畸形数据不该把内存撑爆。</summary>
    private const int MaxOutput = 1 << 20;

    /// <summary>11 开头的短字面量码表:位长、前缀、对应的字节。</summary>
    private static readonly PrefixToken[] ShortLiterals =
    [
        new(5, 0b11000, 0x00), new(5, 0b11001, 0x01),
        new(6, 0b110100, 0x02), new(6, 0b110101, 0x03), new(6, 0b110110, 0xFF),
        new(7, 0b1101110, 0x04), new(7, 0b1101111, 0x05),
        new(7, 0b1110000, 0x06), new(7, 0b1110001, 0x07),
        new(7, 0b1110010, 0x08), new(7, 0b1110011, 0x09),
        new(7, 0b1110100, 0x0A), new(7, 0b1110101, 0x0B),
        new(7, 0b1110110, 0x3A), new(7, 0b1110111, 0x3B),
        new(7, 0b1111000, 0x3C), new(7, 0b1111001, 0x3D),
        new(7, 0b1111010, 0x3E), new(7, 0b1111011, 0x3F),
        new(7, 0b1111100, 0x40), new(7, 0b1111101, 0x80),
        new(8, 0b11111100, 0x0C), new(8, 0b11111101, 0x38),
        new(8, 0b11111110, 0x39), new(8, 0b11111111, 0x66),
    ];

    /// <summary>
    /// 距离前缀表:位长、前缀、距离基准、值位数。
    /// 基准和上一档的上界首尾相接(0-31、32-159、…),所以距离 = 基准 + 值。
    /// </summary>
    private static readonly PrefixToken[] MatchPrefixes =
    [
        new(5, 0b10001, 0, 5),
        new(5, 0b10010, 32, 7),
        new(5, 0b10011, 160, 9),
        new(5, 0b10100, 672, 10),
        new(5, 0b10101, 1696, 12),
        new(6, 0b101100, 5792, 14),
        new(6, 0b101101, 22176, 15),
        new(7, 0b1011100, 54944, 18),
        new(7, 0b1011101, 317088, 20),
        new(8, 0b10111100, 1365664, 20),
        new(8, 0b10111101, 2414240, 21),
    ];

    private readonly byte[] _history = new byte[HistorySize];
    private int _cursor;
    private int _emitted;

    /// <summary>最近一次失败的原因。探针期靠它分清楚是「口径不对」还是「数据不完整」。</summary>
    public string LastError { get; private set; } = "";

    /// <summary>
    /// 解一段压缩数据。<paramref name="compressed"/> 是 RDP8_BULK_ENCODED_DATA 里
    /// <c>data</c> 那部分 —— 不含前面那个 header 字节,含末尾那个「没用几位」的字节。
    /// </summary>
    public bool TryDecompress(ReadOnlySpan<byte> compressed, out byte[] output)
    {
        output = [];
        LastError = "";

        // 末字节是「末尾有几位没用上」,所以至少要 2 字节才可能装下东西。
        if (compressed.Length < 2)
            return Fail($"长度 {compressed.Length} 太短");

        var unusedBits = compressed[^1];
        if (unusedBits > 7)
            return Fail($"末字节 {unusedBits} 不是 0..7");

        var body = compressed[..^1];
        var totalBits = body.Length * 8 - unusedBits;
        if (totalBits <= 0)
            return Fail($"位数 {totalBits} 非正");

        var reader = new BitReader(body, totalBits);
        var result = new List<byte>(Math.Min(totalBits, MaxOutput));

        while (reader.Remaining > 0)
        {
            var before = result.Count;
            if (!TryReadToken(ref reader, result))
            {
                LastError += $" @bit{reader.Position} 已输出 {before} 字节";
                return false;
            }

            if (result.Count > MaxOutput)
                return Fail($"输出超过 {MaxOutput} 字节");
        }

        output = [.. result];
        return true;
    }

    /// <summary>
    /// 把一段已知明文记进历史环,不解压也不产出。给「整段未压缩」的报文用。
    ///
    /// 为什么要这个入口:RDP8 的历史是**整路已解出的字节流**,不区分哪一段压过、哪一段是
    /// 原样发的。服务端经常一条报文里混着两种段,后面来的压缩段会回溯到前面那段明文里的内容 ——
    /// 只把解压结果喂进历史,距离就会算成「超过已输出」,整条链从此错位。
    /// 实测:漏掉一条 104469 字节的未压缩报文后,下一条压缩报文立刻报
    /// 「距离 157063 超过已输出 91923」,而 91923 + 104469 刚好够。
    /// </summary>
    public void Append(ReadOnlySpan<byte> plain)
    {
        foreach (var value in plain)
            Push(value);
    }

    /// <summary>读一个 token,成功返回 true。位不够或碰到保留编码都算失败。</summary>
    private bool TryReadToken(ref BitReader reader, List<byte> output)
    {
        if (!reader.TryReadBit(out var first))
            return false;

        // 0 开头:普通字面量,再读 8 位就是那个字节。
        if (!first)
        {
            if (!reader.TryReadBits(8, out var literal))
                return false;

            Emit((byte)literal, output);
            return true;
        }

        // 1 开头:先看是不是「11」,短字面量;否则是「10」,匹配。
        if (!reader.TryReadBit(out var second))
            return false;

        if (!reader.TryReadBit(out var third))
            return false;

        if (second)
        {
            // 已经读掉 "11x",把这两位塞回去比对不方便,这里直接按第三位分流。
            return TryReadShortLiteral(ref reader, output, third);
        }

        return TryReadMatch(ref reader, output, third);
    }

    /// <summary>11 开头的短字面量。进来时已经读掉 "11"。</summary>
    private bool TryReadShortLiteral(ref BitReader reader, List<byte> output, bool first)
    {
        // 从第 3 位开始重建前缀:"11" + first + 后续位。
        var acc = 0b11;
        var len = 2;
        var bitValue = first;

        while (true)
        {
            acc = (acc << 1) | (bitValue ? 1 : 0);
            len++;

            for (var i = 0; i < ShortLiterals.Length; i++)
            {
                var token = ShortLiterals[i];
                if (token.Bits != len)
                    continue;

                if ((token.Prefix >> (token.Bits - len)) != acc)
                    continue;

                Emit((byte)token.Base, output);   // 短字面量表把字节值存在 Base 里
                return true;
            }

            // 还没有完整命中的码:得确认还有更长的码能接上,否则就是保留编码。
            var extendable = false;
            foreach (var token in ShortLiterals)
            {
                if (token.Bits > len && (token.Prefix >> (token.Bits - len)) == acc)
                {
                    extendable = true;
                    break;
                }
            }

            if (!extendable || !reader.TryReadBit(out bitValue))
                return false;
        }
    }

    /// <summary>10 开头的匹配:距离前缀 + 距离值 + 长度。进来时已经读掉 "10"。</summary>
    private bool TryReadMatch(ref BitReader reader, List<byte> output, bool first)
    {
        var acc = 0b10;
        var len = 2;
        var bitValue = first;
        PrefixToken hit = default;

        while (true)
        {
            acc = (acc << 1) | (bitValue ? 1 : 0);
            len++;

            var found = false;
            foreach (var token in MatchPrefixes)
            {
                if (token.Bits != len || (token.Prefix >> (token.Bits - len)) != acc)
                    continue;

                hit = token;
                found = true;
                break;
            }

            if (found)
                break;

            var extendable = false;
            foreach (var token in MatchPrefixes)
            {
                if (token.Bits > len && (token.Prefix >> (token.Bits - len)) == acc)
                {
                    extendable = true;
                    break;
                }
            }

            if (!extendable || !reader.TryReadBit(out bitValue))
                return false;
        }

        if (!reader.TryReadBits(hit.ValueBits, out var value))
            return false;

        var distance = hit.Base + (int)value;

        // 距离 0:后面是一段未编码字节。
        if (distance == 0)
            return TryReadUnencodedRun(ref reader, output);

        if (!TryReadLength(ref reader, out var length))
            return false;

        if (length <= 0 || distance > Math.Min(_emitted, HistorySize))
            return Fail($"距离 {distance} 超过已输出 {_emitted}");

        for (var i = 0; i < length; i++)
            Emit(Peek(distance), output);

        return true;
    }

    /// <summary>匹配长度前缀:「一串 1 再一个 0」,1 的个数决定读几位值。</summary>
    private static bool TryReadLength(ref BitReader reader, out int length)
    {
        length = 0;
        if (!reader.TryReadBit(out var bit))
            return false;

        if (!bit)
        {
            length = 3;   // 前缀 0
            return true;
        }

        var ones = 1;
        while (true)
        {
            if (!reader.TryReadBit(out bit))
                return false;

            if (!bit)
                break;

            ones++;
            if (ones > 14)
                return false;   // 规范最长到 111111111111110
        }

        if (!reader.TryReadBits(ones + 1, out var value))
            return false;

        length = (1 << (ones + 1)) + (int)value;
        return true;
    }

    /// <summary>未编码段:15 位长度 → 对齐字节 → 原样搬这么多个字节。</summary>
    private bool TryReadUnencodedRun(ref BitReader reader, List<byte> output)
    {
        if (!reader.TryReadBits(15, out var count))
            return false;

        reader.AlignToByte();

        if (reader.RemainingBytes < (int)count)
            return false;

        for (var i = 0; i < (int)count; i++)
            Emit(reader.ReadByteAtCursor(), output);

        return true;
    }

    /// <summary>记下失败原因并返回 false。</summary>
    private bool Fail(string why)
    {
        if (LastError.Length == 0)
            LastError = why;
        else
            LastError += ", " + why;

        return false;
    }

    /// <summary>往回第 <paramref name="distance"/> 个已输出字节(距离 1 = 上一个)。</summary>
    private byte Peek(int distance)
    {
        var index = _cursor - distance;
        if (index < 0)
            index += HistorySize;

        return _history[index];
    }

    /// <summary>输出一个字节:同时写结果和历史环。</summary>
    private void Emit(byte value, List<byte> output)
    {
        output.Add(value);
        Push(value);
    }

    /// <summary>只写历史环、不产出。解压和未压缩段共用同一条通路,历史才不会走岔。</summary>
    private void Push(byte value)
    {
        _history[_cursor] = value;
        _emitted++;

        if (++_cursor == HistorySize)
            _cursor = 0;
    }

    /// <summary>
    /// 前缀码表里的一项。短字面量用 <see cref="Base"/> 存字节值;
    /// 匹配码用它存距离基准,<see cref="ValueBits"/> 存距离值占几位。
    /// </summary>
    private readonly record struct PrefixToken(int Bits, int Prefix, int Base, int ValueBits = 0);

    /// <summary>MSB 优先的位读取器,越界一律返回 false 而不是抛异常。</summary>
    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly int _totalBits;
        private int _bit;

        public BitReader(ReadOnlySpan<byte> data, int totalBits)
        {
            _data = data;
            _totalBits = totalBits;
            _bit = 0;
        }

        public int Remaining => _totalBits - _bit;

        /// <summary>当前位位置(调试用)。</summary>
        public int Position => _bit;

        /// <summary>对齐之后还能整字节读多少字节。</summary>
        public int RemainingBytes => (_totalBits - _bit) / 8;

        public bool TryReadBit(out bool value)
        {
            value = false;
            if (_bit >= _totalBits)
                return false;

            value = (_data[_bit >> 3] & (0x80 >> (_bit & 7))) != 0;
            _bit++;
            return true;
        }

        public bool TryReadBits(int count, out uint value)
        {
            value = 0;
            if (count <= 0 || count > 32 || Remaining < count)
                return false;

            for (var i = 0; i < count; i++)
            {
                TryReadBit(out var bit);
                value = (value << 1) | (bit ? 1u : 0u);
            }

            return true;
        }

        public void AlignToByte() => _bit = (_bit + 7) & ~7;

        /// <summary>按字节直接取一个(未编码段专用),并把位指针向前挪一个字节。</summary>
        public byte ReadByteAtCursor()
        {
            var value = _data[_bit >> 3];
            _bit += 8;
            return value;
        }
    }
}
