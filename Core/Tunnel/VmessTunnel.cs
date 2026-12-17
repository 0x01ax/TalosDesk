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
        var cmdKey = VmessProtocol.CmdKey(uuid);

        var bodyKey = RandomNumberGenerator.GetBytes(16);
        var bodyIv = RandomNumberGenerator.GetBytes(16);

        var outer = await TunnelDialer.DialAsync(_node, ct).ConfigureAwait(false);
        try
        {
            var header = BuildRequestHeader(host, port, bodyKey, bodyIv, SecurityNibble());
            var sealedHeader = VmessProtocol.SealHeader(cmdKey, header);

            await outer.WriteAsync(sealedHeader, ct).ConfigureAwait(false);
            await outer.FlushAsync(ct).ConfigureAwait(false);

            var zero = _node.Method.Equals("zero", StringComparison.OrdinalIgnoreCase)
                || _node.Method.Equals("none", StringComparison.OrdinalIgnoreCase);
            return new VmessStream(outer, bodyKey, bodyIv, zero ? null : "aes-128-gcm");
        }
        catch
        {
            outer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 请求头里那个「安全方式」半字节。v2ray 的 SecurityType 枚举是
    /// 0=UNKNOWN、1=LEGACY、2=AUTO、3=AES128_GCM、4=CHACHA20_POLY1305、5=NONE、6=ZERO。
    /// 服务端按这个值选 body 解密方式,不能填 AUTO;订阅里的 auto 一律当 AES-128-GCM。
    /// 枚举里的 ZERO(6) 服务端根本没有实现(DecodeRequestBody 落到 default 直接报错),
    /// 所以 zero 只能按 NONE 发,靠「不加密 + 带长度分块」表达。
    /// </summary>
    private byte SecurityNibble() => SecurityNibbleFor(_node.Method);

    /// <summary>方法名 → 安全方式半字节。单独拆出来是为了让测试能逐条钉住映射。</summary>
    internal static byte SecurityNibbleFor(string method) =>
        method.Equals("zero", StringComparison.OrdinalIgnoreCase)
            || method.Equals("none", StringComparison.OrdinalIgnoreCase) ? (byte)5
        : (byte)3;

    /// <summary>
    /// 明文请求头,按 v2ray-core 的 RequestHeader.Encode 逐字节对齐:
    ///   版本(1) + bodyIV(16) + bodyKey(16) + 响应头认证(1) + 选项(1) +
    ///   (填充长度&lt;&lt;4 | 安全方式)(1) + 保留(1) + 命令(1) + 端口(2) + 地址 + 填充 + FNV1a(4)。
    ///
    /// 【两处容易写反的地方】IV 在 Key 前面;端口在地址前面(addrParser 带 PortThenAddress)。
    /// 尾部那 4 字节校验是 v2ray 服务端逐字节核对的,漏了就会被当成「认证失败」直接掐断。
    /// </summary>
    internal static byte[] BuildRequestHeader(string host, int port, byte[] bodyKey, byte[] bodyIv, byte security)
    {
        var address = TunnelCrypto.TargetAddress(host, port, TargetStyle.Vless);
        var paddingLen = Random.Shared.Next(0, 16);

        var header = new byte[1 + 16 + 16 + 1 + 1 + 1 + 1 + 1 + address.Length + paddingLen + 4];
        var at = 0;
        header[at++] = 1; // 版本
        bodyIv.CopyTo(header, at);
        at += 16;
        bodyKey.CopyTo(header, at);
        at += 16;
        header[at++] = 0; // 响应头认证:0 = 服务端回的那个字节也必须是 0
        header[at++] = 0x01; // 选项:ChunkStream(NONE 方式靠它区分「原始流」与「带长度分块」)
        header[at++] = (byte)((paddingLen << 4) | security);
        header[at++] = 0; // 保留字节
        header[at++] = 0x01; // TCP
        address.CopyTo(header, at);
        at += address.Length;
        if (paddingLen > 0)
        {
            RandomNumberGenerator.Fill(header.AsSpan(at, paddingLen));
            at += paddingLen;
        }
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(at), VmessProtocol.Fnv1a32(header.AsSpan(0, at)));
        return header;
    }
}

/// <summary>
/// VMess 的 body 流:服务端响应头 + 「长度 + 密文」分块。
///
/// 【两条容易弄错的约定】长度字段是明文,值等于「载荷 + 16 字节 tag」;
/// 收方向的密钥与 IV 不是请求那套,而是 SHA256(请求 key/IV) 的前 16 字节。
/// </summary>
internal sealed class VmessStream : Stream
{
    private const int MaxChunk = 0x3FFF;

    private readonly Stream _inner;
    private readonly AeadCipher? _send;
    private readonly AeadCipher? _recv;
    private readonly AeadCipher _responseLength;
    private readonly AeadCipher _responsePayload;
    private readonly byte[] _sendIv;
    private readonly byte[] _recvIv;
    private readonly byte[] _responseLengthNonce;
    private readonly byte[] _responsePayloadNonce;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly byte[] _sendNonce = new byte[AeadCipher.NonceSize];
    private readonly byte[] _recvNonce = new byte[AeadCipher.NonceSize];

    private int _sendCount;
    private int _recvCount;
    private bool _responseRead;

    private byte[] _plain = Array.Empty<byte>();
    private int _plainPos;

    public VmessStream(Stream inner, byte[] bodyKey, byte[] bodyIv, string? method)
    {
        _inner = inner;
        _sendIv = bodyIv;

        // 响应方向:AEAD 模式下 key/IV 都再走一次 SHA256 截 16 字节。
        var responseKey = SHA256.HashData(bodyKey)[..16];
        var responseIv = SHA256.HashData(bodyIv)[..16];
        _recvIv = responseIv;

        if (method is not null)
        {
            _send = new AeadCipher(method, bodyKey);
            _recv = new AeadCipher(method, responseKey);
        }

        // 响应头自己还有一层 AEAD,密钥由响应 key/IV 再派生,与服务端对称。
        _responseLength = new AeadCipher("aes-128-gcm",
            VmessProtocol.KdfText(responseKey, VmessProtocol.SaltResponseLengthKey)[..16]);
        _responsePayload = new AeadCipher("aes-128-gcm",
            VmessProtocol.KdfText(responseKey, VmessProtocol.SaltResponsePayloadKey)[..16]);
        _responseLengthNonce = VmessProtocol.KdfText(responseIv, VmessProtocol.SaltResponseLengthNonce)[..12];
        _responsePayloadNonce = VmessProtocol.KdfText(responseIv, VmessProtocol.SaltResponsePayloadNonce)[..12];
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
            if (!_responseRead)
            {
                await ReadResponseHeaderAsync(ct).ConfigureAwait(false);
                _responseRead = true;
                continue;
            }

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

    /// <summary>
    /// 服务端在连上目标后马上先发响应头:18 字节加密的长度块 + 加密的头负载。
    /// 不把它读掉的话,后面会把头当成分块长度解,干什么都失败。
    /// </summary>
    private async Task ReadResponseHeaderAsync(CancellationToken ct)
    {
        var lengthBlock = new byte[2 + AeadCipher.TagSize];
        if (!await ReadExactAsync(lengthBlock, ct).ConfigureAwait(false))
            throw new TunnelException("VMess 服务端在响应头之前就断开了:节点未接受请求头");

        var lengthPlain = new byte[2];
        try
        {
            _responseLength.Decrypt(_responseLengthNonce, lengthBlock.AsSpan(0, 2), lengthBlock.AsSpan(2), lengthPlain);
        }
        catch (CryptographicException ex)
        {
            throw new TunnelException("VMess 响应头解密失败:用户 id / 加密方式与节点不一致", ex);
        }

        var length = BinaryPrimitives.ReadUInt16BigEndian(lengthPlain);
        if (length is < 4 or > 512)
            throw new TunnelException($"VMess 响应头长度异常:{length}");

        var body = new byte[length + AeadCipher.TagSize];
        if (!await ReadExactAsync(body, ct).ConfigureAwait(false))
            throw new TunnelException("VMess 响应头读到一半连接就断了");

        var plain = new byte[length];
        try
        {
            _responsePayload.Decrypt(_responsePayloadNonce, body.AsSpan(0, length), body.AsSpan(length), plain);
        }
        catch (CryptographicException ex)
        {
            throw new TunnelException("VMess 响应头解密失败:用户 id / 加密方式与节点不一致", ex);
        }

        // 第一个字节是服务端把请求里那个响应头认证字节原样抄回来。
        if (plain[0] != 0)
            throw new TunnelException($"VMess 响应头不匹配:{plain[0]}");
    }

    private async Task WriteChunkAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var lengthPlain = new byte[2];

        if (_send is null)
        {
            BinaryPrimitives.WriteUInt16BigEndian(lengthPlain, (ushort)payload.Length);
            await _inner.WriteAsync(lengthPlain, ct).ConfigureAwait(false);
            await _inner.WriteAsync(payload, ct).ConfigureAwait(false);
            return;
        }

        // 长度字段是明文,而且算的是「载荷 + tag」的长度:服务端先读 2 字节定长,
        // 再把剩下的整块丢给 AEAD 开。
        BinaryPrimitives.WriteUInt16BigEndian(lengthPlain, (ushort)(payload.Length + AeadCipher.TagSize));

        VmessProtocol.WriteBodyNonce(_sendNonce, _sendIv, _sendCount++);
        var body = new byte[payload.Length + AeadCipher.TagSize];
        _send.Encrypt(_sendNonce, payload.Span, body.AsSpan(0, payload.Length), body.AsSpan(payload.Length));

        await _inner.WriteAsync(lengthPlain, ct).ConfigureAwait(false);
        await _inner.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private async Task<bool> ReadChunkAsync(CancellationToken ct)
    {
        var lengthBytes = new byte[2];
        if (!await ReadExactAsync(lengthBytes, ct).ConfigureAwait(false))
            return false;

        var length = BinaryPrimitives.ReadUInt16BigEndian(lengthBytes);
        if (length == 0)
            return false;

        if (_recv is null)
        {
            if (length > MaxChunk)
                throw new TunnelException($"VMess 块长度异常:{length}");

            var plainBody = new byte[length];
            if (!await ReadExactAsync(plainBody, ct).ConfigureAwait(false))
                return false;

            _plain = plainBody;
            _plainPos = 0;
            return true;
        }

        if (length < AeadCipher.TagSize || length > MaxChunk + AeadCipher.TagSize)
            throw new TunnelException($"VMess 块长度异常:{length}");

        var body = new byte[length];
        if (!await ReadExactAsync(body, ct).ConfigureAwait(false))
            return false;

        var plainLength = length - AeadCipher.TagSize;
        if (plainLength == 0)
            return false; // 服务端用「只有 tag 的空块」表示正文结束

        var plain = new byte[plainLength];
        VmessProtocol.WriteBodyNonce(_recvNonce, _recvIv, _recvCount++);
        try
        {
            _recv.Decrypt(_recvNonce, body.AsSpan(0, plainLength), body.AsSpan(plainLength), plain);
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
            _responseLength.Dispose();
            _responsePayload.Dispose();
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
