using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace TalosDesk.Tunnel;

/// <summary>
/// Shadowsocks 2022(SIP022) 的双向流。
///
/// 与经典 AEAD 的差别只有两处:
///   1. 子密钥用 BLAKE3 keyed hash(PSK, salt) 派生,不是 HKDF-SHA1;
///   2. 首个长度藏在「固定长度头」里(type + 时间戳 + 首段长度),
///      之后才是「长度 + 负载」的常规分块。响应头里还带客户端 salt 防重放。
///
/// 其余的分块规则(非ce 小端计数、0x3FFF 上限)与经典 AEAD 一致。
/// </summary>
internal sealed class Ss2022Stream : Stream
{
    private const int MaxChunk = 0x3FFF;

    private readonly Stream _inner;
    private readonly string _method;
    private readonly byte[] _psk;
    private readonly int _keySize;

    private readonly byte[] _sendNonce = new byte[AeadCipher.NonceSize];
    private readonly byte[] _recvNonce = new byte[AeadCipher.NonceSize];
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private readonly byte[] _sendSalt;

    private AeadCipher? _sendCipher;
    private AeadCipher? _recvCipher;
    private bool _recvStarted;

    private byte[] _plain = Array.Empty<byte>();
    private int _plainPos;

    public Ss2022Stream(Stream inner, string method, byte[] psk)
    {
        _inner = inner;
        _method = method;
        _psk = psk;
        _keySize = psk.Length;
        _sendSalt = RandomNumberGenerator.GetBytes(_keySize);
    }

    public async Task StartAsync(byte[] address, CancellationToken ct)
    {
        var subkey = Blake3.KeyedHash(_psk, _sendSalt)[.._keySize];
        _sendCipher = new AeadCipher(_method, subkey);

        await _inner.WriteAsync(_sendSalt, ct).ConfigureAwait(false);

        var first = address.Length > MaxChunk ? address[..MaxChunk] : address;
        var header = new byte[11];
        header[0] = 0; // 客户端请求
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(1), (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(9), (ushort)first.Length);

        var headerBlock = new byte[header.Length + AeadCipher.TagSize];
        _sendCipher.Encrypt(_sendNonce, header, headerBlock.AsSpan(0, header.Length), headerBlock.AsSpan(header.Length));
        AeadCipher.Increment(_sendNonce);

        var bodyBlock = new byte[first.Length + AeadCipher.TagSize];
        _sendCipher.Encrypt(_sendNonce, first, bodyBlock.AsSpan(0, first.Length), bodyBlock.AsSpan(first.Length));
        AeadCipher.Increment(_sendNonce);

        await _inner.WriteAsync(headerBlock, ct).ConfigureAwait(false);
        await _inner.WriteAsync(bodyBlock, ct).ConfigureAwait(false);
        await _inner.FlushAsync(ct).ConfigureAwait(false);

        // 地址本身也超长(不可能,域名 255 + 端口 2)时,余下的按普通块补发。
        if (address.Length > first.Length)
            await WriteAsync(address.AsMemory(first.Length), ct).ConfigureAwait(false);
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

        if (!_recvStarted && !await StartRecvAsync(ct).ConfigureAwait(false))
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

    // ---- 收发 ----

    private async Task WriteChunkAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var cipher = _sendCipher ?? throw new TunnelException("SS2022 流还没开始");

        var lengthPlain = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(lengthPlain, (ushort)payload.Length);

        var lengthBlock = new byte[2 + AeadCipher.TagSize];
        cipher.Encrypt(_sendNonce, lengthPlain, lengthBlock.AsSpan(0, 2), lengthBlock.AsSpan(2));
        AeadCipher.Increment(_sendNonce);

        var body = new byte[payload.Length + AeadCipher.TagSize];
        cipher.Encrypt(_sendNonce, payload.Span, body.AsSpan(0, payload.Length), body.AsSpan(payload.Length));
        AeadCipher.Increment(_sendNonce);

        await _inner.WriteAsync(lengthBlock, ct).ConfigureAwait(false);
        await _inner.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private async Task<bool> StartRecvAsync(CancellationToken ct)
    {
        var salt = new byte[_keySize];
        if (!await ReadExactAsync(salt, ct).ConfigureAwait(false))
            return false;

        var subkey = Blake3.KeyedHash(_psk, salt)[.._keySize];
        _recvCipher = new AeadCipher(_method, subkey);

        // 响应固定头:type(1) + 时间戳(8) + 客户端 salt(keySize) + 首段长度(2)
        var headerLength = 11 + _keySize;
        var headerBlock = new byte[headerLength + AeadCipher.TagSize];
        if (!await ReadExactAsync(headerBlock, ct).ConfigureAwait(false))
            return false;

        var header = new byte[headerLength];
        try
        {
            _recvCipher.Decrypt(_recvNonce, headerBlock.AsSpan(0, headerLength), headerBlock.AsSpan(headerLength), header);
        }
        catch (CryptographicException ex)
        {
            throw new TunnelException("SS2022 解密失败:PSK 或加密方式与节点不一致", ex);
        }
        AeadCipher.Increment(_recvNonce);

        if (header[0] != 1)
            throw new TunnelException($"SS2022 响应类型异常:{header[0]}");

        var echoed = header.AsSpan(9, _keySize);
        if (!echoed.SequenceEqual(_sendSalt))
            throw new TunnelException("SS2022 响应里的 salt 与请求不一致(可能是重放或中转改包)");

        var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(9 + _keySize));
        if (length > MaxChunk)
            throw new TunnelException($"SS2022 首段长度异常:{length}");

        _recvStarted = true;
        return await ReadPayloadAsync(length, ct).ConfigureAwait(false);
    }

    private async Task<bool> ReadChunkAsync(CancellationToken ct)
    {
        var cipher = _recvCipher ?? throw new TunnelException("SS2022 流还没开始");

        var lengthBlock = new byte[2 + AeadCipher.TagSize];
        if (!await ReadExactAsync(lengthBlock, ct).ConfigureAwait(false))
            return false;

        var lengthPlain = new byte[2];
        try
        {
            cipher.Decrypt(_recvNonce, lengthBlock.AsSpan(0, 2), lengthBlock.AsSpan(2), lengthPlain);
        }
        catch (CryptographicException ex)
        {
            throw new TunnelException("SS2022 解密失败:PSK 或加密方式与节点不一致", ex);
        }
        AeadCipher.Increment(_recvNonce);

        var length = BinaryPrimitives.ReadUInt16BigEndian(lengthPlain);
        if (length == 0 || length > MaxChunk)
            throw new TunnelException($"SS2022 块长度异常:{length}");

        return await ReadPayloadAsync(length, ct).ConfigureAwait(false);
    }

    private async Task<bool> ReadPayloadAsync(int length, CancellationToken ct)
    {
        var cipher = _recvCipher!;
        var body = new byte[length + AeadCipher.TagSize];
        if (!await ReadExactAsync(body, ct).ConfigureAwait(false))
            return false;

        var plain = new byte[length];
        try
        {
            cipher.Decrypt(_recvNonce, body.AsSpan(0, length), body.AsSpan(length), plain);
        }
        catch (CryptographicException ex)
        {
            throw new TunnelException("SS2022 解密失败:PSK 或加密方式与节点不一致", ex);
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
