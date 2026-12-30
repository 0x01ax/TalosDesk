using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace TalosDesk.TalosLink;

internal static class TalosUdpPacket
{
    internal const byte KindFrame = 1, KindAck = 2, KindHello = 3;
    internal const int ChunkSize = 1200, HeaderSize = 24, TagSize = 16, MaxFrameBytes = 32 * 1024 * 1024;
    internal const int MaxFragments = MaxFrameBytes / ChunkSize + 1;

    // 12 字节 nonce：(fragmentIndex 2B | kind 1B | 0 1B | sequence 8B)。
    // 同方向内 (kind, fragmentIndex, sequence) 唯一；ACK/Hello 的 kind 与帧分片不同，重传同一分片明文完全相同。
    internal static void Nonce(Span<byte> nonce, byte kind, ushort fragmentIndex, long sequence)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(nonce, fragmentIndex);
        nonce[2] = kind;
        nonce[3] = 0;
        BinaryPrimitives.WriteInt64LittleEndian(nonce.Slice(4), sequence);
    }

    internal static byte[] Seal(AesGcm aes, byte kind, bool keyFrame, uint sessionId, long sequence,
        ushort fragmentIndex, ushort fragmentCount, int totalLength, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[HeaderSize + payload.Length + TagSize];
        SealInto(aes, kind, keyFrame, sessionId, sequence, fragmentIndex, fragmentCount, totalLength, payload, packet);
        return packet;
    }

    internal static void SealInto(AesGcm aes, byte kind, bool keyFrame, uint sessionId, long sequence,
        ushort fragmentIndex, ushort fragmentCount, int totalLength, ReadOnlySpan<byte> payload, Span<byte> packet)
    {
        packet[0] = (byte)'T'; packet[1] = (byte)'U';
        packet[2] = kind; packet[3] = keyFrame ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(packet[4..], sessionId);
        BinaryPrimitives.WriteInt64LittleEndian(packet[8..], sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(packet[16..], fragmentIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(packet[18..], fragmentCount);
        BinaryPrimitives.WriteInt32LittleEndian(packet[20..], totalLength);
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, kind, fragmentIndex, sequence);
        aes.Encrypt(nonce, payload, packet.Slice(HeaderSize, payload.Length), packet.Slice(HeaderSize + payload.Length, TagSize), packet[..HeaderSize]);
    }

    internal static bool Open(AesGcm aes, byte[] packet, int length, uint expectedSession, out byte kind, out bool keyFrame,
        out long sequence, out ushort fragmentIndex, out ushort fragmentCount, out int totalLength, out byte[] payload)
    {
        Span<byte> buffer = stackalloc byte[ChunkSize];
        var ok = OpenInto(aes, packet, length, expectedSession, out kind, out keyFrame, out sequence, out fragmentIndex,
            out fragmentCount, out totalLength, buffer, out var written);
        payload = ok ? buffer[..written].ToArray() : [];
        return ok;
    }

    internal static bool OpenInto(AesGcm aes, byte[] packet, int length, uint expectedSession, out byte kind, out bool keyFrame,
        out long sequence, out ushort fragmentIndex, out ushort fragmentCount, out int totalLength, Span<byte> buffer, out int written)
    {
        kind = 0; keyFrame = false; sequence = 0; fragmentIndex = 0; fragmentCount = 0; totalLength = 0; written = 0;
        if (length < HeaderSize + TagSize || length > packet.Length || packet[0] != 'T' || packet[1] != 'U') return false;
        kind = packet[2]; keyFrame = (packet[3] & 1) != 0;
        if ((packet[3] & ~1) != 0) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(4)) != expectedSession) return false;
        sequence = BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(8));
        fragmentIndex = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(16));
        fragmentCount = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(18));
        totalLength = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(20));
        var bodyLength = length - HeaderSize - TagSize;
        if (kind == KindFrame)
        {
            if (sequence < 1 || fragmentCount < 1 || fragmentCount > MaxFragments || fragmentIndex >= fragmentCount
                || totalLength < 1 || totalLength > MaxFrameBytes || fragmentCount != (totalLength + ChunkSize - 1) / ChunkSize)
                return false;
            var expectedBody = fragmentIndex == fragmentCount - 1 ? totalLength - (fragmentCount - 1) * ChunkSize : ChunkSize;
            if (bodyLength != expectedBody) return false;
        }
        else if (kind is KindAck or KindHello)
        {
            if (fragmentIndex != 0 || fragmentCount != 1 || totalLength != 0 || bodyLength != 0) return false;
        }
        else return false;
        if (bodyLength > buffer.Length) return false;
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, kind, fragmentIndex, sequence);
        try
        {
            aes.Decrypt(nonce, packet.AsSpan(HeaderSize, bodyLength), packet.AsSpan(HeaderSize + bodyLength, TagSize), buffer[..bodyLength], packet.AsSpan(0, HeaderSize));
            written = bodyLength;
            return true;
        }
        // 通道释放先取消再释放密钥,接收线程可能拿着已释放的 AesGcm 走到这里;
        // 原生线程上的未捕获异常会终止进程,已释放一律按拒绝报文处理。
        catch (Exception ex) when (ex is CryptographicException or ObjectDisposedException)
        {
            return false;
        }
    }

    internal static UdpClient CreateServerSocket(int preferredPort)
    {
        UdpClient udp;
        if (Socket.OSSupportsIPv6)
        {
            udp = new UdpClient(AddressFamily.InterNetworkV6);
            udp.Client.DualMode = true;
            try { udp.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, preferredPort)); }
            catch (SocketException) { udp.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0)); }
        }
        else
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
            try { udp.Client.Bind(new IPEndPoint(IPAddress.Any, preferredPort)); }
            catch (SocketException) { udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0)); }
        }
        TrySetBuffer(() => udp.Client.SendBufferSize = 8 * 1024 * 1024, () => udp.Client.SendBufferSize = 4 * 1024 * 1024);
        return udp;
    }

    internal static void TrySetBuffer(Action primary, Action fallback)
    {
        try { primary(); }
        catch (SocketException) { try { fallback(); } catch (SocketException) { } }
    }

    internal static void TryIncreaseReceiveBuffer(UdpClient udp)
    {
        foreach (var size in new[] { 32, 16, 8, 4 })
        {
            try { udp.Client.ReceiveBufferSize = size * 1024 * 1024; return; }
            catch (SocketException) { }
        }
    }
}

/// <summary>
/// v3 服务端 UDP 视频通道：只发送不阻塞等 ACK，丢包不重传 P 帧（由客户端跳号请求 IDR）；
/// 最新未确认关键帧退避补发至多三次，单向断流后本次会话锁定 TLS。
/// </summary>
internal sealed class TalosUdpServerChannel : IDisposable
{
    private readonly UdpClient _udp;
    private readonly Socket _socket;
    private readonly int _port;
    private readonly uint _sessionId;
    private readonly byte[] _key;
    private readonly object _sendLock = new();
    private readonly AesGcm _sendAes, _recvAes;
    private readonly Thread _rxThread;
    private readonly Task _retransmitTask;
    private readonly CancellationTokenSource _stop = new();
    private IPEndPoint? _client;
    private long _lastRxTicks;
    private byte[][]? _keyDatagrams;
    private long _keySequence, _keyLastSent;
    private int _keyRetries, _disposed;
    private readonly TalosDelivery _delivery = new();
    private int _failed;
    public event Action? Fallback;
    public bool? TakeWindow()
    {
        lock (_sendLock) return _delivery.TakeWindow(Environment.TickCount64);
    }
    private void FallBack()
    {
        _delivery.Fail();
        if (Interlocked.Exchange(ref _failed, 1) != 0) return;
        _keyDatagrams = null;
        Fallback?.Invoke();
    }
    public long UdpFramesSent { get; private set; }
    internal long TxDatagrams, TxErrors, RxHello, LastSendError;

    public TalosUdpServerChannel(int tcpPort)
    {
        _udp = TalosUdpPacket.CreateServerSocket(tcpPort);
        // UdpClient.Dispose 会清空 Client；保留 Socket 引用让并发操作按已释放异常退出。
        _socket = _udp.Client;
        _port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        _sessionId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        _key = RandomNumberGenerator.GetBytes(32);
        _sendAes = new AesGcm(_key, TalosUdpPacket.TagSize);
        _recvAes = new AesGcm(_key, TalosUdpPacket.TagSize);
        _rxThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "TalosLink UDP 服务端接收" };
        _rxThread.Start();
        _retransmitTask = Task.Run(RetransmitLoop);
    }

    public int Port => _port;
    public byte[] Offer() => TalosWire.Pack(w => { w.Write(Port); w.Write(_sessionId); w.Write(_key); });

    public bool Active
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _failed) != 0 || Volatile.Read(ref _client) is null) return false;
            return Environment.TickCount64 - Interlocked.Read(ref _lastRxTicks) < 5000;
        }
    }

    public bool SendFrame(long sequence, ReadOnlySpan<byte> frame, bool keyFrame)
    {
        if (!Active || sequence <= 0 || frame.Length is 0 or > TalosUdpPacket.MaxFrameBytes) return false;
        var count = (frame.Length + TalosUdpPacket.ChunkSize - 1) / TalosUdpPacket.ChunkSize;
        var datagrams = keyFrame ? new byte[count][] : null;
        lock (_sendLock)
        {
            var target = Volatile.Read(ref _client);
            if (target is null || !Active) return false;
            try
            {
                Span<byte> scratch = stackalloc byte[TalosUdpPacket.HeaderSize + TalosUdpPacket.ChunkSize + TalosUdpPacket.TagSize];
                for (var i = 0; i < count; i++)
                {
                    var offset = i * TalosUdpPacket.ChunkSize;
                    var size = Math.Min(TalosUdpPacket.ChunkSize, frame.Length - offset);
                    var datagram = scratch[..(TalosUdpPacket.HeaderSize + size + TalosUdpPacket.TagSize)];
                    TalosUdpPacket.SealInto(_sendAes, TalosUdpPacket.KindFrame, keyFrame, _sessionId, sequence,
                        (ushort)i, (ushort)count, frame.Length, frame.Slice(offset, size), datagram);
                    if (datagrams is not null) datagrams[i] = datagram.ToArray();
                    _socket.SendTo(datagram, SocketFlags.None, target);
                    TxDatagrams++;
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                TxErrors++;
                if (ex is SocketException se) LastSendError = (long)se.SocketErrorCode;
                FallBack();
                return false;
            }
            _delivery.Sent(sequence, Environment.TickCount64);
            if (keyFrame)
            {
                _keyDatagrams = datagrams; _keySequence = sequence;
                _keyLastSent = Environment.TickCount64; _keyRetries = 0;
            }
            UdpFramesSent++;
            return true;
        }
    }

    private async Task RetransmitLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(60, _stop.Token).ConfigureAwait(false);
                lock (_sendLock)
                {
                    var now = Environment.TickCount64;
                    if (_delivery.TakeStaleRefresh(now)) Fallback?.Invoke();
                    // 允许丢 ACK 后刷新恢复，但 Hello 不能掩盖持续的视频单向断流。
                    if (_delivery.VideoTimedOut(now) ||
                        (Volatile.Read(ref _client) is not null && now - Interlocked.Read(ref _lastRxTicks) >= 5000))
                    { FallBack(); continue; }
                    if (_keyDatagrams is null || _keyRetries >= 3 || !Active) continue;
                    if (now - _keyLastSent < (120 << _keyRetries)) continue;
                    var target = _client;
                    if (target is null) continue;
                    try
                    {
                        foreach (var datagram in _keyDatagrams)
                        {
                            _socket.SendTo(datagram, target);
                            TxDatagrams++;
                        }
                        _keyLastSent = now;
                        if (++_keyRetries >= 3) _keyDatagrams = null;
                    }
                    catch (SocketException) { TxErrors++; FallBack(); }
                    catch (ObjectDisposedException) { return; }
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
    }

    private void ReceiveLoop()
    {
        var buffer = new byte[4096];
        EndPoint remote = new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            int read;
            try { read = _socket.ReceiveFrom(buffer, ref remote); }
            catch (SocketException) when (_stop.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }
            catch (InvalidOperationException) when (_stop.IsCancellationRequested) { break; }
            catch (InvalidOperationException) { continue; }
            try
            {
                if (!TalosUdpPacket.OpenInto(_recvAes, buffer, read, _sessionId, out var kind, out _, out var sequence, out _, out _, out _, Span<byte>.Empty, out _))
                    continue;
                if (kind == TalosUdpPacket.KindHello)
                {
                    var source = (IPEndPoint)remote;
                    if (Volatile.Read(ref _client) is null) AppLog.Write($"TalosLink UDP 服务端收到 Hello：来源 {source}，本地端口 {Port}");
                    Volatile.Write(ref _client, new IPEndPoint(source.Address, source.Port));
                    Interlocked.Exchange(ref _lastRxTicks, Environment.TickCount64);
                }
                else if (kind == TalosUdpPacket.KindAck)
                {
                    lock (_sendLock)
                    {
                        var now = Environment.TickCount64;
                        if (!_delivery.Confirm(sequence, now)) continue;
                        Interlocked.Exchange(ref _lastRxTicks, now);
                        if (sequence == _keySequence) _keyDatagrams = null;
                    }
                }
            }
            // 原生接收线程上的未捕获异常会直接终止整个进程，释放竞态一律退出循环。
            catch (Exception ex) when (ex is ObjectDisposedException or CryptographicException or InvalidOperationException) { break; }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        try { _udp.Close(); _udp.Dispose(); } catch { }
        if (_rxThread.IsAlive) _rxThread.Join(500);
        try { _retransmitTask.Wait(500); } catch { }
        _sendAes.Dispose(); _recvAes.Dispose(); _stop.Dispose();
    }
}

/// <summary>
/// v3 客户端 UDP 接收通道：大接收缓冲、独立阻塞收包线程、严格分片边界重组、完整帧即回 ACK 并回调。
/// 残缺帧 60ms 未完成直接丢弃，绝不把迟到碎片拼进新帧；同时每秒发 Hello 维持服务端 UDP 活性。
/// </summary>
internal sealed class TalosUdpClientChannel : IDisposable
{
    private sealed class Partial
    {
        public required byte[] Data;
        public required bool[] Seen;
        public int Count;
        public long FirstSeen;
    }

    private readonly UdpClient _udp;
    private readonly Socket _socket;
    private readonly IPEndPoint _server;
    private readonly uint _sessionId;
    private readonly Action<TalosVideoFrame> _onFrame;
    private readonly AesGcm _sendAes, _recvAes;
    private readonly object _gate = new();
    private readonly Dictionary<long, Partial> _partials = [];
    private readonly Thread _rxThread;
    private readonly Task _helloTask;
    private readonly CancellationTokenSource _stop = new();
    private long _helloCounter;
    private int _disposed, _diagErrors, _diagDrops;
    internal long RxDatagrams, RxOpened, RxCompleted, RxSourceMismatch, RxGcmFail, RxCallback, RxSockError;
    internal long LastSourcePort, ExpectedPort;

    public TalosUdpClientChannel(IPAddress serverAddress, int port, uint sessionId, byte[] key, Action<TalosVideoFrame> onFrame)
    {
        if (port is < 1 or > 65535 || key.Length != 32) throw new ArgumentException("UDP 通道参数非法");
        _server = new IPEndPoint(serverAddress, port);
        _sessionId = sessionId; _onFrame = onFrame;
        _udp = new UdpClient(serverAddress.AddressFamily);
        _socket = _udp.Client;
        _socket.Bind(new IPEndPoint(serverAddress.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        TalosUdpPacket.TryIncreaseReceiveBuffer(_udp);
        try { _socket.SendBufferSize = 1024 * 1024; } catch (SocketException) { }
        _sendAes = new AesGcm(key, TalosUdpPacket.TagSize);
        _recvAes = new AesGcm(key, TalosUdpPacket.TagSize);
        _rxThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "TalosLink UDP 客户端接收" };
        _rxThread.Start();
        _helloTask = Task.Run(HelloLoop);
    }

    public static bool TryParseOffer(byte[] data, out int port, out uint sessionId, out byte[] key)
    {
        port = 0; sessionId = 0; key = [];
        try
        {
            using var reader = TalosWire.Reader(data);
            port = reader.ReadInt32(); sessionId = reader.ReadUInt32(); key = reader.ReadBytes(32);
            TalosWire.End(reader);
            return port is >= 1 and <= 65535 && sessionId != 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException)
        { return false; }
    }

    private void SendControl(byte kind, long sequence)
    {
        try
        {
            var packet = TalosUdpPacket.Seal(_sendAes, kind, false, _sessionId, sequence, 0, 1, 0, ReadOnlySpan<byte>.Empty);
            _socket.SendTo(packet, _server);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or CryptographicException) { }
    }

    private async Task HelloLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                SendControl(TalosUdpPacket.KindHello, Interlocked.Increment(ref _helloCounter));
                await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
            }
        }
        // Dispose 先取消再释放 CTS,循环下一拍重新求值 _stop.Token 可能撞上已释放状态。
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
    }

    private static bool SameAddress(IPAddress a, IPAddress b)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (b.IsIPv4MappedToIPv6) b = b.MapToIPv4();
        return a.Equals(b);
    }

    private void ReceiveLoop()
    {
        var buffer = new byte[2048];
        Span<byte> payload = stackalloc byte[TalosUdpPacket.ChunkSize];
        EndPoint remote = new IPEndPoint(_server.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            int read;
            try { read = _socket.ReceiveFrom(buffer, ref remote); }
            catch (SocketException) when (_stop.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex) { if (System.Threading.Interlocked.Increment(ref _diagErrors) <= 5) AppLog.Write($"TalosLink UDP 客户端收包 Socket 异常：{ex.SocketErrorCode} {ex.Message}"); continue; }
            catch (InvalidOperationException) when (_stop.IsCancellationRequested) { break; }
            catch (InvalidOperationException ex) { if (System.Threading.Interlocked.Increment(ref _diagErrors) <= 5) AppLog.Write($"TalosLink UDP 客户端收包状态异常：{ex.Message}"); continue; }
            RxDatagrams++;
            if (remote is not IPEndPoint source || source.Port != _server.Port || !SameAddress(source.Address, _server.Address))
            {
                LastSourcePort = (remote as IPEndPoint)?.Port ?? -1; ExpectedPort = _server.Port;
                RxSourceMismatch++;
                if (System.Threading.Interlocked.Increment(ref _diagDrops) <= 5) AppLog.Write($"TalosLink UDP 客户端忽略来源不符报文：{remote}，期望 {_server}");
                continue;
            }
            if (!TalosUdpPacket.OpenInto(_recvAes, buffer, read, _sessionId, out var kind, out var keyFlag, out var sequence,
                    out var fragmentIndex, out var fragmentCount, out var totalLength, payload, out var written))
            { RxGcmFail++; if (System.Threading.Interlocked.Increment(ref _diagDrops) <= 5) AppLog.Write($"TalosLink UDP 客户端 GCM/边界校验拒绝报文：长度 {read}"); continue; }
            RxOpened++;
            if (kind != TalosUdpPacket.KindFrame) continue;
            var complete = false;
            byte[]? frameBytes = null;
            lock (_gate)
            {
                var now = Environment.TickCount64;
                // 定期清理过期残片并限制并发重组帧数，防止乱序/丢包导致内存无界增长。
                if (!_partials.TryGetValue(sequence, out var part))
                {
                    List<long>? stale = null;
                    var bytes = totalLength;
                    foreach (var entry in _partials)
                        if (now - entry.Value.FirstSeen > 60) (stale ??= []).Add(entry.Key);
                        else bytes += entry.Value.Data.Length;
                    if (stale is not null) foreach (var key in stale) _partials.Remove(key);
                    while (_partials.Count >= 12 || bytes > 2 * TalosUdpPacket.MaxFrameBytes)
                    {
                        long oldestKey = 0, oldestTime = long.MaxValue;
                        foreach (var entry in _partials)
                            if (entry.Value.FirstSeen < oldestTime) { oldestTime = entry.Value.FirstSeen; oldestKey = entry.Key; }
                        bytes -= _partials[oldestKey].Data.Length;
                        _partials.Remove(oldestKey);
                    }
                    part = new Partial
                    {
                        Data = new byte[totalLength],
                        Seen = new bool[fragmentCount],
                        FirstSeen = now,
                    };
                    _partials[sequence] = part;
                }
                if (part.Data.Length != totalLength || part.Seen.Length != fragmentCount) { _partials.Remove(sequence); continue; }
                if (!part.Seen[fragmentIndex])
                {
                    part.Seen[fragmentIndex] = true; part.Count++;
                    payload[..written].CopyTo(part.Data.AsSpan(fragmentIndex * TalosUdpPacket.ChunkSize));
                }
                if (part.Count == fragmentCount)
                {
                    frameBytes = part.Data;
                    _partials.Remove(sequence);
                    complete = true;
                }
            }
            if (complete && frameBytes is not null)
            {
                RxCompleted++;
                try
                {
                    var parsed = TalosVideoFrame.Parse(frameBytes);
                    if (parsed.Sequence != sequence || keyFlag != parsed.KeyFrame) continue;
                    SendControl(TalosUdpPacket.KindAck, sequence);
                    RxCallback++;
                    _onFrame(parsed);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or ObjectDisposedException) { }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        try { _udp.Close(); _udp.Dispose(); } catch { }
        if (_rxThread.IsAlive) _rxThread.Join(500);
        try { _helloTask.Wait(500); } catch { }
        _sendAes.Dispose(); _recvAes.Dispose(); _stop.Dispose();
    }
}
