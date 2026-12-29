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
        packet[0] = (byte)'T'; packet[1] = (byte)'U';
        packet[2] = kind; packet[3] = keyFrame ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), sessionId);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(8), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(16), fragmentIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(18), fragmentCount);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(20), totalLength);
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, kind, fragmentIndex, sequence);
        aes.Encrypt(nonce, payload, packet.AsSpan(HeaderSize, payload.Length), packet.AsSpan(HeaderSize + payload.Length, TagSize), packet.AsSpan(0, HeaderSize));
        return packet;
    }

    internal static bool Open(AesGcm aes, byte[] packet, int length, uint expectedSession, out byte kind, out bool keyFrame,
        out long sequence, out ushort fragmentIndex, out ushort fragmentCount, out int totalLength, out byte[] payload)
    {
        kind = 0; keyFrame = false; sequence = 0; fragmentIndex = 0; fragmentCount = 0; totalLength = 0; payload = [];
        if (length < HeaderSize + TagSize || packet[0] != 'T' || packet[1] != 'U') return false;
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
        payload = new byte[bodyLength];
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, kind, fragmentIndex, sequence);
        try
        {
            aes.Decrypt(nonce, packet.AsSpan(HeaderSize, bodyLength), packet.AsSpan(HeaderSize + bodyLength, TagSize), payload, packet.AsSpan(0, HeaderSize));
            return true;
        }
        catch (CryptographicException)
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
/// 最新未确认关键帧按 20ms 间隔补发最多 20 次，收到更新的 ACK 即停止补旧关键帧。
/// </summary>
internal sealed class TalosUdpServerChannel : IDisposable
{
    private readonly UdpClient _udp;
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
    public long UdpFramesSent { get; private set; }
    internal long TxDatagrams, TxErrors, RxHello, LastSendError;

    public TalosUdpServerChannel(int tcpPort)
    {
        _udp = TalosUdpPacket.CreateServerSocket(tcpPort);
        _port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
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
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _client) is null) return false;
            return Environment.TickCount64 - Interlocked.Read(ref _lastRxTicks) < 5000;
        }
    }

    public bool SendFrame(long sequence, byte[] frame, bool keyFrame)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        var count = (frame.Length + TalosUdpPacket.ChunkSize - 1) / TalosUdpPacket.ChunkSize;
        var datagrams = new byte[count][];
        lock (_sendLock)
        {
            var target = Volatile.Read(ref _client);
            if (target is null || !Active) return false;
            for (var i = 0; i < count; i++)
            {
                var offset = i * TalosUdpPacket.ChunkSize;
                var size = Math.Min(TalosUdpPacket.ChunkSize, frame.Length - offset);
                datagrams[i] = TalosUdpPacket.Seal(_sendAes, TalosUdpPacket.KindFrame, keyFrame, _sessionId, sequence,
                    (ushort)i, (ushort)count, frame.Length, frame.AsSpan(offset, size));
            }
            try
            {
                foreach (var datagram in datagrams)
                {
                    _udp.Client.SendTo(datagram, target);
                    TxDatagrams++;
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                TxErrors++;
                if (ex is SocketException se) LastSendError = (long)se.SocketErrorCode;
                // 套接字缓冲拥塞时立刻放弃本帧剩余分片，绝不排队积压制造延迟。
                return true;
            }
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
                    if (_keyDatagrams is null || _keyRetries >= 30 || !Active) continue;
                    var now = Environment.TickCount64;
                    if (now - _keyLastSent < 60) continue;
                    var target = _client;
                    if (target is null) continue;
                    try
                    {
                        foreach (var datagram in _keyDatagrams)
                            _udp.Client.SendTo(datagram, target);
                        _keyLastSent = now; _keyRetries++;
                    }
                    catch (SocketException) { _keyRetries++; }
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
            try { read = _udp.Client.ReceiveFrom(buffer, ref remote); }
            catch (SocketException) when (_stop.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }
            catch (InvalidOperationException) when (_stop.IsCancellationRequested) { break; }
            catch (InvalidOperationException) { continue; }
            try
            {
                if (!TalosUdpPacket.Open(_recvAes, buffer, read, _sessionId, out var kind, out _, out var sequence, out _, out _, out _, out _))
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
                    Interlocked.Exchange(ref _lastRxTicks, Environment.TickCount64);
                    lock (_sendLock)
                        if (_keyDatagrams is not null && sequence >= _keySequence) _keyDatagrams = null;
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
        _udp.Client.Bind(new IPEndPoint(serverAddress.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        TalosUdpPacket.TryIncreaseReceiveBuffer(_udp);
        try { _udp.Client.SendBufferSize = 1024 * 1024; } catch (SocketException) { }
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
            _udp.Client.SendTo(packet, _server);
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
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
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
        EndPoint remote = new IPEndPoint(_server.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            int read;
            try { read = _udp.Client.ReceiveFrom(buffer, ref remote); }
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
            if (!TalosUdpPacket.Open(_recvAes, buffer, read, _sessionId, out var kind, out var keyFlag, out var sequence,
                    out var fragmentIndex, out var fragmentCount, out var totalLength, out var payload))
            { RxGcmFail++; if (System.Threading.Interlocked.Increment(ref _diagDrops) <= 5) AppLog.Write($"TalosLink UDP 客户端 GCM/边界校验拒绝报文：长度 {read}"); continue; }
            RxOpened++;
            if (kind != TalosUdpPacket.KindFrame) continue;
            var complete = false;
            byte[]? frameBytes = null;
            lock (_gate)
            {
                var now = Environment.TickCount64;
                // 定期清理过期残片并限制并发重组帧数，防止乱序/丢包导致内存无界增长。
                if (_partials.Count >= 12 || sequence % 32 == 0)
                {
                    List<long>? stale = null;
                    foreach (var entry in _partials)
                        if (now - entry.Value.FirstSeen > 60) (stale ??= []).Add(entry.Key);
                    if (stale is not null) foreach (var key in stale) _partials.Remove(key);
                    while (_partials.Count >= 12)
                    {
                        long oldestKey = 0, oldestTime = long.MaxValue;
                        foreach (var entry in _partials)
                            if (entry.Value.FirstSeen < oldestTime) { oldestTime = entry.Value.FirstSeen; oldestKey = entry.Key; }
                        _partials.Remove(oldestKey);
                    }
                }
                if (!_partials.TryGetValue(sequence, out var part))
                {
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
                    payload.CopyTo(part.Data, fragmentIndex * TalosUdpPacket.ChunkSize);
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
                SendControl(TalosUdpPacket.KindAck, sequence);
                try
                {
                    var parsed = TalosVideoFrame.Parse(frameBytes);
                    if ((keyFlag && !parsed.KeyFrame) || (!keyFlag && parsed.KeyFrame)) continue;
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
