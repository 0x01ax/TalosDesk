using System.Net;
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
    private readonly Channel<(TalosPacket Type, byte[] Data)> _output = Channel.CreateBounded<(TalosPacket, byte[])>(64);
    private readonly TalosFrames _frames = new();
    private readonly object _permissionGate = new();
    private TalosMode _mode, _requestedMode;
    private int _epoch;
    private bool _clipboard;
    private int _started, _closed;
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
    private TalosClient(TcpClient tcp, TalosWire wire, string fingerprint, TalosMode requestedMode, byte[] permission)
    { _tcp = tcp; _wire = wire; Fingerprint = fingerprint; _requestedMode = requestedMode; ApplyPermission(permission); }

    /// <summary>先核验 TLS 设备指纹，再发送临时密码证明；发现消息从不替代信任核验。</summary>
    public static async Task<TalosClient> Connect(IPAddress address, int port, string password, TalosMode mode,
        TalosIdentity identity, Func<string, CancellationToken, Task<bool>> verifyFingerprint, CancellationToken token)
    {
        if (!TalosWire.IsLan(address)) throw new ArgumentException("TalosLink 仅允许局域网地址");
        if (mode is not (TalosMode.View or TalosMode.Control)) throw new ArgumentException("连接模式非法");
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var tcp = new TcpClient(address.AddressFamily) { NoDelay = true };
        TalosWire? wire = null;
        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            await tcp.ConnectAsync(address, port, connectTimeout.Token).ConfigureAwait(false);
            var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => TalosIdentity.ValidCertificate(cert));
            wire = new TalosWire(tls);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "TalosLink", ClientCertificates = new X509CertificateCollection { identity.Certificate },
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, connectTimeout.Token).ConfigureAwait(false);
            if (tls.RemoteCertificate is null) throw new AuthenticationException("共享方没有设备身份");
            var fingerprint = TalosIdentity.FingerprintOf(tls.RemoteCertificate);
            using var approvalTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            approvalTimeout.CancelAfter(TimeSpan.FromSeconds(25));
            if (!await verifyFingerprint(fingerprint, approvalTimeout.Token).WaitAsync(approvalTimeout.Token).ConfigureAwait(false))
                throw new AuthenticationException("设备指纹未确认");
            var challenge = await wire.Read(token).ConfigureAwait(false);
            if (challenge.Type != TalosPacket.Challenge || challenge.Data.Length != 32) throw new AuthenticationException("认证挑战非法");
            var proof = TalosWire.Proof(password, challenge.Data, mode, identity.Fingerprint, fingerprint);
            await wire.Send(TalosPacket.Authenticate, [(byte)mode, ..proof], token).ConfigureAwait(false);
            var permission = await wire.Read(token).ConfigureAwait(false);
            if (permission.Type != TalosPacket.Permission) throw new AuthenticationException("共享方未授权");
            return new(tcp, wire, fingerprint, mode, permission.Data);
        }
        catch { wire?.Dispose(); tcp.Dispose(); throw; }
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
        if (Interlocked.Exchange(ref _started, 1) == 0) _run = Run();
        Queue(TalosPacket.Refresh, []);
    }
    private async Task Run()
    {
        var sender = SendLoop(); var heartbeat = TalosServer.Heartbeat(_wire, _stop);
        var code = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var packet = await _wire.Read(_stop.Token).ConfigureAwait(false);
                switch (packet.Type)
                {
                    case TalosPacket.Frame:
                        var frame = _frames.Decode(packet.Data); Width = frame.ScreenWidth; Height = frame.ScreenHeight;
                        Frame?.Invoke(frame); break;
                    case TalosPacket.Permission: ApplyPermission(packet.Data); break;
                    case TalosPacket.Clipboard:
                        using (var reader = TalosWire.Reader(packet.Data))
                        {
                            var epoch = reader.ReadInt32(); var text = TalosWire.ReadText(reader, 32768); TalosWire.End(reader);
                            lock (_permissionGate)
                                if (_mode == TalosMode.Control && _clipboard && epoch == _epoch) ClipboardFromRemote?.Invoke(text, epoch);
                        }
                        break;
                    case TalosPacket.Ping: if (packet.Data.Length != 0) throw new InvalidDataException(); break;
                    case TalosPacket.Close: return;
                    default: throw new InvalidDataException("共享方消息不允许");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or InvalidOperationException or System.Text.DecoderFallbackException)
        { if (!_stop.IsCancellationRequested) { code = -1; Status?.Invoke("连接结束：" + ex.Message); } }
        finally
        {
            Interlocked.Exchange(ref _closed, 1); _stop.Cancel(); _output.Writer.TryComplete();
            _wire.Dispose(); _tcp.Dispose();
            try { await Task.WhenAll(sender, heartbeat).ConfigureAwait(false); } catch (OperationCanceledException) { }
            Closed?.Invoke(code);
        }
    }
    private async Task SendLoop()
    {
        try
        {
            await foreach (var packet in _output.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
                await _wire.Send(packet.Type, packet.Data, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { _stop.Cancel(); }
    }
    private void Queue(TalosPacket type, byte[] bytes)
    {
        if (IsAlive && !_output.Writer.TryWrite((type, bytes)))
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
    public void SendPointer(int x, int y, int buttons) => Input(TalosPacket.Pointer, w => { w.Write(x); w.Write(y); w.Write(buttons); });
    public void SendWheel(int x, int y, int buttons, int delta) => Wheel(delta, false);
    public void SendHWheel(int x, int y, int buttons, int delta) => Wheel(delta, true);
    private void Wheel(int delta, bool horizontal) => Input(TalosPacket.Wheel, w => { w.Write(Math.Clamp(delta, -1200, 1200)); w.Write(horizontal); });
    public void OfferClipboardText(string text)
    { if (System.Text.Encoding.UTF8.GetByteCount(text) <= 32768) Input(TalosPacket.Clipboard, w => TalosWire.Text(w, text), clipboard: true); }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _stop.Cancel(); _output.Writer.TryComplete(); _tcp.Dispose(); _wire.Dispose();
        // 接收循环负责完成清理；不在 UI 线程同步等待网络。
        _ = _run;
    }
}
