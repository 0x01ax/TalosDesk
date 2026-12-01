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
/// ACK、丢失检测、重传与流。
///
/// 【丢失检测做到哪一步】RTT 估计与 PTO 照 RFC 9002 的骨架来(平滑 RTT、
/// 四倍偏差、每重传一次退避),再加上「后面已有 3 个包被确认就立即重传」的
/// 快速重传与一个包粒度的在途窗口。拥塞控制只保留了窗口减半的骨架,
/// 没有做 pacing —— 隧道场景够用,且每一步都能在单测里推出预期值。
///
/// 【为什么 ACK 立即发】服务器要等 ACK 才会把拥塞窗口往前推,也会据此决定重传。
/// 攒着 ACK 会让我们在首个 RTT 内表现成「不回话」,握手直接超时。
/// </summary>
public sealed class QuicConnection : IDisposable
{
    private const int MaxDatagramSize = 1200;
    private const int MaxStreamChunk = 900;
    /// <summary>
    /// 判「对端彻底没声音」的静默时长。只在还有在途包时生效(见定时线程),
    /// 所以空闲的长连接不会被误杀。
    /// </summary>
    private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(30);

    /// <summary>最近一次收到任何 UDP 数据报的时刻(ticks)。</summary>
    private long _lastReceiveTicks = DateTime.UtcNow.Ticks;

    /// <summary>后面的包被确认到这个数,就不再等超时(与 RFC 9002 的包阈值一致)。</summary>
    private const ulong PacketLossThreshold = 3;

    private sealed class SentPacket
    {
        public required QuicLevel Level { get; init; }

        public required byte[] Frames { get; init; }

        /// <summary>
        /// 这一帧曾经用过的所有包号(原发一次,之后每次重传一个)。
        ///
        /// 只认最新包号会漏掉一个很常见的情形:原包其实到了对端,是它的 ACK 丢在半路;
        /// 我们 PTO 重传换了新包号,之后再收到的 ACK 指向的仍是旧包号 —— 记录永远
        /// 对不上,活活重传到「重传五次仍未确认」把整条连接掐掉。
        /// </summary>
        public List<ulong> PacketNumbers { get; } = new();

        // 快速重传要把时间戳拨到过去,让定时线程立即捡走,所以不能是 init-only。
        public DateTime SentAt { get; set; }

        public int Attempts { get; set; }

        /// <summary>已被 ACK(或已判死):定时线程不要再拿它重传。</summary>
        public bool Done { get; set; }

        public ulong LatestPacketNumber => PacketNumbers[^1];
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

    // ---- 1-RTT 密钥更新(RFC 9001 §6) ----
    // 流量大的连接上对端会换一次密钥并把相位位翻转;我们若不会换,
    // 从那一刻起每个包都 AEAD 失败 —— 真机上表现为「读到几十 KB 后
    // 彻底断流」。下一把密钥只能从 secret 再派生,不能用旧 key 再展开。
    private byte[]? _appSendSecret;
    private byte[]? _appRecvSecret;
    private bool _appSendPhase;
    private bool _appRecvPhase;
    private QuicPacketKeys? _appRecvPrevious;

    /// <summary>退役但可能仍有发送在途的密钥,连接关闭时统一释放。</summary>
    private readonly List<QuicPacketKeys> _retiredKeys = new();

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
    private readonly QuicLossDetector _loss = new();

    private ulong _nextPnInitial;
    private ulong _nextPnHandshake;
    private ulong _nextPnApp;

    /// <summary>握手层的在途记录是否已经作废(1-RTT 一开跑就没必要再等它们)。</summary>
    private bool _handshakeStateDropped;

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

    /// <summary>连接生命期令牌:连接一死(重传耗尽/接收异常/对端关闭)就取消。</summary>
    internal CancellationToken LifetimeToken => _lifetime.Token;

    /// <summary>连接死掉的原因。读方拿到它才能把「二十秒没数据」翻译成人话。</summary>
    internal string ClosedReason => _closedReason;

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
            // 先等在途窗口,再等流控额度。没有在途上限时,1MB 额度会变成
            // 上千个包一瞬间涌进 UDP,服务器的接收缓冲先满,丢包率随吞吐一起涨。
            await WaitForWindowAsync(ct).ConfigureAwait(false);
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

    /// <summary>在途可靠包数已达窗口上限时等一等;连接关闭会直接把等的人叫醒。</summary>
    private async Task WaitForWindowAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        while (!linked.IsCancellationRequested)
        {
            int outstanding;
            lock (_outstandingGate)
                outstanding = _outstanding.Count;

            if (outstanding < _loss.Window)
                return;

            await Task.Delay(5, linked.Token).ConfigureAwait(false);
        }

        linked.Token.ThrowIfCancellationRequested();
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

    private void SendFireAndForget(QuicLevel level, byte[] frames, bool reliable = true) =>
        _ = SendFramesAsync(level, frames, CancellationToken.None, reliable).ContinueWith(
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

    private async Task SendFramesAsync(
        QuicLevel level, byte[] frames, CancellationToken ct,
        bool reliable = true, SentPacket? into = null, int attempts = 0)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 重传前刚被 ACK 掉:帧已经送到,不必再发一份。
            if (into is not null)
            {
                lock (_outstandingGate)
                {
                    if (into.Done)
                        return;
                }
            }

            var (keys, packetNumber) = NextPacketNumber(level);
            if (keys is null)
                return;   // 这个级别的密钥还没就绪(比如服务端握手包还没到)

            var packet = BuildPacket(level, packetNumber, frames, keys);
            if (reliable)
            {
                // 纯 ACK 帧不进重传队列:它确认的包对端自有自己的定时器,
                // 把 ACK 也当成「等确认的包」只会让队列里一半是 ACK,
                // 白白占掉在途窗口。
                lock (_outstandingGate)
                {
                    if (into is null)
                    {
                        into = new SentPacket { Level = level, Frames = frames };
                        _outstanding.Add(into);
                    }

                    into.PacketNumbers.Add(packetNumber);
                    into.SentAt = DateTime.UtcNow;
                    into.Attempts = attempts;
                }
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

        return QuicPacket.BuildShort(_destinationCid, packetNumber, frames, keys, pnLength, _appSendPhase ? 1 : 0);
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
        // 64KB 而不是 1350:开启 GSO 的服务端会一次发出大于 MTU 的 UDP 数据报,
        // 缓冲不够时 Receive 会静默截断,后面每个包都 AEAD 失败 —— 现象是
        // 「读到某个字节数之后所有包都解不开」,看起来像密钥坏了。
        var buffer = new byte[64 * 1024];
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
                // 任何数据报都算「对端还在」—— 就算后面解不开,也说明线路通着。
                Interlocked.Exchange(ref _lastReceiveTicks, DateTime.UtcNow.Ticks);
                Dump("recv.bin", buffer.AsSpan(0, received));
                if (received == buffer.Length)
                    Trace($"recv datagram {received}B 已达缓冲上限,可能被截断");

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
            // 相位位被头保护盖着,只能靠「换一把密钥能不能解开」来判断对端是否 key update。
            if (level != QuicLevel.OneRtt
                || !TryParseWithOtherKeyPhase(packet, out header, out frames, out var keyNote))
            {
                Trace($"parse fail {level} len={packet.Length} first=0x{packet[0]:X2} {_sourceCid.Length}B-dcid: {error?.Message}");
                // 解不开就是这个包坏了(或密钥不对);握手期再等一下重传,别立刻判死。
                return false;
            }

            Trace($"recv OneRtt 换相位后解开:{keyNote}");
        }

        _lastPacketLength = header!.TotalLength;
        Trace($"recv {level} pn={header.PacketNumber} pnl={header.PacketNumberLength} len={header.TotalLength} of {packet.Length}");

        // 服务端给的源连接 ID 从此就是我们的 DCID。
        if (header.LongHeader && header.SourceConnectionId.Length > 0 && !header.SourceConnectionId.AsSpan().SequenceEqual(_destinationCid))
            _destinationCid = header.SourceConnectionId;

        TrackReceived(level, header.PacketNumber);

        // 1-RTT 的包已经到了,说明握手早已完成:再等 Initial/Handshake 空间
        // 的确认没有任何意义,而服务端在握手结束后几乎不会再回这两个空间的
        // ACK。定时器不知道这件事,到点重传五次就把一条活着的连接判死 ——
        // 真机上的表现就是「正文读到一半突然连接关闭:包 6 重传 5 次仍未确认」。
        if (level == QuicLevel.OneRtt)
            DropHandshakeSendState();

        HandleFrames(level, frames);

        return true;
    }

    /// <summary>
    /// 下一相位的候选密钥(按可能性排序)。
    ///
    /// 真机上的 Hysteria2 节点在 key update 时<b>只换载荷密钥、不换包头保护密钥</b>:
    /// 用旧 hp 解出的包号永远精确等于期望值,而载荷必须用 ku(secret) 派生出的
    /// key/iv 才解得开。只按 RFC 9001 §6 的「三件套一起换」去试,对端一换密钥
    /// 我们就再也读不出一个包 —— 表现为「正文读到几十 KB 后彻底停住,直到读超时」。
    ///
    /// 两种都列出来,谁解得开就按谁的规则来(AEAD 校验通过即 2^-128 强证据)。
    /// 还往后多算一级:对端连换两次而我们只错过一个包时,靠它接上。
    /// </summary>
    internal static IEnumerable<(QuicPacketKeys Keys, byte[] Secret, bool KeepsHeaderProtection, string Label)>
        BuildNextPhaseCandidates(byte[] recvSecret, byte[] currentHp)
    {
        var secret = recvSecret;
        for (var step = 1; step <= 2; step++)
        {
            secret = QuicHkdf.NextTrafficSecret(secret);
            var suffix = step == 1 ? "" : $"+{step}";

            var full = QuicHkdf.DerivePacketKeys(secret);
            yield return (full, secret, false, $"标准{suffix}");

            // 同一份 key/iv,但包头保护仍用旧的那把。
            yield return (new QuicPacketKeys(full.Key, full.Iv, currentHp), secret, true, $"仅载荷{suffix}");
        }
    }

    /// <summary>
    /// 用另一把密钥相位再解一次。
    ///
    /// 先试「下一相位」(对端刚做了 key update,最常发生);再试「上一相位」
    /// (更新前发出的包还在路上)。两把都能解开时以「下一相位」为准 ——
    /// 上一相位只在不切换的前提下接下那一个包。
    /// </summary>
    private bool TryParseWithOtherKeyPhase(
        ReadOnlySpan<byte> packet,
        out QuicHeader? header,
        out byte[] frames,
        out string note)
    {
        header = null;
        frames = Array.Empty<byte>();
        note = "";

        if (_appRecv is null || _appRecvSecret is null)
        {
            Trace("key phase:app 密钥缺失,无法派生下一把");
            return false;
        }

        foreach (var candidate in BuildNextPhaseCandidates(_appRecvSecret, _appRecv.Hp))
        {
            if (!QuicPacket.TryParse(packet, candidate.Keys, _sourceCid.Length, out header, out frames, out _))
            {
                candidate.Keys.Dispose();
                continue;
            }

            // 提交本次更新:旧的那把降级为「上一相位」,接住仍在路上的老包。
            _appRecvPrevious?.Dispose();
            _appRecvPrevious = _appRecv;
            _appRecv = candidate.Keys;
            _appRecvSecret = candidate.Secret;
            _appRecvPhase = !_appRecvPhase;

            // 对端换了载荷密钥,我们的发送密钥必须跟上,否则它读不懂我们后面的包。
            // 包头保护要不要跟着换,完全看对端怎么做的 —— 它只换载荷,我们也就
            // 只换载荷(仍翻相位位),否则我们的包它一样解不开。
            AdvanceSendKeys(candidate.KeepsHeaderProtection);

            note = $"对端 key update({candidate.Label}),读相位={_appRecvPhase},发送相位={_appSendPhase}";
            return true;
        }

        if (_appRecvPrevious is not null
            && QuicPacket.TryParse(packet, _appRecvPrevious, _sourceCid.Length, out header, out frames, out _))
        {
            note = "上一相位的迟到包(不切换)";
            return true;
        }

        return false;
    }

    /// <summary>
    /// 发送密钥跟进对端一次(相位位跟着翻转,否则对端认不出这是新密钥)。
    ///
    /// keepHeaderProtection 表示对端换密钥时没换包头保护密钥 —— 那就得跟着它,否则
    /// 我们发出去的包头保护方式它解不开。
    /// </summary>
    private void AdvanceSendKeys(bool keepHeaderProtection)
    {
        if (_appSendSecret is null || _appSend is null)
            return;

        var nextSecret = QuicHkdf.NextTrafficSecret(_appSendSecret);
        var derived = QuicHkdf.DerivePacketKeys(nextSecret);

        QuicPacketKeys nextKeys;
        if (keepHeaderProtection)
        {
            nextKeys = new QuicPacketKeys(derived.Key, derived.Iv, _appSend.Hp);
            // key/iv 是同一份数组,这里只释放临时对象自己的 AEAD 实例。
            derived.Dispose();
        }
        else
        {
            nextKeys = derived;
        }

        // 旧写密钥立即退役:再发一个旧相位的包,对端会把它当成又一次
        // key update 而反复切换。退役的密钥不马上 Dispose —— 发送路径
        // 可能刚拿到它的引用,留到连接关闭时统一释放。
        _retiredKeys.Add(_appSend);

        _appSendSecret = nextSecret;
        _appSend = nextKeys;
        _appSendPhase = !_appSendPhase;
    }

    /// <summary>握手层的在途记录作废。只在第一次收到 1-RTT 包时做一次。</summary>
    private void DropHandshakeSendState()
    {
        if (_handshakeStateDropped)
            return;

        _handshakeStateDropped = true;

        lock (_outstandingGate)
        {
            for (var i = _outstanding.Count - 1; i >= 0; i--)
            {
                if (_outstanding[i].Level == QuicLevel.OneRtt)
                    continue;

                // 标成 Done 而不是仅仅移除:定时线程可能已经把它拣走了。
                _outstanding[i].Done = true;
                _outstanding.RemoveAt(i);
            }
        }
    }

    private void TrackReceived(QuicLevel level, ulong packetNumber)
    {
        var set = level switch
        {
            QuicLevel.Initial => _recvInitial,
            QuicLevel.Handshake => _recvHandshake,
            _ => _recvApp,
        };

        if (set.Count > 512)
        {
            // 只丢掉最老的一段。整个 Clear 会让 ACK 帧的「最大包号」回落,
            // 对端会当成「对面什么都没收到」而白重传一轮。
            var keepFrom = packetNumber > 256 ? packetNumber - 256 : 0;
            set.RemoveWhere(n => n < keepFrom);
        }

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

        _ = SendFramesAsync(level, writer.ToArray(), CancellationToken.None, reliable: false)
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
                        stream.OnReset((int)errorCode);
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
                    // PATH_RESPONSE 丢了对方会再 challenge 一次,不需要我们自己重传。
                    SendFireAndForget(level, writer.ToArray(), reliable: false);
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

    /// <summary>
    /// 一帧是否已被确认:它用过的任一包号落在任一个 ACK 区间里都算。
    ///
    /// 重传前后的副本字节完全相同,对端收到哪一份都等于这帧到了;反过来,
    /// 只认最新包号会让「原包已到、ACK 丢在半路」的记录永远出不了队。
    /// 抽成静态方法是为了能在单测里直接钉住这两种情形。
    /// </summary>
    internal static bool IsAcknowledged(
        IReadOnlyList<ulong> packetNumbers, IReadOnlyList<(ulong Low, ulong High)> ranges)
    {
        foreach (var range in ranges)
        {
            foreach (var packetNumber in packetNumbers)
            {
                if (packetNumber >= range.Low && packetNumber <= range.High)
                    return true;
            }
        }

        return false;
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

        var now = DateTime.UtcNow;
        SentPacket? sample = null;
        var lost = 0;

        lock (_outstandingGate)
        {
            for (var i = _outstanding.Count - 1; i >= 0; i--)
            {
                var packet = _outstanding[i];
                if (packet.Level != level)
                    continue;

                var acked = IsAcknowledged(packet.PacketNumbers, ackRanges);

                if (acked)
                {
                    // 只拿没重传过的包做 RTT 采样(Karn):重传包的往返分不清
                    // 回的是第一份还是第二份,采进去会把 RTT 估偏。
                    if (packet.Attempts == 0 && (sample is null || packet.LatestPacketNumber > sample.LatestPacketNumber))
                        sample = packet;

                    packet.Done = true;
                    _outstanding.RemoveAt(i);
                    continue;
                }

                // 快速重传:同一包号空间里,比它大的包已经有 3 个被确认。
                // 把时间戳拨到很久以前,让定时线程下一拍(100ms)去重发 ——
                // 接收线程里不能直接拿发送锁发包。
                if (largest >= PacketLossThreshold
                    && packet.LatestPacketNumber <= largest - PacketLossThreshold
                    && packet.SentAt != DateTime.MinValue)
                {
                    packet.SentAt = DateTime.MinValue;
                    lost++;
                }
            }
        }

        if (sample is not null)
            _loss.OnAckSample(now - sample.SentAt);

        if (lost > 0)
            _loss.OnPacketLoss();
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
        _appSendSecret = _tls.ClientApplicationSecret;
        _appRecvSecret = _tls.ServerApplicationSecret;
        var sendSecretLength = _appSendSecret?.Length.ToString() ?? "无";
        var recvSecretLength = _appRecvSecret?.Length.ToString() ?? "无";
        Trace($"app keys 安装:send-secret {sendSecretLength}B recv-secret {recvSecretLength}B");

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

            var now = DateTime.UtcNow;
            List<SentPacket> expired;
            int outstandingCount;
            lock (_outstandingGate)
            {
                // 超时按包看:重传过的包自己带退避次数,所以固定 400ms
                // 换成了「PTO × 2^attempts」,封顶 4 秒。
                outstandingCount = _outstanding.Count;
                expired = _outstanding.Where(p => now - p.SentAt > _loss.RtoFor(p.Attempts)).ToList();
                if (expired.Count > 0)
                    _loss.OnTimeout();
            }

            // 重传次数本身不是判死的理由(RFC 9002 §6.2):丢包就该一直重、按 PTO 退避。
            // 旧实现在重传 5 次后直接 Fail,把一次短暂丢包变成「连接已关闭」——
            // 真机上的表现是「认证没有回音:包 26 重传 5 次仍未确认」。
            // 真正该判死的是「对端彻底没声音」:还有在途包、且连续 IdleLimit
            // 内没有任何数据报进来(RFC 9000 §10.1 的 idle timeout 思路)。
            if (outstandingCount > 0)
            {
                var lastReceive = new DateTime(Interlocked.Read(ref _lastReceiveTicks), DateTimeKind.Utc);
                if (now - lastReceive > IdleLimit)
                {
                    Fail($"对端 {IdleLimit.TotalSeconds:0} 秒没有任何回音");
                    return;
                }
            }

            foreach (var packet in expired)
            {
                // 不新建记录,而是把新包号追加到同一条记录上:重传前后的副本对
                // ACK 而言是同一个东西,ACK 指哪一个都能把它清出队列。旧实现在
                // 这里换掉整条记录,一旦对端确认的是重传前那个包号,新记录就
                // 永远等不到确认 —— 丢一个 ACK 就能把整条连接耗到「重传五次」。
                try
                {
                    await SendFramesAsync(
                        packet.Level, packet.Frames, _lifetime.Token,
                        reliable: true, into: packet, attempts: packet.Attempts + 1).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException)
                {
                    return;
                }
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
        _appRecvPrevious?.Dispose();
        foreach (var retired in _retiredKeys)
            retired.Dispose();
        _sendLock.Dispose();
    }
}
