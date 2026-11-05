using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TalosDesk.Ssh;

/// <summary>
/// SSH 端口转发(RFC 4254 §4 全局请求 + §7 TCP 转发)。
///
/// 和 SshConnection 共用传输层、主机密钥校验和认证(ConnectAuthenticated),但独占一条连接。
/// 原因:一个传输层只能有一个读循环,而 SshConnection 的读线程已经被终端会话占住,
/// 且它只认固定的通道号 1。把转发通道塞进去等于重写会话分发;用"伴随连接"则
/// 终端路径一行不用动 —— 这是本模块"classic 零回归"的边界。
///
/// 覆盖:
///   -L  本地监听 → direct-tcpip 出站通道(每个本地连接开一条通道)
///   -R  tcpip-forward 全局请求 → 服务端监听 → forwarded-tcpip 入站通道(回连本地目标)
///   cancel-tcpip-forward 撤掉 -R 监听;连接断开时服务端会自行回收。
/// </summary>
public sealed class SshPortForwarder : IDisposable
{
    private const uint LocalWindowSize = 2 * 1024 * 1024;
    private const uint LocalMaxPacket = 32 * 1024;

    /// <summary>补窗口的批量阈值:攒够这么多再发 WINDOW_ADJUST,避免小包把连接刷满。</summary>
    private const int AdjustBatch = 64 * 1024;

    private readonly SshTransport _transport;
    private readonly Action<string>? _log;
    private readonly Thread _reader;

    private readonly object _idLock = new();
    private uint _nextChannelId = 1;

    private readonly object _channelsLock = new();
    private readonly Dictionary<uint, ForwardChannel> _channels = new();

    private readonly object _opensLock = new();
    private readonly Dictionary<uint, PendingOpen> _pendingOpens = new();

    // 全局请求必须串行:SSH 的应答按请求顺序回来,没有请求号可以对号入座。
    private readonly object _globalGate = new();
    private GlobalReply? _globalReply;

    private readonly object _rulesLock = new();
    private readonly List<RemoteForwardRule> _remoteRules = new();
    private readonly List<LocalForward> _localForwards = new();

    private volatile bool _closed;

    public string Negotiated =>
        $"kex={_transport.KexAlgorithm} hostkey={_transport.HostKeyAlgorithm} " +
        $"c2s={_transport.CipherClientToServer}/{_transport.MacClientToServer} " +
        $"s2c={_transport.CipherServerToClient}/{_transport.MacServerToClient}";

    public string? HostKeyFingerprint => _transport.HostKey?.FingerprintSha256;

    private SshPortForwarder(SshTransport transport, Action<string>? log)
    {
        _transport = transport;
        _log = log;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "ssh-fwd-reader" };
    }

    /// <summary>建一条独立的已认证连接专门跑转发。调用方自己在后台线程跑(会阻塞到认证完成)。</summary>
    public static SshPortForwarder Open(SshConnectOptions options, Action<string>? log = null)
    {
        var (client, transport) = SshConnection.ConnectAuthenticated(options, _ => { }, log);
        try
        {
            var forwarder = new SshPortForwarder(transport, log);
            forwarder._reader.Start();
            return forwarder;
        }
        catch
        {
            transport.Dispose();
            client.Dispose();
            throw;
        }
    }

    // ---- 本地转发 -L ----

    /// <summary>
    /// 开始监听本地端口并转发到服务端视角的 targetHost:targetPort。
    /// listenPort 传 0 时由系统分配,实际端口看返回值。
    /// </summary>
    public LocalForward AddLocalForward(string bindHost, int listenPort, string targetHost, int targetPort)
    {
        if (listenPort is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(listenPort));

        var listener = new TcpListener(ResolveBindAddress(bindHost), listenPort);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start(64);

        var forward = new LocalForward
        {
            Listener = listener,
            ListenHost = bindHost,
            ListenPort = ((IPEndPoint)listener.LocalEndpoint).Port,
            TargetHost = targetHost,
            TargetPort = targetPort,
        };

        var thread = new Thread(() => AcceptLoop(forward)) { IsBackground = true, Name = "ssh-lforward" };
        forward.AcceptThread = thread;

        lock (_rulesLock)
            _localForwards.Add(forward);
        thread.Start();

        _log?.Invoke($"本地转发已监听 {bindHost}:{forward.ListenPort} → {targetHost}:{targetPort}");
        return forward;
    }

    private void AcceptLoop(LocalForward forward)
    {
        while (!_closed)
        {
            TcpClient client;
            try
            {
                client = forward.Listener.AcceptTcpClient();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            var thread = new Thread(() => ServeLocalClient(forward, client)) { IsBackground = true, Name = "ssh-lforward-conn" };
            thread.Start();
        }
    }

    private void ServeLocalClient(LocalForward forward, TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            var origin = client.Client.RemoteEndPoint as IPEndPoint;
            var channel = OpenDirectTcpip(forward.TargetHost, forward.TargetPort,
                origin?.Address.ToString() ?? "127.0.0.1", origin?.Port ?? 0, client);
            StartPumps(channel);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"本地转发连接失败({forward.TargetHost}:{forward.TargetPort}):{ex.Message}");
            try { client.Dispose(); } catch { /* 已经在拆了 */ }
        }
    }

    /// <summary>direct-tcpip:目标地址是"服务端视角"的地址,源地址只用于服务端日志。</summary>
    private ForwardChannel OpenDirectTcpip(string targetHost, int targetPort, string originHost, int originPort, TcpClient socket)
    {
        var channelId = NextChannelId();
        var channel = new ForwardChannel
        {
            LocalId = channelId,
            Socket = socket,
            Stream = socket.GetStream(),
        };

        // 先登记再发 OPEN:服务端可能把确认和数据连在一起发,读线程必须先能按通道号找到它。
        lock (_channelsLock)
            _channels[channelId] = channel;

        var pending = new PendingOpen();
        lock (_opensLock)
            _pendingOpens[channelId] = pending;

        try
        {
            _transport.WriteMessage(new SshWriter()
                .Byte(90)
                .String("direct-tcpip")
                .UInt32(channelId)
                .UInt32(LocalWindowSize)
                .UInt32(LocalMaxPacket)
                .String(targetHost)
                .UInt32((uint)targetPort)
                .String(originHost)
                .UInt32((uint)originPort)
                .ToArray());

            if (!pending.Wait(TimeSpan.FromSeconds(20)))
                throw new SshException("等待 direct-tcpip 通道确认超时");

            if (!pending.Ok)
                throw new SshException($"服务端拒绝 direct-tcpip 通道: {pending.Description}(原因码 {pending.Reason})");

            channel.RemoteId = pending.RemoteId;
            channel.RemoteWindow = pending.RemoteWindow;
            channel.RemoteMaxPacket = pending.RemoteMaxPacket is > 0 and <= 1024 * 1024 ? pending.RemoteMaxPacket : 32768;
            return channel;
        }
        catch
        {
            lock (_opensLock)
                _pendingOpens.Remove(channelId);
            lock (_channelsLock)
                _channels.Remove(channelId);
            channel.Closed = true;
            try { socket.Dispose(); } catch { /* 已经在拆了 */ }
            throw;
        }
        finally
        {
            lock (_opensLock)
                _pendingOpens.Remove(channelId);
        }
    }

    // ---- 远端转发 -R ----

    /// <summary>
    /// 让服务端监听 listenHost:listenPort,连进来的连接回连到"本机视角"的 targetHost:targetPort。
    /// listenPort 传 0 时由服务端分配,实际端口看返回值(客户端自己监听 0 端口时只有 sshd 知道分到哪个)。
    /// </summary>
    public RemoteForward AddRemoteForward(string listenHost, int listenPort, string targetHost, int targetPort)
    {
        if (listenPort is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(listenPort));

        var payload = SendGlobalRequest("tcpip-forward", writer =>
        {
            writer.String(listenHost);
            writer.UInt32((uint)listenPort);
        });

        var boundPort = listenPort;
        if (listenPort == 0)
        {
            // 请求 0 端口时服务端会在成功应答里回一个 uint32 的实际端口(RFC 4254 §7.1)。
            if (payload.Length < 4)
                throw new SshException("服务端接受了 tcpip-forward 却没有返回分配到的端口");
            boundPort = (int)new SshReader(payload).UInt32();
        }

        var rule = new RemoteForwardRule
        {
            BindHost = listenHost,
            BoundPort = boundPort,
            TargetHost = targetHost,
            TargetPort = targetPort,
        };

        lock (_rulesLock)
            _remoteRules.Add(rule);

        _log?.Invoke($"远端转发已建立 服务端 {listenHost}:{boundPort} → 本地 {targetHost}:{targetPort}");
        return new RemoteForward { Rule = rule, Owner = this };
    }

    internal void CancelRemoteForward(RemoteForwardRule rule)
    {
        lock (_rulesLock)
        {
            if (!_remoteRules.Remove(rule))
                return;
        }

        try
        {
            SendGlobalRequest("cancel-tcpip-forward", writer =>
            {
                writer.String(rule.BindHost);
                writer.UInt32((uint)rule.BoundPort);
            });
            _log?.Invoke($"远端转发已撤销 {rule.BindHost}:{rule.BoundPort}");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"撤销远端转发失败 {rule.BindHost}:{rule.BoundPort}:{ex.Message}");
        }
    }

    /// <summary>服务端发起的 forwarded-tcpip:先连本地目标,连通了才确认通道,连不上就回 OPEN_FAILURE。</summary>
    private void OnForwardedTcpipOpen(SshReader reader, uint remoteId, uint remoteWindow, uint remoteMaxPacket)
    {
        var connectedHost = reader.Text();
        var connectedPort = (int)reader.UInt32();
        var originHost = reader.Text();
        var originPort = (int)reader.UInt32();

        RemoteForwardRule? rule;
        lock (_rulesLock)
        {
            rule = _remoteRules.FirstOrDefault(r => r.BoundPort == connectedPort);
        }

        if (rule is null)
        {
            _log?.Invoke($"收到未登记的 forwarded-tcpip 通道 {connectedHost}:{connectedPort},回绝");
            RejectOpen(remoteId, 1, "没有匹配的远端转发规则");
            return;
        }

        // 拨号可能耗时(超时/不可达),不能占住读线程 —— 否则整条 SSH 连接的数据都停住。
        var thread = new Thread(() => ConnectBackAndStart(rule, remoteId, remoteWindow, remoteMaxPacket, originHost, originPort))
        {
            IsBackground = true,
            Name = "ssh-rforward-conn",
        };
        thread.Start();
    }

    private void ConnectBackAndStart(RemoteForwardRule rule, uint remoteId, uint remoteWindow, uint remoteMaxPacket,
        string originHost, int originPort)
    {
        var socket = new TcpClient { NoDelay = true };
        try
        {
            var connect = socket.ConnectAsync(rule.TargetHost, rule.TargetPort);
            if (!connect.Wait(TimeSpan.FromSeconds(10)))
                throw new SshException($"回连 {rule.TargetHost}:{rule.TargetPort} 超时");

            var channelId = NextChannelId();
            var channel = new ForwardChannel
            {
                LocalId = channelId,
                RemoteId = remoteId,
                RemoteWindow = remoteWindow,
                RemoteMaxPacket = remoteMaxPacket is > 0 and <= 1024 * 1024 ? remoteMaxPacket : 32768,
                Socket = socket,
                Stream = socket.GetStream(),
            };

            // 先登记再确认:确认之后服务端可能立刻发数据,读线程必须能按通道号找到它。
            lock (_channelsLock)
                _channels[channelId] = channel;

            _transport.WriteMessage(new SshWriter()
                .Byte(91)
                .UInt32(remoteId)
                .UInt32(channelId)
                .UInt32(LocalWindowSize)
                .UInt32(LocalMaxPacket)
                .ToArray());

            _log?.Invoke($"远端转发通道已建立 {originHost}:{originPort} → 本地 {rule.TargetHost}:{rule.TargetPort}");
            StartPumps(channel);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"远端转发回连失败({rule.TargetHost}:{rule.TargetPort}):{ex.Message}");
            try { socket.Dispose(); } catch { /* 已经在拆了 */ }
            RejectOpen(remoteId, 2, ex.Message);
        }
    }

    private void RejectOpen(uint remoteId, uint reason, string description)
    {
        try
        {
            _transport.WriteMessage(new SshWriter()
                .Byte(92)
                .UInt32(remoteId)
                .UInt32(reason)
                .String(description)
                .String("")
                .ToArray());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 连接在拆,不必再回
        }
    }

    // ---- 全局请求 ----

    private byte[] SendGlobalRequest(string name, Action<SshWriter> body)
    {
        lock (_globalGate)
        {
            if (_closed)
                throw new SshException("连接已关闭");

            var reply = new GlobalReply();
            _globalReply = reply;
            try
            {
                var writer = new SshWriter().Byte(80).String(name).Bool(true);
                body(writer);
                _transport.WriteMessage(writer.ToArray());

                if (!reply.Wait(TimeSpan.FromSeconds(20)))
                    throw new SshException($"等待全局请求 {name} 的应答超时");

                if (!reply.Success)
                    throw new SshException($"服务端拒绝了全局请求 {name}");

                return reply.Payload;
            }
            finally
            {
                _globalReply = null;
            }
        }
    }

    // ---- 通道收发 ----

    private void StartPumps(ForwardChannel channel)
    {
        new Thread(() => PumpSocketToRemote(channel)) { IsBackground = true, Name = "ssh-fwd-up" }.Start();
        new Thread(() => PumpRemoteToSocket(channel)) { IsBackground = true, Name = "ssh-fwd-down" }.Start();
    }

    /// <summary>本地 → 远端:按对端窗口切块,窗口不够就等 WINDOW_ADJUST(和终端发送同一套流控)。</summary>
    private void PumpSocketToRemote(ForwardChannel channel)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            while (!channel.Closed && !_closed)
            {
                var read = channel.Stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    SendChannelEof(channel);
                    return;
                }

                var offset = 0;
                while (offset < read && !channel.Closed)
                {
                    var want = Math.Min(read - offset, (int)Math.Min(channel.RemoteMaxPacket, 32 * 1024));
                    var budget = ReserveRemoteWindow(channel, want);
                    if (budget <= 0)
                        return;

                    var chunk = new byte[budget];
                    Buffer.BlockCopy(buffer, offset, chunk, 0, budget);
                    _transport.WriteMessage(new SshWriter().Byte(94).UInt32(channel.RemoteId).String(chunk).ToArray());
                    offset += budget;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or SshException)
        {
            if (!channel.Closed)
                _log?.Invoke($"转发通道上行结束:{ex.Message}");
        }
        finally
        {
            SendChannelEof(channel);
        }
    }

    /// <summary>远端 → 本地:拷进本地 socket,写成功后按批量补窗口(窗口只在本端真正消化后才归还)。</summary>
    private void PumpRemoteToSocket(ForwardChannel channel)
    {
        var batch = 0;
        try
        {
            while (true)
            {
                byte[] data;
                lock (channel.QueueLock)
                {
                    while (channel.Pending.Count == 0 && !channel.Closed)
                        Monitor.Wait(channel.QueueLock, 250);
                    if (channel.Pending.Count == 0)
                        return;
                    data = channel.Pending.Dequeue();
                }

                channel.Stream.Write(data, 0, data.Length);
                channel.Stream.Flush();

                batch += data.Length;
                if (batch >= AdjustBatch || channel.Pending.Count == 0)
                {
                    SendWindowAdjust(channel, batch);
                    batch = 0;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            if (!channel.Closed)
                _log?.Invoke($"转发通道下行结束:{ex.Message}");
            CloseChannel(channel, sendEof: true);
        }
        finally
        {
            if (batch > 0)
                SendWindowAdjust(channel, batch);
        }
    }

    private int ReserveRemoteWindow(ForwardChannel channel, int want)
    {
        lock (channel.WindowLock)
        {
            while (!channel.Closed && channel.RemoteWindow <= 0)
                Monitor.Wait(channel.WindowLock, 250);

            if (channel.Closed || channel.RemoteWindow <= 0)
                return 0;

            var budget = (int)Math.Min(want, channel.RemoteWindow);
            channel.RemoteWindow -= budget;
            return budget;
        }
    }

    private void SendWindowAdjust(ForwardChannel channel, int bytes)
    {
        if (bytes <= 0 || channel.Closed)
            return;

        try
        {
            lock (channel.WindowLock)
                channel.LocalWindowLeft += (uint)bytes;
            _transport.WriteMessage(new SshWriter().Byte(93).UInt32(channel.RemoteId).UInt32((uint)bytes).ToArray());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SshException)
        {
            // 通道在拆,不用补
        }
    }

    /// <summary>本地这一侧读完(半关闭):只发 EOF,让远端还能把剩下的数据送回来。</summary>
    private void SendChannelEof(ForwardChannel channel)
    {
        lock (channel.StateLock)
        {
            if (channel.EofSent || channel.Closed)
                return;
            channel.EofSent = true;
        }

        TryWrite(new SshWriter().Byte(96).UInt32(channel.RemoteId).ToArray());

        // 两个方向都 EOF 了就没有要继续传的数据,直接收尾(等对端 CLOSE 只会拖着 socket)。
        lock (channel.StateLock)
        {
            if (channel.EofReceived && !channel.CloseSent)
                CloseLocked(channel, sendEof: false);
        }
    }

    private void CloseChannel(ForwardChannel channel, bool sendEof)
    {
        lock (channel.StateLock)
            CloseLocked(channel, sendEof);
    }

    private void CloseLocked(ForwardChannel channel, bool sendEof)
    {
        if (channel.CloseSent)
            return;
        channel.CloseSent = true;
        channel.Closed = true;

        lock (channel.WindowLock)
            Monitor.PulseAll(channel.WindowLock);
        lock (channel.QueueLock)
            Monitor.PulseAll(channel.QueueLock);

        if (sendEof && !channel.EofSent)
            TryWrite(new SshWriter().Byte(96).UInt32(channel.RemoteId).ToArray());
        TryWrite(new SshWriter().Byte(97).UInt32(channel.RemoteId).ToArray());

        try { channel.Stream.Dispose(); } catch { /* 已经在拆了 */ }
        try { channel.Socket.Dispose(); } catch { /* 已经在拆了 */ }

        lock (_channelsLock)
            _channels.Remove(channel.LocalId);
    }

    private void TryWrite(byte[] payload)
    {
        try
        {
            _transport.WriteMessage(payload);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SshException)
        {
            // 连接已经在拆,写不出去不算错
        }
    }

    private uint NextChannelId()
    {
        lock (_idLock)
            return _nextChannelId++;
    }

    // ---- 读循环 ----

    private void ReadLoop()
    {
        try
        {
            while (!_closed)
            {
                var message = _transport.ReadMessage();
                if (message.Length == 0)
                    continue;

                switch (message[0])
                {
                    case 80: // GLOBAL_REQUEST
                        OnGlobalRequest(message);
                        break;
                    case 81: // REQUEST_SUCCESS
                        _globalReply?.Complete(true, message.Skip(1).ToArray());
                        break;
                    case 82: // REQUEST_FAILURE
                        _globalReply?.Complete(false, Array.Empty<byte>());
                        break;
                    case 90: // CHANNEL_OPEN(服务端发起)
                        OnChannelOpen(message);
                        break;
                    case 91: // CHANNEL_OPEN_CONFIRMATION
                        OnOpenConfirmed(message);
                        break;
                    case 92: // CHANNEL_OPEN_FAILURE
                        OnOpenFailed(message);
                        break;
                    case 93: // WINDOW_ADJUST
                        OnWindowAdjust(message);
                        break;
                    case 94: // CHANNEL_DATA
                        OnChannelData(message);
                        break;
                    case 95: // CHANNEL_EXTENDED_DATA:TCP 转发通道不会有,丢掉
                        break;
                    case 96: // CHANNEL_EOF
                        OnChannelEof(message);
                        break;
                    case 97: // CHANNEL_CLOSE
                        OnChannelClose(message);
                        break;
                    case 98: // CHANNEL_REQUEST:转发通道不认这类请求
                        OnChannelRequest(message);
                        break;
                    case 99: // CHANNEL_SUCCESS
                    case 100: // CHANNEL_FAILURE
                        break;
                    default:
                        break;
                }
            }
        }
        catch (SshKexIntegrityException ex)
        {
            // 运行期服务端发起重协商时握手被改写。这里刻意不自动重连:重连会换掉整条传输层,
            // 已建立的转发通道和窗口状态全部作废,用户看到的是"转发时好时坏"。宁可断开并说清楚。
            if (!_closed)
                _log?.Invoke(
                    "[kex] 重协商时握手被链路改写,转发连接已断开(不做自动重连,以免通道状态错乱)。" +
                    $"请检查本机代理/直连规则后重新连接。{ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or SshException or ObjectDisposedException or SocketException
                                       or InvalidDataException)
        {
            if (!_closed)
                _log?.Invoke($"转发连接读循环结束:{ex.Message}");
        }
        finally
        {
            _closed = true;
            CloseEverything();
        }
    }

    private void OnGlobalRequest(byte[] message)
    {
        var reader = new SshReader(message, 1);
        var name = reader.Text();
        var wantReply = reader.Bool();

        if (!wantReply)
            return;

        // 服务端探活请求回成功,其余一律拒绝(我们不接受 x11/agent 转发)。
        if (string.Equals(name, "keepalive@openssh.com", StringComparison.Ordinal))
            TryWrite(new SshWriter().Byte(81).ToArray());
        else
            TryWrite(new SshWriter().Byte(82).ToArray());
    }

    private void OnChannelOpen(byte[] message)
    {
        var reader = new SshReader(message, 1);
        var type = reader.Text();
        var remoteId = reader.UInt32();
        var remoteWindow = reader.UInt32();
        var remoteMaxPacket = reader.UInt32();

        if (string.Equals(type, "forwarded-tcpip", StringComparison.Ordinal))
            OnForwardedTcpipOpen(reader, remoteId, remoteWindow, remoteMaxPacket);
        else
            RejectOpen(remoteId, 3, $"不支持服务端发起 {type} 通道");
    }

    private void OnOpenConfirmed(byte[] message)
    {
        var reader = new SshReader(message, 1);
        var channelId = reader.UInt32();
        var remoteId = reader.UInt32();
        var remoteWindow = reader.UInt32();
        var maxPacket = reader.UInt32();

        lock (_channelsLock)
        {
            if (_channels.TryGetValue(channelId, out var channel))
            {
                channel.RemoteId = remoteId;
                channel.RemoteWindow = remoteWindow;
                channel.RemoteMaxPacket = maxPacket is > 0 and <= 1024 * 1024 ? maxPacket : 32768;
            }
        }

        PendingOpen? pending;
        lock (_opensLock)
            _pendingOpens.TryGetValue(channelId, out pending);
        pending?.Complete(true, remoteId, remoteWindow, maxPacket, 0, "");
    }

    private void OnOpenFailed(byte[] message)
    {
        var reader = new SshReader(message, 1);
        var channelId = reader.UInt32();
        var reason = reader.UInt32();
        var description = reader.Text();

        PendingOpen? pending;
        lock (_opensLock)
            _pendingOpens.TryGetValue(channelId, out pending);
        pending?.Complete(false, 0, 0, 0, reason, description);
    }

    private void OnWindowAdjust(byte[] message)
    {
        var reader = new SshReader(message, 1);
        var channelId = reader.UInt32();
        var increment = reader.UInt32();

        if (!TryGetChannel(channelId, out var channel))
            return;

        lock (channel.WindowLock)
        {
            channel.RemoteWindow += increment;
            Monitor.PulseAll(channel.WindowLock);
        }
    }

    private void OnChannelData(byte[] message)
    {
        var reader = new SshReader(message, 1);
        var channelId = reader.UInt32();
        var data = reader.String();

        if (!TryGetChannel(channelId, out var channel))
            return;

        lock (channel.WindowLock)
            channel.LocalWindowLeft -= (uint)data.Length;

        lock (channel.QueueLock)
        {
            channel.Pending.Enqueue(data);
            Monitor.PulseAll(channel.QueueLock);
        }
    }

    private void OnChannelEof(byte[] message)
    {
        var reader = new SshReader(message, 1);
        var channelId = reader.UInt32();

        if (!TryGetChannel(channelId, out var channel))
            return;

        try { channel.Socket.Client.Shutdown(SocketShutdown.Send); } catch { /* 本地对端可能已经关了 */ }

        lock (channel.StateLock)
        {
            channel.EofReceived = true;
            if (channel.EofSent && !channel.CloseSent)
                CloseLocked(channel, sendEof: false);
        }
    }

    private void OnChannelClose(byte[] message)
    {
        var reader = new SshReader(message, 1);
        var channelId = reader.UInt32();

        if (TryGetChannel(channelId, out var channel))
            CloseChannel(channel, sendEof: false);
    }

    private void OnChannelRequest(byte[] message)
    {
        var reader = new SshReader(message, 1);
        var channelId = reader.UInt32();
        reader.Text();
        var wantReply = reader.Bool();

        if (wantReply && TryGetChannel(channelId, out var channel))
            TryWrite(new SshWriter().Byte(100).UInt32(channel.RemoteId).ToArray());
    }

    private bool TryGetChannel(uint channelId, out ForwardChannel channel)
    {
        lock (_channelsLock)
            return _channels.TryGetValue(channelId, out channel!);
    }

    private void CloseEverything()
    {
        // 先把等回应的线程放行 —— 连接断了就别让它们干等到超时。
        _globalReply?.Complete(false, Array.Empty<byte>());
        lock (_opensLock)
        {
            foreach (var pending in _pendingOpens.Values)
                pending.Complete(false, 0, 0, 0, 0, "连接已关闭");
        }

        lock (_rulesLock)
        {
            foreach (var forward in _localForwards)
                forward.Dispose();
            _localForwards.Clear();
            _remoteRules.Clear();
        }

        List<ForwardChannel> channels;
        lock (_channelsLock)
        {
            channels = _channels.Values.ToList();
            _channels.Clear();
        }

        foreach (var channel in channels)
            CloseChannel(channel, sendEof: false);
    }

    private static IPAddress ResolveBindAddress(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host == "*" || host == "0.0.0.0")
            return IPAddress.Any;
        if (host == "localhost" || host == "::1")
            return IPAddress.Loopback;
        return IPAddress.TryParse(host, out var address) ? address : IPAddress.Loopback;
    }

    public void Dispose()
    {
        if (_closed)
        {
            _transport.Dispose();
            return;
        }

        _closed = true;
        CloseEverything();
        _transport.Dispose();

        // 读线程会因流关闭抛异常退出,这里只等一小会儿,不阻塞调用方。
        _reader.Join(TimeSpan.FromSeconds(2));
    }

    // ---- 内部类型 ----

    private sealed class ForwardChannel
    {
        public uint LocalId;
        public uint RemoteId;
        public long RemoteWindow;
        public uint RemoteMaxPacket = 32768;
        public uint LocalWindowLeft = LocalWindowSize;

        public readonly object WindowLock = new();
        public readonly object QueueLock = new();
        public readonly object StateLock = new();
        public readonly Queue<byte[]> Pending = new();

        public TcpClient Socket = null!;
        public NetworkStream Stream = null!;

        public volatile bool Closed;
        public bool EofSent;
        public bool EofReceived;
        public bool CloseSent;
    }

    private sealed class PendingOpen
    {
        private readonly ManualResetEventSlim _done = new(false);

        public bool Ok { get; private set; }
        public uint RemoteId { get; private set; }
        public uint RemoteWindow { get; private set; }
        public uint RemoteMaxPacket { get; private set; }
        public uint Reason { get; private set; }
        public string Description { get; private set; } = "";

        public bool Wait(TimeSpan timeout) => _done.Wait(timeout);

        public void Complete(bool ok, uint remoteId, uint remoteWindow, uint remoteMaxPacket, uint reason, string description)
        {
            Ok = ok;
            RemoteId = remoteId;
            RemoteWindow = remoteWindow;
            RemoteMaxPacket = remoteMaxPacket;
            Reason = reason;
            Description = description;
            _done.Set();
        }
    }

    private sealed class GlobalReply
    {
        private readonly ManualResetEventSlim _done = new(false);

        public bool Success { get; private set; }
        public byte[] Payload { get; private set; } = Array.Empty<byte>();

        public bool Wait(TimeSpan timeout) => _done.Wait(timeout);

        public void Complete(bool success, byte[] payload)
        {
            Success = success;
            Payload = payload;
            _done.Set();
        }
    }

    internal sealed class RemoteForwardRule
    {
        public string BindHost = "";
        public int BoundPort;
        public string TargetHost = "";
        public int TargetPort;
    }

    /// <summary>-L 的句柄:Dispose 只停本地监听,已建立的通道各自跑完。</summary>
    public sealed class LocalForward : IDisposable
    {
        public string ListenHost { get; init; } = "";
        public int ListenPort { get; init; }
        public string TargetHost { get; init; } = "";
        public int TargetPort { get; init; }

        internal TcpListener Listener { get; init; } = null!;
        internal Thread? AcceptThread { get; set; }

        public void Dispose()
        {
            try { Listener.Stop(); } catch { /* 已经停了 */ }
        }
    }

    /// <summary>-R 的句柄:Dispose 会向服务端发 cancel-tcpip-forward。</summary>
    public sealed class RemoteForward : IDisposable
    {
        internal RemoteForwardRule Rule { get; init; } = null!;
        internal SshPortForwarder Owner { get; init; } = null!;

        public string ListenHost => Rule.BindHost;
        public int ListenPort => Rule.BoundPort;
        public string TargetHost => Rule.TargetHost;
        public int TargetPort => Rule.TargetPort;

        public void Dispose() => Owner.CancelRemoteForward(Rule);
    }
}
