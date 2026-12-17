using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace TalosDesk.Tunnel;

/// <summary>
/// Shadowsocks 经典 AEAD(SIP004) 的双向流。
///
/// 线格式:
///   客户端 → 服务端: salt(keySize) + 若干块
///   每块: 加密后的长度(2+16) + 加密后的负载(len+16)
///   非ce: 12 字节,前 4 字节为 0,后 8 字节小端计数;长度与负载各消耗一个计数。
///
/// 【为什么要包成 Stream】上层(SSH/RDP/HTTP)只认字节流,块边界是这条流自己的事。
/// 读侧负责把块拼回来,写侧负责按 0x3FFF 切片(规范上限)。
/// </summary>
internal sealed class SsAeadStream : Stream
{
    /// <summary>单个块的最大明文长度(SIP004 规定)。</summary>
    private const int MaxChunk = 0x3FFF;

    private readonly Stream _inner;
    private readonly string _method;
    private readonly byte[] _masterKey;

    private readonly byte[] _sendNonce = new byte[AeadCipher.NonceSize];
    private readonly byte[] _recvNonce = new byte[AeadCipher.NonceSize];
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private AeadCipher? _sendCipher;
    private AeadCipher? _recvCipher;
    private bool _recvSaltRead;

    private byte[] _plain = Array.Empty<byte>();
    private int _plainPos;

    public SsAeadStream(Stream inner, string method, byte[] masterKey)
    {
        _inner = inner;
        _method = method;
        _masterKey = masterKey;
    }

    /// <summary>先把 salt 发出去,再发第一块(通常是目标地址)。这一步必须在读任何数据之前做。</summary>
    public async Task StartAsync(string host, int port, CancellationToken ct)
    {
        var salt = RandomNumberGenerator.GetBytes(_masterKey.Length);
        var subkey = TunnelCrypto.HkdfSha1(_masterKey, salt, "ss-subkey", _masterKey.Length);
        _sendCipher = new AeadCipher(_method, subkey);

        await _inner.WriteAsync(salt, ct).ConfigureAwait(false);
        await WriteChunkAsync(TunnelCrypto.TargetAddress(host, port, TargetStyle.Socks5), ct).ConfigureAwait(false);
        await _inner.FlushAsync(ct).ConfigureAwait(false);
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

        if (!_recvSaltRead && !await ReadSaltAsync(ct).ConfigureAwait(false))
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

    // ---- 块收发 ----

    private async Task WriteChunkAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var cipher = _sendCipher ?? throw new TunnelException("SS 流还没开始");
        var lengthBlock = new byte[2 + AeadCipher.TagSize];
        var lengthPlain = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(lengthPlain, (ushort)payload.Length);

        cipher.Encrypt(_sendNonce, lengthPlain, lengthBlock.AsSpan(0, 2), lengthBlock.AsSpan(2, AeadCipher.TagSize));
        AeadCipher.Increment(_sendNonce);

        var body = new byte[payload.Length + AeadCipher.TagSize];
        cipher.Encrypt(_sendNonce, payload.Span, body.AsSpan(0, payload.Length), body.AsSpan(payload.Length, AeadCipher.TagSize));
        AeadCipher.Increment(_sendNonce);

        await _inner.WriteAsync(lengthBlock, ct).ConfigureAwait(false);
        await _inner.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private async Task<bool> ReadSaltAsync(CancellationToken ct)
    {
        var salt = new byte[_masterKey.Length];
        if (!await ReadExactAsync(salt, ct).ConfigureAwait(false))
            return false;

        var subkey = TunnelCrypto.HkdfSha1(_masterKey, salt, "ss-subkey", _masterKey.Length);
        _recvCipher = new AeadCipher(_method, subkey);
        _recvSaltRead = true;
        return true;
    }

    private async Task<bool> ReadChunkAsync(CancellationToken ct)
    {
        var cipher = _recvCipher ?? throw new TunnelException("SS 流还没开始");

        var lengthBlock = new byte[2 + AeadCipher.TagSize];
        if (!await ReadExactAsync(lengthBlock, ct).ConfigureAwait(false))
            return false;

        var lengthPlain = new byte[2];
        try
        {
            cipher.Decrypt(_recvNonce, lengthBlock.AsSpan(0, 2), lengthBlock.AsSpan(2, AeadCipher.TagSize), lengthPlain);
        }
        catch (CryptographicException ex)
        {
            throw new TunnelException("SS 解密失败:口令或加密方式与节点不一致", ex);
        }
        AeadCipher.Increment(_recvNonce);

        var length = BinaryPrimitives.ReadUInt16BigEndian(lengthPlain);
        if (length == 0 || length > MaxChunk)
            throw new TunnelException($"SS 块长度异常:{length}");

        var body = new byte[length + AeadCipher.TagSize];
        if (!await ReadExactAsync(body, ct).ConfigureAwait(false))
            return false;

        var plain = new byte[length];
        try
        {
            cipher.Decrypt(_recvNonce, body.AsSpan(0, length), body.AsSpan(length, AeadCipher.TagSize), plain);
        }
        catch (CryptographicException ex)
        {
            throw new TunnelException("SS 解密失败:口令或加密方式与节点不一致", ex);
        }
        AeadCipher.Increment(_recvNonce);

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
            _sendCipher?.Dispose();
            _recvCipher?.Dispose();
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
