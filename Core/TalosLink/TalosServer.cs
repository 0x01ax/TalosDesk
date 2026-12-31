using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using TalosDesk.Platform;

namespace TalosDesk.TalosLink;

/// <summary>只在显式开启共享时存在。直连与中继共用单会话、认证、限速与撤权逻辑。</summary>
public sealed class TalosServer : IAsyncDisposable, ITalosShareHost
{
    public const int DefaultPort = 36971;
    private readonly TalosIdentity _identity;
    private readonly ITalosDesktop _desktop;
    private readonly string _monitor;
    private readonly TalosWorkerMedia? _worker;
    private TalosDesktopStatus _desktopStatus = new(TalosDesktopState.Recovering, 0, 0, "");
    private int _workerDesktopEpoch = 1, _pendingRecovery;
    private (string Id, string Name, int Width, int Height) _workerMonitor;
    public TalosQuality Quality { get; }
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _state = new();
    private readonly Dictionary<IPAddress, (long Since, int Count)> _attempts = [];
    private readonly TalosPermission _permission;
    private readonly Task _acceptTask;
    private readonly Task _relayTask;
    public event Action<bool>? RelayAvailabilityChanged;
    private volatile bool _relayReady;
    public bool RelayReady => _relayReady;
    private Task _sessionTask = Task.CompletedTask;
    private TalosWire? _wire;
    private CancellationTokenSource? _sessionStop;
    private const int MaxAttemptsPerIp = 10;
    private const int MaxAttemptsGlobal = 60;
    private int _busy, _revision, _refresh = 1, _allowPublic;
    private int _cursorRefresh = 1;
    private long _window, _lastRejectLog;
    private int _globalAttempts;
    private int _videoFallback;
    private readonly TalosDiagnostics _diagnostics = new();
    private int _targetRate = 120;
    internal long UdpFramesSent;
    public TalosPerformance Performance => _diagnostics.Snapshot(target: Volatile.Read(ref _targetRate));
    public string CodecFallbackReason { get; private set; } = "";
    public TalosCodec ActiveCodec { get; private set; } = TalosCodec.Bgra;
    public string EncoderBackend { get; private set; } = "无损";
    public int TargetBitrate { get; private set; } = 24000000;
    public event Action<TalosPerformance>? PerformanceUpdated;
    public TalosDesktopStatus DesktopStatus => Volatile.Read(ref _desktopStatus);
    public event Action<TalosDesktopStatus>? DesktopStatusChanged;
    private (int W, int H, int NativeW, int NativeH) _size;
    private string? _activeMonitor;
    private string _verifyCode;
    private readonly object _codeLock = new();
    private int _rotateVerifyOnUse;
    // 会话续期凭据(由 _state 保护):只在原设备指纹下于断开后短时间内有效,不放宽 6 位短期码本身的单次性。
    private const long ResumeWindowMs = 5 * 60 * 1000;
    private string? _resumeKey, _resumeFingerprint;
    private long _resumeUntil;
    private TalosMode _resumeMode;
    private bool _controlRevoked;
    private bool _resumeClipboard;
    /// <summary>本机固定协助码,用于识别设备与发现查询;认证只认验证码。</summary>
    public string AssistCode { get; }
    /// <summary>当前生效的 6 位验证码;长期模式可由共享方随时更换,短期模式使用一次即自动换新。</summary>
    public string VerifyCode => Volatile.Read(ref _verifyCode);
    /// <summary>验证码验证通过一次后立刻作废并换新(短期模式);长期模式保持关闭。</summary>
    public bool RotateVerifyOnUse
    {
        get => Volatile.Read(ref _rotateVerifyOnUse) != 0;
        set => Volatile.Write(ref _rotateVerifyOnUse, value ? 1 : 0);
    }
    /// <summary>短期验证码被使用后自动轮换出的新码(供界面同步显示)。</summary>
    public event Action<string>? VerifyCodeChanged;
    public void SetVerifyCode(string code)
    {
        var normalized = TalosVerifyCode.Normalize(code);
        if (!TalosVerifyCode.IsValid(normalized)) throw new ArgumentException("验证码需要是 6 位字母或数字", nameof(code));
        lock (_codeLock) Volatile.Write(ref _verifyCode, normalized);
        // 手动换码/改码同时撤销旧会话续期凭据。
        lock (_state) { _resumeKey = null; _resumeFingerprint = null; _resumeUntil = 0; }
    }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Fingerprint => _identity.Fingerprint;
    public bool Connected => Volatile.Read(ref _wire) is not null;
    public bool HasPeer => Volatile.Read(ref _busy) != 0;
    /// <summary>是否允许非局域网来源直连入站(显式开启;中继出方向不受此开关限制)。</summary>
    public bool AllowPublic
    {
        get => Volatile.Read(ref _allowPublic) != 0;
        set => Volatile.Write(ref _allowPublic, value ? 1 : 0);
    }
    public TalosMode Mode => _permission.Snapshot.Mode;
    public bool IsClipboardEnabled => _permission.Snapshot.Clipboard;
    private string? _lastRemoteClipboard;
    /// <summary>剪贴板文本比对基线:系统剪贴板常把 \n 归一为 \r\n,比对时统一换行防乒乓回环。</summary>
    internal static string NormalizeClipboard(string text) => text.Replace("\r\n", "\n");
    public bool IsClipboardAuthorized(int epoch)
    {
        var permission = _permission.Snapshot;
        return Connected && permission.Mode == TalosMode.Control && permission.Clipboard && permission.Epoch == epoch;
    }
    public event Action<string>? Status;
    public event Action<TalosMode>? ModeChanged;
    public Action<string, int>? SetClipboardText { get; set; }
    public Func<string?>? GetClipboardText { get; set; }

    public TalosServer(TalosIdentity identity, ITalosDesktop desktop, string monitorId,
        int port = DefaultPort, IPAddress? bind = null,
        TalosQuality quality = TalosQuality.Auto, bool allowPublic = false, string? verifyCode = null, bool rotateVerifyOnUse = false,
        TalosRelaySettings? relay = null)
        : this(identity, desktop, monitorId, null, port, bind, quality, allowPublic, verifyCode, rotateVerifyOnUse, relay) { }
    /// <summary>系统服务模式：桌面捕获/编码由交互会话内的工作进程完成，本进程只负责网络、认证、权限与转发。</summary>
    internal TalosServer(TalosIdentity identity, ITalosWorkerConnection connection,
        int port = DefaultPort, IPAddress? bind = null,
        TalosQuality quality = TalosQuality.Auto, bool allowPublic = false, string? verifyCode = null, bool rotateVerifyOnUse = false,
        TalosRelaySettings? relay = null)
        : this(identity, null, connection.MonitorId, connection, port, bind, quality, allowPublic, verifyCode, rotateVerifyOnUse, relay) { }
    private TalosServer(TalosIdentity identity, ITalosDesktop? desktop, string monitorId, ITalosWorkerConnection? connection,
        int port, IPAddress? bind, TalosQuality quality, bool allowPublic, string? verifyCode, bool rotateVerifyOnUse, TalosRelaySettings? relay)
    {
        TalosWorkerMedia? worker = null;
        if (connection is not null)
        {
            worker = new TalosWorkerMedia(connection, new WorkerSink(this));
            desktop = new WorkerReleaseProxy(worker);
        }
        if (desktop is null) throw new ArgumentNullException(nameof(desktop));
        var limits = TalosQualityLimits.For(quality); Quality = quality;
        _targetRate = limits.FramesPerSecond; TargetBitrate = limits.InitialBitrate;
        if (worker is null && !desktop.Monitors.Any(m => m.Id == monitorId)) throw new ArgumentException("共享显示器不存在", nameof(monitorId));
        _identity = identity; _desktop = desktop; _monitor = monitorId; _worker = worker;
        _allowPublic = allowPublic ? 1 : 0;
        _rotateVerifyOnUse = rotateVerifyOnUse ? 1 : 0;
        _permission = new(desktop);
        AssistCode = identity.AssistCode;
        var requestedVerify = TalosVerifyCode.Normalize(verifyCode);
        _verifyCode = TalosVerifyCode.IsValid(requestedVerify) ? requestedVerify : TalosVerifyCode.Generate();
        _listener = new TcpListener(bind ?? (Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any), port);
        if (bind is null && Socket.OSSupportsIPv6) _listener.Server.DualMode = true;
        _listener.Start(4);
        _acceptTask = AcceptLoop();
        _relayTask = relay is { Valid: true } ? RelayLoop(relay) : Task.CompletedTask;
        worker?.Start();
    }
    private void SetRelayReady(bool ready)
    {
        if (RelayReady == ready) return;
        _relayReady = ready;
        RelayAvailabilityChanged?.Invoke(ready);
    }

    private async Task RelayLoop(TalosRelaySettings settings)
    {
        var token = _stop.Token;
        var delay = 1;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pair = await TalosRelay.Open(settings, AssistCode, true, token, () => SetRelayReady(true)).ConfigureAwait(false);
                SetRelayReady(false);
                var ip = ((IPEndPoint)pair.Socket.Client.RemoteEndPoint!).Address;
                if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                {
                    // 本机忙时立即关闭配对连接(对端马上收到断开而非挂起),并做最小退避防止连续配对空转。
                    pair.Dispose();
                    try { await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
                // 中继会话的限流在拿到客户端 mTLS 指纹后按指纹计数,不能把共享中继服务器 IP 当成客户端。
                delay = 1;
                await Serve(pair.Socket, ip, pair.Transport).ConfigureAwait(false);
            }
            catch (TalosRelay.RelayRenewException) { delay = 1; continue; }
            catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException
                or OperationCanceledException or InvalidOperationException or ArgumentException)
            {
                SetRelayReady(false);
                if (token.IsCancellationRequested) break;
                AppLog.Write($"TalosLink 中继暂不可用，{delay}s 后重试 ({ex.GetType().Name})");
                try { await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                delay = Math.Min(delay * 2, 30);
            }
        }
        SetRelayReady(false);
    }

    private bool AllowAttempt(IPAddress ip)
    {
        var now = Environment.TickCount64;
        if (now - _window >= 60000) { _attempts.Clear(); _globalAttempts = 0; _window = now; }
        if (++_globalAttempts > MaxAttemptsGlobal) return false;
        var old = _attempts.GetValueOrDefault(ip);
        var next = now - old.Since >= 60000 ? (now, 1) : (old.Since, old.Count + 1);
        _attempts[ip] = next;
        return next.Item2 <= MaxAttemptsPerIp;
    }
    private readonly Dictionary<string, (long Since, int Count)> _relayAttempts = [];
    private bool AllowRelayAttempt(string fingerprint)
    {
        lock (_relayAttempts)
        {
            var now = Environment.TickCount64;
            var old = _relayAttempts.GetValueOrDefault(fingerprint);
            var next = now - old.Since >= 60000 ? (now, 1) : (old.Since, old.Count + 1);
            _relayAttempts[fingerprint] = next;
            return next.Item2 <= MaxAttemptsPerIp;
        }
    }
    private void Reject(TcpClient tcp, IPAddress ip, string reason)
    {
        tcp.Dispose();
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastRejectLog);
        if (now - last < 2000 || Interlocked.CompareExchange(ref _lastRejectLog, now, last) != last) return;
        AppLog.Write($"TalosLink 拒绝来自 {ip} 的连接：{reason}");
    }
    private async Task AcceptLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                var ip = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
                if (!AllowPublic && !TalosWire.IsLan(ip)) { Reject(tcp, ip, "来源不在局域网范围且未开启允许外网连接"); continue; }
                // 忙时先拒绝且不消耗尝试额度:握手或已连接期间的多余探测不能把正常重试挤进限流。
                if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) { Reject(tcp, ip, "已有连接正在处理"); continue; }
                if (!AllowAttempt(ip)) { Volatile.Write(ref _busy, 0); Reject(tcp, ip, "尝试过于频繁，已暂时限流"); continue; }
                _sessionTask = Serve(tcp, ip);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
    }
    private void ConsumeVerifyCode(string used)
    {
        if (!RotateVerifyOnUse) return;
        string next;
        lock (_codeLock)
        {
            if (!RotateVerifyOnUse || !string.Equals(Volatile.Read(ref _verifyCode), used, StringComparison.Ordinal)) return;
            next = TalosVerifyCode.Generate();
            Volatile.Write(ref _verifyCode, next);
        }
        VerifyCodeChanged?.Invoke(next);
    }
    private async Task Serve(TcpClient tcp, IPAddress ip, Stream? relay = null)
    {
        using (tcp)
        using (var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            var token = sessionStop.Token;
            lock (_state) _sessionStop = sessionStop;
            ModeChanged?.Invoke(TalosMode.View);
            Task frames = Task.CompletedTask;
            Task heartbeat = Task.CompletedTask;
            Task clipboardLoop = Task.CompletedTask;
            Task cursorLoop = Task.CompletedTask;
            Task inputLoop = Task.CompletedTask;
            var inputQueue = new TalosInputQueue();
            TalosUdpServerChannel? udpChannel = null;
            string? endStatus = null, sessionResumeKey = null;
            using var window = new TalosFrameWindow();
            using var preparedEncoder = new TalosEncoderLease();
            try
            {
                tcp.NoDelay = true;
                var route = relay is not null ? TalosRoute.Relay : TalosWire.IsLan(ip) ? TalosRoute.Lan : TalosRoute.Wan;
                var limits = TalosQualityLimits.For(Quality, route);
                using var tls = new SslStream(relay ?? tcp.GetStream(), false, (_, cert, _, _) => TalosIdentity.ValidCertificate(cert));
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _identity.Certificate, ClientCertificateRequired = true,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        ApplicationProtocols = TalosWire.Protocols,
                        CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
                    }, timeout.Token).ConfigureAwait(false);
                }
                if (tls.RemoteCertificate is null) throw new AuthenticationException("对方没有设备身份");
                var fingerprint = TalosIdentity.FingerprintOf(tls.RemoteCertificate);
                if (relay is not null && !AllowRelayAttempt(fingerprint)) throw new AuthenticationException("中继来源尝试过于频繁");
                using var wire = new TalosWire(tls, TalosWire.NegotiatedVersion(tls.NegotiatedApplicationProtocol));
                var mode = TalosMode.View;
                var isResume = false;
                string? candidateKey = null;
                byte[] nonce;
                string verify;
                try
                {
                    nonce = RandomNumberGenerator.GetBytes(32);
                    await wire.Send(TalosPacket.Challenge, nonce, token).ConfigureAwait(false);
                    var auth = await wire.Read(token).ConfigureAwait(false);
                    if (auth.Type != TalosPacket.Authenticate || auth.Data.Length != 33) throw new AuthenticationException("认证消息非法");
                    mode = TalosWire.Mode(auth.Data[0]);
                    verify = VerifyCode;
                    var expected = TalosWire.Proof(verify, nonce, mode, fingerprint, Fingerprint, wire.Version);
                    if (!CryptographicOperations.FixedTimeEquals(expected, auth.Data.AsSpan(1)))
                    {
                        // 常规验证码不匹配时才尝试会话续期:必须是同一 mTLS 设备指纹 + 未过期的会话续期凭据,且不超出原授权模式。
                        lock (_state) candidateKey = _resumeKey;
                        var resumeProof = string.IsNullOrEmpty(candidateKey)
                            ? null
                            : TalosWire.Proof(candidateKey, nonce, mode, fingerprint, Fingerprint, wire.Version);
                        lock (_state)
                        {
                            if (resumeProof is null || _resumeKey is null || _resumeKey != candidateKey
                                || _resumeFingerprint != fingerprint || _resumeUntil <= Environment.TickCount64
                                || !CryptographicOperations.FixedTimeEquals(resumeProof, auth.Data.AsSpan(1)))
                                throw new AuthenticationException("验证码错误");
                            mode = mode == TalosMode.Control && _resumeMode == TalosMode.Control ? TalosMode.Control : TalosMode.View;
                            isResume = true;
                        }
                    }
                    if ((relay is null && route != TalosRoute.Lan && !AllowPublic) || (!isResume && verify != VerifyCode))
                        throw new AuthenticationException("协助方未授权");
                    token.ThrowIfCancellationRequested();
                }
                catch (AuthenticationException ex)
                {
                    // 认证失败时通知对端具体原因(复用 Close 包,不改协议版本),避免客户端把验证码错误当成断网。
                    try
                    {
                        var reason = ex.Message == "验证码错误" ? "验证码错误" : "协助方未授权";
                        await wire.Send(TalosPacket.Close, Encoding.UTF8.GetBytes(reason), token).ConfigureAwait(false);
                    }
                    catch { /* 通知失败不掩盖原认证异常 */ }
                    throw;
                }
                AppLog.Write(isResume
                    ? $"TalosLink 收到会话续期请求：来自 {ip}，模式 {(mode == TalosMode.View ? "仅观看" : "远程操作")}，协议 v{wire.Version}"
                    : $"TalosLink 收到连接请求：来自 {ip}，模式 {(mode == TalosMode.View ? "仅观看" : "远程操作")}，协议 v{wire.Version}");
                // 初次授权和断线续期共用权限状态，续期不能扩大授权范围。
                lock (_state)
                {
                    token.ThrowIfCancellationRequested();
                    if (isResume ? candidateKey != _resumeKey : verify != VerifyCode)
                        throw new AuthenticationException("协助方未授权");
                    if (isResume && _resumeMode != TalosMode.Control) mode = TalosMode.View;
                    if (!isResume) _controlRevoked = false;
                    _resumeClipboard = mode == TalosMode.Control && (!isResume || _resumeClipboard);
                    _permission.Set(mode, clipboard: _resumeClipboard);
                    _lastRemoteClipboard = null;
                    _wire = wire; _sessionStop = sessionStop; _refresh = 1;
                    sessionResumeKey = TalosWire.ResumeKey(nonce);
                    _resumeKey = sessionResumeKey; _resumeFingerprint = fingerprint; _resumeMode = mode; _resumeUntil = long.MaxValue;
                }
                await NotifyPermission(wire, token).ConfigureAwait(false);
                int w, h;
                ITalosVideoEncoder? encoder = null;
                if (_worker is not null)
                {
                    // 工作进程负责捕获与编码：只按握手上报的显示器画幅协商能力，真正捕获发生在交互会话内。
                    w = Math.Max(2, _worker.MonitorWidth >= 2 ? _worker.MonitorWidth & ~1 : 1920);
                    h = Math.Max(2, _worker.MonitorHeight >= 2 ? _worker.MonitorHeight & ~1 : 1080);
                    if (route == TalosRoute.Relay && Quality == TalosQuality.Auto)
                        (w, h) = FitSize(w, h, 1920, 1080);
                    _activeMonitor = _worker.MonitorId.Length != 0 ? _worker.MonitorId : _monitor;
                    CodecFallbackReason = "";
                }
                else
                {
                    var monitor = _desktop.RefreshMonitor(_monitor) ?? _desktop.Monitors.FirstOrDefault(m => m.Id == _monitor) ?? _desktop.Monitors.FirstOrDefault();
                    if (monitor is null) throw new InvalidDataException("共享显示器不可用");
                    _activeMonitor = monitor.Id;
                    // 原生画幅；只把奇数边缘偶数化供 4:2:0，中继 Auto 可等比缩小。
                    w = Math.Max(2, monitor.Width & ~1); h = Math.Max(2, monitor.Height & ~1);
                    if (route == TalosRoute.Relay && Quality == TalosQuality.Auto)
                        (w, h) = FitSize(w, h, 1920, 1080);
                    ITalosVideoEncoder? candidate = null; var note = "编码器不可用";
                    try { if (((w | h) & 1) == 0) candidate = PlatformServices.TalosVideo?.TryCreateEncoder(w, h, limits.FramesPerSecond, limits.InitialBitrate, out note); }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException) { note = ex.Message; }
                    encoder = candidate;
                    preparedEncoder.Encoder = candidate; preparedEncoder.Width = w; preparedEncoder.Height = h; preparedEncoder.Note = note;
                    CodecFallbackReason = encoder is null ? note : "";
                }
                var fpsCap = Math.Clamp(limits.FramesPerSecond, 1, 240);
                var features = TalosFeatures.SeparateCursor;
                await wire.Send(TalosPacket.Capabilities,
                    new TalosCapabilities((byte)(_worker is not null || encoder is not null ? 3 : 1), 1, w, h, fpsCap, features).Pack(wire.Version), token).ConfigureAwait(false);
                using var capabilityTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                capabilityTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                var capabilityPacket = await wire.Read(capabilityTimeout.Token).ConfigureAwait(false);
                if (capabilityPacket.Type != TalosPacket.Capabilities) throw new InvalidDataException("缺少 TalosLink 能力消息");
                var peerCapabilities = TalosCapabilities.Parse(capabilityPacket.Data, wire.Version);
                if (route == TalosRoute.Relay && Quality == TalosQuality.Auto)
                    peerCapabilities = peerCapabilities with
                    {
                        Width = Math.Min(1920, peerCapabilities.Width), Height = Math.Min(1080, peerCapabilities.Height)
                    };
                if (peerCapabilities.Width < 2 || peerCapabilities.Height < 2) throw new InvalidDataException("对方不支持共享画幅");
                if (encoder is null && _worker is null) peerCapabilities = peerCapabilities with { DecodeCodecs = 1 };
                if (relay is null)
                {
                    try
                    {
                        udpChannel = new TalosUdpServerChannel(Port);
                        udpChannel.Fallback += () =>
                        {
                            if (_worker is { } workerFallback) _ = workerFallback.SendKeyFrameRequestAsync(_stop.Token);
                            else Interlocked.Exchange(ref _refresh, 1);
                        };
                        await wire.Send(TalosPacket.UdpOffer, udpChannel.Offer(), token).ConfigureAwait(false);
                        AppLog.Write($"TalosLink 已发放 UDP 低延迟通道：端口 {udpChannel.Port}，原生画幅 {w}×{h}");
                    }
                    catch (Exception ex) when (ex is SocketException or InvalidOperationException or IOException)
                    {
                        AppLog.Write($"TalosLink UDP 通道创建失败，回退 TLS 传输：{ex.Message}");
                        udpChannel?.Dispose(); udpChannel = null;
                    }
                }
                // 认证且能力协商成功才算用掉短期验证码:密码错误或协商失败都不轮换,对方可直接用原码重试;续期不消耗新短码。
                if (!isResume) ConsumeVerifyCode(verify);
                Interlocked.Exchange(ref _videoFallback, 0);
                Status?.Invoke(mode == TalosMode.View ? "已连接：仅观看" : "已连接：远程操作");
                ModeChanged?.Invoke(mode);
                Interlocked.Exchange(ref _cursorRefresh, 1);
                await PublishDesktopStatusAsync(new TalosDesktopStatus(TalosDesktopState.Recovering, _permission.Snapshot.Epoch, 0, "")).ConfigureAwait(false);
                if (_worker is { } workerMedia)
                {
                    // 工作进程模式：捕获/编码/光标/剪贴板/输入都在交互会话内完成，这里只下发会话参数并转发。
                    await workerMedia.StartPeerAsync(new TalosPeerSpec(wire, udpChannel, peerCapabilities.Width, peerCapabilities.Height,
                        peerCapabilities.FramesPerSecond, peerCapabilities.CanDecode(TalosCodec.H264), Quality, route, sessionStop),
                        _permission.Snapshot, token).ConfigureAwait(false);
                }
                else
                {
                    frames = CaptureLoop(wire, sessionStop, peerCapabilities, window, udpChannel, _activeMonitor ?? _monitor, route, preparedEncoder);
                    cursorLoop = Task.Run(() => CursorLoop(wire, sessionStop));
                    clipboardLoop = ClipboardLoop(wire, sessionStop);
                    // 输入注入放在专用长任务线程：SendInput/SetCursorPos 偶发阻塞时绝不拖住读循环的 ACK/权限处理。
                    inputLoop = Task.Factory.StartNew(() =>
                    {
                        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; }
                        catch (Exception ex) when (ex is PlatformNotSupportedException or ThreadStateException or System.Security.SecurityException) { }
                        InputLoop(inputQueue, sessionStop);
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
                heartbeat = Heartbeat(wire, sessionStop);
                var inputWindow = Environment.TickCount64;
                var inputCount = 0;
                var textBytes = 0;
                var lastKeyFrameRequest = -1000L;
                while (!token.IsCancellationRequested)
                {
                    var packet = await wire.Read(token).ConfigureAwait(false);
                    if (Environment.TickCount64 - inputWindow >= 1000)
                    { inputWindow = Environment.TickCount64; inputCount = 0; textBytes = 0; }
                    if (++inputCount > 2000) throw new InvalidDataException("输入频率超出限制");
                    if (packet.Type == TalosPacket.Text && (textBytes += packet.Data.Length) > 4096)
                        throw new InvalidDataException("文本输入频率超出限制");
                    if (packet.Type == TalosPacket.Close) break;
                    if (packet.Type == TalosPacket.Ping) { if (packet.Data.Length != 0) throw new InvalidDataException("心跳报文长度非法"); continue; }
                    if (packet.Type == TalosPacket.Refresh)
                    {
                        if (packet.Data.Length != 0) throw new InvalidDataException("刷新报文长度非法");
                        if (_worker is { } workerRefresh) await workerRefresh.SendRefreshAsync(token).ConfigureAwait(false);
                        else { Interlocked.Exchange(ref _refresh, 1); Interlocked.Exchange(ref _cursorRefresh, 1); }
                        continue;
                    }
                    if (packet.Type == TalosPacket.Acknowledge)
                    {
                        var ack = TalosAck.Parse(packet.Data);
                        if (_worker is { } workerAck)
                        {
                            // 工作进程持有编码窗口与代次：ACK 原样转发，由它释放信用并把恢复中的状态提升为就绪。
                            await workerAck.ForwardAckAsync(ack, token).ConfigureAwait(false);
                            if (ack.Stage == 1) Interlocked.Increment(ref _diagnostics.Decoded);
                            else if (ack.Stage == 2) Interlocked.Increment(ref _diagnostics.Submitted);
                            continue;
                        }
                        if (window.Acknowledge(ack))
                        {
                            if (ack.Stage == 1)
                            {
                                Interlocked.Add(ref _diagnostics.Decoded, window.Released);
                                var status = Volatile.Read(ref _desktopStatus);
                                if (status.State == TalosDesktopState.Recovering && ack.Generation >= status.Generation)
                                    await PublishDesktopStatusAsync(new TalosDesktopStatus(TalosDesktopState.Ready, status.Epoch, ack.Generation, "")).ConfigureAwait(false);
                            }
                            else if (ack.Stage == 2) Interlocked.Add(ref _diagnostics.Submitted, window.Released);
                            else if (ack.Stage == 4)
                            { Interlocked.Exchange(ref _videoFallback, 1); Interlocked.Exchange(ref _refresh, 1); }
                            else if (ack.Stage == 5) Interlocked.Exchange(ref _refresh, 1); // 跳过依赖帧后补完整基线，不回退编码格式。
                        }
                        continue;
                    }
                    if (packet.Type == TalosPacket.KeyFrameRequest)
                    {
                        if (packet.Data.Length != 0) throw new InvalidDataException("关键帧请求长度非法");
                        var now = Environment.TickCount64;
                        const int throttle = 100;
                        if (now - lastKeyFrameRequest >= throttle)
                        {
                            lastKeyFrameRequest = now;
                            if (_worker is { } workerKey) await workerKey.SendKeyFrameRequestAsync(token).ConfigureAwait(false);
                            else Interlocked.Exchange(ref _refresh, 1);
                        }
                        continue;
                    }
                    if (packet.Type == TalosPacket.ModeRequest)
                    {
                        if (packet.Data.Length != 1) throw new InvalidDataException("权限请求长度非法");
                        var requested = TalosWire.Mode(packet.Data[0]);
                        int revision;
                        lock (_state) revision = _revision;
                        lock (_state)
                        {
                            if (_controlRevoked || revision != _revision || token.IsCancellationRequested) requested = TalosMode.View;
                            ++_revision;
                            // 重复的控制请求不能重新开启共享方已关闭的剪贴板。
                            _resumeClipboard = requested == TalosMode.Control && (Mode != TalosMode.Control || IsClipboardEnabled);
                            _permission.Set(requested, clipboard: _resumeClipboard);
                            _resumeMode = Mode;
                        }
                        if (_worker is { } workerMode) await workerMode.SendPermissionAsync(_permission.Snapshot, token).ConfigureAwait(false);
                        await NotifyPermission(wire, token).ConfigureAwait(false);
                        ModeChanged?.Invoke(Mode);
                        continue;
                    }
                    if (packet.Type == TalosPacket.Resize)
                    {
                        using var resizeReader = TalosWire.Reader(packet.Data);
                        var rw = resizeReader.ReadInt32(); var rh = resizeReader.ReadInt32();
                        TalosWire.End(resizeReader);
                        if (TalosDisplayModePlanner.NormalizeTarget(rw, rh) is { } targetSize)
                        {
                            if (_worker is { } workerResize) await workerResize.SendResizeAsync(targetSize.Width, targetSize.Height, token).ConfigureAwait(false);
                            else if (_desktop is ITalosDisplayResize resizer
                                && resizer.TrySetDisplaySize(Volatile.Read(ref _activeMonitor) ?? _monitor, targetSize.Width, targetSize.Height))
                            { Interlocked.Exchange(ref _refresh, 1); Interlocked.Exchange(ref _cursorRefresh, 1); }
                        }
                        continue;
                    }
                    if (_worker is { } workerInput) await ProcessInputWorkerAsync(workerInput, packet.Type, packet.Data, token).ConfigureAwait(false);
                    else ProcessInput(inputQueue, packet.Type, packet.Data);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 任何单会话异常都不能逃逸成未处理任务;原因用固定中文键供界面 Loc.T 翻译,原始异常只写日志。
                var reason = ex switch
                {
                    OperationCanceledException when (token.IsCancellationRequested) => "对方已断开连接",
                    OperationCanceledException => "连接超时，请检查双方网络或地址",
                    AuthenticationException => ex.Message is "验证码错误" or "对方没有设备身份" or "认证消息非法" ? ex.Message : "身份验证失败",
                    InvalidDataException or DecoderFallbackException => ex.Message == TalosWire.VersionMismatchMessage ? TalosWire.VersionMismatchMessage : "连接数据异常，会话已结束",
                    _ => "对方已断开连接",
                };
                endStatus = reason;
                AppLog.Write($"TalosLink 会话结束 {ip}：{ex.GetType().Name} {ex.Message}");
                if (!_stop.IsCancellationRequested) Status?.Invoke(reason);
            }
            finally
            {
                sessionStop.Cancel();
                inputQueue.Complete();
                udpChannel?.Dispose(); udpChannel = null;
                lock (_state)
                {
                    _wire = null; _sessionStop = null; ++_revision;
                    _permission.Set(TalosMode.View);
                    // 会话结束后保留 5 分钟续期窗口供瞬态重连;主动断开/改码已先清空 _resumeKey,不会被这里复活。
                    if (_resumeKey is not null && _resumeKey == sessionResumeKey)
                        _resumeUntil = Environment.TickCount64 + ResumeWindowMs;
                }
                if (_worker is not null) _worker.StopPeer();
                // 收尾异常不能逃逸:否则 _busy 永远停在 1,后续连接会被永久静默拒绝。
                try { await Task.WhenAll(frames, heartbeat, clipboardLoop, cursorLoop, inputLoop).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 会话收尾失败：{ex.GetType().Name} {ex.Message}"); }
                Volatile.Write(ref _busy, 0);
                ModeChanged?.Invoke(TalosMode.View);
                Status?.Invoke(_stop.IsCancellationRequested ? "协助已停止" : endStatus ?? "协助已开启");
            }
        }
    }
    /// <summary>桌面锁定/切换瞬间拒绝注入属正常瞬态：丢弃该次输入但绝不能把异常抛到会话主循环杀掉整条连接。</summary>
    private bool SafeExecute(int epoch, Action action, bool clipboard = false)
    {
        try { return _permission.Execute(epoch, action, clipboard); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException) { return false; }
    }
    /// <summary>读循环只做报文解析、范围校验与坐标缩放，随后入有界队列；注入由专用线程按序执行。</summary>
    private void ProcessInput(TalosInputQueue input, TalosPacket type, byte[] data)
    {
        var enqueuedAt = Stopwatch.GetTimestamp();
        using var reader = TalosWire.Reader(data);
        var epoch = reader.ReadInt32();
        switch (type)
        {
            case TalosPacket.Key:
                var down = reader.ReadBoolean(); var keysym = reader.ReadInt32();
                TalosWire.End(reader);
                RequireInput(input.TryKey(epoch, down, keysym, enqueuedAt)); break;
            case TalosPacket.Text:
                var text = TalosWire.ReadText(reader, 8192); TalosWire.End(reader);
                RequireInput(input.TryText(epoch, text, enqueuedAt)); break;
            case TalosPacket.Pointer:
                var x = reader.ReadInt32(); var y = reader.ReadInt32(); var buttons = reader.ReadInt32(); TalosWire.End(reader);
                (int W, int H, int NativeW, int NativeH) size;
                lock (_state) size = _size;
                if (buttons is < 0 or > 7) throw new InvalidDataException("鼠标按键数据非法");
                // 分辨率切换或窗口缩放过渡期坐标可能短暂越界:忽略该点,不能因此踢掉整条会话。
                if (size.W <= 0 || size.H <= 0 || x < 0 || y < 0 || x >= size.W || y >= size.H) break;
                RequireInput(input.TryPointer(epoch, (int)((long)x * size.NativeW / size.W), (int)((long)y * size.NativeH / size.H), buttons, enqueuedAt)); break;
            case TalosPacket.Wheel:
                var delta = reader.ReadInt32(); var horizontal = reader.ReadBoolean(); TalosWire.End(reader);
                if (delta is < -1200 or > 1200) throw new InvalidDataException("滚轮数据非法");
                RequireInput(input.TryWheel(epoch, delta, horizontal, enqueuedAt)); break;
            case TalosPacket.Clipboard:
                var clip = TalosWire.ReadText(reader, 32768); TalosWire.End(reader);
                RequireInput(input.TryClipboard(epoch, clip, enqueuedAt)); break;
            default: throw new InvalidDataException("客户端消息不允许");
        }
    }
    private static void RequireInput(bool accepted)
    {
        // 输入队列溢出不能静默丢弃抬键：按异常断开并让受控端释放全部按键。
        if (!accepted) throw new InvalidOperationException("输入队列已满");
    }
    /// <summary>工作进程模式的输入转发：与进程内模式相同做范围/缩放校验后整包下发给交互会话内的工作进程。</summary>
    private async Task ProcessInputWorkerAsync(TalosWorkerMedia worker, TalosPacket type, byte[] data, CancellationToken token)
    {
        using var reader = TalosWire.Reader(data);
        var epoch = reader.ReadInt32();
        switch (type)
        {
            case TalosPacket.Key:
                {
                    var down = reader.ReadBoolean(); var keysym = reader.ReadInt32(); TalosWire.End(reader);
                    await worker.SendInputAsync(type, epoch, w => { w.Write(down); w.Write(keysym); }, token).ConfigureAwait(false);
                    break;
                }
            case TalosPacket.Text:
                {
                    var text = TalosWire.ReadText(reader, 8192); TalosWire.End(reader);
                    await worker.SendInputAsync(type, epoch, w => TalosWire.Text(w, text), token).ConfigureAwait(false);
                    break;
                }
            case TalosPacket.Pointer:
                {
                    var x = reader.ReadInt32(); var y = reader.ReadInt32(); var buttons = reader.ReadInt32(); TalosWire.End(reader);
                    if (buttons is < 0 or > 7) throw new InvalidDataException("鼠标按键数据非法");
                    (int W, int H, int NativeW, int NativeH) size;
                    lock (_state) size = _size;
                    // 分辨率切换或窗口缩放过渡期坐标可能短暂越界:忽略该点,不能因此踢掉整条会话。
                    if (size.W <= 0 || size.H <= 0 || x < 0 || y < 0 || x >= size.W || y >= size.H) break;
                    var nx = (int)((long)x * size.NativeW / size.W); var ny = (int)((long)y * size.NativeH / size.H);
                    if (nx is < 0 or > 16384 || ny is < 0 or > 16384) break;
                    await worker.SendInputAsync(type, epoch, w => { w.Write(nx); w.Write(ny); w.Write(buttons); }, token).ConfigureAwait(false);
                    break;
                }
            case TalosPacket.Wheel:
                {
                    var delta = reader.ReadInt32(); var horizontal = reader.ReadBoolean(); TalosWire.End(reader);
                    if (delta is < -1200 or > 1200) throw new InvalidDataException("滚轮数据非法");
                    await worker.SendInputAsync(type, epoch, w => { w.Write(delta); w.Write(horizontal); }, token).ConfigureAwait(false);
                    break;
                }
            case TalosPacket.Clipboard:
                {
                    var clip = TalosWire.ReadText(reader, 32768); TalosWire.End(reader);
                    await worker.SendInputAsync(type, epoch, w => TalosWire.Text(w, clip), token).ConfigureAwait(false);
                    break;
                }
            default: throw new InvalidDataException("客户端消息不允许");
        }
    }
    private void InputLoop(TalosInputQueue input, CancellationTokenSource stop)
    {
        try
        {
            (_desktop as ITalosInputThread)?.AttachInputThread();
            while (input.TryRead(stop.Token, out var item) && item is not null)
            {
                _diagnostics.Measure("input-queue", item.EnqueuedAt);
                var started = Stopwatch.GetTimestamp();
                ApplyInput(item);
                _diagnostics.Measure("input-inject", started);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write($"TalosLink 输入注入线程异常：{ex.GetType().Name} {ex.Message}");
            stop.Cancel();
        }
    }
    private void ApplyInput(TalosInputQueue.Item item)
    {
        switch (item.Type)
        {
            case TalosPacket.Key: SafeKey(item.Epoch, item.Down, item.KeySym); break;
            case TalosPacket.Text:
                foreach (var rune in item.Text!.EnumerateRunes())
                    if (!SafeText(item.Epoch, rune.ToString())) break;
                break;
            case TalosPacket.Pointer: SafePointer(item.Epoch, item.X, item.Y, item.Buttons); break;
            case TalosPacket.Wheel: SafeWheel(item.Epoch, item.Delta, item.Horizontal); break;
            case TalosPacket.Clipboard: SafeClipboard(item.Epoch, item.Text!); break;
        }
    }
    private bool SafeKey(int epoch, bool down, int keysym)
    {
        try { return _permission.Key(epoch, down, keysym); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException) { return false; }
    }
    private bool SafeText(int epoch, string text)
    {
        try { return _permission.Text(epoch, text); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException) { return false; }
    }
    private bool SafePointer(int epoch, int x, int y, int buttons)
    {
        try { return _permission.Pointer(epoch, x, y, buttons); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException) { return false; }
    }
    private bool SafeWheel(int epoch, int delta, bool horizontal)
    {
        try { return _permission.Wheel(epoch, delta, horizontal); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException) { return false; }
    }
    private bool SafeClipboard(int epoch, string clip)
    {
        try
        {
            return _permission.Execute(epoch, () =>
            {
                Volatile.Write(ref _lastRemoteClipboard, clip);
                SetClipboardText?.Invoke(clip, epoch);
            }, clipboard: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException) { return false; }
    }
    private Task NotifyPermission(TalosWire wire, CancellationToken token)
    {
        var snapshot = _permission.Snapshot;
        return wire.Send(TalosPacket.Permission, TalosWire.Pack(w =>
        { w.Write((byte)snapshot.Mode); w.Write(snapshot.Epoch); w.Write(snapshot.Clipboard); }), token);
    }
    /// <summary>
    /// 独立剪贴板推送:不挂在画面帧循环上(桌面静止无新帧时也必须能同步)。
    /// 只推授权后的新变化;本机当前值若等于刚收到的远端值则不回发,避免双向乒乓。
    /// </summary>
    private async Task ClipboardLoop(TalosWire wire, CancellationTokenSource stop)
    {
        string? previous = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(400, stop.Token).ConfigureAwait(false);
                var permission = _permission.Snapshot;
                if (permission.Mode != TalosMode.Control || !permission.Clipboard)
                {
                    previous = null;
                    continue;
                }
                string? text = null;
                if (!_permission.Execute(permission.Epoch, () => text = GetClipboardText?.Invoke(), clipboard: true) || text is null)
                    continue;
                if (System.Text.Encoding.UTF8.GetByteCount(text) > 32768) continue;
                if (previous is null)
                {
                    // 首次进入授权只建基线,不用被控端残留旧剪贴板覆盖主控。
                    previous = text;
                    continue;
                }
                if (string.Equals(NormalizeClipboard(text), NormalizeClipboard(previous), StringComparison.Ordinal))
                    continue;
                var remote = Volatile.Read(ref _lastRemoteClipboard);
                if (remote is not null && string.Equals(NormalizeClipboard(text), NormalizeClipboard(remote), StringComparison.Ordinal))
                {
                    previous = text;
                    continue;
                }
                previous = text;
                await wire.Send(TalosPacket.Clipboard, TalosWire.Pack(w => { w.Write(permission.Epoch); TalosWire.Text(w, text); }), stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException)
        { AppLog.Write($"TalosLink 剪贴板发送中断：{ex.GetType().Name} {ex.Message}"); stop.Cancel(); }
    }
    private async Task CursorLoop(TalosWire wire, CancellationTokenSource stop)
    {
        var source = _desktop as ITalosCursorSource;
        TalosCursorSnapshot? last = null;
        long sequence = 0, shapeId = 0, lastSent = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                TalosCursorSnapshot? current;
                var monitorId = Volatile.Read(ref _activeMonitor) ?? _monitor;
                try { current = source?.CaptureCursor(monitorId); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException)
                { current = null; } // 安全桌面/会话切换时只隐藏光标，不读取另一桌面。
                var monitors = _desktop.Monitors;
                var monitor = monitors.FirstOrDefault(m => m.Id == monitorId) ?? monitors.FirstOrDefault();
                current ??= last is null ? new(0, 0, monitor?.Width ?? 2, monitor?.Height ?? 2, true, null, Available: false)
                    : last with { Available = false };
                var force = Interlocked.Exchange(ref _cursorRefresh, 0) != 0;
                var now = Environment.TickCount64;
                if (force || current != last || now - lastSent >= 1000)
                {
                    var changed = last is null || !ReferenceEquals(current.Shape, last.Shape);
                    if (changed) shapeId++;
                    await wire.Send(TalosPacket.Cursor, new TalosCursorPacket(++sequence, current, force || changed, shapeId).Pack(), stop.Token).ConfigureAwait(false);
                    last = current; lastSent = now;
                }
                await Task.Delay(8, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        { AppLog.Write($"TalosLink 光标通道中断：{ex.GetType().Name}"); stop.Cancel(); }
    }

    private sealed record Captured(TalosCapture Native, long Timestamp);
    private async Task CaptureLoop(TalosWire wire, CancellationTokenSource stop, TalosCapabilities? peer, TalosFrameWindow window,
        TalosUdpServerChannel? udpChannel, string monitorId, TalosRoute route, TalosEncoderLease preparedEncoder)
    {
        var maxRate = Math.Min(peer?.FramesPerSecond ?? 120, TalosQualityLimits.For(Quality, route).FramesPerSecond);
        if (_desktop is ITalosRefreshRate refreshSource)
        {
            // 仅按真实物理刷新率限速；RDP/无头虚拟适配器常虚报 1~32Hz，不能据此压制高刷采集。
            var refresh = refreshSource.RefreshRateFor(monitorId);
            if (refresh >= 59) maxRate = Math.Clamp(Math.Min(maxRate, refresh), 1, 240);
        }
        var rate = new TalosRateController(maxRate);
        Volatile.Write(ref _targetRate, rate.Rate);
        using var video = new TalosVideoSender(PlatformServices.TalosVideo, peer?.CanDecode(TalosCodec.H264) == true, rate.Rate, Quality, route);
        if (peer?.CanDecode(TalosCodec.H264) == true) video.Adopt(preparedEncoder);
        else preparedEncoder.Dispose();
        var latest = Channel.CreateBounded<Captured>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest }, item =>
        { item.Native.Dispose(); Interlocked.Increment(ref _diagnostics.ReplacedCaptures); });
        var producer = Task.Run(async () =>
        {
            var pacer = new TalosPacer(Stopwatch.Frequency, Stopwatch.GetTimestamp(), rate.Rate);
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var started = Stopwatch.GetTimestamp();
                    // 即使静态桌面没有新帧，丢失最后一幅图或 ACK 后也必须主动补完整基线。
                    if (window.Expire(Environment.TickCount64)) Interlocked.Exchange(ref _refresh, 1);
                    TalosCapture? capturedNative = null;
                    for (var attempt = 0; ; attempt++)
                    {
                        try
                        {
                            var mon = _desktop.RefreshMonitor(monitorId);
                            if (mon is null) throw new InvalidOperationException("显示器暂不可用");
                            monitorId = mon.Id;
                            Volatile.Write(ref _activeMonitor, monitorId);
                            // 桌面无变化且无需关键帧时不重复搬运旧画面；有刷新/IDR 请求时必须抓完整画面。
                            var onlyNew = Volatile.Read(ref _refresh) == 0;
                            capturedNative = onlyNew ? _desktop.CaptureIfUpdated(monitorId) : _desktop.Capture(monitorId);
                            if (attempt > 0)
                            {
                                // 桌面恢复后立即补一帧全量/IDR 并重建视频世代，确保客户端从干净基线续画。
                                AppLog.Write($"TalosLink 桌面捕获已恢复（重试 {attempt} 次后）");
                                Interlocked.Exchange(ref _refresh, 1);
                                Interlocked.Exchange(ref _pendingRecovery, 1);
                            }
                            break;
                        }
                        catch (Exception ex) when ((ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) && !stop.IsCancellationRequested)
                        {
                            // 锁屏/安全桌面/RDP 断开切换会抛 InvalidOperationException：必须无限退避保活，绝不杀会话。
                            if (attempt == 0 || (attempt + 1) % 60 == 0)
                            {
                                AppLog.Write($"TalosLink 桌面暂不可捕（锁屏或桌面切换），保持连接退避重试：{ex.Message}");
                                var state = ProbeDesktopState(ex);
                                if (state != TalosDesktopState.Ready)
                                    await PublishDesktopStatusAsync(new TalosDesktopStatus(state, Volatile.Read(ref _desktopStatus).Epoch, 0, ex.Message)).ConfigureAwait(false);
                            }
                            Thread.Sleep(Math.Min(1000, 100 + attempt * 50));
                        }
                    }
                    if (capturedNative is null)
                    {
                        pacer.SetRate(rate.Rate, Stopwatch.GetTimestamp());
                        await TalosPacer.Wait(pacer.Deadline, stop.Token).ConfigureAwait(false);
                        pacer.Advance(Stopwatch.GetTimestamp());
                        continue;
                    }
                    var native = capturedNative;
                    _diagnostics.Measure("capture", started); Interlocked.Increment(ref _diagnostics.Captured);
                    if (!latest.Writer.TryWrite(new(native, started))) native.Dispose();
                    pacer.SetRate(rate.Rate, Stopwatch.GetTimestamp());
                    await TalosPacer.Wait(pacer.Deadline, stop.Token).ConfigureAwait(false);
                    pacer.Advance(Stopwatch.GetTimestamp());
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { if (!stop.IsCancellationRequested) { AppLog.Write($"TalosLink 桌面捕获中断：{ex.GetType().Name} {ex.Message}"); Status?.Invoke("桌面协助中断，请检查捕获与编码器"); } stop.Cancel(); }
            finally { latest.Writer.TryComplete(); }
        });
        var statisticsAt = Stopwatch.GetTimestamp(); var processingSum = 0d; var processedCount = 0; var congested = false;
        var tcpFrames = 0; var blockedFrames = 0;
        try
        {
            while (await latest.Reader.WaitToReadAsync(stop.Token).ConfigureAwait(false))
            {
                var acquireStarted = Stopwatch.GetTimestamp();
                using var reservation = await window.AcquireResponsive(() => Interlocked.Exchange(ref _refresh, 1), stop.Token).ConfigureAwait(false);
                _diagnostics.Measure("decode-credit-wait", acquireStarted);
                // 信用等待反映对端消费速度，等待桌面产生新帧的时间不属于拥塞。
                if (Stopwatch.GetElapsedTime(acquireStarted).TotalMilliseconds > Math.Max(20d, 2000d / rate.Rate))
                    congested = true;
                if (!latest.Reader.TryRead(out var captured)) continue;
                using var native = captured.Native;
                _diagnostics.Measure("capture-to-encode", captured.Timestamp);
                var started = Stopwatch.GetTimestamp();
                // 原生分辨率零缩放零拷贝（仅奇数宽高裁剪末行/列）；仅超出对端声明的最大解码画幅时才等比缩小。
                var (targetW, targetH) = FitSize(native.Width, native.Height, peer!.Width, peer.Height);
                using var frame = TalosFrames.Fit(native, targetW, targetH);
                _diagnostics.Measure("conversion", started);
                var localProcessing = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                lock (_state) _size = (frame.Width, frame.Height, native.Width, native.Height);
                if (peer is not null && (frame.Width > peer.Width || frame.Height > peer.Height)) throw new InvalidDataException("对方不支持共享画幅");
                if (Interlocked.Exchange(ref _pendingRecovery, 0) != 0)
                {
                    // 捕获中断后恢复（桌面切换/锁屏解锁）：开启新权限世代与视频世代，旧输入与旧帧全部作废。
                    int epoch;
                    lock (_state)
                    {
                        var snapshot = _permission.Snapshot;
                        epoch = _permission.Set(snapshot.Mode, snapshot.Clipboard);
                    }
                    video.RestartStream();
                    Interlocked.Exchange(ref _refresh, 1);
                    await NotifyPermission(wire, stop.Token).ConfigureAwait(false);
                    await PublishDesktopStatusAsync(new TalosDesktopStatus(TalosDesktopState.Recovering, epoch, video.Generation, "")).ConfigureAwait(false);
                }
                started = Stopwatch.GetTimestamp();
                var force = Interlocked.Exchange(ref _refresh, 0) != 0;
                // 采集端已用 CaptureIfUpdated 过滤无变化画面，编码前不再做全帧 Coverage 瓦片扫描。
                var encoded = video.Encode(frame, (long)(captured.Timestamp * (1000000d / Stopwatch.Frequency)), force,
                    Interlocked.Exchange(ref _videoFallback, 0) != 0, checkCoverage: false);
                var bytes = encoded?.Pack();
                _diagnostics.Measure("encoding", started);
                localProcessing += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (video.FallbackReason.Length != 0) CodecFallbackReason = video.FallbackReason;
                ActiveCodec = video.Codec; EncoderBackend = video.EncoderBackend; TargetBitrate = video.TargetBitrate;
                if (bytes is not null)
                {
                    if (encoded is not null) reservation.Commit(encoded.Generation, encoded.Sequence);
                    started = Stopwatch.GetTimestamp();
                    var sentUdp = encoded is not null && udpChannel is not null
                        && udpChannel.SendFrame(encoded.Sequence, bytes, encoded.KeyFrame);
                    if (!sentUdp)
                    {
                        await TalosFrameChunks.Send(wire, bytes, stop.Token).ConfigureAwait(false);
                        Interlocked.Add(ref _diagnostics.Bytes, bytes.Length + 9);
                    }
                    else { Interlocked.Add(ref _diagnostics.Bytes, bytes.Length); Interlocked.Increment(ref UdpFramesSent); }
                    _diagnostics.Measure("send", started);
                    var sendMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (!sentUdp)
                    {
                        tcpFrames++;
                        if (sendMs > 25) blockedFrames++;
                    }
                    Interlocked.Increment(ref _diagnostics.Sent);
                }
                // 只统计本地缩放+编码耗时；窗口等槽位与 wire.Send 网络耗时由 congested 单独表达，避免误判编码过载。
                processingSum += localProcessing; processedCount++;
                if (Stopwatch.GetElapsedTime(statisticsAt).TotalSeconds >= 1)
                {
                    // 用窗口平均处理耗时而非单帧尖峰评估编码能力，避免偶发尖峰把高刷档位一路打到 60Hz。
                    var processingAvg = processedCount > 0 ? processingSum / processedCount : 0;
                    // 编码吞吐低于采集刷新率时由容量 1 DropOldest 队列自然丢帧跟随最新画面；
                    // 若按本地编码耗时降档，pacer 会把采集本身压到 30Hz 并触发 30↔60 振荡。仅真实网络拥塞才降档。
                    var udpPressure = udpChannel?.TakeWindow();
                    var pressure = udpPressure == true || (blockedFrames >= 2 && blockedFrames * 10 >= tcpFrames);
                    var samples = !congested && !pressure && tcpFrames < 5 && udpPressure is null ? 0 : processedCount;
                    ObserveCaptureWindow(rate, video, processingAvg, congested, true, samples, pressure);
                    Volatile.Write(ref _targetRate, rate.Rate);
                    PerformanceUpdated?.Invoke(_diagnostics.Snapshot(window.Pending, rate.Rate));
                    statisticsAt = Stopwatch.GetTimestamp(); processingSum = 0; processedCount = tcpFrames = blockedFrames = 0; congested = false;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!stop.IsCancellationRequested)
            {
                AppLog.Write($"TalosLink 画面发送中断：{ex.GetType().Name} {ex.Message}");
                Status?.Invoke(ex is OperationCanceledException ? "画面发送超时，连接已中断" : "桌面协助中断，请检查捕获与编码器");
            }
            stop.Cancel();
        }
        finally
        {
            stop.Cancel();
            try { await producer.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 捕获收尾失败：{ex.GetType().Name} {ex.Message}"); }
            while (latest.Reader.TryRead(out var captured)) captured.Native.Dispose();
        }
    }
    /// <summary>工作进程上报桌面状态：重建桌面时先升权限世代并同步两端闸门，再向客户端发布状态。</summary>
    private async Task OnWorkerDesktopStatusAsync(TalosDesktopStatus status, CancellationToken token)
    {
        if (_stop.IsCancellationRequested) return;
        if (status.State == TalosDesktopState.Recovering && status.Epoch != Volatile.Read(ref _workerDesktopEpoch))
        {
            Volatile.Write(ref _workerDesktopEpoch, status.Epoch);
            lock (_state)
            {
                var snapshot = _permission.Snapshot;
                _permission.Set(snapshot.Mode, snapshot.Clipboard);
            }
            // 先让工作进程输入闸门切到新世代，再通知客户端，旧代次输入在两端都不能进入新桌面。
            if (_worker is { } worker) await worker.SendPermissionAsync(_permission.Snapshot, token).ConfigureAwait(false);
            TalosWire? wire; CancellationTokenSource? stop;
            lock (_state) { wire = _wire; stop = _sessionStop; }
            if (wire is not null && stop is not null)
            {
                try { await NotifyPermission(wire, stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException or ObjectDisposedException)
                {
                    AppLog.Write($"TalosLink 权限通知失败：{ex.GetType().Name} {ex.Message}");
                    stop.Cancel();
                    return;
                }
            }
        }
        await PublishDesktopStatusAsync(status).ConfigureAwait(false);
    }
    private void OnWorkerMonitor(string monitorId, string name, int width, int height)
    {
        bool changed;
        lock (_state)
        {
            changed = _workerMonitor != (monitorId, name, width, height);
            _workerMonitor = (monitorId, name, width, height);
        }
        if (changed) AppLog.Write($"TalosLink 桌面工作进程上报显示器：{name}（{monitorId}），{width}×{height}");
    }
    private void OnWorkerFrameSize(int width, int height, int nativeWidth, int nativeHeight)
    {
        lock (_state) _size = (width, height, nativeWidth, nativeHeight);
    }
    private void OnWorkerFrameSent(int payloadBytes, bool udp)
    {
        var frameBytes = Math.Max(0, payloadBytes - TalosWorkerFrame.PrefixLength);
        Interlocked.Increment(ref _diagnostics.Sent);
        Interlocked.Add(ref _diagnostics.Bytes, udp ? frameBytes : frameBytes + 9);
        if (udp) Interlocked.Increment(ref UdpFramesSent);
    }
    private void OnWorkerPerformance(TalosWorkerPerformance performance)
    {
        ActiveCodec = performance.Codec;
        EncoderBackend = performance.EncoderBackend;
        if (performance.FallbackReason.Length != 0) CodecFallbackReason = performance.FallbackReason;
        TargetBitrate = performance.TargetBitrate;
        Volatile.Write(ref _targetRate, performance.TargetRate);
        Interlocked.Exchange(ref _diagnostics.Captured, performance.Captured);
        Interlocked.Exchange(ref _diagnostics.Sent, performance.Sent);
        Interlocked.Exchange(ref _diagnostics.Bytes, performance.Bytes);
        Interlocked.Exchange(ref _diagnostics.ReplacedCaptures, performance.Replaced);
        PerformanceUpdated?.Invoke(_diagnostics.Snapshot(performance.Pending, performance.TargetRate));
    }
    private void OnWorkerDisconnected()
    {
        if (_stop.IsCancellationRequested) return;
        // 工作进程重启后桌面整体重建：下次上报的恢复状态会触发权限世代升级。
        Volatile.Write(ref _workerDesktopEpoch, 0);
        AppLog.Write("TalosLink 桌面工作进程连接已断开，保持客户端连接等待恢复");
        _ = PublishDesktopStatusAsync(new TalosDesktopStatus(TalosDesktopState.Recovering, Volatile.Read(ref _desktopStatus).Epoch, 0, ""));
    }
    /// <summary>发布桌面状态：先更新本机快照并通知界面，再向 v6 客户端发送状态消息；任何异常都不向外抛出。</summary>
    private async Task PublishDesktopStatusAsync(TalosDesktopStatus status)
    {
        try
        {
            status = status with { Epoch = _permission.Snapshot.Epoch };
            Volatile.Write(ref _desktopStatus, status);
            AppLog.Write($"TalosLink 桌面状态：{status.State}，epoch {status.Epoch}，代次 {status.Generation}{(status.Detail.Length != 0 ? "，" + status.Detail : "")}");
            try { DesktopStatusChanged?.Invoke(status); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 桌面状态通知失败：{ex.GetType().Name} {ex.Message}"); }
            TalosWire? wire; CancellationTokenSource? stop;
            lock (_state) { wire = _wire; stop = _sessionStop; }
            if (wire is null || stop is null || wire.Version < 6) return;
            try { await wire.Send(TalosPacket.DesktopState, (status with { Detail = "" }).Pack(), stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException or ObjectDisposedException)
            {
                AppLog.Write($"TalosLink 桌面状态发送失败：{ex.GetType().Name} {ex.Message}");
                stop.Cancel();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write($"TalosLink 桌面状态发布失败：{ex.GetType().Name} {ex.Message}");
        }
    }
    /// <summary>进程内模式：按桌面探测或捕获异常推断当前不能出图的原因。</summary>
    private TalosDesktopState ProbeDesktopState(Exception? error)
    {
        if (_desktop is ITalosDesktopStatus status)
        {
            try
            {
                var state = status.ProbeState();
                if (state != TalosDesktopState.Ready) return state;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException) { }
        }
        if (error is null) return TalosDesktopState.Ready;
        if (error.Message.Contains("显示器", StringComparison.Ordinal)) return TalosDesktopState.NoMonitor;
        if (error.Message.Contains("锁屏", StringComparison.Ordinal) || error.Message.Contains("安全桌面", StringComparison.Ordinal))
            return TalosDesktopState.SignInRequired;
        if (error.Message.Contains("断开", StringComparison.Ordinal) || error.Message.Contains("会话", StringComparison.Ordinal))
            return TalosDesktopState.SessionDisconnected;
        return TalosDesktopState.CaptureFailed;
    }
    /// <summary>工作进程模式下的桌面占位：权限闸门与撤权经它转发到工作进程，本机不捕获也不注入。</summary>
    private sealed class WorkerReleaseProxy(TalosWorkerMedia media) : ITalosDesktop
    {
        public IReadOnlyList<TalosMonitor> Monitors => [];
        public TalosCapture Capture(string monitorId) => throw new NotSupportedException("工作进程模式不直接捕获");
        public void Key(bool down, int keysym) { }
        public void Text(string text) { }
        public void Pointer(int x, int y, int buttons) { }
        public void Wheel(int delta, bool horizontal) { }
        public void ReleaseAll() => media.ReleaseAll();
        public void Dispose() { }
    }
    private sealed class WorkerSink(TalosServer owner) : ITalosWorkerSink
    {
        public Task OnWorkerDesktopStatusAsync(TalosDesktopStatus status, CancellationToken token) => owner.OnWorkerDesktopStatusAsync(status, token);
        public void OnWorkerMonitor(string monitorId, string name, int width, int height) => owner.OnWorkerMonitor(monitorId, name, width, height);
        public void OnWorkerFrameSize(int width, int height, int nativeWidth, int nativeHeight) => owner.OnWorkerFrameSize(width, height, nativeWidth, nativeHeight);
        public void OnWorkerFrameSent(int payloadBytes, bool udp) => owner.OnWorkerFrameSent(payloadBytes, udp);
        public void OnWorkerPerformance(TalosWorkerPerformance performance) => owner.OnWorkerPerformance(performance);
        public void OnWorkerDisconnected() => owner.OnWorkerDisconnected();
    }
    // 顺序即契约：先调帧率，再把调整后的 rate.Rate 传给码率策略；帧率刚变的窗口不会同窗触发码率升降。
    internal static (int Width, int Height) FitSize(int width, int height, int maxWidth, int maxHeight)
    {
        var scale = Math.Min(1d, Math.Min((double)maxWidth / width, (double)maxHeight / height));
        return (Math.Max(2, (int)(width * scale) & ~1), Math.Max(2, (int)(height * scale) & ~1));
    }
    internal static void ObserveCaptureWindow(TalosRateController rate, TalosVideoSender video,
        double processingMilliseconds, bool congested, bool ignoreLocalProcessing, int sampleCount, bool networkPressure = false)
    {
        if (sampleCount > 0) rate.Observe(ignoreLocalProcessing ? 0 : processingMilliseconds, congested || networkPressure);
        else rate.ResetWindow();
        video.ObserveWindow(processingMilliseconds, congested, rate.Rate, sampleCount, networkPressure);
    }
    internal static async Task Heartbeat(TalosWire wire, CancellationTokenSource stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(5000, stop.Token).ConfigureAwait(false);
                await wire.Send(TalosPacket.Ping, [], stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException)
        { AppLog.Write($"TalosLink 服务端心跳中断：{ex.GetType().Name} {ex.Message}"); stop.Cancel(); }
    }
    public void Downgrade()
    {
        lock (_state)
        {
            ++_revision; _controlRevoked = true;
            _permission.Set(TalosMode.View); _resumeMode = TalosMode.View; _resumeClipboard = false;
        }
        ModeChanged?.Invoke(TalosMode.View);
        NotifyCurrent();
    }
    public void SetClipboardEnabled(bool enabled)
    {
        lock (_state) _resumeClipboard = _permission.EnableClipboard(enabled);
        NotifyCurrent();
    }
    private void NotifyCurrent()
    {
        lock (_state)
            if (_wire is { } wire && _sessionStop is { } stop)
            {
                if (_worker is { } worker) _ = SendNotificationWorker(worker, wire, stop);
                else _ = SendNotification(wire, stop);
            }
    }
    private async Task SendNotification(TalosWire wire, CancellationTokenSource stop)
    {
        try { await NotifyPermission(wire, stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException)
        { AppLog.Write($"TalosLink 权限通知失败：{ex.GetType().Name} {ex.Message}"); stop.Cancel(); }
    }
    /// <summary>工作进程模式：先把新权限世代下发给交互会话内的输入闸门，再通知客户端。</summary>
    private async Task SendNotificationWorker(TalosWorkerMedia worker, TalosWire wire, CancellationTokenSource stop)
    {
        try
        {
            await worker.SendPermissionAsync(_permission.Snapshot, stop.Token).ConfigureAwait(false);
            await NotifyPermission(wire, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException or ObjectDisposedException)
        { AppLog.Write($"TalosLink 权限通知失败：{ex.GetType().Name} {ex.Message}"); stop.Cancel(); }
    }
    public void Disconnect()
    {
        lock (_state)
        {
            ++_revision; _permission.Set(TalosMode.View); _sessionStop?.Cancel();
            // 共享方主动「断开对方」同时撤销续期凭据,对方不能静默续回。
            _resumeKey = null; _resumeFingerprint = null; _resumeUntil = 0;
        }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Stop(); Disconnect();
        try
        {
            try { await _acceptTask.ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
            try { await Task.WhenAll(_sessionTask, _relayTask).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 停止共享时收尾失败：{ex.GetType().Name} {ex.Message}"); }
        }
        finally
        {
            if (_worker is { } worker)
            {
                try { await worker.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 工作进程代理停止失败：{ex.GetType().Name} {ex.Message}"); }
            }
            _desktop.Dispose(); _stop.Dispose();
        }
    }
}
