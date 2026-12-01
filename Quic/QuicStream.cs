using System.IO;

namespace TalosDesk.Quic;

/// <summary>
/// 一条 QUIC 双向流,包装成 .NET <see cref="Stream"/> —— 上层(隧道、HTTP/3)只认 Stream。
///
/// 【收半边的乱序处理】QUIC 的 STREAM 帧带偏移,可以对到达顺序完全乱来。
/// 这里按偏移把数据摆回原位,只有「正好接上」的那一段才交给读方;
/// 直接append会让上层读到错位的数据,而错位在加密隧道里极难发现。
/// </summary>
public sealed class QuicStream : Stream
{
    private readonly QuicConnection? _connection;
    private readonly bool _bidirectional;

    /// <summary>连接的生命期令牌:连接一死就取消,读方据此立刻放弃而不是干等。</summary>
    private readonly CancellationToken _lifetime;

    /// <summary>取连接死因;单测可以给一个假的。</summary>
    private readonly Func<string>? _closedReason;

    /// <summary>还没接上的乱序段:偏移 → 数据。</summary>
    private readonly SortedDictionary<ulong, byte[]> _outOfOrder = new();

    /// <summary>已按序拼好的待读数据。</summary>
    private readonly MemoryStream _received = new();

    private readonly SemaphoreSlim _signal = new(0);
    private readonly object _gate = new();

    private ulong _readOffset;
    private bool _finReceived;
    private bool _sendClosed;
    private bool _disposed;

    /// <summary>FIN 声明出来的流总长。读到这个位置才算完,不是「FIN 到了就算完」。</summary>
    private ulong _finalSize;

    /// <summary>对端 RESET_STREAM 的错误码;-1 表示没被重置。</summary>
    private int _resetErrorCode = -1;

    internal QuicStream(QuicConnection connection, ulong id, bool bidirectional)
        : this(connection, id, bidirectional, connection.LifetimeToken, () => connection.ClosedReason)
    {
    }

    /// <summary>
    /// 只带「生命期令牌 + 死因」的构造:流的读半边只依赖这两样东西。
    /// 拆出来是为了单测能在不建连接的情况下验「连接一死,读方立刻失败」。
    /// </summary>
    internal QuicStream(
        QuicConnection? connection, ulong id, bool bidirectional,
        CancellationToken lifetime, Func<string>? closedReason)
    {
        _connection = connection;
        _bidirectional = bidirectional;
        _lifetime = lifetime;
        _closedReason = closedReason;
        Id = id;
    }

    public ulong Id { get; }

    public override bool CanRead => !_disposed && _bidirectional;

    public override bool CanWrite => !_disposed && !_sendClosed;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException("QUIC 流没有长度");

    public override long Position
    {
        get => throw new NotSupportedException("QUIC 流不支持定位");
        set => throw new NotSupportedException("QUIC 流不支持定位");
    }

    /// <summary>对端是否已经关了发送半边。</summary>
    public bool EndOfStreamReceived
    {
        get { lock (_gate) return _finReceived; }
    }

    /// <summary>
    /// 对端 RESET_STREAM 时给的错误码(HHTP/3 的 H3_* 码也在这一层);-1 表示没重置。
    /// 上层报错时带上它,才分得清「服务端说请求不完整」与「服务端不要了」。
    /// </summary>
    public int ResetErrorCode
    {
        get { lock (_gate) return _resetErrorCode; }
    }

    // ---- 读 ----

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ReadCoreAsync(buffer, cancellationToken);

    private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.Length == 0)
            return 0;

        // 连接一死就立刻醒:否则读方只能盯着一个永远不会来的信号,干等到上层
        // 超时才放弃,而真实死因(重传耗尽/接收异常/对端关闭)被淹没成
        // 一句「操作超时」—— 探针上表现为「正文读到一半卡住二十秒」。
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);

        while (true)
        {
            lock (_gate)
            {
                if (_received.Length > _received.Position)
                {
                    var available = (int)Math.Min(_received.Length - _received.Position, buffer.Length);
                    _received.GetBuffer()
                        .AsSpan((int)_received.Position, available)
                        .CopyTo(buffer.Span);
                    _received.Position += available;
                    return available;
                }

                // 只有「读游标走到 FIN 声明的最终长度」才是干净的流结束。
                // 只看 _finReceived 会在「FIN 包先到、数据包还在重传路上」时
                // 把缺数据当成 EOF —— 读方拿到半截响应,报「响应流提前结束」。
                if (_finReceived && ((ulong)_received.Position >= _finalSize || _resetErrorCode >= 0))
                    return 0;   // 干净的流结束(或被对端重置)
            }

            try
            {
                await _signal.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 调用方还在等,是连接自己没了。把原因原样交给它。
                if (!_lifetime.IsCancellationRequested)
                    throw;

                var reason = _closedReason?.Invoke() ?? "";
                throw new QuicException(reason.Length > 0 ? $"QUIC 连接已关闭:{reason}" : "QUIC 连接已关闭");
            }
        }
    }

    // ---- 写 ----

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        WriteCoreAsync(buffer, cancellationToken);

    private async ValueTask WriteCoreAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (_sendClosed)
            throw new QuicException("流已经关了发送方向");

        if (_connection is not { } connection)
            throw new QuicException("这条流没有接在连接上,不能发数据");

        await connection.SendStreamAsync(Id, buffer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>关掉发送半边:发一个空的 FIN 帧。</summary>
    public void CloseSend()
    {
        if (_sendClosed)
            return;

        _sendClosed = true;
        _connection?.SendStreamFin(Id);
    }

    // ---- 由连接层回调 ----

    /// <summary>
    /// 收到一段 STREAM 数据。必须容忍乱序、重复(重传)与重叠 ——
    /// 重传在丢包时是常态,把重复数据当错误会把能通的连接掐掉。
    /// </summary>
    internal void Deliver(ulong offset, ReadOnlySpan<byte> data, bool fin)
    {
        lock (_gate)
        {
            if (data.Length > 0)
                Insert(offset, data.ToArray());

            if (fin)
            {
                // FIN 的 offset + 长度就是这条流的最终大小。它可能比已收数据大
                // (中间还缺包,重传在路上),所以 EOF 判定要用它,不能用「收到 FIN」。
                var end = offset + (ulong)data.Length;
                if (end > _finalSize)
                    _finalSize = end;

                _finReceived = true;
            }

            DrainContiguous();
        }

        _signal.Release();
    }

    internal void OnReset(int errorCode)
    {
        lock (_gate)
        {
            // RESET 是不可逆的:对端明确说这段不要了,读方立即结束,不再等重传。
            _resetErrorCode = errorCode;
            _finReceived = true;
        }

        // 唤醒所有卡在 ReadAsync 上的调用方,让它们看到流结束而不是永远等下去。
        _signal.Release();
    }

    private void Insert(ulong offset, byte[] data)
    {
        // 「整段都在已读位置之前」才是纯重复。写成 offset >= _readOffset + len
        // 会把任何落在读游标前方的乱序段当成重复扔掉 —— 而 UDP 上乱序是常态:
        // 服务端先发 [1246,1469) 再发 [0,1246) 时,前半截就这么没了,读方最后
        // 只能拿到 1246 字节,现象是 HTTP/3 那句「响应流提前结束」。
        if (offset + (ulong)data.Length <= _readOffset)
            return;   // 整段都在已读位置之前:纯重复

        if (offset < _readOffset)
        {
            // 部分重叠:砍掉已经交出去的那一截。
            var skip = (int)(_readOffset - offset);
            if (skip >= data.Length)
                return;

            data = data.AsSpan(skip).ToArray();
            offset = _readOffset;
        }

        _outOfOrder[offset] = data;
    }

    private void DrainContiguous()
    {
        while (true)
        {
            // 先清掉完全过期(已经交出去)的段,再把跨在已读位置上的段截短。
            while (_outOfOrder.Count > 0)
            {
                var first = _outOfOrder.First();
                var end = first.Key + (ulong)first.Value.Length;
                if (end <= _readOffset)
                {
                    _outOfOrder.Remove(first.Key);
                    continue;
                }

                if (first.Key < _readOffset)
                {
                    var skip = (int)(_readOffset - first.Key);
                    _outOfOrder.Remove(first.Key);
                    _outOfOrder[_readOffset] = first.Value.AsSpan(skip).ToArray();
                    continue;
                }

                break;
            }

            if (_outOfOrder.Count == 0)
                return;

            var head = _outOfOrder.First();
            if (head.Key != _readOffset)
                return;   // 中间还缺一段,等它

            _outOfOrder.Remove(head.Key);

            // MemoryStream 的 Position 同时被当成「写位置」和「读游标」用:
            // 直接 Write 会把游标一起推到末尾,读侧看到 Length == Position
            // 就以为没数据,数据再多也读成 EOF。写完把游标放回去。
            var cursor = _received.Position;
            _received.Position = _received.Length;
            _received.Write(head.Value);
            _received.Position = cursor;

            _readOffset += (ulong)head.Value.Length;
        }
    }

    // ---- 不支持的操作 ----

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException("QUIC 流不支持定位");

    public override void SetLength(long value) => throw new NotSupportedException("QUIC 流不支持调整长度");

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;

            // 关流 = 发 FIN,让对面知道不用再等了。连接已经死了就静静算了。
            try
            {
                CloseSend();
            }
            catch (Exception)
            {
            }
        }

        base.Dispose(disposing);
    }
}
