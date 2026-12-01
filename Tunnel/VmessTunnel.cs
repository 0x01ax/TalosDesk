using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace TalosDesk.Tunnel;

/// <summary>
/// VMess(AEAD)。请求头见 <see cref="VmessProtocol"/>;之后是「长度 + 负载」的分块,
/// 长度与负载各用一次 AEAD,nonce 由计数与 body IV 拼出。
///
/// 支持 aes-128-gcm(含订阅里写的 auto)与 zero(不加密)。
/// chacha20-poly1305 需要 32 字节 body key,与 v2ray 的 16 字节约定不一致,
/// 先明确不支持而不是猜着发。
/// </summary>
public sealed class VmessTunnel : ITunnel
{
    private readonly TunnelNode _node;

    public VmessTunnel(TunnelNode node) => _node = node;

    public string Describe => $"VMess {_node.TransportName} {_node.Endpoint}";

    public async Task<Stream> OpenAsync(string host, int port, CancellationToken ct)
    {
        var uuid = TunnelCrypto.UuidBytes(_node.Uuid);
        var cmdKey = MD5.HashData(uuid);

        var bodyKey = RandomNumberGenerator.GetBytes(16);
        var bodyIv = RandomNumberGenerator.GetBytes(16);

        var outer = await TunnelDialer.DialAsync(_node, ct).ConfigureAwait(false);
        try
        {
            var header = BuildRequestHeader(host, port, bodyKey, bodyIv);
            var sealedHeader = VmessProtocol.SealHeader(cmdKey, header);

            await outer.WriteAsync(sealedHeader, ct).ConfigureAwait(false);
            await outer.FlushAsync(ct).ConfigureAwait(false);

            var zero = _node.Method.Equals("zero", StringComparison.OrdinalIgnoreCase)
                || _node.Method.Equals("none", StringComparison.OrdinalIgnoreCase);
            return new VmessStream(outer, zero ? null : bodyKey, bodyIv);
        }
        catch
        {
            outer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 明文请求头: 版本(1) + bodyKey(16) + bodyIV(16) + 响应头开关(1) +
    /// 选项(1) + 随机填充长度(1) + 填充 + 命令(1) + 端口(2) + 地址。
    /// </summary>
    private static byte[] BuildRequestHeader(string host, int port, byte[] bodyKey, byte[] bodyIv)
    {
        var address = TunnelCrypto.TargetAddress(host, port, TargetStyle.Vless);
        var padding = RandomNumberGenerator.GetBytes(Random.Shared.Next(0, 16));

        var header = new byte[1 + 16 + 16 + 1 + 1 + 1 + padding.Length + 1 + address.Length];
        var at = 0;
        header[at++] = 1; // 版本
        bodyKey.CopyTo(header, at);
        at += 16;
        bodyIv.CopyTo(header, at);
        at += 16;
        header[at++] = 0; // 不要求服务端回响应头
        header[at++] = 0; // 选项:不启用 chunk 长度混淆
        header[at++] = (byte)padding.Length;
        padding.CopyTo(header, at);
        at += padding.Length;
        header[at++] = 0x01; // TCP
        address.CopyTo(header, at);
        return header;
    }
}

/// <summary>VMess 的 body 流:分块 + (可选)AEAD。</summary>
internal sealed class VmessStream : Stream
{
    private const int MaxChunk = 0x3FFF;

    private readonly Stream _inner;
    private readonly byte[] _iv;
    private readonly AeadCipher? _send;
    private readonly AeadCipher? _recv;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly byte[] _sendNonce = new byte[AeadCipher.NonceSize];
    private readonly byte[] _recvNonce = new byte[AeadCipher.NonceSize];

    private int _sendCount;
    private int _recvCount;

    private byte[] _plain = Array.Empty<byte>();
    private int _plainPos;

    public VmessStream(Stream inner, byte[]? bodyKey, byte[] bodyIv)
    {
        _inner = inner;
        _iv = bodyIv;
        if (bodyKey is not null)
        {
            _send = new AeadCipher("aes-128-gcm", bodyKey);
            _recv = new AeadCipher("aes-128-gcm", bodyKey);
        }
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

        while (_plainPos >= _plain.Length)
        {
            if (!await ReadChunkAsync(ct).ConfigureAwait(false))
                return 0;
        }

        var take = Math.Min(buffer.Length, _plain.Length - _plainPos);
        _plain.AsMemory(_plainPos, take).CopyTo(buffer);
        _plainPos += take;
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
            var offset = 0;
            while (offset < buffer.Length)
            {
                var take = Math.Min(MaxChunk, buffer.Length - offset);
                await WriteChunkAsync(buffer.Slice(offset, take), ct).ConfigureAwait(false);
                offset += take;
            }
            await _inner.FlushAsync(ct).ConfigureAwait(false);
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

    // ---- 分块 ----

    private async Task WriteChunkAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var lengthPlain = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(lengthPlain, (ushort)payload.Length);

        if (_send is null)
        {
            await _inner.WriteAsync(lengthPlain, ct).ConfigureAwait(false);
            await _inner.WriteAsync(payload, ct).ConfigureAwait(false);
            return;
        }

        VmessProtocol.WriteBodyNonce(_sendNonce, _iv, _sendCount++);
        var lengthBlock = new byte[2 + AeadCipher.TagSize];
        _send.Encrypt(_sendNonce, lengthPlain, lengthBlock.AsSpan(0, 2), lengthBlock.AsSpan(2));

        VmessProtocol.WriteBodyNonce(_sendNonce, _iv, _sendCount++);
        var body = new byte[payload.Length + AeadCipher.TagSize];
        _send.Encrypt(_sendNonce, payload.Span, body.AsSpan(0, payload.Length), body.AsSpan(payload.Length));

        await _inner.WriteAsync(lengthBlock, ct).ConfigureAwait(false);
        await _inner.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private async Task<bool> ReadChunkAsync(CancellationToken ct)
    {
        if (_recv is null)
        {
            var plainLength = new byte[2];
            if (!await ReadExactAsync(plainLength, ct).ConfigureAwait(false))
                return false;

            var rawLength = BinaryPrimitives.ReadUInt16BigEndian(plainLength);
            if (rawLength == 0 || rawLength > MaxChunk)
                throw new TunnelException($"VMess 块长度异常:{rawLength}");

            var plainBody = new byte[rawLength];
            if (!await ReadExactAsync(plainBody, ct).ConfigureAwait(false))
                return false;

            _plain = plainBody;
            _plainPos = 0;
            return true;
        }

        var lengthBlock = new byte[2 + AeadCipher.TagSize];
        if (!await ReadExactAsync(lengthBlock, ct).ConfigureAwait(false))
            return false;

        VmessProtocol.WriteBodyNonce(_recvNonce, _iv, _recvCount++);
        var lengthPlain = new byte[2];
        try
        {
            _recv.Decrypt(_recvNonce, lengthBlock.AsSpan(0, 2), lengthBlock.AsSpan(2), lengthPlain);
        }
        catch (CryptographicException ex)
        {
            throw new TunnelException("VMess 解密失败:用户 id 或加密方式与节点不一致", ex);
        }

        var length = BinaryPrimitives.ReadUInt16BigEndian(lengthPlain);
        if (length == 0 || length > MaxChunk)
            throw new TunnelException($"VMess 块长度异常:{length}");

        var body = new byte[length + AeadCipher.TagSize];
        if (!await ReadExactAsync(body, ct).ConfigureAwait(false))
            return false;

        var plain = new byte[length];
        VmessProtocol.WriteBodyNonce(_recvNonce, _iv, _recvCount++);
        try
        {
            _recv.Decrypt(_recvNonce, body.AsSpan(0, length), body.AsSpan(length), plain);
        }
        catch (CryptographicException ex)
        {
            throw new TunnelException("VMess 解密失败:用户 id 或加密方式与节点不一致", ex);
        }

        _plain = plain;
        _plainPos = 0;
        return true;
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
        {
            _send?.Dispose();
            _recv?.Dispose();
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
