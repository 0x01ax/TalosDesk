using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace TalosDesk.Tunnel;

/// <summary>
/// WebSocket 客户端流:在已经铺好的 Stream(可能带 TLS)上做 HTTP/1.1 Upgrade,
/// 之后把 WS 二进制帧还原成字节流。
///
/// 【为什么不用 ClientWebSocket】它自己负责建 TCP/TLS,拿不到我们这条连路
/// (可能带 SNI / ALPN / 自签放行)。手写握手与帧编解码两百来行,
/// 换来的是五种协议共用同一份连路语义。
///
/// 【为什么要按帧读而不是按字节读】WS 帧头会插在数据中间,不能把底层流
/// 直接交给协议层,否则帧头会被当成密文。
/// </summary>
public sealed class WebSocketClientStream : Stream
{
    private const int MaxFrame = 16 * 1024 * 1024;

    /// <summary>
    /// 伪装成浏览器:有的 CDN / 机场按 UA 分流,没有 UA 的升级请求会被直接断掉。
    /// 用通用 Chrome UA,不冒充具体版本,免得跟着浏览器发版过时。
    /// </summary>
    private const string ClientAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private readonly Stream _inner;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private byte[] _frame = Array.Empty<byte>();
    private int _framePos;

    private WebSocketClientStream(Stream inner) => _inner = inner;

    public static async Task<Stream> ConnectAsync(Stream inner, TunnelNode node, CancellationToken ct)
    {
        var path = string.IsNullOrWhiteSpace(node.Path) ? "/" : node.Path;
        if (!path.StartsWith('/'))
            path = "/" + path;

        var host = !string.IsNullOrWhiteSpace(node.HostHeader) ? node.HostHeader
            : !string.IsNullOrWhiteSpace(node.Sni) ? node.Sni
            : node.Server;

        // Host 头要带端口(非默认端口时),否则部分 CDN 会 400。
        if (!host.Contains(':', StringComparison.Ordinal) && node.Port is not (80 or 443))
            host = $"{host}:{node.Port}";

        var key = Convert.ToBase64String(Guid.NewGuid().ToByteArray());

        var request = new StringBuilder()
            .Append("GET ").Append(path).Append(" HTTP/1.1\r\n")
            .Append("Host: ").Append(host).Append("\r\n")
            .Append("User-Agent: ").Append(ClientAgent).Append("\r\n")
            .Append("Upgrade: websocket\r\n")
            .Append("Connection: Upgrade\r\n")
            .Append("Sec-WebSocket-Key: ").Append(key).Append("\r\n")
            .Append("Sec-WebSocket-Version: 13\r\n")
            .Append("\r\n");

        var bytes = Encoding.ASCII.GetBytes(request.ToString());
        await inner.WriteAsync(bytes, ct).ConfigureAwait(false);
        await inner.FlushAsync(ct).ConfigureAwait(false);

        var header = await ReadHeaderAsync(inner, ct).ConfigureAwait(false);
        var statusLine = header.Split("\r\n", 2)[0];
        var parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[1] != "101")
            throw new TunnelException($"WebSocket 握手被拒:{statusLine}");

        return new WebSocketClientStream(inner);
    }

    /// <summary>逐字节读到空行:101 之后紧跟着就是帧,不能多读一个字节。</summary>
    private static async Task<string> ReadHeaderAsync(Stream inner, CancellationToken ct)
    {
        var buffer = new byte[1];
        var header = new StringBuilder();
        while (header.Length < 16384)
        {
            var read = await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                throw new TunnelException("WebSocket 握手过程中连接被关闭");
            header.Append((char)buffer[0]);
            if (header.Length >= 4
                && header[^1] == '\n' && header[^2] == '\r'
                && header[^3] == '\n' && header[^4] == '\r')
                return header.ToString();
        }

        throw new TunnelException("WebSocket 握手响应头过长");
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0)
            return 0;

        while (_framePos >= _frame.Length)
        {
            if (!await ReadFrameAsync(ct).ConfigureAwait(false))
                return 0;
        }

        var take = Math.Min(buffer.Length, _frame.Length - _framePos);
        _frame.AsMemory(_framePos, take).CopyTo(buffer);
        _framePos += take;
        return take;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0)
            return;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteFrameAsync(0x2, buffer, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    // ---- 帧 ----

    private async Task<bool> ReadFrameAsync(CancellationToken ct)
    {
        var head = new byte[2];
        if (!await ReadExactAsync(head, ct).ConfigureAwait(false))
            return false;

        var opcode = head[0] & 0x0F;
        var masked = (head[1] & 0x80) != 0;
        long length = head[1] & 0x7F;

        if (length == 126)
        {
            var ext = new byte[2];
            if (!await ReadExactAsync(ext, ct).ConfigureAwait(false))
                return false;
            length = BinaryPrimitives.ReadUInt16BigEndian(ext);
        }
        else if (length == 127)
        {
            var ext = new byte[8];
            if (!await ReadExactAsync(ext, ct).ConfigureAwait(false))
                return false;
            length = (long)BinaryPrimitives.ReadUInt64BigEndian(ext);
        }

        if (length is < 0 or > MaxFrame)
            throw new TunnelException($"WebSocket 帧长度异常:{length}");

        byte[]? mask = null;
        if (masked)
        {
            mask = new byte[4];
            if (!await ReadExactAsync(mask, ct).ConfigureAwait(false))
                return false;
        }

        var payload = new byte[length];
        if (length > 0 && !await ReadExactAsync(payload, ct).ConfigureAwait(false))
            return false;

        if (mask is not null)
            for (var i = 0; i < payload.Length; i++)
                payload[i] ^= mask[i & 3];

        switch (opcode)
        {
            case 0x8: // close
                // close 帧带 2 字节状态码 + 原因。丢了它,断线就变成没头没脑的 EOF ——
                // “WS 通了但发完请求就被关”这种问题完全看不出原因。
                if (payload.Length >= 2)
                {
                    var code = BinaryPrimitives.ReadUInt16BigEndian(payload);
                    var reason = payload.Length > 2
                        ? Encoding.UTF8.GetString(payload, 2, payload.Length - 2)
                        : "";
                    AppLog.Write($"[tunnel] WebSocket 被对端关闭 code={code} reason={reason}");
                }
                return false;

            case 0x9: // ping → 原样回 pong
                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await WriteFrameAsync(0xA, payload, ct).ConfigureAwait(false);
                }
                finally
                {
                    _writeGate.Release();
                }
                return true;

            case 0xA: // pong
                return true;

            default: // 0x0 continuation / 0x1 text / 0x2 binary 都当数据
                _frame = payload;
                _framePos = 0;
                return true;
        }
    }

    private async Task WriteFrameAsync(int opcode, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var header = new byte[14];
        var at = 0;
        header[at++] = (byte)(0x80 | opcode); // FIN + opcode

        var length = payload.Length;
        if (length < 126)
        {
            header[at++] = (byte)(0x80 | length); // 客户端必须 mask
        }
        else if (length <= ushort.MaxValue)
        {
            header[at++] = 0x80 | 126;
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(at), (ushort)length);
            at += 2;
        }
        else
        {
            header[at++] = 0x80 | 127;
            BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(at), (ulong)length);
            at += 8;
        }

        var mask = new byte[4];
        Random.Shared.NextBytes(mask);
        mask.CopyTo(header, at);
        at += 4;

        // payload 不能被就地改写(调用方可能还握着那块内存),复制一份再打掩码。
        var masked = payload.ToArray();
        for (var i = 0; i < masked.Length; i++)
            masked[i] ^= mask[i & 3];

        // 帧头与载荷合成一次写:少一条 TLS 记录,也避开了「连续两小块写」在
        // 托管 TLS(SslStream / BouncyCastle)上 flush 语义不一致的风险。
        var frame = new byte[at + masked.Length];
        header.AsSpan(0, at).CopyTo(frame);
        masked.CopyTo(frame, at);
        await _inner.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    private async Task<bool> ReadExactAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await _inner.ReadAsync(buffer[read..], ct).ConfigureAwait(false);
            if (n == 0)
                return false;
            read += n;
        }
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _inner.Dispose();
        base.Dispose(disposing);
    }
}
