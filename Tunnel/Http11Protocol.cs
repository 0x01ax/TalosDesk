using System.IO;
using System.IO.Compression;
using System.Text;

namespace TalosDesk.Tunnel;

/// <summary>HTTP/1.1 响应头。只保留我们自己要用到的形状:状态码、原因短语、原始头部对。</summary>
internal sealed class Http11Head
{
    public int StatusCode { get; set; }

    public string Reason { get; set; } = "";

    public List<(string Name, string Value)> Headers { get; } = new();

    public string? Find(string name)
    {
        foreach (var (header, value) in Headers)
        {
            if (header.Equals(name, StringComparison.OrdinalIgnoreCase))
                return value;
        }

        return null;
    }
}

/// <summary>
/// HTTP/1.1 的报文读写:请求序列化、响应头解析、三种响应体的解码。
///
/// 【为什么只做 1.1】这一层跑在我们自己铺的 TLS 上,ALPN 只声明 http/1.1。
/// 模型服务商(Chat Completions / Messages / Models)都是 1.1 就够,不必引入一套 h2 帧。
///
/// 【为什么每个请求都 Connection: close】没有连接池就没有「复用一条半死连接」的坑,
/// 也不用处理流水线、抢先关闭、idle 超时。代价是每次多一次握手 —— 模型请求本身
/// 是秒级的长事务,这笔开销不显眼。
/// </summary>
internal static class Http11Protocol
{
    private const int MaxHeadBytes = 64 * 1024;

    /// <summary>逐跳头:只对当前这一条连接有意义,不能透传给对端,也不能从对端透传给上层。</summary>
    private static readonly string[] HopByHop =
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade",
    };

    public static async Task WriteRequestAsync(
        Stream stream,
        string method,
        string target,
        string host,
        IReadOnlyList<(string Name, string Value)> headers,
        byte[] body,
        CancellationToken ct)
    {
        var head = new StringBuilder()
            .Append(method).Append(' ').Append(string.IsNullOrEmpty(target) ? "/" : target).Append(" HTTP/1.1\r\n")
            .Append("Host: ").Append(host).Append("\r\n")
            .Append("Connection: close\r\n")
            .Append("Content-Length: ").Append(body.Length.ToString()).Append("\r\n");

        foreach (var (name, value) in headers)
        {
            if (IsHopByHop(name))
                continue;

            // 这三个由我们自己算,让调用方带进来只会两边打架。
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;

            head.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        head.Append("\r\n");

        var headBytes = Encoding.UTF8.GetBytes(head.ToString());
        var frame = new byte[headBytes.Length + body.Length];
        headBytes.CopyTo(frame, 0);
        body.CopyTo(frame, headBytes.Length);

        // 头与体合成一次写:少一条连接上的往返,也避开分两次写在托管 TLS 上的缓冲差异。
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 读到空行为止。返回的 leftover 是「已经读进来、但属于响应体」的字节 ——
    /// 丢掉它,响应体开头就会少几个字节,流式 JSON 会直接解析失败。
    /// </summary>
    public static async Task<(Http11Head Head, byte[] Leftover)> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream(1024);
        var chunk = new byte[1024];

        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
                throw new IOException("HTTP 响应在头部就中断了");

            buffer.Write(chunk, 0, read);

            var span = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
            var end = IndexOfHeadEnd(span);
            if (end >= 0)
            {
                var headText = Encoding.UTF8.GetString(span[..end]);
                var leftover = span[(end + 4)..].ToArray();
                return (ParseHead(headText), leftover);
            }

            if (buffer.Length > MaxHeadBytes)
                throw new IOException("HTTP 响应头过长");
        }
    }

    /// <summary>按响应头决定用哪种方式切出响应体:chunked、定长、读到 EOF。</summary>
    public static Stream CreateBody(Stream stream, Http11Head head, byte[] leftover)
    {
        Stream body;
        var transfer = head.Find("Transfer-Encoding");
        if (transfer is not null && transfer.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            body = new ChunkedBodyStream(stream, leftover);
        else if (long.TryParse(head.Find("Content-Length"), out var length) && length >= 0)
            body = new FixedBodyStream(stream, leftover, length);
        else
            body = new PrefixStream(stream, leftover); // Connection: close 语义:读到 EOF 为止

        // 我们发的是 Accept-Encoding: identity,但有的网关不看这个。真压了就解压,
        // 免得上层把 gzip 字节当 JSON 去解析。解压是纯托管实现,不牵涉系统 TLS。
        var encoding = head.Find("Content-Encoding");
        if (string.IsNullOrWhiteSpace(encoding))
            return body;

        if (encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
            return new GZipStream(body, CompressionMode.Decompress);
        if (encoding.Contains("deflate", StringComparison.OrdinalIgnoreCase))
            return new DeflateStream(body, CompressionMode.Decompress);
        if (encoding.Contains("br", StringComparison.OrdinalIgnoreCase))
            return new BrotliStream(body, CompressionMode.Decompress);

        return body;
    }

    private static bool IsHopByHop(string name) =>
        HopByHop.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static int IndexOfHeadEnd(ReadOnlySpan<byte> span)
    {
        for (var i = 3; i < span.Length; i++)
        {
            if (span[i] == (byte)'\n' && span[i - 1] == (byte)'\r'
                && span[i - 2] == (byte)'\n' && span[i - 3] == (byte)'\r')
                return i - 3; // 不含 \r\n\r\n 本身
        }

        return -1;
    }

    private static Http11Head ParseHead(string text)
    {
        var lines = text.Split("\r\n");
        var status = lines[0].Split(' ', 3);

        if (status.Length < 2 || !status[0].StartsWith("HTTP/", StringComparison.Ordinal))
            throw new IOException($"对方回的不是 HTTP:{lines[0]}");

        if (!int.TryParse(status[1], out var code))
            throw new IOException($"HTTP 状态码无法解析:{lines[0]}");

        var head = new Http11Head
        {
            StatusCode = code,
            Reason = status.Length > 2 ? status[2] : "",
        };

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
                continue;

            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;

            head.Headers.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }

        return head;
    }
}

/// <summary>
/// 已经在头部读取时多读进来的字节,要先还给上层再继续读底层。
/// 三种响应体流共用这一份「预读回填」逻辑。
/// </summary>
internal abstract class PrefixedStream : Stream
{
    private readonly Stream _inner;
    private byte[] _prefix;
    private int _prefixAt;

    protected PrefixedStream(Stream inner, byte[] prefix)
    {
        _inner = inner;
        _prefix = prefix;
    }

    protected Stream Inner => _inner;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>先吐预读的字节,吐完再读底层。返回 0 表示底层也到 EOF。</summary>
    protected async ValueTask<int> ReadRawAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_prefixAt < _prefix.Length)
        {
            var take = Math.Min(buffer.Length, _prefix.Length - _prefixAt);
            _prefix.AsMemory(_prefixAt, take).CopyTo(buffer);
            _prefixAt += take;
            return take;
        }

        _prefix = Array.Empty<byte>();
        _prefixAt = 0;
        return await _inner.ReadAsync(buffer, ct).ConfigureAwait(false);
    }

    protected async ValueTask ReadRawExactAsync(byte[] buffer, CancellationToken ct)
    {
        var at = 0;
        while (at < buffer.Length)
        {
            var read = await ReadRawAsync(buffer.AsMemory(at), ct).ConfigureAwait(false);
            if (read == 0)
                throw new IOException("响应体提前结束");
            at += read;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _inner.Dispose(); } catch (Exception) { /* 对端已断 */ }
        }

        base.Dispose(disposing);
    }
}

/// <summary>定长响应体:Content-Length 说多少就给多少,多出来的字节属于下一条消息(我们不复用连接,直接忽略)。</summary>
internal sealed class FixedBodyStream : PrefixedStream
{
    private long _left;

    public FixedBodyStream(Stream inner, byte[] prefix, long length) : base(inner, prefix) => _left = length;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0 || _left <= 0)
            return 0;

        var take = (int)Math.Min(buffer.Length, _left);
        var read = await ReadRawAsync(buffer[..take], ct).ConfigureAwait(false);
        _left -= read;
        return read;
    }
}

/// <summary>读到 EOF:响应既没有 Content-Length 也不是 chunked 时,关闭连接就是结束信号。</summary>
internal sealed class PrefixStream : PrefixedStream
{
    public PrefixStream(Stream inner, byte[] prefix) : base(inner, prefix)
    {
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        ReadRawAsync(buffer, ct);
}

/// <summary>
/// chunked 响应体:分块长度是十六进制,每块后面跟 CRLF,0 长度块之后是 trailer。
/// LLM 的流式响应几乎都是这个编码 —— 解错一处,SSE 就会在读某一行时卡住或串行。
/// </summary>
internal sealed class ChunkedBodyStream : PrefixedStream
{
    private long _chunkLeft;
    private bool _done;

    public ChunkedBodyStream(Stream inner, byte[] prefix) : base(inner, prefix)
    {
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0)
            return 0;

        while (true)
        {
            if (_done)
                return 0;

            if (_chunkLeft > 0)
            {
                var take = (int)Math.Min(buffer.Length, _chunkLeft);
                var read = await ReadRawAsync(buffer[..take], ct).ConfigureAwait(false);
                if (read == 0)
                    throw new IOException("chunked 响应在块中间中断");

                _chunkLeft -= read;
                if (_chunkLeft == 0)
                {
                    var crlf = new byte[2];
                    await ReadRawExactAsync(crlf, ct).ConfigureAwait(false);
                }

                return read;
            }

            var line = await ReadLineAsync(ct).ConfigureAwait(false);
            var sizeText = line.Split(';')[0].Trim();
            if (!long.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber, null, out _chunkLeft) || _chunkLeft < 0)
                throw new IOException($"chunk 长度无法解析:「{line}」");

            if (_chunkLeft == 0)
            {
                // trailer 可能是若干个头,以空行结束。
                while ((await ReadLineAsync(ct).ConfigureAwait(false)).Length > 0)
                {
                }

                _done = true;
                return 0;
            }
        }
    }

    private async ValueTask<string> ReadLineAsync(CancellationToken ct)
    {
        var bytes = new List<byte>(16);
        var one = new byte[1];

        while (true)
        {
            var read = await ReadRawAsync(one, ct).ConfigureAwait(false);
            if (read == 0)
                throw new IOException("chunked 响应在块头处中断");

            if (one[0] == (byte)'\n')
                break;

            bytes.Add(one[0]);
            if (bytes.Count > 256)
                throw new IOException("chunk 头过长");
        }

        if (bytes.Count > 0 && bytes[^1] == (byte)'\r')
            bytes.RemoveAt(bytes.Count - 1);

        return Encoding.ASCII.GetString(bytes.ToArray());
    }
}
