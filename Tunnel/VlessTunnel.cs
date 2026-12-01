using System.IO;

namespace TalosDesk.Tunnel;

/// <summary>
/// VLESS:一次性的明文请求头,之后纯字节透传(加密靠 TLS/WS/CDN)。
///
/// 请求头: version(0) + uuid(16) + 附加项长度(0) + 命令(1=TCP) + 端口 + 地址
/// 注意端口在地址之前 —— 与 SS/Trojan 相反,写反了服务端会连到一个奇怪的端口。
///
/// 响应头: 服务端先回 version(0) + 附加项长度(0),之后才是转发数据。
///
/// 【为什么不能在 OpenAsync 里同步读掉它】服务端不是「建连即发」:它要等到有下行
/// 数据才把这两个字节带上。建连时等它,会把本来正常的链路等成超时。
/// 所以改成第一次读时再吃掉(见 <see cref="VlessResponseStream"/>)。
///
/// 【不读掉会怎样】上层看到的第一个字节永远是 0:明文 HTTP 变成 "\0\0HTTP/1.1",
/// TLS 客户端的记录头被读成 0x0000,报「帧长度非法」—— 看起来像服务端不认请求。
///
/// 【vision 为什么要单独一档】xtls-rprx-vision 要求请求头里声明 flow,并在外层 TLS
/// 之上再套一层自己的分帧(见 <see cref="VisionStream"/>)。声明了却没按帧发包,
/// 或者按帧发了却没声明,服务端都会把这条连接当成伪装流量 —— 握手成功,零数据。
/// </summary>
public sealed class VlessTunnel : ITunnel
{
    private readonly TunnelNode _node;

    public VlessTunnel(TunnelNode node) => _node = node;

    public string Describe => $"VLESS {_node.TransportName} {_node.Endpoint}";

    public async Task<Stream> OpenAsync(string host, int port, CancellationToken ct)
    {
        var vision = _node.Vision;
        var dialed = await TunnelDialer.DialExAsync(_node, ct, captureRaw: vision).ConfigureAwait(false);
        var outer = dialed.Stream;
        try
        {
            var uuid = TunnelCrypto.UuidBytes(_node.Uuid);
            await outer.WriteAsync(RequestHeader(uuid, host, port, vision), ct).ConfigureAwait(false);
            await outer.FlushAsync(ct).ConfigureAwait(false);

            if (!vision)
                return new VlessResponseStream(outer);

            if (dialed.Raw is null)
                throw new TunnelException("xtls-rprx-vision 需要裸 TCP 连路,当前节点拿不到(只有 REALITY 支持)");

            return new VisionStream(outer, dialed.Raw, uuid);
        }
        catch
        {
            outer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 请求头:version(0) + uuid(16) + 附加项 + 命令(1=TCP) + 地址。
    /// vision 的附加项是 protobuf 编好的 flow 字段,长度前缀也包含在内。
    /// </summary>
    internal static byte[] RequestHeader(byte[] uuid, string host, int port, bool vision)
    {
        var address = TunnelCrypto.TargetAddress(host, port, TargetStyle.Vless);
        var addons = vision ? VisionStream.RequestAddons : Array.Empty<byte>();

        // vision 的附加项字节自带长度前缀;不用附加项时也要占一个 0 字节长度。
        var addonBytes = vision ? addons.Length : 1;
        var header = new byte[1 + 16 + addonBytes + 1 + address.Length];
        var at = 0;
        header[at++] = 0; // 版本
        uuid.CopyTo(header, at);
        at += 16;

        if (vision)
        {
            // 附加项:长度字节 + protobuf 内容(自带前导长度)
            addons.CopyTo(header, at);
            at += addons.Length;
        }
        else
        {
            header[at++] = 0; // 不使用附加项
        }

        header[at++] = 0x01; // TCP
        address.CopyTo(header, at);
        return header;
    }
}

/// <summary>
/// 把 VLESS 的响应头从下行流里吃掉,对上层完全透明。
///
/// 兼容两种服务端:按规范回响应头的(Xray / sing-box),和压根不回的。
/// 靠首字节判别 —— 响应头的 version 必须是 0;会把「数据首字节恰好是 0」误判成响应头,
/// 但 TLS(0x16)、HTTP('G' / 'H')、SSH('S' / 's') 都不是 0。
/// </summary>
internal sealed class VlessResponseStream : Stream
{
    private readonly Stream _inner;

    private byte[] _pending = Array.Empty<byte>();
    private int _pendingAt;
    private bool _headerDone;

    public VlessResponseStream(Stream inner) => _inner = inner;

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

        if (_pendingAt < _pending.Length)
        {
            var take = Math.Min(buffer.Length, _pending.Length - _pendingAt);
            _pending.AsMemory(_pendingAt, take).CopyTo(buffer);
            _pendingAt += take;
            return take;
        }

        if (!_headerDone)
        {
            _headerDone = true;

            var leftover = await ConsumeHeaderAsync(ct).ConfigureAwait(false);
            if (leftover.Length > 0)
            {
                // 对方没回响应头,这两个字节是真正的数据 —— 先还给上层。
                _pending = leftover;
                _pendingAt = 0;
                return await ReadAsync(buffer, ct).ConfigureAwait(false);
            }
        }

        return await _inner.ReadAsync(buffer, ct).ConfigureAwait(false);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        _inner.WriteAsync(buffer, ct);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        _inner.WriteAsync(buffer, offset, count, ct);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>
    /// 吃掉 version + 附加项长度 [+ 附加项]。
    /// 返回「不是响应头、得还给上层」的字节;空数组表示响应头已吃掉。
    /// </summary>
    private async ValueTask<byte[]> ConsumeHeaderAsync(CancellationToken ct)
    {
        var head = new byte[2];
        var got = 0;
        while (got < 2)
        {
            var read = await _inner.ReadAsync(head.AsMemory(got), ct).ConfigureAwait(false);
            if (read == 0)
                return head[..got];

            got += read;
        }

        if (head[0] != 0)
            return head;

        var addon = (int)head[1];
        var sink = new byte[64];
        while (addon > 0)
        {
            var read = await _inner.ReadAsync(sink.AsMemory(0, Math.Min(addon, sink.Length)), ct).ConfigureAwait(false);
            if (read == 0)
                return Array.Empty<byte>();

            addon -= read;
        }

        return Array.Empty<byte>();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _inner.Dispose(); } catch (Exception) { /* 对端已断 */ }
        }

        base.Dispose(disposing);
    }
}
