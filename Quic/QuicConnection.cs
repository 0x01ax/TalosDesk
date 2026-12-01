using System.IO;
using System.Net;
using System.Net.Sockets;

namespace TalosDesk.Quic;

/// <summary>
/// UDP 层的整包改写。Hysteria2 的 salamander 混淆就挂在这一层:
/// 它不碰 QUIC 的任何字段,只是把每个数据报当成不透明字节块改写。
///
/// 【为什么做成接口而不是写死 BLAKE2b】QUIC 本身与混淆无关;
/// 把混淆算法硬编码进连接层,以后再加一种混淆就得动 QUIC 的核心收发路径。
/// </summary>
public interface IQuicDatagramCodec
{
    /// <summary>发包:明文数据报 → 线上字节。</summary>
    byte[] Wrap(ReadOnlySpan<byte> datagram);

    /// <summary>收包:线上字节 → 明文数据报。认不出(垃圾包/别的协议)返回 null。</summary>
    byte[]? Unwrap(ReadOnlySpan<byte> datagram);
}

public sealed class QuicConnectOptions
{
    /// <summary>SNI。Hysteria2 里就是节点配置的 sni/peer。</summary>
    public string ServerName { get; init; } = "";

    public string[] AlpnProtocols { get; init; } = { "h3" };

    public bool AllowInsecure { get; init; }

    /// <summary>
    /// 证书钉扎(Hysteria2 的 pinSHA256,十六进制,可带 ":" / "-",大小写不敏)。
    /// 空就是裸信任链;非空则要求叶子证书 DER 的 SHA-256 完全相等。
    /// </summary>
    public string PinSha256 { get; init; } = "";

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>整包混淆;空就是裸 QUIC。</summary>
    public IQuicDatagramCodec? Obfuscator { get; init; }
}

/// <summary>
/// 一条 QUIC v1 客户端连接(RFC 9000)。跑在 UDP 上,自己管加密级别切换、
/// ACK、简单重传与流。
///
/// 【为什么是「简单」重传】完整 QUIC 的丢失检测有 RTT 估计、PTO、拥塞控制。
/// 这里按固定 400ms 超时重发未确认的帧 —— 隧道场景(终端、HTTP 请求)
/// 对吞吐不敏感,但对「丢一个包就卡死」零容忍,固定超时足够稳且看得懂。
///
/// 【为什么 ACK 立刻发】服务器要等 ACK 才会把拥塞窗口往前推,也会据此决定重传。
/// 攒着 ACK 会让我们在首个 RTT 内表现成「不回话」,握手直接超时。
/// </summary>
public sealed class QuicConnection : IDisposable
{
    private const int MaxDatagramSize = 1200;
    private const int MaxStreamChunk = 900;
    private static readonly TimeSpan Rto = TimeSpan.FromMilliseconds(400);
    private const int MaxAttempts = 5;

    private sealed class SentPacket
    {
        public required QuicLevel Level { get; init; }
        public required ulong PacketNumber { get; init; }
        public required byte[] Frames { get; init; }
        public required DateTime SentAt { get; init; }
        public int Attempts { get; set; }
    }

    private sealed class CryptoBuffer
    {
        public readonly SortedDictionary<ulong, byte[]> Pending = new();
        public ulong Offset;
    }

    private readonly Socket _socket;
    private readonly EndPoint _remote;
    private readonly QuicConnectOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<bool> _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly byte[] _sourceCid = new byte[8];
    private byte[] _destinationCid = new byte[8];
    private byte[] _retryToken = Array.Empty<byte>();

    private Tls13Handshake _tls;

    private QuicPacketKeys _initialSend;
    private QuicPacketKeys _initialRecv;
    private QuicPacketKeys? _handshakeSend;
    private QuicPacketKeys? _handshakeRecv;
    private QuicPacketKeys? _appSend;
    private QuicPacketKeys? _appRecv;

    private readonly Dictionary<QuicLevel, CryptoBuffer> _crypto = new()
    {
        [QuicLevel.Initial] = new CryptoBuffer(),
        [QuicLevel.Handshake] = new CryptoBuffer(),
        // 1-RTT 也有 CRYPTO:握手完成后服务端还会发 NewSessionTicket。
        // 没有这个桶就会把「正常的新会话票据」当成炸包,整条连接直接判死。
        [QuicLevel.OneRtt] = new CryptoBuffer(),
    };

    private readonly HashSet<ulong> _recvInitial = new();
    private readonly HashSet<ulong> _recvHandshake = new();
    private readonly HashSet<ulong> _recvApp = new();
    private readonly bool[] _ackPending = new bool[4];

    private readonly List<SentPacket> _outstanding = new();
    private readonly object _outstandingGate = new();

    private ulong _nextPnInitial;
    private ulong _nextPnHandshake;
    private ulong _nextPnApp;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Dictionary<ulong, QuicStream> _streams = new();
    private ulong _nextStreamId;
    private ulong _nextUniStreamId = 2;

    // 发送侧流控(对端给的额度)与接收侧额度(我们自己给出去的)。
    private long _peerMaxData;
    private long _peerMaxStreamData;
    private long _sentData;
    private readonly Dictionary<ulong, long> _streamSent = new();

    private long _recvMaxData = 1 << 20;
    private long _recvData;
    private long _recvMaxStreamData = 1 << 18;
    private readonly Dictionary<ulong, long> _streamRecv = new();

    private TaskCompletionSource _flowSignal = NewSignal();
    private volatile string _closedReason = "";

    private QuicConnection(string host, int port, QuicConnectOptions options)
    {
        _options = options;
        _remote = new IPEndPoint(Resolve(host), port);
        _socket = new Socket(_remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        System.Security.Cryptography.RandomNumberGenerator.Fill(_sourceCid);
        System.Security.Cryptography.RandomNumberGenerator.Fill(_destinationCid);

        _tls = new Tls13Handshake(new Tls13Options
        {
            ServerName = options.ServerName,
            AlpnProtocols = options.AlpnProtocols,
            AllowInsecure = options.AllowInsecure,
            PinnedCertificateSha256 = options.PinSha256.Length > 0
                ? CertificatePin.Parse(options.PinSha256)
                : null,
            TransportParameters = QuicTransportParameters.BuildClient(_sourceCid),
        });

        // Initial 密钥只看客户端第一个包的 DCID(RFC 9001 §5.2)。
        (_initialSend, _initialRecv) = QuicHkdf.DeriveInitial(_destinationCid);
    }

    /// <summary>协商出来的 ALPN(收完 ServerHello 之后才有值)。</summary>
    public string NegotiatedAlpn => _tls.NegotiatedAlpn;

    /// <summary>服务端证书(调试与日志用)。</summary>
    public System.Security.Cryptography.X509Certificates.X509Certificate2? ServerCertificate => _tls.ServerCertificate;

    public bool HandshakeComplete => _handshake.Task.IsCompletedSuccessfully;

    // ---- 建立 ----

    public static async Task<QuicConnection> ConnectAsync(string host, int port, QuicConnectOptions options, CancellationToken ct)
    {
        var connection = new QuicConnection(host, port, options);
        try
        {
            await connection.StartAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private async Task StartAsync(CancellationToken ct)
    {
        _socket.Connect(_remote);

        var receive = Task.Run(ReceiveLoopAsync, CancellationToken.None);
        var timer = Task.Run(TimerLoopAsync, CancellationToken.None);

        var clientHello = _tls.CreateClientHello();
        var frames = new QuicWriter();
        QuicFrames.WriteCrypto(frames, 0, clientHello);
        await SendFramesAsync(QuicLevel.Initial, frames.ToArray(), ct).ConfigureAwait(false);

        try
        {
            await _handshake.Task.WaitAsync(_options.Timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            var reason = _closedReason.Length > 0 ? $"({_closedReason})" : "";
            throw new QuicException($"QUIC 握手超时{reason}");
        }

        _ = receive;
        _ = timer;
    }

    private static IPAddress Resolve(string host)
    {
        if (IPAddress.TryParse(host, out var literal))
            return literal;

        var addresses = Dns.GetHostAddresses(host);
        // 优先 IPv4:机场节点的 AAAA 常常是坏的,连不上还拖慢超时。
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault()
            ?? throw new QuicException($"解析不出 {host} 的地址");
    }

    // ---- 流 ----

    /// <summary>开一条客户端发起的双向流。Hysteria2 的每条 TCP 连接对应一条。</summary>
    public QuicStream OpenStream()
    {
        var stream = new QuicStream(this, _nextStreamId, bidirectional: true);
        _streams[_nextStreamId] = stream;
        _streamSent[_nextStreamId] = 0;
        _nextStreamId += 4;   // 客户端发起的双向流 ID 是 0,4,8…
        return stream;
    }

    /// <summary>开一条客户端发起的单向流。HTTP/3 的控制流与 QPACK 流走这里。</summary>
    public QuicStream OpenUniStream()
    {
        var stream = new QuicStream(this, _nextUniStreamId, bidirectional: false);
        _streams[_nextUniStreamId] = stream;
        _streamSent[_nextUniStreamId] = 0;
        _nextUniStreamId += 4;   // 单向流 ID 是 2,6,10…
        return stream;
    }

    internal async Task SendStreamAsync(ulong streamId, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var offset = _streamSent.TryGetValue(streamId, out var sent) ? (ulong)sent : 0;

        while (data.Length > 0)
        {
            // 先等额度,再按额度切块。没有额度时死等会让用户以为卡死,所以带超时。
            await WaitForCreditAsync(streamId, ct).ConfigureAwait(false);

            var credit = Math.Min(_peerMaxData - _sentData, _peerMaxStreamData - (long)offset);
            if (credit <= 0)
                continue;

            var chunk = (int)Math.Min(Math.Min(credit, data.Length), MaxStreamChunk);
            var frames = new QuicWriter(32 + chunk);
            QuicFrames.WriteStream(frames, streamId, offset, data.Span[..chunk], fin: false);

            await SendFramesAsync(QuicLevel.OneRtt, frames.ToArray(), ct).ConfigureAwait(false);

            offset += (ulong)chunk;
            _streamSent[streamId] = (long)offset;
            _sentData += chunk;
            data = data[chunk..];
        }
    }

    internal void SendStreamFin(ulong streamId)
    {
        var offset = _streamSent.TryGetValue(streamId, out var sent) ? (ulong)sent : 0;

        // FIN 是「偏移到这儿就没有了」的声明,空载荷也要发帧。
        var frames = new QuicWriter(32);
        QuicFrames.WriteStream(frames, streamId, offset, ReadOnlySpan<byte>.Empty, fin: true);
        SendFireAndForget(QuicLevel.OneRtt, frames.ToArray());
    }

    private async Task WaitForCreditAsync(ulong streamId, CancellationToken ct)
    {
        var offset = _streamSent.TryGetValue(streamId, out var sent) ? sent : 0;
        if (Math.Min(_peerMaxData - _sentData, _peerMaxStreamData - offset) > 0)
            return;
        var signal = _flowSignal;
        try
        {
            await signal.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new QuicException($"{streamId} 号流等发送额度超时(对端一直没给 MAX_DATA)");
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void WakeWriters()
    {
        var old = _flowSignal;
        _flowSignal = NewSignal();
        old.TrySetResult();
    }

    // ---- 发送 ----

    private void SendFireAndForget(QuicLevel level, byte[] frames) =>
        _ = SendFramesAsync(level, frames, CancellationToken.None).ContinueWith(
            t => _closedReason = t.Exception?.GetBaseException().Message ?? _closedReason,
            TaskContinuationOptions.OnlyOnFaulted);

    // ---- 抓包 ----

    /// <summary>
    /// 抓包开关:环境变量 TALOS_QUIC_DUMP 指向一个目录时,把收到的数据报、发出去的数据报
    /// 以及喂给 TLS 的握手字节各追加一份。
    ///
    /// 自研协议栈出问题时,「实际收到的字节」比任何推断都可靠 —— 握手错一位就会表现为
    /// 几层之外的一句「越界」。平时这个变量不设,开销只是一个空字符串判断。
    /// </summary>
    private static readonly string? DumpDir = Environment.GetEnvironmentVariable("TALOS_QUIC_DUMP");

    private static void Dump(string name, ReadOnlySpan<byte> data)
    {
        if (string.IsNullOrEmpty(DumpDir))
            return;

        try
        {
            Directory.CreateDirectory(DumpDir);
            using var stream = new FileStream(
                Path.Combine(DumpDir, name), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 抓包失败不该把协议带下水。
        }
    }

    /// <summary>
    /// 帧级追踪:同一个开关下往 trace.log 追加一行行文本(收/发了哪个级别的什么帧)。
    /// 抓包只给字节,而「握手通了之后对方彻底不理你」这类问题要看的是帧序列 ——
    /// 是没收到响应,还是收到了却被当成未知帧。
    /// </summary>
    private static void Trace(string message)
    {
        if (string.IsNullOrEmpty(DumpDir))
            return;

        try
        {
            Directory.CreateDirectory(DumpDir);
            File.AppendAllText(Path.Combine(DumpDir, "trace.log"), message + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private async Task SendFramesAsync(QuicLevel level, byte[] frames, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (keys, packetNumber) = NextPacketNumber(level);
            if (keys is null)
                return;   // 这个级别的密钥还没就绪(比如服务端握手包还没到)

            var packet = BuildPacket(level, packetNumber, frames, keys);
            lock (_outstandingGate)
            {
                _outstanding.Add(new SentPacket
                {
                    Level = level,
                    PacketNumber = packetNumber,
                    Frames = frames,
                    SentAt = DateTime.UtcNow,
                });
            }

            // 混淆改写发生在最后一步:QUIC 的包长、包头保护、ACK 全都按明文算,
            // 只有「字节出网卡」这件事换了一副样子。
            var wire = _options.Obfuscator?.Wrap(packet) ?? packet;

            await _socket.SendAsync(wire, SocketFlags.None, ct).ConfigureAwait(false);
            Dump("sent.bin", wire);
            Trace($"send {level} pn={packetNumber} {packet.Length}B frames={frames.Length}B");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private (QuicPacketKeys? Keys, ulong PacketNumber) NextPacketNumber(QuicLevel level)
    {
        switch (level)
        {
            case QuicLevel.Initial:
                return (_initialSend, _nextPnInitial++);
            case QuicLevel.Handshake:
                return (_handshakeSend, _nextPnHandshake++);
            default:
                return (_appSend, _nextPnApp++);
        }
    }

    private byte[] BuildPacket(QuicLevel level, ulong packetNumber, byte[] frames, QuicPacketKeys keys)
    {
        var pnLength = PickPacketNumberLength(packetNumber);

        if (level is QuicLevel.Initial or QuicLevel.Handshake)
        {
            var type = level == QuicLevel.Initial ? QuicPacketType.Initial : QuicPacketType.Handshake;
            var token = level == QuicLevel.Initial ? _retryToken : Array.Empty<byte>();

            byte[] packet;
            var extraPadding = 0;
            // 客户端首个 Initial 必须撑到 1200 字节;补到刚好够为止(最多算两轮,
            // 因为 padding 字节本身会让 length 字段的 varint 长度变化)。
            do
            {
                var padded = new QuicWriter(frames.Length + extraPadding);
                padded.WriteBytes(frames);
                if (extraPadding > 0)
                    QuicFrames.WritePadding(padded, extraPadding);

                packet = QuicPacket.BuildLong(type, QuicPacket.Version1, _destinationCid, _sourceCid, token, packetNumber, padded.Span, keys, pnLength);
                if (packet.Length >= MaxDatagramSize)
                    break;

                extraPadding += MaxDatagramSize - packet.Length;
            }
            while (packet.Length < MaxDatagramSize);

            return packet;
        }

        return QuicPacket.BuildShort(_destinationCid, packetNumber, frames, keys, pnLength);
    }

    private static int PickPacketNumberLength(ulong packetNumber) => packetNumber switch
    {
        < 1UL << 8 => 1,
        < 1UL << 16 => 2,
        < 1UL << 24 => 3,
        _ => 4,
    };

    // ---- 接收 ----

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[2048];
        while (!_lifetime.IsCancellationRequested)
        {
            int received;
            try
            {
                received = await _socket.ReceiveAsync(buffer, SocketFlags.None, _lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }

            try
            {
                Dump("recv.bin", buffer.AsSpan(0, received));

                var datagram = buffer.AsSpan(0, received);
                if (_options.Obfuscator is { } obfuscator)
                {
                    // 解不开就当没收到:UDP 上本来就允许乱序、重复、垃圾。
                    var plain = obfuscator.Unwrap(datagram);
                    if (plain is null)
                        continue;

                    datagram = plain;
                }

                HandleDatagram(datagram);
            }
            catch (QuicException ex)
            {
                Fail(ex.Message);
                return;
            }
            catch (Exception ex)
            {
                Fail($"接收处理异常:{ex.Message}");
                return;
            }
        }
    }

    private void HandleDatagram(ReadOnlySpan<byte> datagram)
    {
        var offset = 0;
        while (offset < datagram.Length)
        {
            var rest = datagram[offset..];
            if (rest.Length < 5)
                return;

            var first = rest[0];
            if ((first & 0x80) == 0)
            {
                // 短头 = 1-RTT。密钥没就绪说明是极端乱序,丢掉即可。
                if (_appRecv is null)
                    return;

                if (!HandlePacket(rest, _appRecv, QuicLevel.OneRtt, receivedInitial: false))
                    return;

                offset += _lastPacketLength;
                continue;
            }

            var version = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(rest[1..]);
            if (version == 0)
                throw new QuicException("服务端回了版本协商包:它不支持 QUIC v1");

            var type = (QuicPacketType)((first >> 4) & 0x03);
            switch (type)
            {
                case QuicPacketType.Retry:
                    HandleRetry(rest);
                    return;

                case QuicPacketType.Initial:
                    if (!HandlePacket(rest, _initialRecv, QuicLevel.Initial, receivedInitial: false))
                        return;
                    offset += _lastPacketLength;
                    break;

                case QuicPacketType.Handshake:
                    EnsureHandshakeKeys();
                    if (_handshakeRecv is null)
                        return;
                    if (!HandlePacket(rest, _handshakeRecv, QuicLevel.Handshake, receivedInitial: false))
                        return;
                    offset += _lastPacketLength;
                    break;

                case QuicPacketType.ZeroRtt:
                    // 我们不发 0-RTT,服务端也不该发。
                    return;
            }
        }
    }

    private int _lastPacketLength;

    private void EnsureHandshakeKeys()
    {
        if (_handshakeRecv is not null)
            return;

        if (_tls.ServerHandshakeKeys is null || _tls.ClientHandshakeKeys is null)
            return;

        _handshakeRecv = _tls.ServerHandshakeKeys;
        _handshakeSend = _tls.ClientHandshakeKeys;
    }

    private bool HandlePacket(ReadOnlySpan<byte> packet, QuicPacketKeys keys, QuicLevel level, bool receivedInitial)
    {
        _ = receivedInitial;

        // 收方向的短头里装的是「我们自己给出去的连接 ID」长度(对端拿它当目标),
        // 而不是我们对端连接 ID 的长度 —— 两个长度大多数时候碰巧一样,但语义不能混。
        if (!QuicPacket.TryParse(packet, keys, _sourceCid.Length, out var header, out var frames, out var error))
        {
            Trace($"parse fail {level}: {error}");
            // 解不开就是这个包坏了(或密钥不对);握手期再等一下重传,别立刻判死。
            if (level is QuicLevel.Initial)
                return false;

            return false;
        }

        _lastPacketLength = header!.TotalLength;

        // 服务端给的源连接 ID 从此就是我们的 DCID。
        if (header.LongHeader && header.SourceConnectionId.Length > 0 && !header.SourceConnectionId.AsSpan().SequenceEqual(_destinationCid))
            _destinationCid = header.SourceConnectionId;

        TrackReceived(level, header.PacketNumber);
        HandleFrames(level, frames);

        return true;
    }

    private void TrackReceived(QuicLevel level, ulong packetNumber)
    {
        var set = level switch
        {
            QuicLevel.Initial => _recvInitial,
            QuicLevel.Handshake => _recvHandshake,
            _ => _recvApp,
        };

        if (set.Count > 256)
            set.Clear();   // 只保最近一段就够 ACK 用了

        set.Add(packetNumber);
    }

    private void SendPendingAck(QuicLevel level)
    {
        var index = (int)level;
        if (_ackPending[index])
            return;

        var set = level switch
        {
            QuicLevel.Initial => _recvInitial,
            QuicLevel.Handshake => _recvHandshake,
            _ => _recvApp,
        };

        if (set.Count == 0)
            return;

        var ranges = BuildRanges(set);
        var writer = new QuicWriter(64);
        QuicFrames.WriteAck(writer, ranges);
        _ackPending[index] = true;

        _ = SendFramesAsync(level, writer.ToArray(), CancellationToken.None)
            .ContinueWith(t =>
            {
                _ackPending[index] = false;
                if (t.IsFaulted)
                    _closedReason = t.Exception?.GetBaseException().Message ?? _closedReason;
            }, TaskScheduler.Default);
    }

    /// <summary>把收到的包号压成降序区间列表(ACK 帧要求降序)。</summary>
    private static List<(ulong Lowest, ulong Highest)> BuildRanges(HashSet<ulong> packetNumbers)
    {
        var sorted = packetNumbers.ToArray();
        Array.Sort(sorted);
        Array.Reverse(sorted);

        var ranges = new List<(ulong, ulong)>();
        ulong high = sorted[0];
        ulong low = sorted[0];

        for (var i = 1; i < sorted.Length; i++)
        {
            if (sorted[i] + 1 == low)
            {
                low = sorted[i];
                continue;
            }

            ranges.Add((low, high));
            high = sorted[i];
            low = sorted[i];
        }

        ranges.Add((low, high));
        return ranges;
    }

    // ---- 帧 ----

    private void HandleFrames(QuicLevel level, byte[] frames)
    {
        var reader = new QuicReader(frames);
        var ackEliciting = false;

        while (!reader.IsEmpty)
        {
            var type = reader.ReadVarint();
            if (type == QuicFrameType.Padding)
                continue;

            Trace($"recv {level} frame 0x{type:X}");
            ackEliciting = true;

            if (type is >= 0x08 and <= 0x0F)
            {
                HandleStreamFrame(type, ref reader);
                continue;
            }

            switch (type)
            {
                case QuicFrameType.Ping:
                    break;

                case QuicFrameType.Ack:
                case QuicFrameType.AckEcn:
                    HandleAckFrame(level, ref reader, hasEcn: type == QuicFrameType.AckEcn);
                    break;

                case QuicFrameType.Crypto:
                {
                    var offset = reader.ReadVarint();
                    var data = reader.ReadVarintBytes().ToArray();
                    OnCrypto(level, offset, data);
                    break;
                }

                case QuicFrameType.ResetStream:
                {
                    var streamId = reader.ReadVarint();
                    var errorCode = reader.ReadVarint();
                    var finalSize = reader.ReadVarint();
                    Trace($"  reset stream {streamId} code={errorCode} final={finalSize}");
                    if (_streams.TryGetValue(streamId, out var stream))
                        stream.OnReset(0);
                    break;
                }

                case QuicFrameType.StopSending:
                {
                    var streamId = reader.ReadVarint();
                    var errorCode = reader.ReadVarint();
                    Trace($"  stop_sending stream {streamId} code={errorCode}");
                    break;
                }

                case QuicFrameType.MaxData:
                    _peerMaxData = (long)reader.ReadVarint();
                    WakeWriters();
                    break;

                case QuicFrameType.MaxStreamData:
                {
                    reader.ReadVarint();   // stream id:本实现所有流共用同一份额度
                    _peerMaxStreamData = (long)reader.ReadVarint();
                    WakeWriters();
                    break;
                }

                case QuicFrameType.MaxStreamsBidi:
                case QuicFrameType.MaxStreamsUni:
                    reader.ReadVarint();
                    break;

                case QuicFrameType.NewConnectionId:
                {
                    // 序列号(varint) + retire_prior_to(varint) + 长度(单字节!) + CID + 16 字节重置令牌。
                    // 长度字段只有 1 字节 —— 当 varint 读会在长度 <64 时「碰巧对上」,一大就全错位。
                    reader.ReadVarint();
                    reader.ReadVarint();
                    var cidLength = reader.ReadByte();
                    reader.Take(cidLength);
                    reader.Take(16);
                    break;
                }

                case QuicFrameType.NewToken:
                    reader.ReadVarintBytes();   // 长度 + 令牌
                    break;

                case QuicFrameType.RetireConnectionId:
                case QuicFrameType.DataBlocked:
                case QuicFrameType.StreamDataBlocked:
                    reader.ReadVarint();
                    break;

                case QuicFrameType.PathChallenge:
                {
                    var data = reader.Take(8).ToArray();
                    var writer = new QuicWriter(16);
                    QuicFrames.WritePathResponse(writer, data);
                    SendFireAndForget(level, writer.ToArray());
                    break;
                }

                case QuicFrameType.HandshakeDone:
                    WakeWriters();
                    break;

                case QuicFrameType.ConnectionClose:
                case QuicFrameType.ConnectionCloseApp:
                {
                    var errorCode = reader.ReadVarint();
                    if (type == QuicFrameType.ConnectionClose)
                        reader.ReadVarint();   // frame type
                    var reason = System.Text.Encoding.UTF8.GetString(reader.ReadVarintBytes());
                    Fail(reason.Length > 0 ? $"{reason}(错误码 {errorCode})" : $"连接被对方关闭(错误码 {errorCode})");
                    return;
                }

                default:
                    throw new QuicException($"收到不认识的帧类型 0x{type:X}");
            }
        }

        // 收到就回 ACK:不回的话服务端会一直重传,握手期直接超时。
        if (ackEliciting)
            SendPendingAck(level);
    }

    private void HandleStreamFrame(ulong type, ref QuicReader reader)
    {
        var streamId = reader.ReadVarint();
        var hasOffset = (type & 0x04) != 0;
        var hasLength = (type & 0x02) != 0;
        var fin = (type & 0x01) != 0;

        var offset = hasOffset ? reader.ReadVarint() : 0;
        var data = hasLength ? reader.ReadVarintBytes().ToArray() : reader.ReadRemaining().ToArray();

        Trace($"  stream {streamId} off={offset} len={data.Length} fin={fin}");

        if (data.Length > 0)
        {
            _recvData += data.Length;
            _streamRecv[streamId] = (_streamRecv.TryGetValue(streamId, out var current) ? current : 0) + data.Length;
        }

        if (_streams.TryGetValue(streamId, out var stream))
            stream.Deliver(offset, data, fin);

        MaybeGrantCredit(streamId);
    }

    /// <summary>数据攒到一半额度就补一次窗口,别等用完才补 —— 那会让发送方卡在窗口边界上。</summary>
    private void MaybeGrantCredit(ulong streamId)
    {
        if (_recvData * 2 > _recvMaxData)
        {
            _recvMaxData += 1 << 20;
            var writer = new QuicWriter(32);
            QuicFrames.WriteMaxData(writer, (ulong)_recvMaxData);
            SendFireAndForget(QuicLevel.OneRtt, writer.ToArray());
        }

        var streamUsed = _streamRecv.TryGetValue(streamId, out var used) ? used : 0;
        if (streamUsed * 2 > _recvMaxStreamData)
        {
            _recvMaxStreamData += 1 << 18;
            var writer = new QuicWriter(48);
            QuicFrames.WriteMaxStreamData(writer, streamId, (ulong)_recvMaxStreamData);
            SendFireAndForget(QuicLevel.OneRtt, writer.ToArray());
        }
    }

    private void HandleAckFrame(QuicLevel level, ref QuicReader reader, bool hasEcn)
    {
        var largest = reader.ReadVarint();
        reader.ReadVarint();   // ack delay
        var rangeCount = reader.ReadVarint();
        var firstRange = reader.ReadVarint();

        var highest = largest;
        var lowest = largest - firstRange;
        var ackRanges = new List<(ulong Low, ulong High)> { (lowest, highest) };

        for (var i = 0UL; i < rangeCount; i++)
        {
            var gap = reader.ReadVarint();
            var length = reader.ReadVarint();
            highest = lowest - gap - 2;
            lowest = highest - length;
            ackRanges.Add((lowest, highest));
        }

        if (hasEcn)
        {
            reader.ReadVarint();   // ECT0
            reader.ReadVarint();   // ECT1
            reader.ReadVarint();   // CE
        }

        lock (_outstandingGate)
        {
            _outstanding.RemoveAll(p =>
                p.Level == level && ackRanges.Any(r => p.PacketNumber >= r.Low && p.PacketNumber <= r.High));
        }
    }

    // ---- 握手数据 ----

    private void OnCrypto(QuicLevel level, ulong offset, byte[] data)
    {
        var buffer = _crypto[level];
        buffer.Pending[offset] = data;

        // Handshake 级别的数据必须排在 Initial 的历史之后,先把前一级清干净。
        if (level == QuicLevel.Handshake)
            FlushCrypto(QuicLevel.Initial);

        FlushCrypto(level);
    }

    private void FlushCrypto(QuicLevel level)
    {
        var buffer = _crypto[level];

        while (buffer.Pending.TryGetValue(buffer.Offset, out var chunk))
        {
            buffer.Pending.Remove(buffer.Offset);
            buffer.Offset += (ulong)chunk.Length;
            Dump($"crypto-{level}.bin", chunk);

            Tls13FeedResult result;
            try
            {
                result = _tls.Feed(chunk);
            }
            catch (Exception ex)
            {
                Fail($"TLS 握手失败:{ex.Message}");
                throw;
            }

            if (result.HandshakeKeysReady)
            {
                EnsureHandshakeKeys();
                if (_tls.ClientApplicationKeys is not null && _tls.ServerApplicationKeys is not null)
                    InstallApplicationKeys();
            }

            if (result.HandshakeOutput.Length > 0)
            {
                var frames = new QuicWriter(result.HandshakeOutput.Length + 16);
                QuicFrames.WriteCrypto(frames, 0, result.HandshakeOutput);
                // 输出跟着输入走:握手级的产出是客户端 Finished,1-RTT 的产出
                // (比如收到 KeyUpdate 后的回应)必须走 1-RTT,发错级对方解不开。
                SendFireAndForget(level, frames.ToArray());
            }

            if (result.ApplicationKeysReady)
            {
                InstallApplicationKeys();
                _handshake.TrySetResult(true);
            }
        }
    }

    private void InstallApplicationKeys()
    {
        if (_appSend is not null)
            return;

        _appSend = _tls.ClientApplicationKeys;
        _appRecv = _tls.ServerApplicationKeys;

        var transport = _tls.ServerTransportParameters;
        if (transport is not null)
        {
            _peerMaxData = (long)transport.InitialMaxData;
            // 我们发起的是「双向我们这边发起」的流,对端用 bidi_remote 这套额度限制我们发。
            _peerMaxStreamData = (long)transport.InitialMaxStreamDataBidiRemote;
        }

        WakeWriters();
    }

    // ---- Retry ----

    private void HandleRetry(ReadOnlySpan<byte> packet)
    {
        // Retry: 首字节 + 版本 + DCIDlen + DCID(原客户端 SCID) + SCIDlen + SCID(新的服务端 CID)
        //        + token + 16 字节完整性标签。
        var offset = 1 + 4;
        var dcidLength = packet[offset];
        offset += 1 + dcidLength;

        var scidLength = packet[offset];
        offset += 1;
        _destinationCid = packet.Slice(offset, scidLength).ToArray();
        offset += scidLength;

        if (packet.Length < offset + 16)
            return;

        _retryToken = packet[offset..^16].ToArray();

        // 新 DCID 意味着新的 Initial 密钥,包号也重新从 0 开始。
        (_initialSend, _initialRecv) = QuicHkdf.DeriveInitial(_destinationCid);
        _nextPnInitial = 0;
        _recvInitial.Clear();

        // Retry 之后是另一次握手:新的 x25519 密钥、新的转录。旧的 TLS 状态直接抛弃。
        _tls = new Tls13Handshake(new Tls13Options
        {
            ServerName = _options.ServerName,
            AlpnProtocols = _options.AlpnProtocols,
            AllowInsecure = _options.AllowInsecure,
            TransportParameters = QuicTransportParameters.BuildClient(_sourceCid),
        });

        var clientHello = _tls.CreateClientHello();
        var frames = new QuicWriter();
        QuicFrames.WriteCrypto(frames, 0, clientHello);
        SendFireAndForget(QuicLevel.Initial, frames.ToArray());
    }

    // ---- 重传 ----

    private async Task TimerLoopAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(100, _lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            List<SentPacket> expired;
            lock (_outstandingGate)
            {
                var now = DateTime.UtcNow;
                expired = _outstanding.Where(p => now - p.SentAt > Rto).ToList();
            }

            foreach (var packet in expired)
            {
                if (packet.Attempts >= MaxAttempts)
                {
                    Fail($"包 {packet.PacketNumber} 重传 {MaxAttempts} 次仍未确认");
                    return;
                }

                packet.Attempts++;
                try
                {
                    await SendFramesAsync(packet.Level, packet.Frames, _lifetime.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException)
                {
                    return;
                }

                lock (_outstandingGate)
                    _outstanding.Remove(packet);
            }
        }
    }

    // ---- 关闭 ----

    private void Fail(string reason)
    {
        if (_closedReason.Length == 0)
            _closedReason = reason;

        if (!_handshake.Task.IsCompleted)
            _handshake.TrySetException(new QuicException(reason));

        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        Fail("连接已关闭");

        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _initialSend.Dispose();
        _initialRecv.Dispose();
        _handshakeSend?.Dispose();
        _handshakeRecv?.Dispose();
        _appSend?.Dispose();
        _appRecv?.Dispose();
        _sendLock.Dispose();
    }
}
