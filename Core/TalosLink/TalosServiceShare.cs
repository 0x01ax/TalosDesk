using TalosDesk.Platform;

namespace TalosDesk.TalosLink;

/// <summary>
/// 界面侧的系统服务共享代理：服务（TalosDeskTalosLink）持有设备身份、监听与连接，
/// 界面经本机管道轮询快照并下发操作；关闭界面只解除代理，不停止服务端共享与连接。
/// </summary>
public sealed class TalosServiceShare : ITalosShareHost
{
    private static readonly IReadOnlyDictionary<string, TalosStageTiming> NoStages = new Dictionary<string, TalosStageTiming>();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _poll;
    private readonly object _gate = new();
    private TalosServiceStatus _status;
    private bool _disposed;

    public TalosServiceShare(TalosServiceStatus? initial = null, int pollMilliseconds = 400)
    {
        _status = initial ?? new TalosServiceStatus();
        _poll = Task.Run(() => PollAsync(Math.Max(100, pollMilliseconds)));
    }

    /// <summary>服务最新快照（只读引用，勿修改字段）。</summary>
    public TalosServiceStatus Current { get { lock (_gate) return _status; } }

    /// <summary>快照任意变化时触发，界面据此整体刷新共享区。</summary>
    public event Action? SnapshotChanged;
    public event Action<string>? Status;
    public event Action<TalosMode>? ModeChanged;
    public event Action<string>? VerifyCodeChanged;
    public event Action<bool>? RelayAvailabilityChanged;
    public event Action<TalosPerformance>? PerformanceUpdated;
    public event Action<TalosDesktopStatus>? DesktopStatusChanged;

    public TalosQuality Quality => TalosQuality.Auto;
    public string AssistCode => Current.AssistCode;
    public string VerifyCode => Current.VerifyCode;
    public bool RotateVerifyOnUse { get => Current.RotateVerifyOnUse; set { } }
    public int Port => Current.Port;
    public string Fingerprint => Current.Fingerprint;
    public bool Connected => Current.Connected;
    public bool HasPeer => Current.HasPeer;
    public bool AllowPublic { get => Current.AllowPublic; set => _ = SetAllowPublicAsync(value); }
    public TalosMode Mode => ToMode(Current.Mode);
    public bool IsClipboardEnabled => Current.ClipboardEnabled;
    public bool RelayReady => Current.RelayReady;
    public TalosDesktopStatus DesktopStatus => ToDesktopStatus(Current);
    public TalosPerformance Performance => ToPerformance(Current);
    public string CodecFallbackReason => Current.CodecFallbackReason;
    public TalosCodec ActiveCodec => (TalosCodec)Current.ActiveCodec;
    public string EncoderBackend => Current.EncoderBackend;
    public int TargetBitrate => Current.TargetBitrate;
    public Action<string, int>? SetClipboardText { get; set; }
    public Func<string?>? GetClipboardText { get; set; }

    /// <summary>服务端当前是否处于协助开启状态。</summary>
    public bool Sharing => Current.Sharing;
    /// <summary>验证码是否为长期模式（由服务端保存的配置决定）。</summary>
    public bool LongTermVerify => Current.LongTermVerify;
    /// <summary>服务端状态描述（协助已开启/已连接：远程操作等）。</summary>
    public string StatusText => Current.StatusText;

    public async Task<TalosServiceReply> StartAsync(string verifyCode, bool allowPublic, bool longTerm, TalosRelaySettings? relay, CancellationToken token = default) =>
        await SendCoreAsync(new TalosServiceRequest
        {
            Op = TalosServiceClient.Ops.Start,
            Value = verifyCode ?? "",
            Flag = allowPublic,
            Flag2 = longTerm ? "keep" : "rotate",
            Relay = relay,
        }, token).ConfigureAwait(false);

    public Task<TalosServiceReply> StopAsync(CancellationToken token = default) =>
        SendCoreAsync(new TalosServiceRequest { Op = TalosServiceClient.Ops.Stop }, token);

    public Task<TalosServiceReply> SetVerifyCodeAsync(string code, CancellationToken token = default) =>
        SendCoreAsync(new TalosServiceRequest { Op = TalosServiceClient.Ops.VerifyCode, Value = code }, token);

    public Task<TalosServiceReply> SetVerifyModeAsync(bool longTerm, string code, CancellationToken token = default) =>
        SendCoreAsync(new TalosServiceRequest { Op = TalosServiceClient.Ops.VerifyMode, Flag = longTerm, Value = code }, token);

    public Task<TalosServiceReply> SetAllowPublicAsync(bool allow, CancellationToken token = default) =>
        SendCoreAsync(new TalosServiceRequest { Op = TalosServiceClient.Ops.AllowPublic, Flag = allow }, token);

    public Task<TalosServiceReply> SetRelayAsync(TalosRelaySettings? relay, CancellationToken token = default) =>
        SendCoreAsync(new TalosServiceRequest { Op = TalosServiceClient.Ops.Relay, Relay = relay }, token);

    public Task<TalosServiceReply> SetClipboardAsync(bool enabled, CancellationToken token = default) =>
        SendCoreAsync(new TalosServiceRequest { Op = TalosServiceClient.Ops.Clipboard, Flag = enabled }, token);

    private async Task<TalosServiceReply> SendCoreAsync(TalosServiceRequest request, CancellationToken token)
    {
        var reply = await TalosServiceClient.SendAsync(request, 3000, token).ConfigureAwait(false);
        if (reply.Status is { } status) ApplyStatus(status);
        return reply;
    }

    public void SetVerifyCode(string code) => _ = SetVerifyCodeAsync(code);
    public void Downgrade() => _ = SendCoreAsync(new TalosServiceRequest { Op = TalosServiceClient.Ops.Downgrade }, CancellationToken.None);
    public void Disconnect() => _ = SendCoreAsync(new TalosServiceRequest { Op = TalosServiceClient.Ops.Disconnect }, CancellationToken.None);
    public void SetClipboardEnabled(bool enabled) => _ = SetClipboardAsync(enabled);
    /// <summary>剪贴板内容由工作进程在交互会话内原生读写，界面代理不做授权判断。</summary>
    public bool IsClipboardAuthorized(int epoch) => false;

    private async Task PollAsync(int interval)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var status = await TalosServiceClient.QueryAsync(300, _stop.Token).ConfigureAwait(false);
                if (status is not null) ApplyStatus(status);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppLog.Write($"TalosLink 服务状态轮询异常：{ex.GetType().Name} {ex.Message}");
            }
            try { await Task.Delay(interval, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void ApplyStatus(TalosServiceStatus next)
    {
        string? statusText = null, verifyCode = null;
        TalosMode? mode = null;
        bool? relayReady = null;
        TalosDesktopStatus? desktop = null;
        TalosPerformance? performance = null;
        lock (_gate)
        {
            if (_disposed) return;
            var previous = _status;
            if (Same(previous, next)) return;
            _status = next;
            if (previous.StatusText != next.StatusText || previous.Sharing != next.Sharing) statusText = next.StatusText;
            if (previous.Mode != next.Mode) mode = ToMode(next.Mode);
            if (previous.VerifyCode != next.VerifyCode && next.VerifyCode.Length > 0) verifyCode = next.VerifyCode;
            if (previous.RelayReady != next.RelayReady) relayReady = next.RelayReady;
            if (previous.DesktopState != next.DesktopState || previous.DesktopEpoch != next.DesktopEpoch ||
                previous.DesktopGeneration != next.DesktopGeneration || previous.DesktopDetail != next.DesktopDetail)
                desktop = ToDesktopStatus(next);
            if (previous.Captured != next.Captured || previous.Sent != next.Sent || previous.Decoded != next.Decoded ||
                previous.Submitted != next.Submitted || previous.Bytes != next.Bytes ||
                previous.TargetFramesPerSecond != next.TargetFramesPerSecond)
                performance = ToPerformance(next);
        }
        if (statusText is not null) Raise(Status, statusText);
        if (mode is { } changedMode) Raise(ModeChanged, changedMode);
        if (verifyCode is not null) Raise(VerifyCodeChanged, verifyCode);
        if (relayReady is { } ready) Raise(RelayAvailabilityChanged, ready);
        if (desktop is { } ds) Raise(DesktopStatusChanged, ds);
        if (performance is { } perf) Raise(PerformanceUpdated, perf);
        try { SnapshotChanged?.Invoke(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 服务状态通知异常：{ex.GetType().Name} {ex.Message}"); }
    }

    private static void Raise<T>(Action<T>? handler, T value)
    {
        if (handler is null) return;
        try { handler(value); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 服务状态通知异常：{ex.GetType().Name} {ex.Message}"); }
    }

    private static bool Same(TalosServiceStatus a, TalosServiceStatus b) =>
        a.Installed == b.Installed && a.Running == b.Running && a.Sharing == b.Sharing &&
        a.AssistCode == b.AssistCode && a.VerifyCode == b.VerifyCode && a.RotateVerifyOnUse == b.RotateVerifyOnUse &&
        a.LongTermVerify == b.LongTermVerify && a.Port == b.Port && a.Fingerprint == b.Fingerprint &&
        a.AllowPublic == b.AllowPublic && a.Connected == b.Connected && a.HasPeer == b.HasPeer &&
        a.RelayReady == b.RelayReady && a.ClipboardEnabled == b.ClipboardEnabled && a.Mode == b.Mode &&
        a.StatusText == b.StatusText && a.DesktopState == b.DesktopState && a.DesktopEpoch == b.DesktopEpoch &&
        a.DesktopGeneration == b.DesktopGeneration && a.DesktopDetail == b.DesktopDetail &&
        a.WorkerRunning == b.WorkerRunning && a.WorkerSessionId == b.WorkerSessionId &&
        a.CodecFallbackReason == b.CodecFallbackReason && a.ActiveCodec == b.ActiveCodec &&
        a.EncoderBackend == b.EncoderBackend && a.TargetBitrate == b.TargetBitrate &&
        a.Captured == b.Captured && a.Sent == b.Sent && a.Decoded == b.Decoded && a.Submitted == b.Submitted &&
        a.Bytes == b.Bytes && a.TargetFramesPerSecond == b.TargetFramesPerSecond;

    private static TalosMode ToMode(int mode) => mode == (int)TalosMode.Control ? TalosMode.Control : TalosMode.View;

    private static TalosDesktopStatus ToDesktopStatus(TalosServiceStatus status)
    {
        var state = Enum.IsDefined(typeof(TalosDesktopState), status.DesktopState)
            ? (TalosDesktopState)status.DesktopState : TalosDesktopState.Recovering;
        return new TalosDesktopStatus(state, status.DesktopEpoch, status.DesktopGeneration, status.DesktopDetail ?? "");
    }

    private static TalosPerformance ToPerformance(TalosServiceStatus status) =>
        new(status.Captured, status.Sent, status.Decoded, status.Submitted, 0, 0, status.Bytes, 0, status.TargetFramesPerSecond, NoStages);

    public async ValueTask DisposeAsync()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        _stop.Cancel();
        try { await _poll.ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 服务代理收尾异常：{ex.Message}"); }
        _stop.Dispose();
    }
}
