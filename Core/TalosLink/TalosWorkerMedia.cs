using System.ComponentModel;
using System.Net.Sockets;

namespace TalosDesk.TalosLink;

/// <summary>服务进程访问桌面工作进程的连接工厂：定位交互会话内的工作进程并建立本机管道。</summary>
internal interface ITalosWorkerConnection
{
    /// <summary>期望共享的显示器 Id；空串由工作进程选择首个显示器。</summary>
    string MonitorId { get; }

    /// <summary>连接（必要时拉起）工作进程并返回已连通的管道流。</summary>
    Task<Stream> OpenAsync(CancellationToken token);
}

/// <summary>工作进程事件在服务侧的接收端，由 TalosServer 实现并转成客户端报文与界面状态。</summary>
internal interface ITalosWorkerSink
{
    Task OnWorkerDesktopStatusAsync(TalosDesktopStatus status, CancellationToken token);
    void OnWorkerMonitor(string monitorId, string name, int width, int height);
    void OnWorkerFrameSize(int width, int height, int nativeWidth, int nativeHeight);
    void OnWorkerFrameSent(int payloadBytes, bool udp);
    void OnWorkerPerformance(TalosWorkerPerformance performance);
    void OnWorkerDisconnected();
}

/// <summary>单条客户端会话交给工作进程的编码参数与发送出口。</summary>
internal sealed record TalosPeerSpec(TalosWire Wire, TalosUdpServerChannel? Udp, int Width, int Height, int FramesPerSecond,
    bool CanDecodeH264, TalosQuality Quality, TalosRoute Route, CancellationTokenSource SessionStop);

/// <summary>
/// 服务进程侧的工作进程代理：维护本机管道并在断流后自动重连；把会话配置/权限/输入/ACK 下发给工作进程，
/// 把编码帧/光标/桌面状态/统计转发给当前客户端。关闭界面或客户端断开都不停止工作进程。
/// </summary>
internal sealed class TalosWorkerMedia : IAsyncDisposable
{
    private sealed class Peer
    {
        public required TalosPeerSpec Spec;
        public bool ConfiguredOnce;
        public int MaxGeneration;
    }

    private readonly ITalosWorkerConnection _connection;
    private readonly ITalosWorkerSink _sink;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _gate = new();
    private Task _loop = Task.CompletedTask;
    private Stream? _stream;
    private Peer? _peer;
    private Stream? _configuredStream;
    private (TalosMode Mode, int Epoch, bool Clipboard) _permission;
    private string _helloMonitorId = "", _helloName = "";
    private int _helloWidth, _helloHeight, _started;

    public TalosWorkerMedia(ITalosWorkerConnection connection, ITalosWorkerSink sink)
    {
        _connection = connection;
        _sink = sink;
    }

    public string MonitorId => Volatile.Read(ref _helloMonitorId);
    public string MonitorName => Volatile.Read(ref _helloName);
    public int MonitorWidth => Volatile.Read(ref _helloWidth);
    public int MonitorHeight => Volatile.Read(ref _helloHeight);

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _loop = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        var delay = 200;
        while (!token.IsCancellationRequested)
        {
            Stream? stream = null;
            try
            {
                stream = await _connection.OpenAsync(token).ConfigureAwait(false);
                Volatile.Write(ref _stream, stream);
                delay = 200;
                await EnsureConfiguredAsync(stream, token).ConfigureAwait(false);
                while (!token.IsCancellationRequested)
                {
                    var message = await TalosWorkerWire.ReadAsync(stream, token).ConfigureAwait(false);
                    if (message is null) { AppLog.Write("TalosLink 桌面工作进程已断开管道，准备重连"); break; }
                    await DispatchAsync(message.Value.Type, message.Value.Payload, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!token.IsCancellationRequested) AppLog.Write($"TalosLink 工作进程连接中断：{ex.GetType().Name} {ex.Message}");
            }
            finally
            {
                if (stream is not null)
                {
                    Interlocked.CompareExchange(ref _stream, null, stream);
                    lock (_gate) { if (ReferenceEquals(_configuredStream, stream)) _configuredStream = null; }
                    try { stream.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { }
                    _sink.OnWorkerDisconnected();
                }
            }
            if (token.IsCancellationRequested) break;
            try { await Task.Delay(delay, token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            delay = Math.Min(delay * 2, 2000);
        }
    }

    private async Task DispatchAsync(TalosWorkerMessage type, byte[] payload, CancellationToken token)
    {
        switch (type)
        {
            case TalosWorkerMessage.Hello:
                {
                    var hello = TalosWorkerHello.Parse(payload);
                    Volatile.Write(ref _helloMonitorId, hello.MonitorId);
                    Volatile.Write(ref _helloName, hello.Name);
                    Volatile.Write(ref _helloWidth, hello.Width);
                    Volatile.Write(ref _helloHeight, hello.Height);
                    _sink.OnWorkerMonitor(hello.MonitorId, hello.Name, hello.Width, hello.Height);
                    break;
                }
            case TalosWorkerMessage.Frame:
                {
                    var header = TalosWorkerFrame.ReadHeader(payload);
                    Peer? peer;
                    lock (_gate) peer = _peer;
                    if (peer is null) break;
                    var sentUdp = peer.Spec.Udp is { } udp
                        && udp.SendFrame(header.Sequence, payload.AsSpan(TalosWorkerFrame.PrefixLength), header.KeyFrame);
                    if (!sentUdp)
                    {
                        try
                        {
                            await TalosFrameChunks.Send(peer.Spec.Wire, payload, TalosWorkerFrame.PrefixLength,
                                payload.Length - TalosWorkerFrame.PrefixLength, peer.Spec.SessionStop.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (peer.Spec.SessionStop.IsCancellationRequested) { break; }
                        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
                        {
                            if (!peer.Spec.SessionStop.IsCancellationRequested)
                            {
                                AppLog.Write($"TalosLink 转发远端帧失败：{ex.GetType().Name} {ex.Message}");
                                peer.Spec.SessionStop.Cancel();
                            }
                            break;
                        }
                    }
                    lock (_gate) { if (ReferenceEquals(_peer, peer)) peer.MaxGeneration = Math.Max(peer.MaxGeneration, header.Generation); }
                    _sink.OnWorkerFrameSize(header.Width, header.Height, header.NativeWidth, header.NativeHeight);
                    _sink.OnWorkerFrameSent(payload.Length, sentUdp);
                    break;
                }
            case TalosWorkerMessage.Cursor:
                {
                    Peer? peer;
                    lock (_gate) peer = _peer;
                    if (peer is null) break;
                    try { await peer.Spec.Wire.Send(TalosPacket.Cursor, payload, peer.Spec.SessionStop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (peer.Spec.SessionStop.IsCancellationRequested) { }
                    catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
                    {
                        if (!peer.Spec.SessionStop.IsCancellationRequested)
                        {
                            AppLog.Write($"TalosLink 转发远端光标失败：{ex.GetType().Name} {ex.Message}");
                            peer.Spec.SessionStop.Cancel();
                        }
                    }
                    break;
                }
            case TalosWorkerMessage.DesktopState:
                {
                    var status = TalosDesktopStatus.Parse(payload);
                    await _sink.OnWorkerDesktopStatusAsync(status, token).ConfigureAwait(false);
                    break;
                }
            case TalosWorkerMessage.ClipboardChanged:
                {
                    using var reader = TalosWire.Reader(payload);
                    var epoch = reader.ReadInt32(); var text = TalosWire.ReadText(reader, 32768); TalosWire.End(reader);
                    Peer? peer; (TalosMode Mode, int Epoch, bool Clipboard) permission;
                    lock (_gate) { peer = _peer; permission = _permission; }
                    if (peer is null || permission.Mode != TalosMode.Control || !permission.Clipboard || epoch != permission.Epoch) break;
                    var data = TalosWire.Pack(w => { w.Write(permission.Epoch); TalosWire.Text(w, text); });
                    try { await peer.Spec.Wire.Send(TalosPacket.Clipboard, data, peer.Spec.SessionStop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (peer.Spec.SessionStop.IsCancellationRequested) { }
                    catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
                    {
                        if (!peer.Spec.SessionStop.IsCancellationRequested)
                        {
                            AppLog.Write($"TalosLink 转发远端剪贴板失败：{ex.GetType().Name} {ex.Message}");
                            peer.Spec.SessionStop.Cancel();
                        }
                    }
                    break;
                }
            case TalosWorkerMessage.Performance:
                _sink.OnWorkerPerformance(TalosWorkerPerformance.Parse(payload));
                break;
            case TalosWorkerMessage.Log:
                {
                    using var reader = TalosWire.Reader(payload);
                    var text = TalosWire.ReadText(reader, 2048); TalosWire.End(reader);
                    AppLog.Write("TalosLink 工作进程: " + text);
                    break;
                }
            default:
                throw new InvalidDataException("工作进程消息非法");
        }
    }

    /// <summary>新客户端会话开始：登记会话参数与权限快照；工作进程已连通时立即下发 Configure。</summary>
    public async Task StartPeerAsync(TalosPeerSpec spec, (TalosMode Mode, int Epoch, bool Clipboard) permission, CancellationToken token)
    {
        Stream? stream;
        lock (_gate)
        {
            _peer = new Peer { Spec = spec };
            _permission = permission;
            _configuredStream = null;
            stream = Volatile.Read(ref _stream);
        }
        if (stream is not null) await EnsureConfiguredAsync(stream, token).ConfigureAwait(false);
    }

    /// <summary>客户端会话结束：仅停止工作进程的当前对端，捕获/编码资源与工作进程保持存活。</summary>
    public void StopPeer()
    {
        Stream? stream;
        lock (_gate)
        {
            _peer = null;
            _configuredStream = null;
            stream = Volatile.Read(ref _stream);
        }
        if (stream is not null) _ = TryWriteAsync(stream, TalosWorkerMessage.StopPeer, [], _stop.Token);
    }

    /// <summary>更新工作进程输入闸门的权限世代并立即下发；所有下行写入串行保证顺序。</summary>
    public async Task SendPermissionAsync((TalosMode Mode, int Epoch, bool Clipboard) permission, CancellationToken token)
    {
        Stream? stream;
        lock (_gate)
        {
            _permission = permission;
            stream = Volatile.Read(ref _stream);
        }
        if (stream is null) return;
        var payload = new TalosWorkerPermission(permission.Mode, Math.Max(1, permission.Epoch), permission.Clipboard).Pack();
        await TryWriteAsync(stream, TalosWorkerMessage.Permission, payload, token).ConfigureAwait(false);
    }

    /// <summary>撤权/换码时立即让工作进程释放已按下的键鼠（其余校验按权限世代在 Permission 中完成）。</summary>
    public void ReleaseAll()
    {
        var stream = Volatile.Read(ref _stream);
        if (stream is not null) _ = TryWriteAsync(stream, TalosWorkerMessage.ReleaseAll, [], _stop.Token);
    }

    public Task SendRefreshAsync(CancellationToken token) => SendControlAsync(TalosWorkerMessage.Refresh, token);

    public Task SendResizeAsync(int width, int height, CancellationToken token)
    {
        var stream = Volatile.Read(ref _stream);
        return stream is null || token.IsCancellationRequested ? Task.CompletedTask
            : TryWriteAsync(stream, TalosWorkerMessage.Resize, TalosWire.Pack(w => { w.Write(width); w.Write(height); }), token);
    }

    public Task SendKeyFrameRequestAsync(CancellationToken token) => SendControlAsync(TalosWorkerMessage.KeyFrameRequest, token);

    private Task SendControlAsync(TalosWorkerMessage type, CancellationToken token)
    {
        var stream = Volatile.Read(ref _stream);
        return stream is null || token.IsCancellationRequested ? Task.CompletedTask : TryWriteAsync(stream, type, [], token);
    }

    public Task ForwardAckAsync(TalosAck ack, CancellationToken token)
    {
        var stream = Volatile.Read(ref _stream);
        return stream is null || token.IsCancellationRequested
            ? Task.CompletedTask : TryWriteAsync(stream, TalosWorkerMessage.Ack, ack.Pack(), token);
    }

    public Task SendInputAsync(TalosPacket type, int epoch, Action<BinaryWriter> fields, CancellationToken token)
    {
        var stream = Volatile.Read(ref _stream);
        if (stream is null || token.IsCancellationRequested) return Task.CompletedTask;
        var payload = TalosWorkerInput.Pack(type, epoch, fields);
        return TryWriteAsync(stream, TalosWorkerMessage.Input, payload, token);
    }

    private async Task EnsureConfiguredAsync(Stream stream, CancellationToken token)
    {
        byte[] payload;
        lock (_gate)
        {
            if (_peer is not { } peer || ReferenceEquals(_configuredStream, stream)) return;
            var minGeneration = peer.ConfiguredOnce ? Math.Max(1, peer.MaxGeneration + 1) : 0;
            peer.ConfiguredOnce = true;
            _configuredStream = stream;
            var permission = _permission;
            payload = new TalosWorkerConfigure(peer.Spec.Width, peer.Spec.Height, peer.Spec.FramesPerSecond,
                peer.Spec.CanDecodeH264, peer.Spec.Quality, peer.Spec.Route, minGeneration, _connection.MonitorId,
                permission.Mode, Math.Max(1, permission.Epoch), permission.Clipboard).Pack();
        }
        await TryWriteAsync(stream, TalosWorkerMessage.Configure, payload, token).ConfigureAwait(false);
    }

    /// <summary>把一条消息写入工作进程管道；写入串行、带超时。失败即丢弃该流迫使读循环重连，绝不抛出。</summary>
    private async Task TryWriteAsync(Stream stream, TalosWorkerMessage type, byte[] payload, CancellationToken token)
    {
        if (token.IsCancellationRequested || _stop.IsCancellationRequested) return;
        var acquired = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await _writeGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            acquired = true;
            if (!ReferenceEquals(Volatile.Read(ref _stream), stream)) return;
            await TalosWorkerWire.SendAsync(stream, type, payload, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException or InvalidDataException or Win32Exception)
        {
            DropStream(stream, $"{type} {ex.GetType().Name} {ex.Message}");
        }
        finally { if (acquired) _writeGate.Release(); }
    }

    private void DropStream(Stream stream, string reason)
    {
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _stream, null, stream), stream)) return;
        lock (_gate) { if (ReferenceEquals(_configuredStream, stream)) _configuredStream = null; }
        AppLog.Write($"TalosLink 工作进程写入失败：{reason}");
        try { stream.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        var stream = Interlocked.Exchange(ref _stream, null);
        lock (_gate) { _peer = null; _configuredStream = null; }
        if (stream is not null)
        {
            try
            {
                if (await _writeGate.WaitAsync(300).ConfigureAwait(false))
                {
                    try
                    {
                        await TalosWorkerWire.SendAsync(stream, TalosWorkerMessage.Shutdown, [], CancellationToken.None)
                            .WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { }
                    finally { _writeGate.Release(); }
                }
            }
            catch (ObjectDisposedException) { }
            try { stream.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { }
        }
        try { await _loop.ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 工作进程代理收尾失败：{ex.GetType().Name} {ex.Message}"); }
        _writeGate.Dispose();
        _stop.Dispose();
    }
}
