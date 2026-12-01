using System.IO;

namespace TalosDesk.Tunnel;

/// <summary>
/// REALITY 握手完成后的 TLS 1.3 记录层:上层只把它当一个 Stream 用。
///
/// 【为什么自己写而不套 BC 的流】REALITY 的 ClientHello 与 key_share 私钥都是我们自己
/// 生成的,握手密钥也只能自己派生 —— BouncyCastle 那边已经不知道这次握手的密钥了。
/// 从握手结束的那一刻起,记录层必须由同一套密钥接管。
///
/// 【读写为什么是同步的】AesGcm 没有异步 API,记录拆分本身也不值得为它开一个状态机。
/// 与 BouncyCastle 那条路一样:异步入口投到线程池,换来的是「不会卡住 UI 线程」,
/// 代价是每条隧道长期占一个阻塞线程。
///
/// 【Close 为什么要发 close_notify】不发就直接断 TCP,某些服务端会把它当成探测/异常,
/// 顺手把这条出站 IP 记上。发一条 alert 再关,是正常客户端的举止。
/// </summary>
internal sealed class Tls13RecordStream : Stream
{
    private const byte ContentTypeChangeCipherSpec = 20;
    private const byte ContentTypeAlert = 21;
    private const byte ContentTypeHandshake = 22;
    private const byte ContentTypeApplicationData = 23;

    private const byte HandshakeKeyUpdate = 24;

    /// <summary>一条记录最多装 2^14 字节明文;内层类型再占 1 字节。</summary>
    private const int MaxPlaintext = 16384;

    private readonly Stream _transport;
    private readonly object _writeGate = new();

    private Tls13TrafficKeys _read;
    private Tls13TrafficKeys _write;

    private byte[] _pending = Array.Empty<byte>();
    private int _pendingAt;
    private bool _readClosed;
    private bool _disposed;
    private bool _suppressCloseNotify;

    public Tls13RecordStream(Stream transport, Tls13TrafficKeys read, Tls13TrafficKeys write)
    {
        _transport = transport;
        _read = read;
        _write = write;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => !_disposed;
    public override long Length => throw new NotSupportedException();

    /// <summary>
    /// 不要再发 close_notify。xtls-rprx-vision 切到直连之后,这条 TLS 会话的下行已经
    /// 被对端旁路了 —— 再按旧密钥发一条 alert,对端只会当成脏记录。
    /// </summary>
    public void SuppressCloseNotify() => _suppressCloseNotify = true;

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _transport.Flush();

    public override Task FlushAsync(CancellationToken ct) => _transport.FlushAsync(ct);

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0)
            return 0;

        // 只要缓冲里没有字,就继续收记录:KeyUpdate / NewSessionTicket 这类记录
        // 解出来是 0 字节应用数据,不能因此向上层报 0(那代表流结束)。
        while (_pendingAt >= _pending.Length)
        {
            if (_readClosed)
                return 0;

            Fill();
        }

        var take = Math.Min(buffer.Length, _pending.Length - _pendingAt);
        _pending.AsSpan(_pendingAt, take).CopyTo(buffer);
        _pendingAt += take;
        return take;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(ct);

        // 取消不了已经阻塞在 socket 上的 Read,靠调用方 Dispose 把它顶出来。
        return new ValueTask<int>(Task.Run(() => Read(buffer.Span), CancellationToken.None));
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        // 一条记录装不下就切成多条:RECORD 的明文上限是 2^14,超了服务端会
        // 直接报 record_overflow 断连。
        while (buffer.Length > 0)
        {
            var take = Math.Min(buffer.Length, MaxPlaintext);
            lock (_writeGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                RealityTls.WriteEncrypted(_transport, _write, ContentTypeApplicationData, buffer[..take]);
            }

            buffer = buffer[take..];
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return ValueTask.FromCanceled(ct);

        return new ValueTask(Task.Run(() => Write(buffer.Span), CancellationToken.None));
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>读一条记录,把解出来的应用数据放进 <see cref="_pending"/>。</summary>
    private void Fill()
    {
        while (true)
        {
            var (contentType, header, payload) = RealityTls.ReadRecord(_transport);

            if (contentType == ContentTypeChangeCipherSpec)
                continue;   // 兼容中间盒的空 CCS

            if (contentType == ContentTypeAlert)
            {
                HandleAlert(payload);
                return;
            }

            if (contentType != ContentTypeApplicationData)
                throw new TunnelException($"REALITY:连接里出现未加密的记录类型 {contentType}");

            var plaintext = _read.Open(payload, header)
                ?? throw new TunnelException("REALITY:应用数据解密失败(连接被篡改,或对端换了密钥)");

            var (innerType, content) = RealityTls.SplitInner(plaintext);

            switch (innerType)
            {
                case ContentTypeApplicationData:
                    if (content.Length == 0)
                        continue;   // 全填充记录:合法但没数据

                    _pending = content;
                    _pendingAt = 0;
                    return;

                case ContentTypeAlert:
                    HandleAlert(content);
                    return;

                case ContentTypeHandshake:
                    HandlePostHandshake(content);
                    continue;

                default:
                    continue;       // 其它内层类型一律丢掉,不因为对方的客气话断线
            }
        }
    }

    /// <summary>握手后的握手消息:只有 KeyUpdate 需要我们真的回应。</summary>
    private void HandlePostHandshake(byte[] messages)
    {
        var at = 0;
        while (at + 4 <= messages.Length)
        {
            var type = messages[at];
            var length = (messages[at + 1] << 16) | (messages[at + 2] << 8) | messages[at + 3];
            if (at + 4 + length > messages.Length)
                break;

            if (type == HandshakeKeyUpdate && length >= 1)
            {
                var requested = messages[at + 4] == 1;

                // 先换接收密钥(对端从这条消息之后就用新密钥了),再决定回不回。
                var nextRead = _read.Update();
                _read.Dispose();
                _read = nextRead;

                if (requested)
                    RotateWriteKeys(notify: true);
            }

            at += 4 + length;
        }
    }

    /// <summary>换发送密钥。notify 为 true 时先用旧密钥发一条 KeyUpdate 告诉对端。</summary>
    private void RotateWriteKeys(bool notify)
    {
        lock (_writeGate)
        {
            if (notify)
            {
                // KeyUpdate { request_update = update_not_requested(0) }
                RealityTls.WriteEncrypted(_transport, _write, ContentTypeHandshake, new byte[] { HandshakeKeyUpdate, 0, 0, 1, 0 });
            }

            var next = _write.Update();
            _write.Dispose();
            _write = next;
        }
    }

    private void HandleAlert(ReadOnlySpan<byte> payload)
    {
        if (payload.Length >= 2 && payload[1] == 0)
        {
            _readClosed = true;      // close_notify:对端干净地收尾
            return;
        }

        throw new TunnelException($"REALITY 对端报警:{RealityTls.AlertName(payload)}");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;

            try
            {
                // close_notify(level=warning, description=close_notify),发不出去也就算了。
                if (!_suppressCloseNotify)
                {
                    lock (_writeGate)
                        RealityTls.WriteEncrypted(_transport, _write, ContentTypeAlert, new byte[] { 1, 0 });
                }
            }
            catch (Exception)
            {
                // 已经断了。
            }

            try { _transport.Dispose(); } catch (Exception) { /* 已经断了 */ }
            _read.Dispose();
            _write.Dispose();
        }

        base.Dispose(disposing);
    }
}
