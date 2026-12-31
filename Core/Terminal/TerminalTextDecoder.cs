using System.Text;

namespace TalosDesk.Terminal;

/// <summary>
/// 终端字节流的有状态文本解码:默认 UTF-8;遇到明确不符合 UTF-8、但连续符合 GBK 双字节规则
/// 的中文输出(如华为 VRP / 部分旧网络设备按 GBK 吐中文地址集名)时切到 GB18030(GBK 超集)并锁定到本次会话。
///
/// 【为什么不直接整段回退】
/// 会话流是按包到达的,单包可能是半截多字节字符,也可能是纯英文提示符;按包各猜各的编码会把同一段中文
/// 拆成两种编码。因此 UTF-8 模式下把末尾不完整序列暂存到下一次,确认是 GBK 双字节流后再锁定,
/// 锁定后由有状态 GBK Decoder 接管跨包边界;Reset 时恢复 UTF-8 供重连/换会话复用。
/// </summary>
internal sealed class TerminalTextDecoder
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    // 必须在同一段初始化里先注册 Provider 再取编码:字段初始化器先于静态构造函数体执行,
    // 分开写会在其它测试先触发本类型初始化时抛 NotSupportedException(54936)。
    private static readonly Lazy<Encoding> GbkLazy = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // GB18030 的双字节区与 GBK 完全同码,同时兼容少见的四字节扩展。
        return Encoding.GetEncoding(54936);
    });
    private static Encoding Gbk => GbkLazy.Value;

    private Decoder _gbkDecoder = Gbk.GetDecoder();
    private readonly List<byte> _carry = new(4);
    private bool _gbkMode;
    // 刚回退解出过 GBK 汉字:紧跟其后的 GBK 双字节对若恰好也满足 UTF-8 双字节(如 C7 BD),
    // 不再当拉丁/西里尔怪字解出,优先按 GBK 汉字处理;遇到 ASCII 或真正的 3/4 字节 UTF-8 即解除。
    private bool _recentGbkFallback;

    /// <summary>当前是否已切到 GBK 显示模式(诊断与测试只读)。</summary>
    public bool IsGbkMode => _gbkMode;

    public void Reset()
    {
        _gbkMode = false;
        _recentGbkFallback = false;
        _carry.Clear();
        _gbkDecoder.Reset();
    }

    private static bool IsGbkPair(byte lead, byte trail) =>
        lead is >= 0x81 and <= 0xFE && trail is >= 0x40 and <= 0xFE && trail != 0x7F;

    /// <summary>
    /// 把一段字节解码成字符写进 output,返回写入的字符数。
    /// output 容量至少为 bytes.Length + 16 即可(所有分支每字节产出的字符数都不超过 1)。
    /// </summary>
    public int Decode(ReadOnlySpan<byte> bytes, Span<char> output)
    {
        if (_gbkMode)
            return _gbkDecoder.GetChars(bytes, output, flush: false);

        if (_carry.Count == 0)
            return DecodeUtf8(bytes, output);

        var combined = new byte[_carry.Count + bytes.Length];
        _carry.CopyTo(combined, 0);
        bytes.CopyTo(combined.AsSpan(_carry.Count));
        _carry.Clear();
        return DecodeUtf8(combined, output);
    }

    private int DecodeUtf8(ReadOnlySpan<byte> buf, Span<char> output)
    {
        var written = 0;
        var start = 0;
        var pos = 0;

        while (pos < buf.Length)
        {
            if (buf[pos] < 0x80)
            {
                _recentGbkFallback = false;
                pos++;
                continue;
            }

            var (len, minSecond, maxSecond) = LeadInfo(buf[pos]);
            var status = Inspect(buf, pos, len, minSecond, maxSecond);
            if (status == Utf8Status.IncompleteTail)
            {
                // 末尾半截 UTF-8 留到下一次;前面已确认完整的段落直接解码,不留进 _utf8 内部状态。
                written += Utf8.GetChars(buf[start..pos], output[written..]);
                for (var i = pos; i < buf.Length; i++)
                    _carry.Add(buf[i]);
                return written;
            }

            if (status == Utf8Status.Complete)
            {
                if (len == 2 && _recentGbkFallback && IsGbkPair(buf[pos], buf[pos + 1]))
                {
                    written += Utf8.GetChars(buf[start..pos], output[written..]);
                    written += Gbk.GetChars(buf.Slice(pos, 2), output[written..]);
                    pos += 2;
                    start = pos;
                    continue;
                }

                if (len >= 3)
                    _recentGbkFallback = false;
                pos += len;
                continue;
            }

            var gbkPairs = CountGbkPairs(buf, pos);
            if (gbkPairs >= 2)
            {
                // 至少连续两个汉字的双字节序列:基本可断定对端这段输出是 GBK,锁定避免同段汉字被拆成拉丁字符。
                _gbkMode = true;
                written += Utf8.GetChars(buf[start..pos], output[written..]);
                written += _gbkDecoder.GetChars(buf[pos..], output[written..], flush: false);
                return written;
            }

            if (pos + 1 == buf.Length && buf[pos] is >= 0x81 and <= 0xFE)
            {
                // 疑似 GBK 首字节卡在包尾:先存起来等下一包首/尾字节,别急着吐替换符。
                written += Utf8.GetChars(buf[start..pos], output[written..]);
                _carry.Add(buf[pos]);
                return written;
            }

            if (gbkPairs == 1)
            {
                // 孤立一对 GBK 双字节(不够连续两对,不锁死整个会话):按单字回退解码后继续走 UTF-8。
                _recentGbkFallback = true;
                written += Utf8.GetChars(buf[start..pos], output[written..]);
                written += Gbk.GetChars(buf.Slice(pos, 2), output[written..]);
                pos += 2;
                start = pos;
                continue;
            }

            written += Utf8.GetChars(buf[start..pos], output[written..]);
            output[written++] = '\uFFFD';
            pos++;
            start = pos;
        }

        written += Utf8.GetChars(buf[start..], output[written..]);
        return written;
    }

    private static (int Length, byte MinSecond, byte MaxSecond) LeadInfo(byte b)
    {
        if (b is >= 0xC2 and <= 0xDF) return (2, 0x80, 0xBF);
        if (b == 0xE0) return (3, 0xA0, 0xBF);
        if (b is >= 0xE1 and <= 0xEC || b is >= 0xEE and <= 0xEF) return (3, 0x80, 0xBF);
        if (b == 0xED) return (3, 0x80, 0x9F); // 排除 UTF-16 代理项 D800-DFFF
        if (b == 0xF0) return (4, 0x90, 0xBF);
        if (b is >= 0xF1 and <= 0xF3) return (4, 0x80, 0xBF);
        if (b == 0xF4) return (4, 0x80, 0x8F); // 上限 U+10FFFF
        return (0, 0, 0);
    }

    private enum Utf8Status { Complete, IncompleteTail, Invalid }

    private static Utf8Status Inspect(ReadOnlySpan<byte> buf, int pos, int len, byte minSecond, byte maxSecond)
    {
        if (len == 0)
            return Utf8Status.Invalid;

        var available = Math.Min(len, buf.Length - pos);
        if (available >= 2 && (buf[pos + 1] < minSecond || buf[pos + 1] > maxSecond))
            return Utf8Status.Invalid;
        for (var i = 2; i < available; i++)
        {
            if (buf[pos + i] < 0x80 || buf[pos + i] > 0xBF)
                return Utf8Status.Invalid;
        }

        return available < len ? Utf8Status.IncompleteTail : Utf8Status.Complete;
    }

    private static int CountGbkPairs(ReadOnlySpan<byte> buf, int pos)
    {
        var pairs = 0;
        var p = pos;
        while (p + 1 < buf.Length)
        {
            var lead = buf[p];
            var trail = buf[p + 1];
            if (lead is < 0x81 or > 0xFE || trail is < 0x40 or > 0xFE || trail == 0x7F)
                break;
            pairs++;
            p += 2;
        }
        return pairs;
    }
}
