using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Net;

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

    /// <summary>默认探活间隔。超过三倍没收到任何消息就认定链路已死。</summary>
    public static readonly TimeSpan DefaultHeartbeat = TimeSpan.FromSeconds(30);

    private readonly SshTransport _transport;
    private readonly HostLink _link;
    private readonly Action<string>? _log;
    private readonly Thread _reader;
    private Thread? _heartbeat;

    /// <summary>最近一次从对端收到消息的时刻(Environment.TickCount64)。</summary>
    private long _lastReceivedTicks = Environment.TickCount64;

    /// <summary>已经发了一次探活还没回:这期间不重复发,免得请求在途越堆越多。</summary>
    private int _probePending;

    /// <summary>主动关(用户点停止、进程退出)。主动关不报断开,否则界面会白闪一次重连。</summary>
    private volatile bool _userClosing;

    /// <summary>外部判定的死因(心跳超时),优先于读循环抓到的异常显示。</summary>
    private volatile string? _deathReason;

    private volatile string? _lastError;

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

    /// <summary>
    /// 链路意外断开时触发,参数是可以直接展示给用户的原因。
    ///
    /// 主动 Dispose(用户点停止、退出程序)不触发:那是预期内的关闭,上层不该据此重连。
    /// 回调在后台线程发出。
    /// </summary>
    public event Action<string>? Disconnected;

    private SshPortForwarder(HostLink link, SshTransport transport, Action<string>? log)
    {
        _link = link;
        _transport = transport;
        _log = log;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "ssh-fwd-reader" };
    }

    /// <summary>建一条独立的已认证连接专门跑转发。调用方自己在后台线程跑(会阻塞到认证完成)。</summary>
    /// <param name="keepAlive">
    /// 探活间隔。不给就用默认 30 秒;传 <see cref="Timeout.InfiniteTimeSpan"/> 关掉探活(测试用)。
    /// </param>
    public static SshPortForwarder Open(SshConnectOptions options, Action<string>? log = null,
        TimeSpan? keepAlive = null, CancellationToken token = default)
    {
        var (link, transport) = SshConnection.ConnectAuthenticated(options, _ => { }, log, token);
        try
        {
            var forwarder = new SshPortForwarder(link, transport, log);

            var interval = keepAlive ?? DefaultHeartbeat;
            if (interval > TimeSpan.Zero)
            {
                forwarder._heartbeat = new Thread(() => forwarder.HeartbeatLoop(interval))
                {
                    IsBackground = true,
                    Name = "ssh-fwd-heartbeat",
                };
                forwarder._heartbeat.Start();
            }

            forwarder._reader.Start();
            return forwarder;
        }
        catch
        {
            transport.Dispose();
            link.Dispose();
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
                origin?.Address.ToString() ?? "127.0.0.1", origin?.Port ?? 0, client, client.GetStream());
            StartPumps(channel);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"本地转发连接失败({forward.TargetHost}:{forward.TargetPort}):{ex.Message}");
            try { client.Dispose(); } catch { /* 已经在拆了 */ }
        }
    }

    /// <summary>
    /// 开一条到 targetHost:targetPort 的 direct-tcpip 通道,把对端当成本地的一个普通 Stream 交给调用方。
    ///
    /// 跳板机用这个:上层 SSH 以为自己在对一条 TCP 连接说话,实际上每个字节都被塞进了另一条 SSH 的通道。
    /// origin 只进服务端日志,写 127.0.0.1:0 就够。
    /// </summary>
    public Stream OpenTunnel(string targetHost, int targetPort, CancellationToken token = default)
    {
        var tunnel = new TunnelStream(this);
        ForwardChannel channel = OpenDirectTcpip(targetHost, targetPort, "127.0.0.1", 0, null, tunnel, token);

        // 通道确认之后才能挂:确认前失败由 OpenDirectTcpip 自己清理。
        tunnel.Attach(channel);
        StartPumps(channel);
        _log?.Invoke($"跳板通道已打通 → {targetHost}:{targetPort}");
        return tunnel;
    }

    /// <summary>TunnelStream 被上层关掉时,把通道也收掉(RFC 4254 §5.3)。</summary>
    private void CloseTunnel(ForwardChannel channel) => CloseChannel(channel, sendEof: true);

    /// <summary>direct-tcpip:目标地址是"服务端视角"的地址,源地址只用于服务端日志。</summary>
    private ForwardChannel OpenDirectTcpip(string targetHost, int targetPort, string originHost, int originPort,
        TcpClient? socket, Stream stream, CancellationToken token = default)
    {
        var channelId = NextChannelId();
        var channel = new ForwardChannel
        {
            LocalId = channelId,
            Socket = socket,
            Stream = stream,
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
                .ToArray(), token);

            if (!pending.Wait(TimeSpan.FromSeconds(20), token))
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
            try { stream.Dispose(); } catch { /* 已经在拆了 */ }
            try { socket?.Dispose(); } catch { /* 已经在拆了 */ }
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

        // 服务端拒绝 tcpip-forward,几乎都是"这个地址端口绑不上":端口被占、低于 1024 没权限,
        // 或者 GatewayPorts=no 时不允许监听 0.0.0.0。把这条路说出来,别让用户只看到协议名。
        var where = listenPort == 0 ? $"{listenHost} 上的任意端口" : $"{listenHost}:{listenPort}";
        var payload = SendGlobalRequest("tcpip-forward", writer =>
        {
            writer.String(listenHost);
            writer.UInt32((uint)listenPort);
        }, $"服务端无法监听 {where}(端口已被占用、没有权限,或 GatewayPorts 不允许监听这个地址)");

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
            }, $"服务端没有 {rule.BindHost}:{rule.BoundPort} 这条转发规则(可能已经被回收)");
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

    /// <param name="failureHint">
    /// 服务端回 REQUEST_FAILURE 时用的说明。协议层只说"失败了",不说是为什么,
    /// 而调用方知道这条请求在图什么(监听某个端口 / 撤销某条规则),由它给出一句能直接照做的提示。
    /// </param>
    private byte[] SendGlobalRequest(string name, Action<SshWriter> body, string? failureHint = null)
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
                    throw new SshException(failureHint ?? $"服务端拒绝了全局请求 {name}");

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

    /// <summary>
    /// 通道两端可能是 socket,也可能是隧道(跳板机)。两者的「流」方向是反的:
    /// 对 socket 来说 Read 就是从本地对端收数据;对隧道来说,本地 SSH 写进来的字节才是要发往远端的。
    /// 所以泵里不直接调 Stream.Read/Write,而是走这两个入口,让方向语义留在隧道自己手里。
    /// </summary>
    private static int PumpRead(Stream stream, byte[] buffer) => stream is TunnelStream tunnel
        ? tunnel.ReadUp(buffer)
        : stream.Read(buffer, 0, buffer.Length);

    private static void PumpWrite(Stream stream, byte[] data)
    {
        if (stream is TunnelStream tunnel)
        {
            tunnel.WriteDown(data);
            return;
        }

        stream.Write(data, 0, data.Length);
        stream.Flush();
    }

    /// <summary>本地 → 远端:按对端窗口切块,窗口不够就等 WINDOW_ADJUST(和终端发送同一套流控)。</summary>
    private void PumpSocketToRemote(ForwardChannel channel)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            while (!channel.Closed && !_closed)
            {
                var read = PumpRead(channel.Stream, buffer);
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

                    // 这里以前是直接 return:250ms 没下行数据就把泵线程收了,
                    // 之后远端再来的数据只入队没人消化,窗口也不补 —— 长连接空闲一次就永久卡死。
                    if (channel.Pending.Count == 0)
                    {
                        if (channel.Closed)
                            return;
                        continue;
                    }

                    data = channel.Pending.Dequeue();
                }

                PumpWrite(channel.Stream, data);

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
        try { channel.Socket?.Dispose(); } catch { /* 已经在拆了 */ }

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

    // ---- 探活 ----

    /// <summary>
    /// 定期发一个 keepalive@openssh.com 全局请求,靠"服务端必须回一条"来证明链路还活着。
    ///
    /// 为什么非要有它:转发连接空闲时两个方向都没有数据,NAT / 防火墙 / 安全组的会话表
    /// 会把这条流悄悄清掉,而两端都不知道。没有主动发包的话,读循环会永远卡在 ReadMessage 上 ——
    /// 连异常都没有,界面就一直显示"运行中",直到用户发现连不通。
    /// </summary>
    private void HeartbeatLoop(TimeSpan interval)
    {
        var limit = HeartbeatWatch.Limit(interval);

        while (!_closed)
        {
            Thread.Sleep(interval);
            if (_closed)
                return;

            var idle = TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref _lastReceivedTicks));
            if (HeartbeatWatch.ShouldDrop(idle, limit))
            {
                _deathReason = $"心跳超时:{idle.TotalSeconds:F0} 秒没有收到任何数据";
                _log?.Invoke($"[hba] {_deathReason},断开连接");
                Abort();
                return;
            }

            if (HeartbeatWatch.ShouldProbe(idle, interval))
                SendKeepAlive();
        }
    }

    private void SendKeepAlive()
    {
        // 上一次探活还没有回音,就不再发:堆积在途请求对判定没有任何帮助。
        if (Interlocked.Exchange(ref _probePending, 1) == 1)
            return;

        // 全局请求必须串行。拿不到锁说明这一瞬间正好有人在发请求(那本身就是活着的证据),
        // 这一轮跳过,下一轮再说。
        if (!Monitor.TryEnter(_globalGate))
        {
            Volatile.Write(ref _probePending, 0);
            return;
        }

        try
        {
            // want_reply = true:要的就是那条 81/82 回包。这里不等回应 —— 回包到了由读循环
            // 更新"最后收到消息的时刻",探活和普通数据走同一条判定。
            TryWrite(new SshWriter().Byte(80).String("keepalive@openssh.com").Bool(true).ToArray());
        }
        finally
        {
            Monitor.Exit(_globalGate);
        }
    }

    /// <summary>
    /// 外部判定链路已死时收尾:把底层流关掉,让卡在 ReadMessage 的读循环抛出来。
    ///
    /// 只设标记不关流是不行的 —— 死连接上的 ReadMessage 永远不会自己返回,那才是原来的问题。
    /// </summary>
    private void Abort()
    {
        _closed = true;
        try
        {
            _transport.Dispose();
        }
        catch
        {
            // 已经在拆了
        }

        try
        {
            _link.Dispose();
        }
        catch
        {
            // 同上
        }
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

                // 任何一条消息都算"链路活着" —— 包括我们自己探活请求的回包,
                // 所以探活结果和普通数据走的是同一条判定,不用单独维护状态。
                Volatile.Write(ref _lastReceivedTicks, Environment.TickCount64);
                Volatile.Write(ref _probePending, 0);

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
            // 运行期服务端发起重协商时握手被改写(链路上有东西在动字节)。
            // 这里只负责如实报出去;要不要重连、重连几次由 ForwardRunner 决定 ——
            // 它建的是全新连接,不存在"通道状态错乱"的问题。
            _lastError = "重协商时握手被链路改写,请检查本机代理或中间设备";
            if (!_closed)
                _log?.Invoke($"[kex] 重协商时握手被链路改写:{ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or SshException or ObjectDisposedException or SocketException
                                       or InvalidDataException)
        {
            _lastError = ex.Message;
            // 心跳判定死亡时底层流是被我们自己关掉的,这条异常只是收尾的动静,不必再记一遍。
            if (!_closed)
                _log?.Invoke($"转发连接读循环结束:{ex.Message}");
        }
        finally
        {
            _closed = true;
            CloseEverything();

            // 主动关(用户点停止、退出程序)不报:上层拿这个信号去重连,预期内的关闭不该触发。
            if (!_userClosing)
                Disconnected?.Invoke(_deathReason ?? _lastError ?? "连接已断开");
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

        // 半关闭:告诉本端「上行不会再有数据」。socket 直接 shutdown,隧道就是让 Read 归零。
        try
        {
            if (channel.Socket is null)
                (channel.Stream as TunnelStream)?.SendEof();
            else
                channel.Socket.Client.Shutdown(SocketShutdown.Send);
        }
        catch (Exception)
        {
            // 本地对端可能已经关了
        }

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
        // 先立这个标记再关:读循环收尾时会看它决定要不要报"断开"。
        _userClosing = true;

        if (_closed)
        {
            _transport.Dispose();
            _link.Dispose();
            return;
        }

        _closed = true;
        CloseEverything();
        _transport.Dispose();
        _link.Dispose();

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

        public TcpClient? Socket;
        public Stream Stream = null!;

        public volatile bool Closed;
        public bool EofSent;
        public bool EofReceived;
        public bool CloseSent;
    }

    /// <summary>
    /// 一条 direct-tcpip 通道的「本端」,表现成一个普通的双向 Stream。
    ///
    /// 方向约定(和 socket 相反,所以泵里要分开调):
    ///   ReadUp  —— 上层写进来、要发往远端的数据(由 PumpSocketToRemote 取走)
    ///   WriteDown —— 远端送来、要交给上层读的数据(由 PumpRemoteToSocket 放入)
    /// Stream.Read/Write 只服务上层,内部就是这两条队列的搬运。
    /// </summary>
    private sealed class TunnelStream : Stream
    {
        private readonly SshPortForwarder _owner;
        private readonly object _lock = new();
        private readonly Queue<byte[]> _up = new();
        private readonly Queue<byte[]> _down = new();

        private byte[]? _current;
        private int _offset;
        private byte[]? _upRest;
        private int _upRestOffset;
        private int _readTimeout = Timeout.Infinite;
        private bool _closed;
        private bool _eof;
        private ForwardChannel? _channel;

        public TunnelStream(SshPortForwarder owner) => _owner = owner;

        public void Attach(ForwardChannel channel)
        {
            lock (_lock)
                _channel = channel;
        }

        /// <summary>上行:上层(本地 SSH)写进来的字节。</summary>
        public int ReadUp(byte[] buffer)
        {
            lock (_lock)
            {
                while (true)
                {
                    if (_upRest is not null)
                    {
                        var taken = Math.Min(buffer.Length, _upRest.Length - _upRestOffset);
                        Buffer.BlockCopy(_upRest, _upRestOffset, buffer, 0, taken);
                        _upRestOffset += taken;
                        if (_upRestOffset >= _upRest.Length)
                        {
                            _upRest = null;
                            _upRestOffset = 0;
                        }

                        return taken;
                    }

                    if (_up.Count > 0)
                    {
                        _upRest = _up.Dequeue();
                        _upRestOffset = 0;
                        continue;
                    }

                    if (_closed)
                        return 0;

                    Monitor.Wait(_lock);
                }
            }
        }

        /// <summary>下行:远端送来的字节,等上层读。</summary>
        public void WriteDown(byte[] data)
        {
            lock (_lock)
            {
                if (_closed)
                    return;
                _down.Enqueue(data);
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>对端发了 CHANNEL_EOF:读到这里就返回 0,写方向还活着。</summary>
        public void SendEof()
        {
            lock (_lock)
            {
                _eof = true;
                Monitor.PulseAll(_lock);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0)
                return 0;

            lock (_lock)
            {
                // 上层(一次性的 exec 通道)会设读超时,这里照着算,别让它无限等。
                var deadline = _readTimeout == Timeout.Infinite
                    ? 0
                    : Environment.TickCount64 + _readTimeout;

                while (true)
                {
                    if (_current is not null)
                    {
                        var available = Math.Min(count, _current.Length - _offset);
                        Buffer.BlockCopy(_current, _offset, buffer, offset, available);
                        _offset += available;
                        if (_offset >= _current.Length)
                        {
                            _current = null;
                            _offset = 0;
                        }

                        return available;
                    }

                    if (_down.Count > 0)
                    {
                        _current = _down.Dequeue();
                        _offset = 0;
                        continue;
                    }

                    // 关掉和 EOF 都让上层看到「读完了」:SSH 传输层据此结束握手读循环。
                    if (_closed || _eof)
                        return 0;

                    if (_readTimeout == Timeout.Infinite)
                    {
                        Monitor.Wait(_lock);
                        continue;
                    }

                    var left = deadline - Environment.TickCount64;
                    if (left <= 0)
                        throw new IOException("从跳板通道读取超时");
                    Monitor.Wait(_lock, (int)left);
                }
            }
        }

        /// <summary>读超时(毫秒)。Infinite 表示一直等。</summary>
        public override int ReadTimeout
        {
            get => _readTimeout;
            set => _readTimeout = value <= 0 ? Timeout.Infinite : value;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
                return;

            var copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);

            lock (_lock)
            {
                if (_closed)
                    throw new ObjectDisposedException(nameof(TunnelStream));
                _up.Enqueue(copy);
                Monitor.PulseAll(_lock);
            }
        }

        public override void Flush()
        {
            // 没有自己的缓冲要刷:数据入队后由泵线程立刻发走。
        }

        protected override void Dispose(bool disposing)
        {
            ForwardChannel? channel;
            bool first;
            lock (_lock)
            {
                first = !_closed;
                _closed = true;
                channel = _channel;
                _up.Clear();
                _down.Clear();
                _current = null;
                Monitor.PulseAll(_lock);
            }

            // CloseLocked 也会 Dispose 这条流,所以只允许第一个调用者去收通道,否则递归。
            if (disposing && first && channel is not null)
                _owner.CloseTunnel(channel);

            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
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

        public bool Wait(TimeSpan timeout) => Wait(timeout, CancellationToken.None);

        public bool Wait(TimeSpan timeout, CancellationToken token) => _done.Wait(timeout, token);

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
