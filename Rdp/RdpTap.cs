using System.IO;

namespace TalosDesk.Rdp;

/// <summary>
/// 诊断用:贴在裸网络流外面的一层字节旁路,把经过的 TLS 记录按「类型/长度」成帧打出来。
/// TLS1.2 的记录头(类型1字节+版本2字节+长度2字节)是明文,所以即使内容加密,
/// 我们也能看清 auth 成功之后服务端到底发了什么记录、有没有 0x15 alert、我们的 MCS
/// 记录又被封装成什么。仅在环境变量 RDP_TAP=1 时挂上,关掉时完全不参与数据路径。
/// </summary>
internal sealed class RdpTap : Stream
{
    private readonly Stream _inner;
    private readonly Action<string> _log;
    private readonly byte[] _rxFrame = new byte[65535 + 5];
    private int _rxPending;
    private readonly byte[] _txFrame = new byte[65535 + 5];
    private int _txPending;
    private static readonly DateTime _t0 = DateTime.UtcNow;

    public RdpTap(Stream inner, Action<string> log)
    {
        _inner = inner;
        _log = log;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => _inner.CanWrite;
    // SslStream 会向 inner 读写超时;不转发就会命中基类 Stream 的 NotSupportedException,
    // 把诊断变成新故障。原样转发给被包的裸网络流。
    public override bool CanTimeout => _inner.CanTimeout;
    public override int ReadTimeout { get => _inner.ReadTimeout; set => _inner.ReadTimeout = value; }
    public override int WriteTimeout { get => _inner.WriteTimeout; set => _inner.WriteTimeout = value; }
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override void Flush() => _inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => _inner.SetLength(value);

    private static string Stamp() => $"{(DateTime.UtcNow - _t0).TotalMilliseconds:F0}ms";

    private long _readCalls;
    private long _writeCalls;

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = _inner.Read(buffer, offset, count);
        OnIo("RX", n > 0 ? new ReadOnlySpan<byte>(buffer, offset, n) : default, n);
        return n;
    }

    public override int Read(Span<byte> buffer)
    {
        var n = _inner.Read(buffer);
        OnIo("RX", n > 0 ? buffer[..n] : default, n);
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        OnIo("TX", new ReadOnlySpan<byte>(buffer, offset, count), count);
        _inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        OnIo("TX", buffer, buffer.Length);
        _inner.Write(buffer);
    }

    /// <summary>统一入口:可选原始日志证明 tap 被哪些重载命中,再交给成帧逻辑。</summary>
    private void OnIo(string dir, ReadOnlySpan<byte> data, int n)
    {
        bool raw = Environment.GetEnvironmentVariable("RDP_TAP_RAW") == "1";
        if (dir == "TX") { _writeCalls++; if (raw) _log($"[{Stamp()}] RAW TX#{_writeCalls} len={data.Length} {Hex(data)}"); }
        else if (n > 0) { _readCalls++; if (raw) _log($"[{Stamp()}] RAW RX#{_readCalls} len={data.Length} {Hex(data)}"); }

        if (dir == "RX" && n <= 0)
        {
            _log($"[{Stamp()}] RX 0 字节的读(对端 FIN/RST 或暂无数据)");
            return;
        }
        if (data.Length > 0)
            Describe(dir, data);
    }

    /// <summary>把读/写的原始字节按 TLS 记录成帧后逐条标注;不足一条记录的尾巴留到下帧。</summary>
    private void Describe(string dir, ReadOnlySpan<byte> data)
    {
        // 两个方向都可能被拆成多次(写:头+正文分开;读:半条记录),所以都跨调用累积再切帧。
        if (dir == "TX")
        {
            data.CopyTo(_txFrame.AsSpan(_txPending));
            _txPending += data.Length;
            int consumed = FrameLoop(_txFrame.AsSpan(0, _txPending), "TX");
            if (consumed > 0)
            {
                _txPending -= consumed;
                _txFrame.AsSpan(consumed, _txPending).CopyTo(_txFrame);
            }
            else if (_txPending > 0 && _txFrame[0] is not (0x14 or 0x15 or 0x16 or 0x17))
            {
                // 首字节就不是 TLS 记录头:这不是 TLS 数据,整块贴原始预览,避免隐身。
                _log($"[{Stamp()}] TX 非TLS记录 长度={_txPending} {Hex(_txFrame.AsSpan(0, _txPending))}");
                _txPending = 0;
            }
            return;
        }

        data.CopyTo(_rxFrame.AsSpan(_rxPending));
        _rxPending += data.Length;
        int rconsumed = FrameLoop(_rxFrame.AsSpan(0, _rxPending), "RX");
        if (rconsumed > 0)
        {
            _rxPending -= rconsumed;
            _rxFrame.AsSpan(rconsumed, _rxPending).CopyTo(_rxFrame);
        }
    }

    /// <summary>从 buf 开头按记录切帧并逐条日志,返回消耗的字节数(遇到不完整尾巴即停)。</summary>
    private int FrameLoop(ReadOnlySpan<byte> buf, string dir)
    {
        int at = 0;
        while (buf.Length - at >= 5 && buf[at] is 0x14 or 0x15 or 0x16 or 0x17 && buf[at + 1] == 0x03)
        {
            int len = (buf[at + 3] << 8) | buf[at + 4];
            // 只有整条记录都在缓冲里才切出来(len=0 的 CCS/告警也够)。
            if (buf.Length - at - 5 < len) break;
            var body = buf.Slice(at + 5, len);
            _log($"[{Stamp()}] {dir} {TypeName(buf[at])} len={len} {Hex(body)}");
            at += 5 + len;
        }

        return at;
    }

    private static string TypeName(byte t) => t switch
    {
        0x14 => "CCS(改密钥)",
        0x15 => "ALERT(告警!)",
        0x16 => "HANDSHAKE",
        0x17 => "APP-DATA",
        _ => $"0x{t:X2}",
    };

    private static string Hex(ReadOnlySpan<byte> b)
    {
        const int cap = 24;
        var s = Convert.ToHexString(b[..Math.Min(cap, b.Length)]);
        return b.Length > cap ? s + "..." : s;
    }
}
