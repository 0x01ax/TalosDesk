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

/// <summary>只在显式开启共享时存在的局域网监听器；一个连接，逐次审批，无无人值守入口。</summary>
public sealed class TalosServer : IAsyncDisposable
{
    public const int DefaultPort = 36971;
    private readonly TalosIdentity _identity;
    private readonly ITalosDesktop _desktop;
    private readonly string _monitor;
    private readonly TalosQualityLimits _qualityLimits;
    public TalosQuality Quality { get; }
    private readonly Func<TalosPeerRequest, CancellationToken, Task<bool>> _approve;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _state = new();
    private readonly Dictionary<IPAddress, (long Since, int Count)> _attempts = [];
    private readonly TalosPermission _permission;
    private readonly Task _acceptTask;
    private Task _sessionTask = Task.CompletedTask;
    private TalosWire? _wire;
    private CancellationTokenSource? _sessionStop;
    private int _busy, _revision, _refresh = 1, _allowPublic;
    private long _window;
    private int _globalAttempts;
    private int _videoFallback;
    private readonly TalosDiagnostics _diagnostics = new();
    private int _targetRate = 120;
    public TalosPerformance Performance => _diagnostics.Snapshot(target: Volatile.Read(ref _targetRate));
    public string CodecFallbackReason { get; private set; } = "";
    public TalosCodec ActiveCodec { get; private set; } = TalosCodec.Bgra;
    public string EncoderBackend { get; private set; } = "无损";
    public int TargetBitrate { get; private set; } = 24000000;
    public event Action<TalosPerformance>? PerformanceUpdated;
    private (int W, int H, int NativeW, int NativeH) _size;
    private string _verifyCode;
    private readonly object _codeLock = new();
    private int _rotateVerifyOnUse;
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
    }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Fingerprint => _identity.Fingerprint;
    public bool Connected => Volatile.Read(ref _wire) is not null;
    public bool HasPeer => Volatile.Read(ref _busy) != 0;
    /// <summary>是否允许非局域网来源连接(显式开启;逐次审批与限速仍然生效)。</summary>
    public bool AllowPublic
    {
        get => Volatile.Read(ref _allowPublic) != 0;
        set => Volatile.Write(ref _allowPublic, value ? 1 : 0);
    }
    public TalosMode Mode => _permission.Snapshot.Mode;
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
        Func<TalosPeerRequest, CancellationToken, Task<bool>> approve, int port = DefaultPort, IPAddress? bind = null,
        TalosQuality quality = TalosQuality.Auto, bool allowPublic = false, string? verifyCode = null, bool rotateVerifyOnUse = false)
    {
        _qualityLimits = TalosQualityLimits.For(quality); Quality = quality;
        _targetRate = _qualityLimits.FramesPerSecond; TargetBitrate = _qualityLimits.InitialBitrate;
        if (!desktop.Monitors.Any(m => m.Id == monitorId)) throw new ArgumentException("共享显示器不存在", nameof(monitorId));
        _identity = identity; _desktop = desktop; _monitor = monitorId; _approve = approve;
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
    }
    private bool AllowAttempt(IPAddress ip)
    {
        var now = Environment.TickCount64;
        if (now - _window >= 60000) { _attempts.Clear(); _globalAttempts = 0; _window = now; }
        if (++_globalAttempts > 30) return false;
        var old = _attempts.GetValueOrDefault(ip);
        var next = now - old.Since >= 60000 ? (now, 1) : (old.Since, old.Count + 1);
        _attempts[ip] = next;
        return next.Item2 <= 5;
    }
    private async Task AcceptLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                var ip = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
                if ((!AllowPublic && !TalosWire.IsLan(ip)) || !AllowAttempt(ip) || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                { tcp.Dispose(); continue; }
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
    private async Task<bool> Approve(string address, string fingerprint, TalosMode mode, CancellationToken token)
    {
        int revision;
        lock (_state) revision = _revision;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var allowed = await _approve(new(address, fingerprint, mode), timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        lock (_state)
        {
            if (!allowed || revision != _revision || token.IsCancellationRequested) return false;
            _permission.Set(mode);
            return true;
        }
    }
    private async Task Serve(TcpClient tcp, IPAddress ip)
    {
        using (tcp)
        using (var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            var token = sessionStop.Token;
            lock (_state) _sessionStop = sessionStop;
            ModeChanged?.Invoke(TalosMode.View);
            Task frames = Task.CompletedTask;
            Task heartbeat = Task.CompletedTask;
            using var window = new TalosFrameWindow();
            try
            {
                tcp.NoDelay = true;
                using var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => TalosIdentity.ValidCertificate(cert));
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
                using var wire = new TalosWire(tls, TalosWire.NegotiatedVersion(tls.NegotiatedApplicationProtocol));
                var nonce = RandomNumberGenerator.GetBytes(32);
                await wire.Send(TalosPacket.Challenge, nonce, token).ConfigureAwait(false);
                var auth = await wire.Read(token).ConfigureAwait(false);
                if (auth.Type != TalosPacket.Authenticate || auth.Data.Length != 33) throw new AuthenticationException("认证消息非法");
                var mode = TalosWire.Mode(auth.Data[0]);
                var verify = VerifyCode;
                var expected = TalosWire.Proof(verify, nonce, mode, fingerprint, Fingerprint, wire.Version);
                if (!CryptographicOperations.FixedTimeEquals(expected, auth.Data.AsSpan(1)))
                    throw new AuthenticationException("验证码错误");
                ConsumeVerifyCode(verify);
                if (!await Approve(ip.ToString(), fingerprint, mode, token).ConfigureAwait(false))
                    throw new AuthenticationException("协助方未同意连接");
                lock (_state) { _wire = wire; _sessionStop = sessionStop; _refresh = 1; }
                await NotifyPermission(wire, token).ConfigureAwait(false);
                TalosCapabilities? peerCapabilities = null;
                if (wire.Version == 2)
                {
                    var monitor = _desktop.Monitors.First(m => m.Id == _monitor);
                    var ratio = Math.Min(1, Math.Min(1920d / monitor.Width, 1080d / monitor.Height));
                    var w = Math.Max(1, (int)(monitor.Width * ratio)); var h = Math.Max(1, (int)(monitor.Height * ratio));
                    ITalosVideoEncoder? candidate = null; var note = "编码器不可用";
                    try { if (((w | h) & 1) == 0) candidate = PlatformServices.TalosVideo?.TryCreateEncoder(w, h, _qualityLimits.FramesPerSecond, _qualityLimits.InitialBitrate, out note); }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException) { note = ex.Message; }
                    using var encoder = candidate;
                    CodecFallbackReason = encoder is null ? note : "";
                    await wire.Send(TalosPacket.Capabilities, new TalosCapabilities((byte)(encoder is null ? 1 : 3), 1, FramesPerSecond: _qualityLimits.FramesPerSecond).Pack(), token).ConfigureAwait(false);
                    using var capabilityTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    capabilityTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                    var capabilityPacket = await wire.Read(capabilityTimeout.Token).ConfigureAwait(false);
                    if (capabilityPacket.Type != TalosPacket.Capabilities) throw new InvalidDataException("缺少 TalosLink 能力消息");
                    peerCapabilities = TalosCapabilities.Parse(capabilityPacket.Data);
                    if (peerCapabilities.Width < w || peerCapabilities.Height < h) throw new InvalidDataException("对方不支持共享画幅");
                    if (encoder is null) peerCapabilities = peerCapabilities with { DecodeCodecs = 1 };
                }
                Interlocked.Exchange(ref _videoFallback, 0);
                Status?.Invoke(mode == TalosMode.View ? "已连接：仅观看" : "已连接：远程操作");
                ModeChanged?.Invoke(mode);
                frames = CaptureLoop(wire, sessionStop, peerCapabilities, window);
                heartbeat = Heartbeat(wire, sessionStop);
                var inputWindow = Environment.TickCount64;
                var inputCount = 0;
                var textBytes = 0;
                var lastUpgrade = 0L;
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
                    if (packet.Type == TalosPacket.Ping) { if (packet.Data.Length != 0) throw new InvalidDataException(); continue; }
                    if (packet.Type == TalosPacket.Refresh) { if (packet.Data.Length != 0) throw new InvalidDataException(); Interlocked.Exchange(ref _refresh, 1); continue; }
                    if (wire.Version == 2 && packet.Type == TalosPacket.Acknowledge)
                    {
                        var ack = TalosAck.Parse(packet.Data);
                        if (window.Acknowledge(ack))
                        {
                            if (ack.Stage == 1) Interlocked.Increment(ref _diagnostics.Decoded);
                            else if (ack.Stage == 2) Interlocked.Increment(ref _diagnostics.Submitted);
                            else Interlocked.Exchange(ref _videoFallback, 1);
                        }
                        continue;
                    }
                    if (wire.Version == 2 && packet.Type == TalosPacket.KeyFrameRequest)
                    {
                        if (packet.Data.Length != 0) throw new InvalidDataException();
                        var now = Environment.TickCount64;
                        if (now - lastKeyFrameRequest >= 1000) { lastKeyFrameRequest = now; Interlocked.Exchange(ref _refresh, 1); }
                        continue;
                    }
                    if (packet.Type == TalosPacket.ModeRequest)
                    {
                        if (packet.Data.Length != 1) throw new InvalidDataException();
                        var requested = TalosWire.Mode(packet.Data[0]);
                        if (requested == TalosMode.View)
                            lock (_state) { ++_revision; _permission.Set(TalosMode.View); }
                        else if (Mode == TalosMode.View && (lastUpgrade == 0 || Environment.TickCount64 - lastUpgrade >= 30000))
                        {
                            lastUpgrade = Environment.TickCount64;
                            await Approve(ip.ToString(), fingerprint, requested, token).ConfigureAwait(false);
                        }
                        await NotifyPermission(wire, token).ConfigureAwait(false);
                        ModeChanged?.Invoke(Mode);
                        continue;
                    }
                    ProcessInput(packet.Type, packet.Data);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or InvalidOperationException or DecoderFallbackException)
            {
                if (!_stop.IsCancellationRequested) Status?.Invoke("连接结束：" + ex.Message);
            }
            finally
            {
                sessionStop.Cancel();
                lock (_state)
                {
                    _wire = null; _sessionStop = null; ++_revision;
                    _permission.Set(TalosMode.View);
                }
                try { await Task.WhenAll(frames, heartbeat).ConfigureAwait(false); } catch (OperationCanceledException) { }
                Volatile.Write(ref _busy, 0);
                ModeChanged?.Invoke(TalosMode.View);
                Status?.Invoke(_stop.IsCancellationRequested ? "协助已停止" : "协助已开启");
            }
        }
    }
    private void ProcessInput(TalosPacket type, byte[] data)
    {
        using var reader = TalosWire.Reader(data);
        var epoch = reader.ReadInt32();
        switch (type)
        {
            case TalosPacket.Key:
                var down = reader.ReadBoolean(); var keysym = reader.ReadInt32();
                TalosWire.End(reader);
                _permission.Execute(epoch, () => _desktop.Key(down, keysym)); break;
            case TalosPacket.Text:
                var text = TalosWire.ReadText(reader, 8192); TalosWire.End(reader);
                foreach (var rune in text.EnumerateRunes())
                    if (!_permission.Execute(epoch, () => _desktop.Text(rune.ToString()))) break;
                break;
            case TalosPacket.Pointer:
                var x = reader.ReadInt32(); var y = reader.ReadInt32(); var buttons = reader.ReadInt32(); TalosWire.End(reader);
                (int W, int H, int NativeW, int NativeH) size;
                lock (_state) size = _size;
                if (x < 0 || y < 0 || x >= size.W || y >= size.H || buttons is < 0 or > 7) throw new InvalidDataException("指针数据非法");
                _permission.Execute(epoch, () => _desktop.Pointer((int)((long)x * size.NativeW / size.W), (int)((long)y * size.NativeH / size.H), buttons)); break;
            case TalosPacket.Wheel:
                var delta = reader.ReadInt32(); var horizontal = reader.ReadBoolean(); TalosWire.End(reader);
                if (delta is < -1200 or > 1200) throw new InvalidDataException("滚轮数据非法");
                _permission.Execute(epoch, () => _desktop.Wheel(delta, horizontal)); break;
            case TalosPacket.Clipboard:
                var clip = TalosWire.ReadText(reader, 32768); TalosWire.End(reader);
                _permission.Execute(epoch, () => SetClipboardText?.Invoke(clip, epoch), clipboard: true); break;
            default: throw new InvalidDataException("客户端消息不允许");
        }
    }
    private Task NotifyPermission(TalosWire wire, CancellationToken token)
    {
        var snapshot = _permission.Snapshot;
        return wire.Send(TalosPacket.Permission, TalosWire.Pack(w =>
        { w.Write((byte)snapshot.Mode); w.Write(snapshot.Epoch); w.Write(snapshot.Clipboard); }), token);
    }
    private sealed record Captured(TalosCapture Native, long Timestamp);
    private async Task CaptureLoop(TalosWire wire, CancellationTokenSource stop, TalosCapabilities? peer, TalosFrameWindow window)
    {
        var frames = new TalosFrames(); string? previousClipboard = null;
        var rate = new TalosRateController(Math.Min(peer?.FramesPerSecond ?? 120, _qualityLimits.FramesPerSecond));
        Volatile.Write(ref _targetRate, rate.Rate);
        using var video = new TalosVideoSender(PlatformServices.TalosVideo, peer?.CanDecode(TalosCodec.H264) == true, rate.Rate, Quality);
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
                    var native = _desktop.Capture(_monitor);
                    _diagnostics.Measure("capture", started); Interlocked.Increment(ref _diagnostics.Captured);
                    if (!latest.Writer.TryWrite(new(native, started))) native.Dispose();
                    pacer.SetRate(rate.Rate, Stopwatch.GetTimestamp());
                    await TalosPacer.Wait(pacer.Deadline, stop.Token).ConfigureAwait(false);
                    pacer.Advance(Stopwatch.GetTimestamp());
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { if (!stop.IsCancellationRequested) Status?.Invoke("桌面协助中断：" + ex.Message); stop.Cancel(); }
            finally { latest.Writer.TryComplete(); }
        });
        var statisticsAt = Stopwatch.GetTimestamp(); var processingMax = 0d; var congested = false;
        try
        {
            while (await latest.Reader.WaitToReadAsync(stop.Token).ConfigureAwait(false))
            {
                var waitStarted = Stopwatch.GetTimestamp();
                using var reservation = wire.Version == 2 ? await window.Acquire(stop.Token).ConfigureAwait(false) : null;
                congested |= Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds > 1000d / rate.Rate;
                if (!latest.Reader.TryRead(out var captured)) continue;
                using var native = captured.Native;
                var started = Stopwatch.GetTimestamp();
                using var frame = TalosFrames.Scale(native, false);
                _diagnostics.Measure("conversion", started);
                lock (_state) _size = (frame.Width, frame.Height, native.Width, native.Height);
                if (peer is not null && (frame.Width > peer.Width || frame.Height > peer.Height)) throw new InvalidDataException("对方不支持共享画幅");
                started = Stopwatch.GetTimestamp();
                var force = Interlocked.Exchange(ref _refresh, 0) != 0;
                var encoded = wire.Version == 2 ? video.Encode(frame, (long)(captured.Timestamp * (1000000d / Stopwatch.Frequency)), force,
                    Interlocked.Exchange(ref _videoFallback, 0) != 0) : null;
                var bytes = wire.Version == 2 ? encoded?.Pack() : frames.Encode(frame, force);
                _diagnostics.Measure("encoding", started);
                if (video.FallbackReason.Length != 0) CodecFallbackReason = video.FallbackReason;
                ActiveCodec = video.Codec; EncoderBackend = video.EncoderBackend; TargetBitrate = video.TargetBitrate;
                if (bytes is not null)
                {
                    if (encoded is not null) reservation!.Commit(encoded.Generation, encoded.Sequence);
                    started = Stopwatch.GetTimestamp();
                    await wire.Send(TalosPacket.Frame, bytes, stop.Token).ConfigureAwait(false);
                    _diagnostics.Measure("send", started);
                    Interlocked.Increment(ref _diagnostics.Sent); Interlocked.Add(ref _diagnostics.Bytes, bytes.Length + 9);
                }
                var permission = _permission.Snapshot;
                if (permission.Mode == TalosMode.Control && permission.Clipboard)
                {
                    string? text = null;
                    _permission.Execute(permission.Epoch, () => text = GetClipboardText?.Invoke(), clipboard: true);
                    if (text is not null && text != previousClipboard && System.Text.Encoding.UTF8.GetByteCount(text) <= 32768)
                    {
                        previousClipboard = text;
                        await wire.Send(TalosPacket.Clipboard, TalosWire.Pack(w => { w.Write(permission.Epoch); TalosWire.Text(w, text); }), stop.Token).ConfigureAwait(false);
                    }
                }
                else previousClipboard = null;
                processingMax = Math.Max(processingMax, Stopwatch.GetElapsedTime(captured.Timestamp).TotalMilliseconds);
                if (Stopwatch.GetElapsedTime(statisticsAt).TotalSeconds >= 1)
                {
                    rate.Observe(processingMax, congested);
                    video.ObserveWindow(processingMax, congested, rate.Rate);
                    Volatile.Write(ref _targetRate, rate.Rate);
                    PerformanceUpdated?.Invoke(_diagnostics.Snapshot(window.Pending, rate.Rate));
                    statisticsAt = Stopwatch.GetTimestamp(); processingMax = 0; congested = false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { if (!stop.IsCancellationRequested) Status?.Invoke("桌面协助中断：" + ex.Message); stop.Cancel(); }
        finally
        {
            stop.Cancel(); await producer.ConfigureAwait(false);
            while (latest.Reader.TryRead(out var captured)) captured.Native.Dispose();
        }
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
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { stop.Cancel(); }
    }
    public void Downgrade()
    {
        lock (_state) { ++_revision; _permission.Set(TalosMode.View); }
        ModeChanged?.Invoke(TalosMode.View);
        NotifyCurrent();
    }
    public void SetClipboardEnabled(bool enabled)
    {
        _permission.EnableClipboard(enabled);
        NotifyCurrent();
    }
    private void NotifyCurrent()
    {
        lock (_state)
            if (_wire is { } wire && _sessionStop is { } stop) _ = SendNotification(wire, stop);
    }
    private async Task SendNotification(TalosWire wire, CancellationTokenSource stop)
    {
        try { await NotifyPermission(wire, stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { stop.Cancel(); }
    }
    public void Disconnect()
    {
        lock (_state) { ++_revision; _permission.Set(TalosMode.View); _sessionStop?.Cancel(); }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Stop(); Disconnect();
        try { await _acceptTask.ConfigureAwait(false); await _sessionTask.ConfigureAwait(false); }
        finally { _desktop.Dispose(); _stop.Dispose(); }
    }
}
