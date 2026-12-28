using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using TalosDesk.PlatformSupport;
using TalosDesk.TalosLink;

internal static class WindowsLiveCheck
{
    private static readonly WindowProc Callback = OnMessage;
    private static readonly StringBuilder Text = new();
    private static nint _window;
    private static int _keys, _clicks, _wheels;
    private static Exception? _failure;
    private static int _done;

    public static void Run()
    {
        // 只允许本次用户授权的目标，绝不能误在开发机执行输入测试。
        if (!OperatingSystem.IsWindows() || !NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.ToString() == "192.168.176.59"))
            throw new InvalidOperationException("原生输入测试仅允许在 192.168.176.59 执行");
        var cls = new WindowClass { Size = (uint)Marshal.SizeOf<WindowClass>(), Procedure = Callback,
            Instance = GetModuleHandle(null), ClassName = "TalosLinkLiveProbe", Background = 6 };
        if (RegisterClassEx(ref cls) == 0) throw new InvalidOperationException("测试窗口注册失败");
        _window = CreateWindowEx(0, cls.ClassName, "TalosLink 176.59 原生输入测试（不保存文件）", 0x10cf0000,
            100, 100, 640, 420, 0, 0, cls.Instance, 0);
        if (_window == 0) throw new InvalidOperationException("测试窗口创建失败");
        SetForegroundWindow(_window); SetFocus(_window);
        var task = Task.Run(async () =>
        {
            try { await Check(); }
            catch (Exception ex) { _failure = ex; }
            finally { Volatile.Write(ref _done, 1); PostMessage(_window, 0x10, 0, 0); }
        });
        while (GetMessage(out var message, 0, 0, 0) > 0) { TranslateMessage(ref message); DispatchMessage(ref message); }
        task.GetAwaiter().GetResult();
        if (_failure is not null) throw new InvalidOperationException("Windows 实测失败", _failure);
    }
    private static void FocusGuard()
    {
        if (GetForegroundWindow() != _window) throw new InvalidOperationException("测试窗口失去前台，停止输入以保护其它窗口");
    }
    private static async Task Check()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40)); var token = timeout.Token;
        await Task.Delay(500, token); FocusGuard();
        if (Enumerable.Range(1, 255).Any(Down)) throw new InvalidOperationException("桌面存在按下的键或鼠标按钮，停止测试");
        using var desktop = new GuardedDesktop(); using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        var approvals = 0; var clipboard = new List<string>();
        await using var server = new TalosServer(host, desktop, desktop.Monitors[0].Id,
            (_, _) => { Interlocked.Increment(ref approvals); return Task.FromResult(true); }, 0, IPAddress.Loopback);
        server.Status += Console.WriteLine;
        server.SetClipboardText = (text, _) => { lock (clipboard) clipboard.Add(text); };
        await using (var peer = await Peer.Connect(server, identity, TalosMode.View, token))
        {
            var frame = new TalosFrames().Decode(await peer.Read(TalosPacket.Frame));
            if (frame.PixelSource.Length != frame.ScreenWidth * frame.ScreenHeight * 4) throw new InvalidOperationException("捕屏长度错误");
            Console.WriteLine($"windows-native-frame={frame.ScreenWidth}x{frame.ScreenHeight} tls=PASS");
            GetWindowRect(_window, out var rect);
            var x = Math.Clamp(rect.Left + 80, 0, frame.ScreenWidth - 1); var y = Math.Clamp(rect.Top + 100, 0, frame.ScreenHeight - 1);
            var before = (Volatile.Read(ref _keys), Volatile.Read(ref _clicks), Volatile.Read(ref _wheels));
            FocusGuard(); await peer.Writes(peer.Epoch, x, y); await peer.Mode(TalosMode.View); await Task.Delay(100, token);
            if (before != (Volatile.Read(ref _keys), Volatile.Read(ref _clicks), Volatile.Read(ref _wheels)) || Text.Length != 0 || clipboard.Count != 0)
                throw new InvalidOperationException("观看模式执行了写入");
            Console.WriteLine("view-all-writes=REJECTED");
            await peer.Mode(TalosMode.Control);
            if (peer.CurrentMode != TalosMode.Control || approvals != 2) throw new InvalidOperationException("操作升级没有重新审批");
            FocusGuard(); await peer.Send(TalosPacket.Text, w => TalosWire.Text(w, "TalosLink中文123"));
            await Wait(() => { lock (Text) return Text.ToString() == "TalosLink中文123"; }, token);
            FocusGuard(); await peer.Key(true, 65); await peer.Key(false, 65);
            await peer.Pointer(x, y, 1); await peer.Pointer(x, y, 0);
            await peer.Send(TalosPacket.Wheel, w => { w.Write(120); w.Write(false); });
            await Wait(() => Volatile.Read(ref _keys) > before.Item1 && Volatile.Read(ref _clicks) > before.Item2 && Volatile.Read(ref _wheels) > before.Item3, token);
            Console.WriteLine("control-native-key-pointer-wheel=PASS unicode-text=PASS approvals=2");
            await peer.Send(TalosPacket.Clipboard, w => TalosWire.Text(w, "blocked"));
            server.SetClipboardEnabled(true); await peer.Permission();
            await peer.Send(TalosPacket.Clipboard, w => TalosWire.Text(w, "allowed"));
            await Wait(() => { lock (clipboard) return clipboard.Count == 1; }, token);
            server.SetClipboardEnabled(false); await peer.Permission();
            if (clipboard[0] != "allowed") throw new InvalidOperationException("剪贴板授权错误");
            Console.WriteLine("clipboard-protocol-opt-in=PASS system-clipboard=NOT-TOUCHED");
            FocusGuard(); await peer.Key(true, 0xffe3); await peer.Key(true, 66); await peer.Pointer(x, y, 1);
            await Wait(() => Down(0x11) && Down(0x42) && Down(1), token);
            var old = peer.Epoch; server.Downgrade(); await peer.Permission();
            await Wait(() => !Down(0x11) && !Down(0x42) && !Down(1), token);
            Console.WriteLine("downgrade-held-keys-and-button-release=PASS");
            await Task.Delay(100, token);
            before = (Volatile.Read(ref _keys), Volatile.Read(ref _clicks), Volatile.Read(ref _wheels));
            FocusGuard(); await peer.Writes(old, x, y); await peer.Mode(TalosMode.View); await Task.Delay(100, token);
            if (before != (Volatile.Read(ref _keys), Volatile.Read(ref _clicks), Volatile.Read(ref _wheels)) || clipboard.Count != 1)
                throw new InvalidOperationException("降权后旧权限执行写入");
            Console.WriteLine("downgrade-stale-writes=REJECTED");
        }
        await Wait(() => !server.HasPeer, token);
        await using (var peer = await Peer.Connect(server, identity, TalosMode.Control, token))
        {
            await peer.Read(TalosPacket.Frame); FocusGuard(); await peer.Key(true, 0xffe3);
            await Wait(() => Down(0x11), token);
        }
        await Wait(() => !server.HasPeer && !Down(0x11), token);
        if (approvals != 3) throw new InvalidOperationException("重连没有重新审批");
        Console.WriteLine("disconnect-key-release=PASS reconnect-approval=PASS windows-native-live=PASS");
        foreach (var quality in Enum.GetValues<TalosQuality>())
        {
            using var qualityDesktop = new GuardedDesktop();
            await using var qualityServer = new TalosServer(host, qualityDesktop, qualityDesktop.Monitors[0].Id,
                (_, _) => Task.FromResult(true), 0, IPAddress.Loopback, quality);
            using var client = await TalosClient.Connect(IPAddress.Loopback, qualityServer.Port, qualityServer.VerifyCode,
                TalosMode.View, identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), token);
            var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Frame += frame => received.TrySetResult(frame.PixelSource.Length == frame.ScreenWidth * frame.ScreenHeight * 4);
            client.RequestFullUpdate();
            if (!await received.Task.WaitAsync(token) || qualityServer.Performance.TargetFramesPerSecond > TalosQualityLimits.For(quality).FramesPerSecond)
                throw new InvalidOperationException("v2 质量档位原生画面验证失败");
            Console.WriteLine($"windows-native-v2-quality={quality} frame=PASS fps-limit={qualityServer.Performance.TargetFramesPerSecond}");
        }
    }
    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;
    private static async Task Wait(Func<bool> check, CancellationToken token)
    { while (!check()) await Task.Delay(20, token); }
    private static nint OnMessage(nint window, uint message, nuint w, nint l)
    {
        if (message == 0x100) Interlocked.Increment(ref _keys);
        if (message == 0x102 && w >= 32) { lock (Text) Text.Append((char)w); }
        if (message == 0x201) Interlocked.Increment(ref _clicks);
        if (message == 0x20a) Interlocked.Increment(ref _wheels);
        if (message == 0x10 && Volatile.Read(ref _done) == 0) return 0;
        if (message == 2) { PostQuitMessage(0); return 0; }
        return DefWindowProc(window, message, w, l);
    }
    private sealed class Peer(TcpClient tcp, TalosWire wire, CancellationToken token) : IAsyncDisposable
    {
        public int Epoch { get; private set; }
        public TalosMode CurrentMode { get; private set; }
        public static async Task<Peer> Connect(TalosServer server, TalosIdentity identity, TalosMode mode, CancellationToken token)
        {
            var tcp = new TcpClient { NoDelay = true };
            try
            {
                await tcp.ConnectAsync(IPAddress.Loopback, server.Port, token);
                var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => cert is not null && TalosIdentity.FingerprintOf(cert) == server.Fingerprint);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "TalosLink",
                    ClientCertificates = new X509CertificateCollection { identity.Certificate }, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, token);
                var wire = new TalosWire(tls); var peer = new Peer(tcp, wire, token);
                var nonce = await peer.Read(TalosPacket.Challenge);
                var proof = TalosWire.Proof(server.VerifyCode, nonce, mode, identity.Fingerprint, server.Fingerprint);
                await wire.Send(TalosPacket.Authenticate, [(byte)mode, ..proof], token); await peer.Permission(); return peer;
            }
            catch { tcp.Dispose(); throw; }
        }
        public async Task<byte[]> Read(TalosPacket type)
        { while (true) { var packet = await wire.Read(token); if (packet.Type == type) return packet.Data; } }
        public async Task Permission()
        {
            using var reader = TalosWire.Reader(await Read(TalosPacket.Permission));
            CurrentMode = TalosWire.Mode(reader.ReadByte()); Epoch = reader.ReadInt32(); reader.ReadBoolean(); TalosWire.End(reader);
        }
        public async Task Mode(TalosMode mode) { await wire.Send(TalosPacket.ModeRequest, [(byte)mode], token); await Permission(); }
        public Task Send(TalosPacket type, Action<BinaryWriter> action, int? epoch = null) => wire.Send(type,
            TalosWire.Pack(w => { w.Write(epoch ?? Epoch); action(w); }), token);
        public Task Key(bool down, int key) => Send(TalosPacket.Key, w => { w.Write(down); w.Write(key); });
        public Task Pointer(int x, int y, int buttons) => Send(TalosPacket.Pointer, w => { w.Write(x); w.Write(y); w.Write(buttons); });
        public async Task Writes(int epoch, int x, int y)
        {
            await Send(TalosPacket.Key, w => { w.Write(true); w.Write(65); }, epoch);
            await Send(TalosPacket.Text, w => TalosWire.Text(w, "blocked"), epoch);
            await Send(TalosPacket.Pointer, w => { w.Write(x); w.Write(y); w.Write(1); }, epoch);
            await Send(TalosPacket.Wheel, w => { w.Write(120); w.Write(false); }, epoch);
            await Send(TalosPacket.Clipboard, w => TalosWire.Text(w, "blocked"), epoch);
        }
        public ValueTask DisposeAsync() { wire.Dispose(); tcp.Dispose(); return ValueTask.CompletedTask; }
    }
    private sealed class GuardedDesktop : ITalosDesktop
    {
        private readonly WindowsTalosDesktop _inner = new();
        public IReadOnlyList<TalosMonitor> Monitors => _inner.Monitors;
        public TalosCapture Capture(string monitorId) => _inner.Capture(monitorId);
        public void Key(bool down, int keysym) { FocusGuard(); _inner.Key(down, keysym); }
        public void Text(string text) { FocusGuard(); _inner.Text(text); }
        public void Pointer(int x, int y, int buttons) { FocusGuard(); _inner.Pointer(x, y, buttons); }
        public void Wheel(int delta, bool horizontal) { FocusGuard(); _inner.Wheel(delta, horizontal); }
        public void ReleaseAll() => _inner.ReleaseAll();
        public void Dispose() => _inner.Dispose();
    }
    private delegate nint WindowProc(nint window, uint message, nuint w, nint l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass
    { public uint Size, Style; public WindowProc Procedure; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Background; public string? MenuName, ClassName; public nint SmallIcon; }
    [StructLayout(LayoutKind.Sequential)] private struct Message
    { public nint Window; public uint Value; public nuint W; public nint L; public uint Time; public int X, Y; public uint Private; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WindowClass cls);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint ex, string? cls, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint SetFocus(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")] private static extern nint DefWindowProc(nint window, uint message, nuint w, nint l);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool PostMessage(nint window, uint message, nuint w, nint l);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
}
