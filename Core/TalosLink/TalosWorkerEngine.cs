using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;
using TalosDesk.Platform;

namespace TalosDesk.TalosLink;

/// <summary>
/// 桌面工作进程引擎：运行在交互会话内，直接持有捕获/编码/光标/输入资源。
/// 服务进程通过本机管道下发会话配置、权限、输入与 ACK；本引擎只回传编码结果与桌面状态，不接触网络与身份。
/// </summary>
internal sealed class TalosWorkerEngine
{
    private sealed record Captured(TalosCapture Native, long Timestamp);

    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    // 两个锁分离：_inputGate 保护输入闸门与注入/释放，_mediaGate 保护捕获与视频引用，避免 SendInput 阻塞 ACK 读取。
    private readonly object _inputGate = new();
    private readonly object _mediaGate = new();
    private readonly SemaphoreSlim _statusWrite = new(1, 1);
    private readonly TalosInputQueue _input = new();
    private ITalosDesktop? _desktop;
    private bool _desktopLoaded;
    private int _inputThreadStarted;
    private Thread? _inputThread;
    private ITalosDesktop? _attachedDesktop;
    private int _desktopEpoch = 1;
    private TalosMode _gateMode;
    private int _gateEpoch, _gateBlocked = 1;
    private bool _gateClipboard;
    private int _refresh = 1, _cursorRefresh = 1, _videoFallback, _pendingRecovery, _targetRate = 120;
    private string _activeMonitorId = "";
    private string? _lastRemoteClipboard;
    private CancellationTokenSource? _peerCts;
    private Task _peerTask = Task.CompletedTask;
    private TalosFrameWindow? _activeWindow;
    private TalosVideoSender? _activeVideo;
    private long _captured, _sent, _bytes, _replaced;
    private TalosDesktopStatus? _lastStatus;

    internal TalosWorkerEngine(Stream stream) => _stream = stream;

    public async Task<int> RunAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        var stopToken = linked.Token;
        try
        {
            var desktop = EnsureDesktop();
            TalosMonitor? monitor = null;
            try { monitor = desktop?.Monitors.FirstOrDefault(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or ObjectDisposedException) { }
            await SendAsync(TalosWorkerMessage.Hello, new TalosWorkerHello(TalosWorkerWire.Version, Process.GetCurrentProcess().SessionId,
                Environment.ProcessId, monitor?.Id ?? "", monitor?.Name ?? "", monitor?.Width ?? 0, monitor?.Height ?? 0).Pack(), stopToken).ConfigureAwait(false);
            EnsureInputThread();
            while (!stopToken.IsCancellationRequested)
            {
                var message = await TalosWorkerWire.ReadAsync(_stream, stopToken).ConfigureAwait(false);
                if (message is null) break;
                if (message.Value.Type == TalosWorkerMessage.Shutdown)
                {
                    if (message.Value.Payload.Length != 0) throw new InvalidDataException("工作进程关闭消息非法");
                    break;
                }
                await HandleAsync(message.Value.Type, message.Value.Payload, stopToken).ConfigureAwait(false);
            }
            return 0;
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested) { return 0; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or EndOfStreamException or InvalidDataException
            or InvalidOperationException or Win32Exception)
        {
            AppLog.Write($"TalosLink 工作进程消息循环结束：{ex.GetType().Name} {ex.Message}");
            return 1;
        }
        finally
        {
            _stop.Cancel();
            try { await StopPeerAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 工作进程会话收尾失败：{ex.GetType().Name} {ex.Message}"); }
            _input.Complete();
            lock (_inputGate)
            {
                _gateBlocked = 1;
                try { Volatile.Read(ref _desktop)?.ReleaseAll(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or ObjectDisposedException) { }
            }
            if (_inputThread is { IsAlive: true } thread) { try { thread.Join(1000); } catch (ThreadStateException) { } }
            ITalosDesktop? desktop;
            lock (_mediaGate) { desktop = _desktop; _desktop = null; _desktopLoaded = false; }
            try { desktop?.Dispose(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or ObjectDisposedException) { }
        }
    }

    private ITalosDesktop? EnsureDesktop()
    {
        lock (_mediaGate)
        {
            if (_desktopLoaded) return _desktop;
            try
            {
                _desktop = (PlatformServices.TalosDesktop ?? throw new InvalidOperationException("当前平台不支持桌面共享"))();
                _desktopLoaded = true;
                return _desktop;
            }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or Win32Exception
                or DllNotFoundException or EntryPointNotFoundException)
            {
                AppLog.Write($"TalosLink 工作进程创建桌面捕获失败：{ex.GetType().Name} {ex.Message}");
                return null;
            }
        }
    }

    private static (TalosDesktopState State, string Detail) ClassifyDesktop(ITalosDesktop desktop)
    {
        if (desktop is ITalosDesktopStatus status)
        {
            try
            {
                var state = status.ProbeState();
                if (state != TalosDesktopState.Ready) return (state, "");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { return (TalosDesktopState.CaptureFailed, ex.Message); }
        }
        try
        {
            if (desktop.Monitors.Count == 0) return (TalosDesktopState.NoMonitor, "");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return (TalosDesktopState.CaptureFailed, ex.Message); }
        return (TalosDesktopState.Ready, "");
    }

    private static TalosDesktopState ClassifyFailure(ITalosDesktop desktop, Exception ex)
    {
        if (desktop is ITalosDesktopStatus status)
        {
            try
            {
                var state = status.ProbeState();
                if (state != TalosDesktopState.Ready) return state;
            }
            catch (Exception probe) when (probe is not OutOfMemoryException) { }
        }
        else if (ex.Message.Contains("显示器", StringComparison.Ordinal))
            return TalosDesktopState.NoMonitor;
        if (ex.Message.Contains("锁屏", StringComparison.Ordinal) || ex.Message.Contains("安全桌面", StringComparison.Ordinal))
            return TalosDesktopState.SignInRequired;
        if (ex.Message.Contains("断开", StringComparison.Ordinal) || ex.Message.Contains("会话", StringComparison.Ordinal))
            return TalosDesktopState.SessionDisconnected;
        return TalosDesktopState.CaptureFailed;
    }

    private async Task HandleAsync(TalosWorkerMessage type, byte[] payload, CancellationToken token)
    {
        switch (type)
        {
            case TalosWorkerMessage.Configure:
                {
                    var cfg = TalosWorkerConfigure.Parse(payload);
                    await StopPeerAsync().ConfigureAwait(false);
                    await _statusWrite.WaitAsync(token).ConfigureAwait(false);
                    try { _lastStatus = null; }
                    finally { _statusWrite.Release(); }
                    lock (_inputGate)
                    {
                        _gateMode = cfg.Mode; _gateEpoch = cfg.PermissionEpoch;
                        _gateClipboard = cfg.Clipboard; _gateBlocked = 0;
                    }
                    var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    _peerCts = cts;
                    _peerTask = Task.Run(() => RunPeerAsync(cfg, cts.Token));
                    break;
                }
            case TalosWorkerMessage.StopPeer:
                if (payload.Length != 0) throw new InvalidDataException("工作进程停止会话消息非法");
                await StopPeerAsync().ConfigureAwait(false);
                break;
            case TalosWorkerMessage.Ack:
                await HandleAckAsync(payload, token).ConfigureAwait(false);
                break;
            case TalosWorkerMessage.Refresh:
                if (payload.Length != 0) throw new InvalidDataException("工作进程刷新消息非法");
                Interlocked.Exchange(ref _refresh, 1); Interlocked.Exchange(ref _cursorRefresh, 1);
                break;
            case TalosWorkerMessage.Resize:
                {
                    using var reader = TalosWire.Reader(payload);
                    var rw = reader.ReadInt32(); var rh = reader.ReadInt32();
                    TalosWire.End(reader);
                    var desktop = Volatile.Read(ref _desktop);
                    var activeMonitor = Volatile.Read(ref _activeMonitorId);
                    if (desktop is ITalosDisplayResize resizer
                        && TalosDisplayModePlanner.NormalizeTarget(rw, rh) is { } size
                        && resizer.TrySetDisplaySize(activeMonitor.Length != 0 ? activeMonitor : desktop.Monitors.FirstOrDefault()?.Id, size.Width, size.Height))
                    { Interlocked.Exchange(ref _refresh, 1); Interlocked.Exchange(ref _cursorRefresh, 1); }
                    break;
                }
            case TalosWorkerMessage.KeyFrameRequest:
                if (payload.Length != 0) throw new InvalidDataException("工作进程关键帧消息非法");
                Interlocked.Exchange(ref _refresh, 1);
                break;
            case TalosWorkerMessage.Permission:
                {
                    var permission = TalosWorkerPermission.Parse(payload);
                    lock (_inputGate)
                    {
                        _gateMode = permission.Mode; _gateEpoch = permission.Epoch;
                        _gateClipboard = permission.Clipboard; _gateBlocked = 0;
                        try { Volatile.Read(ref _desktop)?.ReleaseAll(); }
                        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or ObjectDisposedException) { }
                    }
                    break;
                }
            case TalosWorkerMessage.ReleaseAll:
                if (payload.Length != 0) throw new InvalidDataException("工作进程释放按键消息非法");
                lock (_inputGate)
                {
                    try { Volatile.Read(ref _desktop)?.ReleaseAll(); }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or ObjectDisposedException) { }
                }
                break;
            case TalosWorkerMessage.Input:
                ParseAndEnqueueInput(payload);
                break;
            default:
                throw new InvalidDataException("服务消息不允许");
        }
    }

    private async Task StopPeerAsync()
    {
        var cts = _peerCts;
        var task = _peerTask;
        _peerCts = null;
        _peerTask = Task.CompletedTask;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
                try { await task.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { AppLog.Write($"TalosLink 工作进程会话收尾失败：{ex.GetType().Name} {ex.Message}"); }
            }
            finally { cts.Dispose(); }
        }
        lock (_mediaGate) { _activeWindow = null; _activeVideo = null; }
        lock (_inputGate)
        {
            _gateBlocked = 1;
            try { Volatile.Read(ref _desktop)?.ReleaseAll(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or ObjectDisposedException) { }
        }
    }

    private async Task HandleAckAsync(byte[] payload, CancellationToken token)
    {
        var ack = TalosAck.Parse(payload);
        TalosFrameWindow? window;
        lock (_mediaGate) window = _activeWindow;
        if (window is null) return;
        bool released;
        try { released = window.Acknowledge(ack); }
        catch (Exception ex) when (ex is InvalidDataException or ObjectDisposedException) { return; }
        if (ack.Stage == 4) { Interlocked.Exchange(ref _videoFallback, 1); Interlocked.Exchange(ref _refresh, 1); }
        else if (ack.Stage == 5) Interlocked.Exchange(ref _refresh, 1);
        else if (ack.Stage == 1 && released)
            await ReportReadyAsync(ack.Generation, token).ConfigureAwait(false);
    }

    /// <summary>串行上报桌面状态并去重；发送失败不记录状态，等待下一次机会重发。</summary>
    private async Task ReportStatusAsync(TalosDesktopStatus status, CancellationToken token)
    {
        try { await _statusWrite.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            if (status == _lastStatus) return;
            if (await TrySendAsync(TalosWorkerMessage.DesktopState, status.Pack(), token).ConfigureAwait(false))
                _lastStatus = status;
        }
        finally { _statusWrite.Release(); }
    }

    /// <summary>客户端解码确认新世代关键帧后，把当前恢复/禁用状态提升为就绪。</summary>
    private async Task ReportReadyAsync(int generation, CancellationToken token)
    {
        try { await _statusWrite.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            if (_lastStatus is not { State: TalosDesktopState.Recovering } current || generation < current.Generation) return;
            var ready = new TalosDesktopStatus(TalosDesktopState.Ready, current.Epoch, generation, "");
            if (await TrySendAsync(TalosWorkerMessage.DesktopState, ready.Pack(), token).ConfigureAwait(false))
                _lastStatus = ready;
        }
        finally { _statusWrite.Release(); }
    }

    private async Task SendAsync(TalosWorkerMessage type, byte[] payload, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await _writeGate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try { await TalosWorkerWire.SendAsync(_stream, type, payload, timeout.Token).ConfigureAwait(false); }
        finally { _writeGate.Release(); }
    }

    /// <summary>
    /// 向服务进程发送一条消息。等待写锁超时只丢本条消息（大帧占用通道时由后续周期重发）；
    /// 真正写入失败或超时才终止工作进程，由服务侧重启恢复。
    /// </summary>
    private async Task<bool> TrySendAsync(TalosWorkerMessage type, byte[] payload, CancellationToken token)
    {
        if (token.IsCancellationRequested) return false;
        var acquired = false;
        try
        {
            var waitMs = type == TalosWorkerMessage.Frame ? 15000 : 1500;
            if (!await _writeGate.WaitAsync(waitMs, token).ConfigureAwait(false)) return false;
            acquired = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(type == TalosWorkerMessage.Frame ? 15000 : 2000));
            await TalosWorkerWire.SendAsync(_stream, type, payload, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or EndOfStreamException
            or InvalidDataException or Win32Exception)
        {
            if (!token.IsCancellationRequested) AppLog.Write($"TalosLink 工作进程发送 {type} 失败：{ex.GetType().Name} {ex.Message}");
            _stop.Cancel();
            return false;
        }
        finally { if (acquired) _writeGate.Release(); }
    }

    private async Task RunPeerAsync(TalosWorkerConfigure cfg, CancellationToken token)
    {
        ITalosDesktop desktop;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var candidate = EnsureDesktop();
            if (candidate is null)
            {
                await ReportStatusAsync(new TalosDesktopStatus(TalosDesktopState.NoMonitor, Volatile.Read(ref _desktopEpoch), 0, "没有可用的桌面捕获"), token).ConfigureAwait(false);
            }
            else
            {
                var (state, detail) = ClassifyDesktop(candidate);
                if (state == TalosDesktopState.Ready) { desktop = candidate; break; }
                await ReportStatusAsync(new TalosDesktopStatus(state, Volatile.Read(ref _desktopEpoch), 0, detail), token).ConfigureAwait(false);
            }
            await Task.Delay(1000, token).ConfigureAwait(false);
        }
        var maxRate = Math.Min(cfg.FramesPerSecond, TalosQualityLimits.For(cfg.Quality, cfg.Route).FramesPerSecond);
        if (maxRate < 1) maxRate = 1;
        var monitorId = cfg.MonitorId.Length != 0 ? cfg.MonitorId : desktop.Monitors.FirstOrDefault()?.Id ?? "";
        Volatile.Write(ref _activeMonitorId, monitorId);
        if (desktop is ITalosRefreshRate refreshSource)
        {
            // 仅按真实物理刷新率限速；RDP/无头虚拟适配器常虚报 1~32Hz，不能据此压制高刷采集。
            var refresh = refreshSource.RefreshRateFor(monitorId);
            if (refresh >= 59) maxRate = Math.Clamp(Math.Min(maxRate, refresh), 1, 240);
        }
        var rate = new TalosRateController(maxRate);
        Volatile.Write(ref _targetRate, rate.Rate);
        using var video = new TalosVideoSender(PlatformServices.TalosVideo, cfg.CanDecodeH264, rate.Rate, cfg.Quality, cfg.Route,
            Math.Max(1, cfg.MinGeneration));
        using var window = new TalosFrameWindow();
        lock (_mediaGate) { _activeWindow = window; _activeVideo = video; }
        Interlocked.Exchange(ref _refresh, 1); Interlocked.Exchange(ref _cursorRefresh, 1);
        Interlocked.Exchange(ref _videoFallback, 0); Interlocked.Exchange(ref _pendingRecovery, 0);
        Interlocked.Exchange(ref _captured, 0); Interlocked.Exchange(ref _sent, 0);
        Interlocked.Exchange(ref _bytes, 0); Interlocked.Exchange(ref _replaced, 0);
        await ReportStatusAsync(new TalosDesktopStatus(TalosDesktopState.Recovering, Volatile.Read(ref _desktopEpoch), video.Generation, ""), token).ConfigureAwait(false);
        using var peerCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var peerToken = peerCts.Token;
        var latest = Channel.CreateBounded<Captured>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest }, item =>
        { item.Native.Dispose(); Interlocked.Increment(ref _replaced); });
        var producer = Task.Run(async () =>
        {
            var pacer = new TalosPacer(Stopwatch.Frequency, Stopwatch.GetTimestamp(), rate.Rate);
            try
            {
                while (!peerToken.IsCancellationRequested)
                {
                    var started = Stopwatch.GetTimestamp();
                    // 即使静态桌面没有新帧，丢失最后一幅图或 ACK 后也必须主动补完整基线。
                    if (window.Expire(Environment.TickCount64)) Interlocked.Exchange(ref _refresh, 1);
                    TalosCapture? capturedNative = null;
                    for (var attempt = 0; ; attempt++)
                    {
                        try
                        {
                            var mon = desktop.RefreshMonitor(monitorId);
                            if (mon is null) throw new InvalidOperationException("显示器暂不可用");
                            monitorId = mon.Id;
                            Volatile.Write(ref _activeMonitorId, monitorId);
                            // 桌面无变化且无需关键帧时不重复搬运旧画面；有刷新/IDR 请求时必须抓完整画面。
                            var onlyNew = Volatile.Read(ref _refresh) == 0;
                            capturedNative = onlyNew ? desktop.CaptureIfUpdated(monitorId) : desktop.Capture(monitorId);
                            if (attempt > 0)
                            {
                                // 桌面恢复后立即补一帧全量/IDR 并重建视频世代，确保客户端从干净基线续画。
                                AppLog.Write($"TalosLink 工作进程桌面捕获已恢复（重试 {attempt} 次后）");
                                Interlocked.Exchange(ref _refresh, 1);
                                Interlocked.Exchange(ref _pendingRecovery, 1);
                            }
                            break;
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException && !peerToken.IsCancellationRequested)
                        {
                            // 锁屏/安全桌面/RDP 断开或桌面切换可能抛任意原生异常（含 WGC 的 SEHException/COMException）：必须退避重试并上报明确桌面状态。
                            if (attempt == 0 || (attempt + 1) % 60 == 0)
                                AppLog.Write($"TalosLink 工作进程桌面暂不可捕（锁屏或桌面切换），保持连接退避重试：{ex.Message}");
                            // 每次退避都重新探测（ReportStatusAsync 对相同状态去重）：锁屏、会话断开、tscon 后停在锁屏等状态迁移能及时上报。
                            var state = ClassifyFailure(desktop, ex);
                            await ReportStatusAsync(new TalosDesktopStatus(state, Volatile.Read(ref _desktopEpoch), 0, ex.Message), peerToken).ConfigureAwait(false);
                            await Task.Delay(Math.Min(1000, 100 + attempt * 50), peerToken).ConfigureAwait(false);
                        }
                    }
                    if (capturedNative is null)
                    {
                        pacer.SetRate(rate.Rate, Stopwatch.GetTimestamp());
                        await TalosPacer.Wait(pacer.Deadline, peerToken).ConfigureAwait(false);
                        pacer.Advance(Stopwatch.GetTimestamp());
                        continue;
                    }
                    var native = capturedNative;
                    Interlocked.Increment(ref _captured);
                    if (!latest.Writer.TryWrite(new Captured(native, started))) native.Dispose();
                    pacer.SetRate(rate.Rate, Stopwatch.GetTimestamp());
                    await TalosPacer.Wait(pacer.Deadline, peerToken).ConfigureAwait(false);
                    pacer.Advance(Stopwatch.GetTimestamp());
                }
            }
            catch (OperationCanceledException) when (peerToken.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!peerToken.IsCancellationRequested)
                {
                    // 捕获循环无法继续时工作进程整体退出（而不是留在无对端的僵尸态），由服务进程断开管道后自动重建。
                    AppLog.Write($"TalosLink 工作进程桌面捕获中断：{ex.GetType().Name} {ex.Message}");
                    peerCts.Cancel();
                    _stop.Cancel();
                }
            }
            finally { latest.Writer.TryComplete(); }
        });
        var cursorTask = Task.Run(() => CursorLoopAsync(desktop, peerToken));
        var clipboardTask = Task.Run(() => ClipboardLoopAsync(peerToken));
        var statsTask = Task.Run(async () =>
        {
            try
            {
                while (!peerToken.IsCancellationRequested)
                {
                    await Task.Delay(1000, peerToken).ConfigureAwait(false);
                    var performance = new TalosWorkerPerformance(Volatile.Read(ref _targetRate), video.Codec, video.EncoderBackend,
                        video.FallbackReason, video.TargetBitrate, window.Pending, Interlocked.Read(ref _captured),
                        Interlocked.Read(ref _sent), Interlocked.Read(ref _bytes), Interlocked.Read(ref _replaced));
                    if (!await TrySendAsync(TalosWorkerMessage.Performance, performance.Pack(), peerToken).ConfigureAwait(false)) return;
                }
            }
            catch (OperationCanceledException) when (peerToken.IsCancellationRequested) { }
        });
        var statisticsAt = Stopwatch.GetTimestamp();
        var congested = false;
        var processingCount = 0;
        double processingSum = 0;
        try
        {
            while (await latest.Reader.WaitToReadAsync(peerToken).ConfigureAwait(false))
            {
                var acquireStarted = Stopwatch.GetTimestamp();
                using var reservation = await window.AcquireResponsive(() => Interlocked.Exchange(ref _refresh, 1), peerToken).ConfigureAwait(false);
                // 信用等待反映对端消费速度；等待桌面产生新帧的时间不属于拥塞。
                if (Stopwatch.GetElapsedTime(acquireStarted).TotalMilliseconds > Math.Max(20d, 2000d / rate.Rate)) congested = true;
                if (!latest.Reader.TryRead(out var captured)) continue;
                using var native = captured.Native;
                var started = Stopwatch.GetTimestamp();
                // 原生分辨率零缩放零拷贝（仅奇数宽高裁剪末行/列）；仅超出对端声明的最大解码画幅时才等比缩小。
                var (targetW, targetH) = TalosServer.FitSize(native.Width, native.Height, cfg.Width, cfg.Height);
                using var frame = TalosFrames.Fit(native, targetW, targetH);
                var localProcessing = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (frame.Width > cfg.Width || frame.Height > cfg.Height) throw new InvalidDataException("对方不支持共享画幅");
                if (Interlocked.Exchange(ref _pendingRecovery, 0) != 0)
                {
                    // 捕获中断后恢复：旧桌面代次作废，阻止旧输入并释放已按下的键鼠，开启新视频世代等待客户端确认新关键帧。
                    int epoch;
                    lock (_inputGate)
                    {
                        _gateBlocked = 1;
                        try { desktop.ReleaseAll(); }
                        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or ObjectDisposedException) { }
                        epoch = ++_desktopEpoch;
                    }
                    video.RestartStream();
                    Interlocked.Exchange(ref _refresh, 1); Interlocked.Exchange(ref _cursorRefresh, 1);
                    await ReportStatusAsync(new TalosDesktopStatus(TalosDesktopState.Recovering, epoch, video.Generation, ""), peerToken).ConfigureAwait(false);
                }
                started = Stopwatch.GetTimestamp();
                var force = Interlocked.Exchange(ref _refresh, 0) != 0;
                // 采集端已用 CaptureIfUpdated 过滤无变化画面，编码前不再做全帧 Coverage 瓦片扫描。
                var encoded = video.Encode(frame, (long)(captured.Timestamp * (1000000d / Stopwatch.Frequency)), force,
                    Interlocked.Exchange(ref _videoFallback, 0) != 0, checkCoverage: false);
                localProcessing += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (encoded is not null)
                {
                    reservation.Commit(encoded.Generation, encoded.Sequence);
                    var payload = TalosWorkerFrame.Pack(encoded, native.Width, native.Height);
                    if (!await TrySendAsync(TalosWorkerMessage.Frame, payload, peerToken).ConfigureAwait(false)) return;
                    Interlocked.Increment(ref _sent);
                    Interlocked.Add(ref _bytes, payload.Length - TalosWorkerFrame.PrefixLength);
                }
                processingCount++; processingSum += localProcessing;
                if (Stopwatch.GetElapsedTime(statisticsAt).TotalSeconds >= 1)
                {
                    var processingAvg = processingCount > 0 ? processingSum / processingCount : 0;
                    // 工作进程未知网络细节：信用等待作为拥塞信号降帧率，本机编码耗时单独调节码率。
                    TalosServer.ObserveCaptureWindow(rate, video, processingAvg, congested, true, processingCount, false);
                    Volatile.Write(ref _targetRate, rate.Rate);
                    statisticsAt = Stopwatch.GetTimestamp(); processingSum = 0; processingCount = 0; congested = false;
                }
            }
        }
        catch (OperationCanceledException) when (peerToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!peerToken.IsCancellationRequested)
            {
                AppLog.Write($"TalosLink 工作进程画面发送中断：{ex.GetType().Name} {ex.Message}");
                _stop.Cancel(); // 致命发送/编码错误：工作进程退出，由服务进程自动重建
            }
            peerCts.Cancel();
        }
        finally
        {
            peerCts.Cancel();
            try { await producer.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 工作进程捕获收尾失败：{ex.GetType().Name} {ex.Message}"); }
            try { await Task.WhenAll(cursorTask, clipboardTask, statsTask).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 工作进程会话收尾失败：{ex.GetType().Name} {ex.Message}"); }
            while (latest.Reader.TryRead(out var leftover)) leftover.Native.Dispose();
            lock (_mediaGate) { _activeWindow = null; _activeVideo = null; }
        }
    }

    private async Task CursorLoopAsync(ITalosDesktop desktop, CancellationToken token)
    {
        var source = desktop as ITalosCursorSource;
        TalosCursorSnapshot? last = null;
        long sequence = 0, shapeId = 0, lastSent = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                TalosCursorSnapshot? current;
                var id = Volatile.Read(ref _activeMonitorId);
                try { current = source?.CaptureCursor(id); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { current = null; } // 安全桌面/会话切换时只隐藏光标，不读取另一桌面。
                var monitors = desktop.Monitors;
                var monitor = monitors.FirstOrDefault(m => m.Id == id) ?? monitors.FirstOrDefault();
                current ??= last is null ? new(0, 0, monitor?.Width ?? 2, monitor?.Height ?? 2, true, null, Available: false)
                    : last with { Available = false };
                var force = Interlocked.Exchange(ref _cursorRefresh, 0) != 0;
                var now = Environment.TickCount64;
                if (force || current != last || now - lastSent >= 1000)
                {
                    var changed = last is null || !ReferenceEquals(current.Shape, last.Shape);
                    if (changed) shapeId++;
                    var packet = new TalosCursorPacket(++sequence, current, force || changed, shapeId).Pack();
                    if (!await TrySendAsync(TalosWorkerMessage.Cursor, packet, token).ConfigureAwait(false)) return;
                    last = current; lastSent = now;
                }
                await Task.Delay(8, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            AppLog.Write($"TalosLink 工作进程光标通道中断：{ex.GetType().Name}");
            _stop.Cancel();
        }
    }

    private async Task ClipboardLoopAsync(CancellationToken token)
    {
        string? previous = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(400, token).ConfigureAwait(false);
                var clipboard = PlatformServices.TalosClipboard;
                if (clipboard is null) continue;
                TalosMode mode; int epoch; bool clipboardAllowed; int blocked;
                lock (_inputGate)
                {
                    mode = _gateMode; epoch = _gateEpoch; clipboardAllowed = _gateClipboard; blocked = _gateBlocked;
                }
                if (blocked != 0 || mode != TalosMode.Control || !clipboardAllowed)
                {
                    previous = null;
                    continue;
                }
                string? text;
                try { text = clipboard.GetText(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or ObjectDisposedException) { continue; }
                if (text is null) continue;
                if (System.Text.Encoding.UTF8.GetByteCount(text) > 32768) continue;
                if (previous is null)
                {
                    // 首次进入授权只建基线,不用被控端残留旧剪贴板覆盖主控。
                    previous = text;
                    continue;
                }
                if (string.Equals(TalosServer.NormalizeClipboard(text), TalosServer.NormalizeClipboard(previous), StringComparison.Ordinal))
                    continue;
                var remote = Volatile.Read(ref _lastRemoteClipboard);
                if (remote is not null && string.Equals(TalosServer.NormalizeClipboard(text), TalosServer.NormalizeClipboard(remote), StringComparison.Ordinal))
                {
                    previous = text;
                    continue;
                }
                previous = text;
                var payload = TalosWire.Pack(w => { w.Write(epoch); TalosWire.Text(w, text); });
                if (!await TrySendAsync(TalosWorkerMessage.ClipboardChanged, payload, token).ConfigureAwait(false)) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            AppLog.Write($"TalosLink 工作进程剪贴板发送中断：{ex.GetType().Name} {ex.Message}");
            _stop.Cancel();
        }
    }

    /// <summary>读循环只做报文解析、范围校验与入队；坐标已由服务进程换算到原生像素。</summary>
    private void ParseAndEnqueueInput(byte[] payload)
    {
        var enqueuedAt = Stopwatch.GetTimestamp();
        using var reader = TalosWire.Reader(payload);
        var type = (TalosPacket)reader.ReadByte();
        var epoch = reader.ReadInt32();
        switch (type)
        {
            case TalosPacket.Key:
                var down = reader.ReadBoolean(); var keysym = reader.ReadInt32();
                TalosWire.End(reader);
                RequireInput(_input.TryKey(epoch, down, keysym, enqueuedAt)); break;
            case TalosPacket.Text:
                var text = TalosWire.ReadText(reader, 8192); TalosWire.End(reader);
                RequireInput(_input.TryText(epoch, text, enqueuedAt)); break;
            case TalosPacket.Pointer:
                var x = reader.ReadInt32(); var y = reader.ReadInt32(); var buttons = reader.ReadInt32(); TalosWire.End(reader);
                if (buttons is < 0 or > 7) throw new InvalidDataException("鼠标按键数据非法");
                if (x < 0 || y < 0 || x > 16384 || y > 16384) throw new InvalidDataException("鼠标坐标数据非法");
                RequireInput(_input.TryPointer(epoch, x, y, buttons, enqueuedAt)); break;
            case TalosPacket.Wheel:
                var delta = reader.ReadInt32(); var horizontal = reader.ReadBoolean(); TalosWire.End(reader);
                if (delta is < -1200 or > 1200) throw new InvalidDataException("滚轮数据非法");
                RequireInput(_input.TryWheel(epoch, delta, horizontal, enqueuedAt)); break;
            case TalosPacket.Clipboard:
                var clip = TalosWire.ReadText(reader, 32768); TalosWire.End(reader);
                RequireInput(_input.TryClipboard(epoch, clip, enqueuedAt)); break;
            default: throw new InvalidDataException("工作进程输入消息非法");
        }
    }

    private static void RequireInput(bool accepted)
    {
        // 输入队列溢出不能静默丢弃抬键：按异常终止工作进程，由服务侧重启并释放全部按键。
        if (!accepted) throw new InvalidOperationException("输入队列已满");
    }

    private void EnsureInputThread()
    {
        if (Interlocked.Exchange(ref _inputThreadStarted, 1) != 0) return;
        var thread = new Thread(InputThreadBody) { IsBackground = true, Name = "TalosLink 工作进程输入注入" };
        try { thread.Priority = ThreadPriority.AboveNormal; }
        catch (Exception ex) when (ex is PlatformNotSupportedException or ThreadStateException or System.Security.SecurityException) { }
        _inputThread = thread;
        thread.Start();
    }

    private void InputThreadBody()
    {
        try
        {
            while (_input.TryRead(_stop.Token, out var item) && item is not null)
                ApplyInput(item);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write($"TalosLink 工作进程输入注入线程异常：{ex.GetType().Name} {ex.Message}");
            _stop.Cancel();
        }
    }

    private void ApplyInput(TalosInputQueue.Item item)
    {
        var desktop = Volatile.Read(ref _desktop);
        if (desktop is null) return;
        try
        {
            if (item.Type == TalosPacket.Text)
            {
                foreach (var rune in item.Text!.EnumerateRunes())
                {
                    lock (_inputGate)
                    {
                        if (!AllowedLocked(item.Epoch, clipboard: false)) return;
                        EnsureAttachedLocked(desktop);
                        desktop.Text(rune.ToString());
                    }
                }
                return;
            }
            lock (_inputGate)
            {
                if (!AllowedLocked(item.Epoch, item.Type == TalosPacket.Clipboard)) return;
                EnsureAttachedLocked(desktop);
                switch (item.Type)
                {
                    case TalosPacket.Key: desktop.Key(item.Down, item.KeySym); break;
                    case TalosPacket.Pointer: desktop.Pointer(item.X, item.Y, item.Buttons); break;
                    case TalosPacket.Wheel: desktop.Wheel(item.Delta, item.Horizontal); break;
                    case TalosPacket.Clipboard:
                        Volatile.Write(ref _lastRemoteClipboard, item.Text!);
                        PlatformServices.TalosClipboard?.SetText(item.Text!);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or ObjectDisposedException) { }
    }

    private bool AllowedLocked(int epoch, bool clipboard) =>
        _gateBlocked == 0 && _gateMode == TalosMode.Control && epoch == _gateEpoch && (!clipboard || _gateClipboard);

    private void EnsureAttachedLocked(ITalosDesktop desktop)
    {
        if (desktop is ITalosInputThread thread && !ReferenceEquals(_attachedDesktop, desktop))
        {
            thread.AttachInputThread();
            _attachedDesktop = desktop;
        }
    }
}
