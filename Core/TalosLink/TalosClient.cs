using System.Diagnostics;
using System.Net;
using TalosDesk.Platform;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using TalosDesk.Remote;

namespace TalosDesk.TalosLink;

public sealed class TalosClient : IRemoteSession
{
    private readonly TcpClient _tcp;
    private readonly TalosWire _wire;
    private readonly CancellationTokenSource _stop = new();
    private readonly TalosOutputQueue _output = new();
    private TalosFrames _frames = new();
    private readonly TalosReceiveSequence _sequence = new();
    private readonly TalosDiagnostics _diagnostics = new();
    private ITalosVideoDecoder? _decoder;
    private TalosCapabilities? _peerCapabilities;
    private int _decoderGeneration, _failedGeneration, _decoderWidth, _decoderHeight;
    private long _lastKeyFrameRequest = -1000, _lastSubmitted;
    // v3：UDP 与 TCP 回退帧统一汇入有界解码队列，单 DecodeLoop 串行解码，TLS 收包循环永不被解码阻塞。
    private readonly Channel<(TalosVideoFrame Video, bool Udp)> _videoQueue = Channel.CreateBounded<(TalosVideoFrame, bool)>(
        new BoundedChannelOptions(2) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });
    private Task _decodeLoop = Task.CompletedTask;
    private TalosUdpClientChannel? _udp;
    private int _v3Generation, _waitingKeyFrame;
    private long _v3Sequence;
    public int ProtocolVersion => _wire.Version;
    public bool HasIndependentCursor { get; private init; }
    public bool PreferLocalPointer => HasIndependentCursor && Mode == TalosMode.Control;
    private readonly TalosFrameChunkReader _frameChunks = new();
    private long _cursorSequence;
    private RemotePointerShape _cursorShape = TalosCursorPacket.DefaultArrow;
    private RemotePointerState? _cursorState;
    public event Action<RemotePointerState>? Pointer;
    public event Action<int, int>? PointerPosition;
    public TalosRoute Route { get; private init; }
    public bool VideoOverUdp { get; private set; }
    public event Action? TransportChanged;
    public int StreamGeneration { get; private set; }
    public long FrameSequence { get; private set; }
    /// <summary>最近一次上抛画面帧头的服务端采集时间戳（服务端 Stopwatch 微秒时钟），供延迟测量对齐使用。</summary>
    public long LastCapturedMicroseconds { get; private set; }
    public TalosCodec ActiveCodec { get; private set; } = TalosCodec.Bgra;
    public TalosPerformance Performance => _diagnostics.Snapshot();
    public string CodecFallbackReason { get; private set; } = "";
    private readonly object _permissionGate = new();
    private TalosMode _mode, _requestedMode;
    private int _epoch;
    private bool _clipboard;
    private int _started, _closed, _localDispose;
    private Task _run = Task.CompletedTask;
    public bool IsAlive => Volatile.Read(ref _closed) == 0;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public TalosMode Mode { get { lock (_permissionGate) return _mode; } }
    public bool ClipboardEnabled { get { lock (_permissionGate) return _clipboard && _mode == TalosMode.Control; } }
    public event Action<RemoteFrame>? Frame;
    public event Action<string>? Status;
    public event Action<int>? Closed;
    public int PermissionVersion { get { lock (_permissionGate) return _epoch; } }
    public event Action<string, int>? ClipboardFromRemote;
    public event Action<TalosMode>? ModeChanged;
    public string Fingerprint { get; }
    /// <summary>最近一次异常断线的说明;正常关闭时为空。仅存内存,供界面遮罩显示。</summary>
    public string CloseReason { get; private set; } = "";
    /// <summary>本次已认证连接派生的会话续期凭据,供断线重连免重复输验证码使用。</summary>
    public string ResumeKey { get; private init; } = "";
    private TalosClient(TcpClient tcp, TalosWire wire, string fingerprint, TalosMode requestedMode, byte[] permission)
    { _tcp = tcp; _wire = wire; Fingerprint = fingerprint; _requestedMode = requestedMode; ApplyPermission(permission); }

    /// <summary>先由调用方核验 TLS 设备指纹(协助码派生比对或重连钉死原指纹),再用验证码或续期凭据发送认证证明。</summary>
    /// <param name="resumeKey">非空时作为会话续期凭据发送证明(替代短期验证码,凭据本身不上送);为空走常规验证码认证。</param>
    public static async Task<TalosClient> Connect(IPAddress address, int port, string verifyCode, TalosMode mode,
        TalosIdentity identity, Func<string, CancellationToken, Task<bool>> verifyFingerprint, CancellationToken token, string? resumeKey = null)
    {
        if (mode is not (TalosMode.View or TalosMode.Control)) throw new ArgumentException("连接模式非法");
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var tcp = await TalosConnector.Dial(address, port, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        return await Authenticate(tcp, null, verifyCode, mode, identity, verifyFingerprint, token, resumeKey).ConfigureAwait(false);
    }

    internal static async Task<TalosClient> Authenticate(TcpClient tcp, Stream? relay, string verifyCode, TalosMode mode,
        TalosIdentity identity, Func<string, CancellationToken, Task<bool>> verifyFingerprint, CancellationToken token, string? resumeKey,
        int maximumProtocolVersion = 4, TalosFeatures supportedFeatures = TalosFeatures.SeparateCursor)
    {
        TalosWire? wire = null;
        ITalosVideoDecoder? preparedDecoder = null;
        var timing = Stopwatch.StartNew();
        try
        {
            if (maximumProtocolVersion is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(maximumProtocolVersion));
            if (mode is not (TalosMode.View or TalosMode.Control)) throw new ArgumentException("连接模式非法");
            var route = relay is not null ? TalosRoute.Relay :
                TalosWire.IsLan(((IPEndPoint)tcp.Client.RemoteEndPoint!).Address) ? TalosRoute.Lan : TalosRoute.Wan;
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            var tls = new SslStream(relay ?? tcp.GetStream(), false, (_, cert, _, _) => TalosIdentity.ValidCertificate(cert));
            wire = new TalosWire(tls);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "TalosLink", ClientCertificates = new X509CertificateCollection { identity.Certificate },
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ApplicationProtocols = TalosWire.Protocols.Where(p => TalosWire.NegotiatedVersion(p) <= maximumProtocolVersion).ToList(),
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, connectTimeout.Token).ConfigureAwait(false);
            wire.Version = TalosWire.NegotiatedVersion(tls.NegotiatedApplicationProtocol);
            AppLog.Write($"[talos-timing] tls={timing.ElapsedMilliseconds}ms");
            timing.Restart();
            if (tls.RemoteCertificate is null) throw new AuthenticationException("协助方没有设备身份");
            var fingerprint = TalosIdentity.FingerprintOf(tls.RemoteCertificate);
            using var approvalTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            approvalTimeout.CancelAfter(TimeSpan.FromSeconds(25));
            if (!await verifyFingerprint(fingerprint, approvalTimeout.Token).WaitAsync(approvalTimeout.Token).ConfigureAwait(false))
                throw new AuthenticationException("设备指纹未确认");
            var challenge = await wire.Read(token).ConfigureAwait(false);
            if (challenge.Type != TalosPacket.Challenge || challenge.Data.Length != 32) throw new AuthenticationException("认证挑战非法");
            var proof = TalosWire.Proof(string.IsNullOrEmpty(resumeKey) ? verifyCode : resumeKey, challenge.Data, mode, identity.Fingerprint, fingerprint, wire.Version);
            await wire.Send(TalosPacket.Authenticate, [(byte)mode, ..proof], token).ConfigureAwait(false);
            var permission = await wire.Read(token).ConfigureAwait(false);
            if (permission.Type == TalosPacket.Close)
            {
                var reason = System.Text.Encoding.UTF8.GetString(permission.Data);
                throw new AuthenticationException(reason == "验证码错误" ? "验证码错误" : "协助方未授权");
            }
            if (permission.Type != TalosPacket.Permission) throw new AuthenticationException("协助方未授权");
            AppLog.Write($"[talos-timing] identity+auth={timing.ElapsedMilliseconds}ms");
            timing.Restart();
            TalosCapabilities? capabilities = null;
            var negotiatedFeatures = TalosFeatures.None;
            var fallback = "";
            if (wire.Version >= 2)
            {
                using var capabilityTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                capabilityTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                var packet = await wire.Read(capabilityTimeout.Token).ConfigureAwait(false);
                if (packet.Type != TalosPacket.Capabilities) throw new InvalidDataException("缺少 TalosLink 能力消息");
                capabilities = TalosCapabilities.Parse(packet.Data, wire.Version);
                ITalosVideoDecoder? candidate = null; var note = "解码器不可用";
                var probeWidth = wire.Version >= 3 ? capabilities.Width : 1920;
                var probeHeight = wire.Version >= 3 ? capabilities.Height : 1080;
                try { candidate = PlatformServices.TalosVideo?.TryCreateDecoder(probeWidth, probeHeight, out note); }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException) { note = ex.Message; }
                preparedDecoder = candidate;
                var decoder = candidate;
                if (decoder is null) fallback = note;
                var decodeCodecs = decoder is null ? (byte)1 : (byte)3;
                negotiatedFeatures = wire.Version >= 4 ? capabilities.Features & supportedFeatures : TalosFeatures.None;
                // 声明本端最大可解码画幅（7680×4320 在 MaxPixels 内），不能回抄当前显示器尺寸：
                // 否则远端显示器或分辨率一旦在握手后变化，就会被握手旧尺寸钳死。
                var reply = wire.Version >= 3
                    ? new TalosCapabilities(1, decodeCodecs, 7680, 4320, Math.Clamp(capabilities.FramesPerSecond, 1, 240),
                        negotiatedFeatures)
                    : new TalosCapabilities(1, decodeCodecs);
                await wire.Send(TalosPacket.Capabilities, reply.Pack(wire.Version), capabilityTimeout.Token).ConfigureAwait(false);
                if (decoder is null) capabilities = capabilities with { EncodeCodecs = 1 };
            }
            if (wire.Version < 3) { preparedDecoder?.Dispose(); preparedDecoder = null; }
            AppLog.Write($"[talos-timing] capabilities+decoder={timing.ElapsedMilliseconds}ms");
            return new(tcp, wire, fingerprint, mode, permission.Data)
            {
                Route = route, _peerCapabilities = capabilities, CodecFallbackReason = fallback, ResumeKey = TalosWire.ResumeKey(challenge.Data),
                HasIndependentCursor = negotiatedFeatures.HasFlag(TalosFeatures.SeparateCursor),
                _decoder = preparedDecoder, _decoderWidth = capabilities?.Width ?? 0, _decoderHeight = capabilities?.Height ?? 0
            };
        }
        catch { preparedDecoder?.Dispose(); wire?.Dispose(); tcp.Dispose(); throw; }
    }
    internal void ApplyPermission(byte[] data)
    {
        using var reader = TalosWire.Reader(data);
        var mode = TalosWire.Mode(reader.ReadByte()); var epoch = reader.ReadInt32(); var clipboard = reader.ReadBoolean(); TalosWire.End(reader);
        if (epoch < 1 || mode == TalosMode.View && clipboard) throw new InvalidDataException("权限消息非法");
        lock (_permissionGate)
        {
            if (epoch < _epoch) return;
            // 本地主动观看的意愿优先，迟到的操作授权不能恢复输入。
            if (_requestedMode == TalosMode.View) mode = TalosMode.View;
            _mode = mode; _epoch = epoch; _clipboard = clipboard && mode == TalosMode.Control;
        }
        ModeChanged?.Invoke(mode);
        Status?.Invoke(mode == TalosMode.View ? "已连接：仅观看" : "已连接：远程操作");
    }
    public void RequestFullUpdate()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _run = Run();
            if (_wire.Version >= 3) _decodeLoop = Task.Run(DecodeLoop);
        }
        Queue(TalosPacket.Refresh, []);
    }
    private async Task DecodeLoop()
    {
        try
        {
            await foreach (var (video, udp) in _videoQueue.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
                await ProcessV3Video(video, udp).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { AppLog.Write($"TalosLink 解码循环异常：{ex.GetType().Name} {ex.Message}"); _stop.Cancel(); }
    }
    private async Task Run()
    {
        var sender = SendLoop(); var heartbeat = ClientHeartbeat();
        var code = -1;
        var closeReason = "网络连接中断，请检查网络后重试";
        var peerClosed = false;
        try
        {
            while (!peerClosed && !_stop.IsCancellationRequested)
            {
                var packet = await _wire.Read(_stop.Token).ConfigureAwait(false);
                switch (packet.Type)
                {
                    case TalosPacket.Cursor when HasIndependentCursor:
                        ReceiveCursor(packet.Data);
                        break;
                    case TalosPacket.FrameChunk when _wire.Version >= 4:
                        if (_frameChunks.Push(packet.Data) is { } complete)
                            _videoQueue.Writer.TryWrite((TalosVideoFrame.Parse(complete), false));
                        break;
                    case TalosPacket.Frame:
                        if (_wire.Version >= 3) _videoQueue.Writer.TryWrite((TalosVideoFrame.Parse(packet.Data), false));
                        else await ReceiveFrame(packet.Data).ConfigureAwait(false);
                        break;
                    case TalosPacket.UdpOffer when _wire.Version >= 3 && Route != TalosRoute.Relay:
                    {
                        if (!TalosUdpClientChannel.TryParseOffer(packet.Data, out var udpPort, out var udpSession, out var udpKey))
                            throw new InvalidDataException("UDP 通道参数非法");
                        var serverAddress = ((IPEndPoint)_tcp.Client.RemoteEndPoint!).Address;
                        var nextUdp = new TalosUdpClientChannel(serverAddress, udpPort, udpSession, udpKey,
                            video => _videoQueue.Writer.TryWrite((video, true)));
                        var oldUdp = Interlocked.Exchange(ref _udp, nextUdp);
                        oldUdp?.Dispose();
                        break;
                    }
                    case TalosPacket.Permission: ApplyPermission(packet.Data); break;
                    case TalosPacket.Clipboard:
                        using (var reader = TalosWire.Reader(packet.Data))
                        {
                            var epoch = reader.ReadInt32(); var text = TalosWire.ReadText(reader, 32768); TalosWire.End(reader);
                            lock (_permissionGate)
                                if (_mode == TalosMode.Control && _clipboard && epoch == _epoch) ClipboardFromRemote?.Invoke(text, epoch);
                        }
                        break;
                    case TalosPacket.Ping: if (packet.Data.Length != 0) throw new InvalidDataException("心跳报文长度非法"); break;
                    case TalosPacket.Close: code = 0; closeReason = "对方结束了协助会话"; peerClosed = true; break;
                    default: throw new InvalidDataException("协助方消息不允许");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or InvalidOperationException or InvalidDataException or System.Text.DecoderFallbackException)
        {
            if (_localDispose == 0)
            {
                AppLog.Write($"TalosLink 客户端连接中断：{ex.GetType().Name} {ex.Message}");
                closeReason = ex is InvalidDataException or System.Text.DecoderFallbackException
                    ? "连接数据异常，会话已中断"
                    : "网络连接中断，请检查网络后重试";
            }
        }
        finally
        {
            // 子任务取消(发送/心跳失败)或 EOF 都不能静默吞掉:统一给出中文原因并保证 Closed 触发。
            Interlocked.Exchange(ref _closed, 1); _stop.Cancel(); _output.Complete();
            _videoQueue.Writer.TryComplete();
            Interlocked.Exchange(ref _udp, null)?.Dispose();
            // 先等解码循环退出（取消令牌会立即唤醒阻塞读），再释放解码器，杜绝并发释放崩溃。
            try { await _decodeLoop.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 解码收尾异常：{ex.Message}"); }
            try { _decoder?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 释放解码器失败：{ex.Message}"); }
            _decoder = null;
            _wire.Dispose(); _tcp.Dispose();
            if (_localDispose != 0) { code = 0; closeReason = ""; }
            CloseReason = closeReason;
            try { await Task.WhenAll(sender, heartbeat).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 子任务收尾异常：{ex.GetType().Name} {ex.Message}"); }
            if (closeReason.Length > 0) Status?.Invoke(Loc.T(closeReason));
            Closed?.Invoke(code);
        }
    }
    private void ReceiveCursor(byte[] data)
    {
        var packet = TalosCursorPacket.Parse(data);
        if (packet.Sequence <= _cursorSequence) return;
        _cursorSequence = packet.Sequence;
        if (packet.ShapeChanged) _cursorShape = packet.Cursor.Shape ?? TalosCursorPacket.DefaultArrow;
        var state = new RemotePointerState(_cursorShape, packet.Cursor.Visible, packet.Cursor.DesktopWidth, packet.Cursor.DesktopHeight,
            packet.Cursor.OutsideSharedDesktop);
        if (state != _cursorState)
        {
            _cursorState = state;
            Pointer?.Invoke(state);
        }
        PointerPosition?.Invoke(packet.Cursor.X, packet.Cursor.Y);
    }

    private async Task ClientHeartbeat()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(5000, _stop.Token).ConfigureAwait(false);
                await _wire.Send(TalosPacket.Ping, [], _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        { AppLog.Write($"TalosLink 心跳发送失败：{ex.GetType().Name} {ex.Message}"); _stop.Cancel(); }
    }
    private async Task ReceiveFrame(byte[] data)
    {
        var started = Stopwatch.GetTimestamp();
        TalosVideoFrame? video = null; RemoteFrame frame;
        if (_wire.Version == 1) frame = _frames.Decode(data);
        else
        {
            video = TalosVideoFrame.Parse(data);
            if (_peerCapabilities?.CanEncode(video.Codec) != true) throw new InvalidDataException("未协商的视频编码");
            if (!_sequence.Accept(video)) return;
            var fresh = _decoderGeneration != video.Generation;
            if (fresh)
            {
                _frames = new(); _decoder?.Dispose(); _decoder = null; _decoderGeneration = video.Generation;
            }
            if (video.Codec == TalosCodec.Bgra)
            {
                if (video.Payload.Length < 17 || video.KeyFrame != (video.Payload[8] == 1)) throw new InvalidDataException("无损帧基线标识非法");
                frame = _frames.Decode(video.Payload);
                if (frame.ScreenWidth != video.Width || frame.ScreenHeight != video.Height) throw new InvalidDataException("帧头与无损画幅不符");
            }
            else
            {
                // 已确认不可用的世代只回一次 stage 4，后续同代帧直接跳过并用 stage 5 释放窗口信用。
                if (_failedGeneration == video.Generation)
                {
                    await _wire.Send(TalosPacket.Acknowledge, new TalosAck(video.Generation, video.Sequence, 5).Pack(), _stop.Token).ConfigureAwait(false);
                    return;
                }
                byte[]? pixels = null;
                try
                {
                    if (fresh)
                    {
                        _decoder = PlatformServices.TalosVideo?.TryCreateDecoder(video.Width, video.Height, out _);
                        AppLog.Write($"TalosLink 创建 H.264 解码器 {video.Width}×{video.Height}：{(_decoder is not null ? "就绪" : "不可用")}（代次 {video.Generation}）");
                    }
                    if (_decoder is null) throw new InvalidOperationException("H.264 解码器不可用");
                    pixels = _decoder.Decode(video.Payload, video.CapturedMicroseconds);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    _failedGeneration = video.Generation; CodecFallbackReason = ex.Message;
                    AppLog.Write($"TalosLink H.264 解码失败回退无损：{ex.GetType().Name} {ex.Message}");
                    await _wire.Send(TalosPacket.Acknowledge, new TalosAck(video.Generation, video.Sequence, 4).Pack(), _stop.Token).ConfigureAwait(false);
                    if (Environment.TickCount64 - _lastKeyFrameRequest >= 1000)
                    { _lastKeyFrameRequest = Environment.TickCount64; Queue(TalosPacket.KeyFrameRequest, []); }
                    return;
                }
                if (pixels is null)
                {
                    // 200ms 未出帧/输入未就绪属瞬态：不判整代失败，仅释放信用并节流请求关键帧，下一帧继续解码。
                    await _wire.Send(TalosPacket.Acknowledge, new TalosAck(video.Generation, video.Sequence, 5).Pack(), _stop.Token).ConfigureAwait(false);
                    if (Environment.TickCount64 - _lastKeyFrameRequest >= 500)
                    { _lastKeyFrameRequest = Environment.TickCount64; Queue(TalosPacket.KeyFrameRequest, []); }
                    return;
                }
                if (pixels.Length != video.Width * video.Height * 4)
                {
                    _failedGeneration = video.Generation; CodecFallbackReason = "H.264 解码画幅长度不符";
                    AppLog.Write($"TalosLink H.264 解码失败回退无损：{CodecFallbackReason}");
                    await _wire.Send(TalosPacket.Acknowledge, new TalosAck(video.Generation, video.Sequence, 4).Pack(), _stop.Token).ConfigureAwait(false);
                    return;
                }
                frame = new RemoteFrame { Width = video.Width, Height = video.Height, ScreenWidth = video.Width, ScreenHeight = video.Height,
                    Source = pixels, SourceStride = video.Width * 4, Resized = fresh };
            }
            StreamGeneration = video.Generation; FrameSequence = video.Sequence; ActiveCodec = video.Codec; LastCapturedMicroseconds = video.CapturedMicroseconds;
        }
        _diagnostics.Measure("decoding", started); Interlocked.Increment(ref _diagnostics.Decoded);
        Width = frame.ScreenWidth; Height = frame.ScreenHeight;
        started = Stopwatch.GetTimestamp(); Frame?.Invoke(frame); _diagnostics.Measure("receive-copy", started);
        if (video is not null) await _wire.Send(TalosPacket.Acknowledge, new TalosAck(video.Generation, video.Sequence, 1).Pack(), _stop.Token).ConfigureAwait(false);
    }
    private void RequestKeyFrameThrottled(int intervalMs)
    {
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref _lastKeyFrameRequest);
        if (now - previous >= intervalMs && Interlocked.CompareExchange(ref _lastKeyFrameRequest, now, previous) == previous)
            Queue(TalosPacket.KeyFrameRequest, []);
    }

    /// <summary>
    /// v3 视频帧处理（仅在 DecodeLoop 上串行调用）：宽松世代切换 + 跳号/待恢复时丢弃 P 帧防花屏，
    /// 关键帧到达立即恢复解码；ACK 走 _wire 直发不挤占输入 FIFO。
    /// </summary>
    private async Task ProcessV3Video(TalosVideoFrame video, bool udp)
    {
        var started = Stopwatch.GetTimestamp();
        if (_peerCapabilities?.CanEncode(video.Codec) != true) return;
        if (video.Generation < _v3Generation) return;
        var fresh = false;
        if (video.Generation > _v3Generation)
        {
            if (!video.KeyFrame) { RequestKeyFrameThrottled(80); return; }
            fresh = true;
            _v3Generation = video.Generation; _v3Sequence = 0; _waitingKeyFrame = 0; _failedGeneration = 0;
            var prepared = _decoderGeneration == 0 && _decoder is not null
                && _decoderWidth == video.Width && _decoderHeight == video.Height;
            _decoderGeneration = prepared ? video.Generation : -1;
            _frames = new();
        }
        if (video.Sequence <= _v3Sequence) return; // UDP 重传或 TCP/UDP 切换产生的重复帧
        if (!video.KeyFrame && (Volatile.Read(ref _waitingKeyFrame) != 0 || video.Sequence != _v3Sequence + 1))
        {
            // 跳号或上一帧解码未出图：绝不把断链 P 帧喂给解码器，直接等 IDR。
            Volatile.Write(ref _waitingKeyFrame, 1);
            RequestKeyFrameThrottled(80);
            return;
        }
        RemoteFrame frame;
        if (video.Codec == TalosCodec.Bgra)
        {
            if (video.Payload.Length < 17 || video.KeyFrame != (video.Payload[8] == 1)) return;
            try { frame = _frames.Decode(video.Payload); }
            catch (InvalidDataException) { _waitingKeyFrame = 1; RequestKeyFrameThrottled(100); return; }
            if (frame.ScreenWidth != video.Width || frame.ScreenHeight != video.Height) return;
        }
        else
        {
            if (_failedGeneration == video.Generation) return;
            var needDecoder = _decoder is null || _decoderGeneration != video.Generation
                || _decoderWidth != video.Width || _decoderHeight != video.Height;
            byte[]? pixels;
            try
            {
                if (needDecoder)
                {
                    _decoder?.Dispose(); _decoder = null;
                    _decoder = PlatformServices.TalosVideo?.TryCreateDecoder(video.Width, video.Height, out _);
                    _decoderGeneration = video.Generation; _decoderWidth = video.Width; _decoderHeight = video.Height;
                    AppLog.Write($"TalosLink 创建 H.264 解码器 {video.Width}×{video.Height}：{(_decoder is not null ? "就绪" : "不可用")}（代次 {video.Generation}）");
                }
                if (_decoder is null) throw new InvalidOperationException("H.264 解码器不可用");
                pixels = _decoder.Decode(video.Payload, video.CapturedMicroseconds);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                _failedGeneration = video.Generation; CodecFallbackReason = ex.Message;
                AppLog.Write($"TalosLink H.264 解码失败回退无损：{ex.GetType().Name} {ex.Message}");
                Volatile.Write(ref _waitingKeyFrame, 1);
                try { await _wire.Send(TalosPacket.Acknowledge, new TalosAck(video.Generation, video.Sequence, 4).Pack(), _stop.Token).ConfigureAwait(false); } catch { }
                RequestKeyFrameThrottled(200);
                return;
            }
            if (pixels is null || pixels.Length != video.Width * video.Height * 4)
            {
                // 单帧未输出或长度异常不判死整代，标记待关键帧恢复并节流请求 IDR。
                Volatile.Write(ref _waitingKeyFrame, 1);
                RequestKeyFrameThrottled(100);
                return;
            }
            frame = new RemoteFrame { Width = video.Width, Height = video.Height, ScreenWidth = video.Width, ScreenHeight = video.Height,
                Source = pixels, SourceStride = video.Width * 4, Resized = fresh || video.Width != Width || video.Height != Height };
        }
        _v3Sequence = video.Sequence; Volatile.Write(ref _waitingKeyFrame, 0);
        if (VideoOverUdp != udp) { VideoOverUdp = udp; TransportChanged?.Invoke(); }
        StreamGeneration = video.Generation; FrameSequence = video.Sequence; ActiveCodec = video.Codec; LastCapturedMicroseconds = video.CapturedMicroseconds;
        _diagnostics.Measure("decoding", started); Interlocked.Increment(ref _diagnostics.Decoded);
        Width = frame.ScreenWidth; Height = frame.ScreenHeight;
        started = Stopwatch.GetTimestamp(); Frame?.Invoke(frame); _diagnostics.Measure("receive-copy", started);
        try { await _wire.Send(TalosPacket.Acknowledge, new TalosAck(video.Generation, video.Sequence, 1).Pack(), _stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>由 bitmap 提交方确认，不代表物理屏幕刷新。合并画面只确认实际提交的最新序号。</summary>
    public void FrameSubmitted(int generation, long sequence, long started)
    {
        if (!IsAlive || _wire.Version < 2 || generation < 1 || sequence < 1 || sequence > FrameSequence) return;
        var previous = Interlocked.Read(ref _lastSubmitted);
        if (sequence <= previous || Interlocked.CompareExchange(ref _lastSubmitted, sequence, previous) != previous) return;
        Interlocked.Increment(ref _diagnostics.Submitted); _diagnostics.Measure("bitmap-submit", started);
        Queue(TalosPacket.Acknowledge, new TalosAck(generation, sequence, 2).Pack());
    }
    public void RenderCallback() => Interlocked.Increment(ref _diagnostics.RenderCallbacks);
    private async Task SendLoop()
    {
        try
        {
            await foreach (var packet in _output.ReadAllAsync(_stop.Token).ConfigureAwait(false))
                await _wire.Send(packet.Type, packet.Data, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        { AppLog.Write($"TalosLink 发送循环失败：{ex.GetType().Name} {ex.Message}"); _stop.Cancel(); }
    }
    private void Queue(TalosPacket type, byte[] bytes)
    {
        if (IsAlive && !_output.TryWrite(type, bytes))
        {
            // 不能丢掉抬键：队列饱和时断开，受控端会释放全部输入。
            _stop.Cancel(); _tcp.Dispose();
        }
    }
    private void Input(TalosPacket type, Action<BinaryWriter> action, bool clipboard = false)
    {
        lock (_permissionGate)
        {
            if (!IsAlive || _mode != TalosMode.Control || clipboard && !_clipboard) return;
            Queue(type, TalosWire.Pack(w => { w.Write(_epoch); action(w); }));
        }
    }
    public void RequestMode(TalosMode mode)
    {
        if (mode is not (TalosMode.View or TalosMode.Control)) throw new ArgumentException("连接模式非法");
        // 主动降权立即停发输入；升级仍等待受控端 Permission。
        lock (_permissionGate)
        {
            _requestedMode = mode;
            if (mode == TalosMode.View) { _mode = mode; _clipboard = false; }
            Queue(TalosPacket.ModeRequest, [(byte)mode]);
        }
        if (mode == TalosMode.View) ModeChanged?.Invoke(mode);
    }
    public void Resize(int width, int height) { }
    public void SendKey(bool down, int keysym) => Input(TalosPacket.Key, w => { w.Write(down); w.Write(keysym); });
    public void SendText(string text)
    { if (System.Text.Encoding.UTF8.GetByteCount(text) <= 8192) Input(TalosPacket.Text, w => TalosWire.Text(w, text)); }
    public void SendPointer(int x, int y, int buttons)
    {
        lock (_permissionGate)
        {
            if (!IsAlive || _mode != TalosMode.Control) return;
            if (!_output.TryPointer(_epoch, x, y, buttons))
            { _stop.Cancel(); _tcp.Dispose(); }
        }
    }
    public void SendWheel(int x, int y, int buttons, int delta)
    { lock (_permissionGate) { SendPointer(x, y, buttons); Wheel(delta, false); } }
    public void SendHWheel(int x, int y, int buttons, int delta)
    { lock (_permissionGate) { SendPointer(x, y, buttons); Wheel(delta, true); } }
    private void Wheel(int delta, bool horizontal) => Input(TalosPacket.Wheel, w => { w.Write(Math.Clamp(delta, -1200, 1200)); w.Write(horizontal); });
    public void OfferClipboardText(string text)
    { if (System.Text.Encoding.UTF8.GetByteCount(text) <= 32768) Input(TalosPacket.Clipboard, w => TalosWire.Text(w, text), clipboard: true); }
    public void Dispose()
    {
        Interlocked.Exchange(ref _localDispose, 1);
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _stop.Cancel(); _output.Complete(); Interlocked.Exchange(ref _udp, null)?.Dispose(); _tcp.Dispose(); _wire.Dispose();
        if (Volatile.Read(ref _started) == 0) Interlocked.Exchange(ref _decoder, null)?.Dispose();
        // 接收循环负责完成清理；不在 UI 线程同步等待网络。
        _ = _run;
    }
}
