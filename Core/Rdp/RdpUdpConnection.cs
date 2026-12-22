using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TalosDesk.Rdp;

/// <summary>
/// RDP-UDP 版本 1/2 的可靠字节流(MS-RDPEUDP),对照 FreeRDP rdpudp.c 的客户端分支实现。
///
/// 只做客户端:SYN → SYN+ACK → 已建立;在途最多 64 个数据报、RTO 指数退避、保活、
/// 缺口停顿检测。上层的 TLS 和 MS-RDPEMT 隧道原样跑在它给出的 <see cref="Stream"/> 上,
/// 这份传输本身不关心字节内容。
///
/// 版本 3(MS-RDPEUDP2)没有实现:SYN 只 offer 版本 2,服务端回 3 时按 2 处理。
/// </summary>
public sealed class RdpUdpConnection : IDisposable
{
    private const int InputBudget = 256;
    private const int MaxInFlight = 4096;
    private const int ClientMaxInFlight = 64;
    private const int ReceiveBufferBytes = 2 * 1024 * 1024;
    private const long ReceiveBudget = (long)RdpUdpWire.ReceiveReach * RdpUdpWire.MtuDefault;
    private const int SynTimeoutMs = 1000;
    private const int SynAttempts = 3;
    private const int MaxRtoMs = 120000;
    private const int MaxRetransmits = 5;
    private const int KeepaliveMs = 5000;
    private const int PeerTimeoutMs = 65000;
    private const int StallTimeoutMs = 16500;
    private const int MaxQueuedChunks = 4096;

    private enum State { Closed, SynSent, Established, Failed }

    private struct ReceiveSlot
    {
        public bool Present;
        public uint Seq;
        public byte[]? Data;
    }

    private sealed class Pending
    {
        public uint Seq;
        public required byte[] Payload;
        public long Sent;
        public long Due;
        public uint Rto;
        public int Retransmits;
        public int Timeouts;
    }

    private readonly object _lock = new();
    private readonly Action<string> _log;
    private readonly uint _initialSequence;
    private readonly RdpUdpStream _stream;

    private Socket? _socket;
    private Thread? _loopThread;
    private bool _disposed;
    private State _state = State.Closed;
    private string? _failure;

    // ---- 握手 ----
    private long _synSentAt;
    private int _synAttempts;

    // ---- 协商结果 ----
    private ushort _version = RdpUdpWire.Version2;
    private int _mtu = RdpUdpWire.MtuDefault;
    private uint _peerWindow = RdpUdpWire.ReceiveWindow;

    // ---- 接收 ----
    private uint _peerInitialSequence;
    private uint _recvNext;
    private uint _recvHighest;
    private uint _ackVectorStart;
    private bool _receivedData;
    private bool _ackPending;
    private bool _cwrPending;
    private readonly ReceiveSlot[] _slots = new ReceiveSlot[RdpUdpWire.ReceiveSlots];
    private int _buffered;
    private long _bufferedBytes;
    private long _bufferingSince;
    private long _lastDelivery;
    private readonly Queue<byte[]> _recvQueue = new();
    private byte[]? _recvCurrent;
    private int _recvCurrentOffset;

    // ---- 发送 ----
    private uint _nextSource;
    private uint _nextCoded;
    private uint _sendBase;
    private readonly List<Pending> _pending = [];
    private readonly Queue<byte[]> _sendQueue = new();
    private uint _srtt;
    private long _lastReceived;
    private long _lastSent;
    private bool _aoaAnnounced;
    private uint _announcedAoA;

    public RdpUdpConnection(Action<string> log, uint? initialSequence = null)
    {
        _log = log;
        _initialSequence = initialSequence ?? NextInitialSequence();
        _stream = new RdpUdpStream(this);
    }

    /// <summary>版本 1/2 的完整数据报给单条有效载荷留的最大字节数(MTU - 80)。</summary>
    public int MaxPayload => _mtu - RdpUdpWire.MaxPayloadOverhead;

    public ushort Version => _version;

    public int Mtu => _mtu;

    public Stream Stream => _stream;

    private static uint NextInitialSequence()
    {
        uint isn;
        do
        {
            isn = (uint)Random.Shared.NextInt64(0, 1L << 32);
        }
        while (isn == 0xFFFFFFFF);   // -1 是 AASYNDATA 的未设哨兵
        return isn;
    }

    private static long NowMs() => Environment.TickCount64;

    /// <summary>连接服务端的 UDP 端口并完成 SYN/SYN+ACK 握手;失败抛 <see cref="RdpException"/>。</summary>
    public void Connect(string host, int port, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (_state != State.Closed || _disposed)
                throw new InvalidOperationException("RDP-UDP 连接已经启动过");
        }

        var address = ResolveHost(host);
        var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            try
            {
                socket.ReceiveBufferSize = ReceiveBufferBytes;
            }
            catch (SocketException ex)
            {
                // 系统给不了这么大只影响突发丢包率,不致命。
                _log($"RDP-UDP 设置接收缓冲区失败({ex.SocketErrorCode}),继续");
            }

            socket.Connect(new IPEndPoint(address, port));
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        lock (_lock)
        {
            _socket = socket;
            _state = State.SynSent;
            _failure = null;
            _synAttempts = 0;
            _lastReceived = NowMs();
            _loopThread = new Thread(Loop) { IsBackground = true, Name = "rdp-udp" };
            _loopThread.Start();
            if (!SendSynLocked(NowMs()))
            {
                _state = State.Closed;
            }
        }

        bool established;
        bool cancelled;
        string? failure;
        lock (_lock)
        {
            while (_state == State.SynSent && !token.IsCancellationRequested)
                Monitor.Wait(_lock, 50);
            established = _state == State.Established;
            cancelled = !established && token.IsCancellationRequested;
            failure = _failure;
            if (!established)
                _state = State.Closed;
        }

        if (established)
            return;

        Thread? thread;
        Socket? sock;
        lock (_lock)
        {
            thread = _loopThread;
            sock = _socket;
            _socket = null;
        }

        sock?.Dispose();
        thread?.Join(500);

        if (cancelled)
            throw new OperationCanceledException("RDP-UDP 连接已取消", token);

        throw new RdpException($"RDP-UDP 握手失败:{failure ?? "未知原因"}");
    }

    private static IPAddress ResolveHost(string host)
    {
        if (IPAddress.TryParse(host, out var parsed))
            return parsed;

        var addresses = Dns.GetHostAddresses(host);
        if (addresses.Length == 0)
            throw new RdpException($"无法解析主机 {host}");

        // 优先 IPv4:Windows 服务端的 UDP 监听通常同时开着,IPv4 路径最省事。
        foreach (var address in addresses)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
                return address;
        }

        return addresses[0];
    }

    // ---- 接收线程 ----

    private void Loop()
    {
        var buffer = new byte[65535];
        while (true)
        {
            Socket? socket;
            lock (_lock)
            {
                if (_disposed || _state is State.Closed or State.Failed)
                    return;
                socket = _socket;
            }

            if (socket is null)
                return;

            bool readable;
            try
            {
                readable = socket.Poll(20_000, SelectMode.SelectRead);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                Fail($"RDP-UDP 等待可读失败({ex.SocketErrorCode}): {ex.Message}");
                return;
            }

            if (readable)
            {
                for (var i = 0; i < InputBudget; i++)
                {
                    int received;
                    try
                    {
                        received = socket.Receive(buffer);
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    catch (SocketException ex)
                    {
                        if (ex.SocketErrorCode == SocketError.WouldBlock)
                            break;
                        if (IsTransient(ex.SocketErrorCode))
                        {
                            // ICMP 端口不可达、网卡瞬断之类:只算这一个数据报丢了,下一轮继续。
                            _log($"RDP-UDP 接收失败({ex.SocketErrorCode}),按丢包继续");
                            break;
                        }

                        Fail($"RDP-UDP 接收失败({ex.SocketErrorCode}): {ex.Message}");
                        return;
                    }

                    lock (_lock)
                    {
                        if (_disposed || _state is State.Closed or State.Failed)
                            return;
                        if (!ProcessDatagramLocked(buffer.AsSpan(0, received), NowMs()))
                            return;
                    }
                }
            }

            lock (_lock)
            {
                if (_disposed || _state is State.Closed or State.Failed)
                    return;
                var now = NowMs();
                if (!AckWhenDueLocked(now) || !FlushSendQueueLocked(now) || !RunTimersLocked(now))
                    return;
            }
        }
    }

    private void Fail(string reason)
    {
        lock (_lock)
            FailLocked(reason);
    }

    private void FailLocked(string reason)
    {
        if (_state == State.Failed || _state == State.Closed || _disposed)
            return;

        _log($"RDP-UDP 连接失败:{reason}");
        _state = State.Failed;
        _failure = reason;
        Monitor.PulseAll(_lock);
    }

    private static bool IsTransient(SocketError error) => error switch
    {
        SocketError.Success => true,
        SocketError.WouldBlock => true,
        SocketError.Interrupted => true,
        SocketError.InProgress => true,
        SocketError.AlreadyInProgress => true,
        SocketError.NoBufferSpaceAvailable => true,
        SocketError.ConnectionReset => true,
        SocketError.ConnectionRefused => true,
        SocketError.NetworkReset => true,
        SocketError.NetworkDown => true,
        SocketError.NetworkUnreachable => true,
        SocketError.HostDown => true,
        SocketError.HostUnreachable => true,
        _ => false,
    };

    // ---- 数据报处理 ----

    private bool ProcessDatagramLocked(ReadOnlySpan<byte> data, long now)
    {
        if (_state is not (State.SynSent or State.Established))
            return true;

        _lastReceived = now;
        if (_state == State.SynSent)
            return ProcessSynAckLocked(data, now);
        return ProcessV1DatagramLocked(data, now);
    }

    private bool ProcessSynAckLocked(ReadOnlySpan<byte> data, long now)
    {
        var maxMtu = _mtu >= RdpUdpWire.MtuMin && _mtu <= RdpUdpWire.MtuDefault
            ? _mtu
            : RdpUdpWire.MtuDefault;
        if (!RdpUdpWire.TryParseSynAck(data, _initialSequence, maxMtu, out var ack))
            return true;

        _mtu = ack.Mtu;
        _version = ack.Version;
        _peerWindow = (uint)ack.ReceiveWindow;
        _peerInitialSequence = ack.PeerInitialSequence;
        _recvNext = RdpUdpWire.Seq32Add(ack.PeerInitialSequence, 1);
        _recvHighest = ack.PeerInitialSequence;
        _ackVectorStart = RdpUdpWire.Seq32Add(ack.PeerInitialSequence, 1);
        _lastDelivery = now;
        _state = State.Established;
        _nextSource = RdpUdpWire.Seq32Add(_initialSequence, 1);
        _nextCoded = RdpUdpWire.Seq32Add(_initialSequence, 1);
        _ackPending = true;

        _log($"RDP-UDP 已建立:版本 0x{_version:X4},MTU {_mtu},服务端初始序号 0x{_peerInitialSequence:X8}");
        Monitor.PulseAll(_lock);
        return FlushSendQueueLocked(now);
    }

    private bool ProcessV1DatagramLocked(ReadOnlySpan<byte> data, long now)
    {
        if (!RdpUdpWire.TryParseHeader(data, out var header))
            return true;

        if ((header.Flags & RdpUdpWire.FlagSyn) != 0)
        {
            // 重复的 SYN+ACK:我方对它的确认丢了,补一发。
            _ackPending = true;
            return true;
        }

        _peerWindow = header.ReceiveWindowSize;
        if ((header.Flags & RdpUdpWire.FlagCn) != 0)
            _cwrPending = true;

        var offset = RdpUdpWire.HeaderLength;

        if ((header.Flags & RdpUdpWire.FlagAck) != 0)
        {
            if (data.Length - offset < 2)
                return true;
            var size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            if (size > RdpUdpWire.MaxAckVector)
                return true;   // 规范:超过 2048 个元素的 ACK 向量整包丢弃
            var padding = RdpUdpWire.AckVectorPadding(2 + size);
            if (data.Length - offset < 2 + size + padding)
                return true;

            RdpUdpWire.DecodeAckVector(header.SnSourceAck, data.Slice(offset + 2, size),
                seq => AcknowledgeSeqLocked(seq, now));
            offset += 2 + size + padding;
        }

        if ((header.Flags & RdpUdpWire.FlagAckOfAcks) != 0)
        {
            if (data.Length - offset < 4)
                return true;
            var reset = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            offset += 4;
            var start = RdpUdpWire.Seq32Add(reset, 1);
            if (RdpUdpWire.Seq32After(start, _ackVectorStart) && !RdpUdpWire.Seq32After(start, _recvNext))
                _ackVectorStart = start;
        }

        if ((header.Flags & RdpUdpWire.FlagCorrelationId) != 0)
        {
            if (data.Length - offset < 32)
                return true;
            offset += 32;
        }

        if ((header.Flags & RdpUdpWire.FlagData) == 0)
            return true;

        if ((header.Flags & RdpUdpWire.FlagFec) != 0)
            return true;

        if (data.Length - offset < 8)
            return true;

        // snCoded 只做诊断,重传会换新值,真正定位数据的是 snSourceStart。
        offset += 4;
        var snSourceStart = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        return ReceiveSourceLocked(snSourceStart, data[offset..], now);
    }

    private bool ReceiveSourceLocked(uint seq, ReadOnlySpan<byte> payload, long now)
    {
        if (!_receivedData)
        {
            // 规范说首个源数据包序号是 ISN+1,也有实现直接用 ISN 本身,两种都认。
            if (seq == _peerInitialSequence)
            {
                _recvNext = seq;
                _ackVectorStart = seq;
            }

            _recvHighest = RdpUdpWire.Seq32Sub(_recvNext, 1);
        }

        _ackPending = true;

        if (RdpUdpWire.Seq32After(_recvNext, seq))
            return true;   // 已交付过,上面的 ACK 会再告诉对端一次

        if (RdpUdpWire.Seq32Diff(seq, _recvNext) >= RdpUdpWire.ReceiveReach)
            return true;

        _receivedData = true;
        if (RdpUdpWire.Seq32After(seq, _recvHighest))
            _recvHighest = seq;

        // 缺口后排队的数据按总字节数设上限:单个数据报不受 MTU 约束,只按个数限会撑爆内存。
        // 正好补上缺口的那块豁免——它马上就被交付,交付本身才会把队列排空。
        if (seq != _recvNext && _bufferedBytes + payload.Length > ReceiveBudget)
            return true;

        if (!StoreSlotLocked(seq, payload, now))
            return false;

        while (true)
        {
            ref var slot = ref _slots[(int)(_recvNext % RdpUdpWire.ReceiveSlots)];
            if (!slot.Present || slot.Seq != _recvNext)
                break;

            var chunk = slot.Data ?? Array.Empty<byte>();
            slot.Data = null;
            slot.Present = false;
            slot.Seq = 0;
            _buffered--;
            _bufferedBytes -= chunk.Length;
            _recvNext = RdpUdpWire.Seq32Add(_recvNext, 1);
            DeliverLocked(chunk, now);
        }

        return true;
    }

    private bool StoreSlotLocked(uint seq, ReadOnlySpan<byte> payload, long now)
    {
        ref var slot = ref _slots[(int)(seq % RdpUdpWire.ReceiveSlots)];
        if (slot.Present)
        {
            if (slot.Seq == seq)
                return true;   // 重复包

            _bufferedBytes -= slot.Data?.Length ?? 0;
            slot = default;
            _buffered--;
        }

        slot.Data = payload.ToArray();
        slot.Seq = seq;
        slot.Present = true;
        _bufferedBytes += payload.Length;
        if (_buffered++ == 0)
            _bufferingSince = now;
        return true;
    }

    private void DeliverLocked(byte[] chunk, long now)
    {
        _lastDelivery = now;
        if (chunk.Length == 0)
            return;

        _recvQueue.Enqueue(chunk);
        Monitor.PulseAll(_lock);
    }

    // ---- 发送 ----

    private bool SendSynLocked(long now)
    {
        var mtu = _mtu >= RdpUdpWire.MtuMin && _mtu <= RdpUdpWire.MtuDefault
            ? _mtu
            : RdpUdpWire.MtuDefault;
        var syn = RdpUdpWire.BuildSyn(_initialSequence, (ushort)mtu);
        _synSentAt = now;
        _synAttempts++;
        _log($"RDP-UDP 发送 SYN #{_synAttempts}(MTU {mtu},版本 0x{RdpUdpWire.ClientVersion:X4})");
        return SendRawLocked(syn, now);
    }

    private bool SendRawLocked(byte[] data, long now)
    {
        var socket = _socket;
        if (socket is null)
        {
            FailLocked("UDP socket 未打开");
            return false;
        }

        try
        {
            socket.Send(data);
            _lastSent = NowMs();
            return true;
        }
        catch (ObjectDisposedException)
        {
            if (_disposed)
                return true;
            FailLocked("UDP socket 已关闭");
            return false;
        }
        catch (SocketException ex)
        {
            if (IsTransient(ex.SocketErrorCode))
            {
                // 发不出去就按丢包处理:重传定时器会补,lastSent 不更新。
                _log($"RDP-UDP 发送失败({ex.SocketErrorCode}),该数据报按丢失处理");
                return true;
            }

            FailLocked($"RDP-UDP 发送失败({ex.SocketErrorCode}): {ex.Message}");
            return false;
        }
    }

    private long RtoBaseLocked()
    {
        var floor = _version == RdpUdpWire.Version1 ? 500L : 300L;
        var rtt2 = (long)_srtt * 2;
        return rtt2 > floor ? rtt2 : floor;
    }

    private uint RtoInitialLocked()
    {
        var rto = RtoBaseLocked();
        return (uint)(rto > MaxRtoMs ? MaxRtoMs : rto);
    }

    private int WindowLimitLocked()
    {
        var limit = ClientMaxInFlight;
        if (_version != RdpUdpWire.Version3 && _peerWindow > 0 && _peerWindow < limit)
            limit = (int)_peerWindow;
        return limit;
    }

    private uint SenderBaseLocked() => _pending.Count > 0 ? _sendBase : _nextSource;

    private Pending? FindPendingLocked(uint seq)
    {
        foreach (var p in _pending)
        {
            if (p.Seq == seq)
                return p;
        }

        return null;
    }

    private void SendBaseAdvanceLocked()
    {
        if (_pending.Count == 0)
        {
            _sendBase = _nextSource;
            return;
        }

        // 在途包都落在 [sendBase, nextSource) 之内,这个循环一定能走到一个在途包。
        while (FindPendingLocked(_sendBase) is null)
            _sendBase = RdpUdpWire.Seq32Add(_sendBase, 1);
    }

    private void AcknowledgeSeqLocked(uint seq, long now)
    {
        var p = FindPendingLocked(seq);
        if (p is null)
            return;

        SampleRttLocked(p, now);
        _pending.Remove(p);
        SendBaseAdvanceLocked();
        Monitor.PulseAll(_lock);
    }

    private void SampleRttLocked(Pending p, long now)
    {
        // 重传过的包分不清 ACK 对应哪一次发送(Karn),不采样。
        if (p.Retransmits > 0)
            return;

        var elapsed = now - p.Sent;
        var sample = elapsed < 0 ? 0u
            : elapsed > uint.MaxValue ? uint.MaxValue
            : (uint)elapsed;

        // 客户端公式:首批样本直接采用,之后按 7/8 加权。
        _srtt = _srtt == 0 ? sample : (uint)(((ulong)_srtt * 7 + sample) / 8);
    }

    private bool FlushSendQueueLocked(long now)
    {
        while (_state == State.Established && _pending.Count < WindowLimitLocked() && _sendQueue.Count > 0)
        {
            // v1 的序号空间是 32 位,在途上限 64,同序号碰撞实际不会发生。
            var payload = _sendQueue.Dequeue();
            var rto = RtoInitialLocked();
            var p = new Pending
            {
                Seq = _nextSource++,
                Payload = payload,
                Sent = now,
                Rto = rto,
                Due = now + rto,
                Retransmits = 0,
                Timeouts = 0,
            };

            if (_pending.Count == 0)
                _sendBase = p.Seq;

            _pending.Add(p);
            if (!SendV1PacketLocked(p, now))
                return false;
        }

        Monitor.PulseAll(_lock);
        return true;
    }

    private bool SendV1PacketLocked(Pending? p, long now)
    {
        var cumulative = RdpUdpWire.Seq32Sub(SenderBaseLocked(), 1);
        var withAoA = !_aoaAnnounced || _announcedAoA != cumulative;

        ushort flags = RdpUdpWire.FlagAck;
        if (withAoA)
            flags |= RdpUdpWire.FlagAckOfAcks;
        if (p is not null)
        {
            flags |= RdpUdpWire.FlagData;
            if (_cwrPending)
            {
                flags |= RdpUdpWire.FlagCwr;
                _cwrPending = false;
            }
        }

        var snSourceAck = _receivedData ? _recvHighest : _peerInitialSequence;
        byte[] ackVector;
        if (!_receivedData)
        {
            ackVector = RdpUdpWire.EncodeEmptyAckVector();
        }
        else
        {
            // 带数据的包只给 ACK 向量留 60 字节,纯 ACK 给 MTU - 12(头 8 + AckOfAcks 4)。
            var room = p is not null ? RdpUdpWire.AckRoom - 4 : _mtu - 12;
            ackVector = RdpUdpWire.EncodeAckVector(_recvHighest, _ackVectorStart, _recvNext, IsSlotReceivedLocked, room);
        }

        _ackPending = false;

        if (withAoA)
        {
            _announcedAoA = cumulative;
            _aoaAnnounced = true;
        }

        uint snCoded = 0;
        if (p is not null)
            snCoded = _nextCoded++;

        var packet = RdpUdpWire.BuildPacket(
            snSourceAck,
            flags,
            ackVector,
            withAoA ? cumulative : null,
            snCoded,
            p?.Seq ?? 0,
            p?.Payload ?? Array.Empty<byte>());
        return SendRawLocked(packet, now);
    }

    private bool IsSlotReceivedLocked(uint seq)
    {
        ref var slot = ref _slots[(int)(seq % RdpUdpWire.ReceiveSlots)];
        return slot.Present && slot.Seq == seq;
    }

    private bool AckWhenDueLocked(long now)
    {
        if (!_ackPending || _state != State.Established)
            return true;
        return SendV1PacketLocked(null, now);
    }

    // ---- 定时器 ----

    private bool RunTimersLocked(long now)
    {
        if (_state == State.SynSent)
        {
            if (now - _synSentAt < SynTimeoutMs)
                return true;
            if (_synAttempts >= SynAttempts)
            {
                FailLocked("no SYN+ACK from the server");
                return false;
            }

            return SendSynLocked(now);
        }

        if (_state != State.Established)
            return false;

        if (now - _lastReceived > PeerTimeoutMs)
        {
            FailLocked("nothing heard from the peer for 65 seconds");
            return false;
        }

        // 缺口后面攒着数据,但既没有新交付也没有新缺口补进来:对端已经不再重传被卡的块。
        var progress = _bufferingSince > _lastDelivery ? _bufferingSince : _lastDelivery;
        if (_buffered > 0 && now - progress > StallTimeoutMs)
        {
            FailLocked("the stream is stuck behind a chunk the peer no longer resends");
            return false;
        }

        // 重传会把 p.Due 往后推,只遍历不改集合,按下标走安全。
        for (var i = 0; i < _pending.Count; i++)
        {
            var p = _pending[i];
            if (now < p.Due)
                continue;

            if (p.Timeouts >= MaxRetransmits)
            {
                FailLocked("a datagram went unacknowledged too many times");
                return false;
            }

            p.Timeouts++;
            p.Rto = (uint)Math.Min((long)p.Rto * 2, MaxRtoMs);
            p.Retransmits++;
            p.Due = now + p.Rto;
            _cwrPending = true;
            if (!SendV1PacketLocked(p, now))
                return false;
        }

        if (now >= _lastSent && now - _lastSent >= KeepaliveMs)
        {
            if (!SendV1PacketLocked(null, now))
                return false;
            _lastSent = now;
        }

        return true;
    }

    // ---- 对外写入口(由 RdpUdpStream 调用) ----

    private int WriteBlockLocked(byte[] buffer, int offset, int count)
    {
        if (_disposed || _state is State.Closed or State.Failed)
            throw new IOException("RDP-UDP 连接已关闭或失败:" + (_failure ?? "已关闭"));
        if (_state is not (State.SynSent or State.Established))
            throw new IOException("RDP-UDP 尚未连接");

        var maxPayload = MaxPayload;
        if (maxPayload <= 0)
            throw new IOException($"RDP-UDP MTU {_mtu} 放不下任何有效载荷");

        var end = offset + count;
        var pos = offset;
        while (pos < end)
        {
            while (_sendQueue.Count >= MaxQueuedChunks && _state == State.Established && !_disposed)
                Monitor.Wait(_lock, 100);
            if (_disposed || _state is State.Closed or State.Failed)
                throw new IOException("RDP-UDP 连接已关闭或失败:" + (_failure ?? "已关闭"));

            var length = Math.Min(maxPayload, end - pos);
            var chunk = new byte[length];
            Buffer.BlockCopy(buffer, pos, chunk, 0, length);
            _sendQueue.Enqueue(chunk);
            pos += length;
        }

        if (!FlushSendQueueLocked(NowMs()))
            throw new IOException("RDP-UDP 发送失败:" + (_failure ?? "未知原因"));
        return count;
    }

    private int ReadBlockLocked(byte[] buffer, int offset, int count)
    {
        if (count <= 0)
            return 0;

        while (true)
        {
            if (_recvCurrent is null && _recvQueue.Count > 0)
            {
                _recvCurrent = _recvQueue.Dequeue();
                _recvCurrentOffset = 0;
            }

            if (_recvCurrent is not null)
            {
                var take = Math.Min(count, _recvCurrent.Length - _recvCurrentOffset);
                Buffer.BlockCopy(_recvCurrent, _recvCurrentOffset, buffer, offset, take);
                _recvCurrentOffset += take;
                if (_recvCurrentOffset >= _recvCurrent.Length)
                    _recvCurrent = null;
                return take;
            }

            if (_disposed || _state == State.Closed)
                return 0;

            if (_state == State.Failed)
                throw new IOException("RDP-UDP 连接失败:" + (_failure ?? "未知原因"));

            Monitor.Wait(_lock, 200);
        }
    }

    public void Dispose()
    {
        Thread? thread;
        Socket? socket;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _state = State.Closed;
            _recvQueue.Clear();
            _sendQueue.Clear();
            _pending.Clear();
            Monitor.PulseAll(_lock);
            thread = _loopThread;
            socket = _socket;
            _socket = null;
        }

        socket?.Dispose();
        if (thread is not null && thread != Thread.CurrentThread)
            thread.Join(500);
    }

    /// <summary>把可靠 UDP 包成 SslStream 能直接用的同步流。</summary>
    private sealed class RdpUdpStream : Stream
    {
        private readonly RdpUdpConnection _owner;

        public RdpUdpStream(RdpUdpConnection owner)
        {
            _owner = owner;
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

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (_owner._lock)
                return _owner.ReadBlockLocked(buffer, offset, count);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
                return;

            lock (_owner._lock)
                _owner.WriteBlockLocked(buffer, offset, count);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
