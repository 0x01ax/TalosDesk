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
    private readonly TalosDiagnostics _diagnostics = new();
    // 最近解码完成的帧时间戳（16 槽固定环）：仅在序号/世代均命中时用于评估呈现等待。
    private readonly long[] _decodedSequence = new long[16];
    private readonly int[] _decodedGeneration = new int[16];
    private readonly long[] _decodedTick = new long[16];
    private ITalosVideoDecoder? _decoder;
    private TalosCapabilities? _peerCapabilities;
    private int _decoderGeneration, _failedGeneration, _decoderWidth, _decoderHeight;
    private long _lastKeyFrameRequest = -1000, _lastSubmitted;
    // UDP 与 TLS 分片统一汇入有界队列；不得覆盖已排队的预测依赖帧。
    private readonly Channel<(TalosVideoFrame Video, bool Udp)> _videoQueue = Channel.CreateBounded<(TalosVideoFrame, bool)>(
        new BoundedChannelOptions(2) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly object _videoAdmission = new();
    private readonly HashSet<long> _queuedVideo = [];
    private Task _decodeLoop = Task.CompletedTask;
    private TalosUdpClientChannel? _udp;
    private int _videoGeneration, _waitingKeyFrame;
    private long _videoSequence;
    public int ProtocolVersion => _wire.Version;
    public bool HasIndependentCursor => true;
    public bool PreferLocalPointer => HasIndependentCursor && Mode == TalosMode.Control;
    private readonly TalosFrameChunkReader _frameChunks = new();
    private readonly TalosCursorCache _cursorCache = new();
    private int _cursorResyncPending;
    public event Action<RemoteCursorUpdate>? CursorUpdate;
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
    private TalosDesktopStatus _desktopStatus = new(TalosDesktopState.Recovering, 0, 0, "");
    private int _desktopEpoch;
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
    public TalosDesktopStatus DesktopStatus => Volatile.Read(ref _desktopStatus);
    public event Action<TalosDesktopStatus>? DesktopStatusChanged;
    public string Fingerprint { get; }
    /// <summary>最近一次异常断线的说明;正常关闭时为空。仅存内存,供界面遮罩显示。</summary>
    public string CloseReason { get; private set; } = "";
    /// <summary>本次已认证连接派生的会话续期凭据,供断线重连免重复输验证码使用。</summary>
    public string ResumeKey { get; private init; } = "";
    private TalosClient(TcpClient tcp, TalosWire wire, string fingerprint, TalosMode requestedMode, byte[] permission)
    {
        _tcp = tcp; _wire = wire; Fingerprint = fingerprint; _requestedMode = requestedMode; ApplyPermission(permission);
        // v5 对端不发送桌面状态：不存在等待恢复语义，直接视为就绪以免界面误报。
        if (wire.Version < 6) _desktopStatus = new TalosDesktopStatus(TalosDesktopState.Ready, 0, 0, "");
    }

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
        TalosIdentity identity, Func<string, CancellationToken, Task<bool>> verifyFingerprint, CancellationToken token, string? resumeKey)
    {
        TalosWire? wire = null;
        ITalosVideoDecoder? preparedDecoder = null;
        var timing = Stopwatch.StartNew();
        try
        {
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
                ApplicationProtocols = TalosWire.Protocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, connectTimeout.Token).ConfigureAwait(false);
            wire.Version = TalosWire.NegotiatedVersion(tls.NegotiatedApplicationProtocol);
            AppLog.Write($"[talos-timing] protocol=v{wire.Version} route={route} tls={timing.ElapsedMilliseconds}ms");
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
            var fallback = "";
            using var capabilityTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            capabilityTimeout.CancelAfter(TimeSpan.FromSeconds(8));
            var packet = await wire.Read(capabilityTimeout.Token).ConfigureAwait(false);
            if (packet.Type != TalosPacket.Capabilities) throw new InvalidDataException("缺少 TalosLink 能力消息");
            capabilities = TalosCapabilities.Parse(packet.Data, wire.Version);
            ITalosVideoDecoder? candidate = null; var note = "解码器不可用";
            var probeWidth = capabilities.Width;
            var probeHeight = capabilities.Height;
            try { candidate = PlatformServices.TalosVideo?.TryCreateDecoder(probeWidth, probeHeight, out note); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException) { note = ex.Message; }
            preparedDecoder = candidate;
            var decoder = candidate;
            if (decoder is null) fallback = note;
            var decodeCodecs = decoder is null ? (byte)1 : (byte)3;
            // 声明本端最大可解码画幅（7680×4320 在 MaxPixels 内），不能回抄当前显示器尺寸：
            // 否则远端显示器或分辨率一旦在握手后变化，就会被握手旧尺寸钳死。
            var reply = new TalosCapabilities(1, decodeCodecs, 7680, 4320, capabilities.FramesPerSecond);
            await wire.Send(TalosPacket.Capabilities, reply.Pack(wire.Version), capabilityTimeout.Token).ConfigureAwait(false);
            if (decoder is null) capabilities = capabilities with { EncodeCodecs = 1 };
            AppLog.Write($"[talos-timing] capabilities+decoder={timing.ElapsedMilliseconds}ms");
            return new(tcp, wire, fingerprint, mode, permission.Data)
            {
                Route = route, _peerCapabilities = capabilities, CodecFallbackReason = fallback, ResumeKey = TalosWire.ResumeKey(challenge.Data),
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
            _decodeLoop = Task.Run(DecodeLoop);
        }
        if (_cursorCache.Latest is { } cursor) CursorUpdate?.Invoke(cursor);
        Queue(TalosPacket.Refresh, []);
    }
    private async Task DecodeLoop()
    {
        try
        {
            await foreach (var (video, udp) in _videoQueue.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                try { ProcessVideo(video, udp); }
                finally { lock (_videoAdmission) _queuedVideo.Remove(video.Sequence); }
            }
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
                    case TalosPacket.Cursor:
                        ReceiveCursor(packet.Data);
                        break;
                    case TalosPacket.FrameChunk:
                        if (_frameChunks.Push(packet.Data) is { } complete)
                            EnqueueVideo(TalosVideoFrame.Parse(complete), false);
                        break;
                    case TalosPacket.UdpOffer when Route != TalosRoute.Relay:
                    {
                        if (!TalosUdpClientChannel.TryParseOffer(packet.Data, out var udpPort, out var udpSession, out var udpKey))
                            throw new InvalidDataException("UDP 通道参数非法");
                        var serverAddress = ((IPEndPoint)_tcp.Client.RemoteEndPoint!).Address;
                        var nextUdp = new TalosUdpClientChannel(serverAddress, udpPort, udpSession, udpKey,
                            video => EnqueueVideo(video, true));
                        var oldUdp = Interlocked.Exchange(ref _udp, nextUdp);
                        oldUdp?.Dispose();
                        break;
                    }
                    case TalosPacket.Permission: ApplyPermission(packet.Data); break;
                    case TalosPacket.DesktopState:
                        {
                            var status = TalosDesktopStatus.Parse(packet.Data);
                            if (status.Epoch != Volatile.Read(ref _desktopEpoch))
                            {
                                // 权限/桌面世代变化：工作进程可能已重启，光标序号与形状从 1 重新开始，先清缓存再接收新世代。
                                Volatile.Write(ref _desktopEpoch, status.Epoch);
                                _cursorCache.Reset();
                                Interlocked.Exchange(ref _cursorResyncPending, 0);
                            }
                            Volatile.Write(ref _desktopStatus, status);
                            try { DesktopStatusChanged?.Invoke(status); }
                            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 桌面状态通知异常：{ex.GetType().Name} {ex.Message}"); }
                            break;
                        }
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
                closeReason = ex switch
                {
                    InvalidDataException { Message: TalosWire.VersionMismatchMessage } => TalosWire.VersionMismatchMessage,
                    InvalidDataException or System.Text.DecoderFallbackException => "连接数据异常，会话已中断",
                    _ => "网络连接中断，请检查网络后重试"
                };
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
    private void EnqueueVideo(TalosVideoFrame video, bool udp)
    {
        lock (_videoAdmission)
        {
            // 新代次的帧序号从 1 重新开始（工作进程/编码器重建）：先按世代过滤，避免被旧代次的最后序号丢弃。
            var generation = Volatile.Read(ref _videoGeneration);
            if (video.Generation < generation) return;
            if (video.Generation == generation && video.Sequence <= Interlocked.Read(ref _videoSequence)) return;
            if (!_queuedVideo.Add(video.Sequence)) return;
            if (_videoQueue.Writer.TryWrite((video, udp))) return;
            _queuedVideo.Remove(video.Sequence);
        }
        // 不丢掉已经排队的依赖帧；异常过载时明确释放信用并请求新的干净基线。
        TryAcknowledge(video.Generation, video.Sequence, 5);
        RequestKeyFrameThrottled(80);
    }

    private void ReceiveCursor(byte[] data)
    {
        var update = _cursorCache.Accept(TalosCursorPacket.Parse(data));
        if (update is not null) { Interlocked.Exchange(ref _cursorResyncPending, 0); CursorUpdate?.Invoke(update); }
        else if (_cursorCache.NeedsShape && Interlocked.CompareExchange(ref _cursorResyncPending, 1, 0) == 0)
            Queue(TalosPacket.Refresh, []);
    }

    private async Task ClientHeartbeat()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(5000, _stop.Token).ConfigureAwait(false);
                // 心跳也走单一写者队列：绝不经 _wire 写锁抢跑输入/ACK。
                Queue(TalosPacket.Ping, []);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }
    private void RequestKeyFrameThrottled(int intervalMs)
    {
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref _lastKeyFrameRequest);
        if (now - previous >= intervalMs && Interlocked.CompareExchange(ref _lastKeyFrameRequest, now, previous) == previous)
            Queue(TalosPacket.KeyFrameRequest, []);
    }

    /// <summary>
    /// 视频帧处理（仅在 DecodeLoop 上串行调用）：宽松世代切换 + 跳号/待恢复时丢弃 P 帧防花屏，
    /// 关键帧到达立即恢复解码；ACK 进入单一写者队列，解码循环不等待网络写锁。
    /// </summary>
    private void ProcessVideo(TalosVideoFrame video, bool udp)
    {
        var stage = DecodeVideo(video, udp);
        TryAcknowledge(video.Generation, video.Sequence, stage);
    }

    private void TryAcknowledge(int generation, long sequence, byte stage)
    {
        // 饱和时静默丢弃：服务端窗口超时会释放信用并请求完整基线，不因此断开控制流。
        if (IsAlive) _output.TryAcknowledge(generation, sequence, stage, Stopwatch.GetTimestamp());
    }

    private byte DecodeVideo(TalosVideoFrame video, bool udp)
    {
        var started = Stopwatch.GetTimestamp();
        if (_peerCapabilities?.CanEncode(video.Codec) != true) return 5;
        if (video.Generation < _videoGeneration) return 5;
        var fresh = false;
        if (video.Generation > _videoGeneration)
        {
            if (!video.KeyFrame) { RequestKeyFrameThrottled(80); return 5; }
            fresh = true;
            Volatile.Write(ref _videoGeneration, video.Generation);
            _videoSequence = 0; _waitingKeyFrame = 0; _failedGeneration = 0;
            var prepared = _decoderGeneration == 0 && _decoder is not null
                && _decoderWidth == video.Width && _decoderHeight == video.Height;
            _decoderGeneration = prepared ? video.Generation : -1;
            _frames = new();
        }
        if (video.Sequence <= _videoSequence) return 5; // UDP 重传或 TCP/UDP 切换产生的重复帧
        if (!video.KeyFrame && (Volatile.Read(ref _waitingKeyFrame) != 0 || video.Sequence != _videoSequence + 1))
        {
            // 跳号或上一帧解码未出图：绝不把断链 P 帧喂给解码器，直接等 IDR。
            Volatile.Write(ref _waitingKeyFrame, 1);
            RequestKeyFrameThrottled(80);
            return 5;
        }
        RemoteFrame frame;
        if (video.Codec == TalosCodec.Bgra)
        {
            if (video.Payload.Length < 17 || video.KeyFrame != (video.Payload[8] == 1))
            { _waitingKeyFrame = 1; RequestKeyFrameThrottled(100); return 5; }
            try { frame = _frames.Decode(video.Payload); }
            catch (InvalidDataException) { _waitingKeyFrame = 1; RequestKeyFrameThrottled(100); return 5; }
            if (frame.ScreenWidth != video.Width || frame.ScreenHeight != video.Height)
            { _waitingKeyFrame = 1; RequestKeyFrameThrottled(100); return 5; }
        }
        else
        {
            if (_failedGeneration == video.Generation) return 5;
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
                RequestKeyFrameThrottled(200);
                return 4;
            }
            if (pixels is null || pixels.Length != video.Width * video.Height * 4)
            {
                // 单帧未输出或长度异常不判死整代，标记待关键帧恢复并节流请求 IDR。
                Volatile.Write(ref _waitingKeyFrame, 1);
                RequestKeyFrameThrottled(100);
                return 5;
            }
            frame = new RemoteFrame { Width = video.Width, Height = video.Height, ScreenWidth = video.Width, ScreenHeight = video.Height,
                Source = pixels, SourceStride = video.Width * 4, Resized = fresh || video.Width != Width || video.Height != Height };
        }
        _videoSequence = video.Sequence; Volatile.Write(ref _waitingKeyFrame, 0);
        if (VideoOverUdp != udp) { VideoOverUdp = udp; TransportChanged?.Invoke(); }
        StreamGeneration = video.Generation; FrameSequence = video.Sequence; ActiveCodec = video.Codec; LastCapturedMicroseconds = video.CapturedMicroseconds;
        _diagnostics.Measure("decoding", started); Interlocked.Increment(ref _diagnostics.Decoded);
        Width = frame.ScreenWidth; Height = frame.ScreenHeight;
        var slot = (int)(video.Sequence & 15);
        Volatile.Write(ref _decodedSequence[slot], video.Sequence);
        Volatile.Write(ref _decodedGeneration[slot], video.Generation);
        Volatile.Write(ref _decodedTick[slot], Stopwatch.GetTimestamp());
        started = Stopwatch.GetTimestamp(); Frame?.Invoke(frame); _diagnostics.Measure("receive-copy", started);
        return 1;
    }

    /// <summary>由 bitmap 提交方确认，不代表物理屏幕刷新。合并画面只确认实际提交的最新序号。</summary>
    public void FrameSubmitted(int generation, long sequence, long started)
    {
        if (!IsAlive || generation < 1 || sequence < 1 || sequence > FrameSequence) return;
        var previous = Interlocked.Read(ref _lastSubmitted);
        if (sequence <= previous || Interlocked.CompareExchange(ref _lastSubmitted, sequence, previous) != previous) return;
        Interlocked.Increment(ref _diagnostics.Submitted); _diagnostics.Measure("bitmap-submit", started);
        var slot = (int)(sequence & 15);
        var decoded = Volatile.Read(ref _decodedTick[slot]);
        if (decoded != 0 && Volatile.Read(ref _decodedSequence[slot]) == sequence
            && Volatile.Read(ref _decodedGeneration[slot]) == generation
            && Volatile.Read(ref _decodedTick[slot]) == decoded)
            _diagnostics.Measure("presentation-wait", decoded);
        TryAcknowledge(generation, sequence, 2);
    }
    public void RenderCallback() => Interlocked.Increment(ref _diagnostics.RenderCallbacks);
    private async Task SendLoop()
    {
        try
        {
            await foreach (var (type, data, enqueuedAt) in _output.ReadAllTimedAsync(_stop.Token).ConfigureAwait(false))
            {
                await _wire.Send(type, data, _stop.Token).ConfigureAwait(false);
                if (type == TalosPacket.Acknowledge) _diagnostics.Measure("ack-send", enqueuedAt);
                else if (type is TalosPacket.Key or TalosPacket.Text or TalosPacket.Pointer or TalosPacket.Wheel or TalosPacket.Clipboard)
                    _diagnostics.Measure("input-send", enqueuedAt);
            }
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
    private readonly object _resizeGate = new();
    private int _resizeWidth, _resizeHeight;
    public void Resize(int width, int height)
    {
        // v5/v6 对端不认识 Resize 包，静默跳过以免断连。
        if (_wire.Version < 7 || TalosDisplayModePlanner.NormalizeTarget(width, height) is not { } target || !IsAlive) return;
        lock (_resizeGate)
        {
            if (_resizeWidth == target.Width && _resizeHeight == target.Height) return;
            _resizeWidth = target.Width; _resizeHeight = target.Height;
        }
        Queue(TalosPacket.Resize, TalosWire.Pack(w => { w.Write(target.Width); w.Write(target.Height); }));
    }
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
