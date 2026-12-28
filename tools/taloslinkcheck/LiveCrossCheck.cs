using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TalosDesk;
using TalosDesk.Platform;
using TalosDesk.PlatformSupport;
using TalosDesk.TalosLink;

/// <summary>
/// 跨真机实测探针（禁止用 127.0.0.1 替代验收）：
/// --serve 在真实网卡 IP 上共享本机桌面；--connect 从另一台真机连接并记录编解码/代次/帧间隔指标、保存远端画面 PNG、验证续期；
/// --motion-window 在本机真实桌面打开大窗口持续绘制运动色块，为 H.264 切换提供足够的画面变化覆盖率。
/// </summary>
internal static class LiveCrossCheck
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public static async Task Run(string[] args)
    {
        var options = Parse(args.Skip(1));
        switch (args[0])
        {
            case "--serve": await Serve(options); break;
            case "--connect": await Connect(options); break;
            case "--motion-window": MotionWindow(options); break;
            default: throw new ArgumentException("未知跨机模式 " + args[0]);
        }
    }

    private static Dictionary<string, string> Parse(IEnumerable<string> args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var iterator = args.GetEnumerator();
        while (iterator.MoveNext())
        {
            var key = iterator.Current.TrimStart('-');
            var value = iterator.MoveNext() ? iterator.Current : "true";
            result[key] = value;
        }
        return result;
    }

    private static string Get(Dictionary<string, string> options, string key, string fallback = "") =>
        options.TryGetValue(key, out var value) ? value : fallback;

    private static string Require(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) && value.Length > 0 ? value : throw new ArgumentException("缺少 --" + key);

    private static void Emit(string eventName, object payload)
    {
        Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object?> { ["event"] = eventName, ["time"] = DateTime.Now.ToString("HH:mm:ss.fff"), ["data"] = payload }, JsonOptions));
    }

    private static ITalosDesktop CreateDesktop() =>
#if TALOS_WINDOWS
        new WindowsTalosDesktop();
#else
        new LinuxTalosDesktop();
#endif

    private static async Task Serve(Dictionary<string, string> options)
    {
        var logPath = Get(options, "log", Path.Combine(Path.GetTempPath(), "taloslink-live-serve.log"));
        AppLog.Redirect(logPath);
        PlatformServices.TalosVideo =
#if TALOS_WINDOWS
            new WindowsTalosVideo();
#else
            new LinuxTalosVideo();
#endif
        var bind = IPAddress.Parse(Require(options, "bind"));
        var port = int.Parse(Get(options, "port", "36971"), CultureInfo.InvariantCulture);
        var seconds = int.Parse(Get(options, "seconds", "180"), CultureInfo.InvariantCulture);
        var rotate = Get(options, "rotate", "false") == "true";
        var verify = Get(options, "verify");
        using var identity = TalosIdentity.Create();
        using var desktop = CreateDesktop();
        var approvals = 0;
        var peerInfo = "";
        await using var server = new TalosServer(identity, desktop, desktop.Monitors[0].Id,
            (request, _) => { Interlocked.Increment(ref approvals); peerInfo = $"{request.Address}/{request.Mode}"; return Task.FromResult(true); },
            port, bind, TalosQuality.Auto, allowPublic: false, string.IsNullOrEmpty(verify) ? null : verify, rotate);
        server.Status += status => Emit("server-status", new { status });
        Emit("ready", new { port = server.Port, bind = bind.ToString(), assistCode = server.AssistCode, verify = server.VerifyCode, fingerprint = server.Fingerprint, desktop = desktop.Monitors[0] });
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000).ConfigureAwait(false);
            var perf = server.Performance;
            perf.Stages.TryGetValue("encoding", out var encoding);
            perf.Stages.TryGetValue("send", out var send);
            Emit("server", new
            {
                server.Connected, server.HasPeer, mode = server.Mode.ToString(), codec = server.ActiveCodec.ToString(),
                encoder = server.EncoderBackend, server.TargetBitrate, fallback = server.CodecFallbackReason,
                perf.Captured, perf.Sent, perf.Decoded, perf.Submitted, perf.PendingFrames, targetFps = perf.TargetFramesPerSecond,
                encodeP50 = encoding?.P50Milliseconds ?? 0, encodeP95 = encoding?.P95Milliseconds ?? 0,
                sendP50 = send?.P50Milliseconds ?? 0, sendP95 = send?.P95Milliseconds ?? 0,
                approvals, peerInfo, verify = server.VerifyCode,
            });
        }
        AppLog.Shutdown();
    }

    private static async Task Connect(Dictionary<string, string> options)
    {
        var logPath = Get(options, "log", Path.Combine(Path.GetTempPath(), "taloslink-live-connect.log"));
        AppLog.Redirect(logPath);
        PlatformServices.TalosVideo =
#if TALOS_WINDOWS
            new WindowsTalosVideo();
#else
            new LinuxTalosVideo();
#endif
        var host = IPAddress.Parse(Require(options, "host"));
        var port = int.Parse(Get(options, "port", "36971"), CultureInfo.InvariantCulture);
        var verify = Require(options, "verify");
        var seconds = int.Parse(Get(options, "seconds", "90"), CultureInfo.InvariantCulture);
        var mode = Get(options, "mode", "control") == "view" ? TalosMode.View : TalosMode.Control;
        var probeInput = Get(options, "probe-input", "false") == "true";
        var resumeTest = Get(options, "resume-test", "false") == "true";
        var shotPrefix = Get(options, "shot-prefix");
        using var identity = TalosIdentity.Create();

        TalosClient client = null!;
        for (var attempt = 0; ; attempt++)
        {
            try { client = await TalosClient.Connect(host, port, verify, mode, identity, (fp, _) => Task.FromResult(true), new CancellationTokenSource(8000).Token).ConfigureAwait(false); break; }
            catch (Exception ex) when (attempt < 40 && ex is System.Net.Sockets.SocketException or IOException or OperationCanceledException or TimeoutException)
            { await Task.Delay(500).ConfigureAwait(false); }
        }
        Emit("connected", new { fingerprint = client.Fingerprint, protocol = client.ProtocolVersion, mode = client.Mode.ToString(), width = client.Width, height = client.Height });

        var stats = new ClientStats();
        void Attach(TalosClient target)
        {
            target.Frame += frame => stats.OnFrame(target, frame, shotPrefix);
            target.Closed += code => Emit("client-closed", new { code, reason = target.CloseReason });
            target.RequestFullUpdate();
        }
        Attach(client);

        var startedAt = Stopwatch.GetTimestamp();
        var nextReport = 1.0;
        var resumeDone = false; var resumedOk = false; var wrongResumeRejected = false;
        var inputStep = 0;
        while (Stopwatch.GetElapsedTime(startedAt).TotalSeconds < seconds)
        {
            var elapsed = Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
            if (elapsed >= nextReport)
            {
                Emit("client", stats.Snapshot(client, elapsed));
                nextReport += 1.0;
            }
            if (probeInput && inputStep < 4 && elapsed >= 3 + inputStep * 1.2)
            {
                inputStep++;
                if (client.Mode == TalosMode.Control)
                {
                    if (inputStep < 4) client.SendPointer(client.Width * inputStep / 5, client.Height / 2, 0);
                    else client.SendPointer(8, 8, 0);
                    Emit("input-sent", new { inputStep, width = client.Width, height = client.Height });
                }
            }
            if (resumeTest && !resumeDone && elapsed >= seconds / 2)
            {
                resumeDone = true;
                var resumeKey = client.ResumeKey;
                var originalMode = client.Mode;
                Emit("resume-begin", new { hasResumeKey = resumeKey.Length > 0, originalMode = originalMode.ToString() });
                client.Dispose();
                await Task.Delay(1500).ConfigureAwait(false);
                try
                {
                    using var bogus = await TalosClient.Connect(host, port, "ZZZZZZ", originalMode, identity, (_, _) => Task.FromResult(true), new CancellationTokenSource(8000).Token, "bogus-key").ConfigureAwait(false);
                }
                catch (Exception) { wrongResumeRejected = true; }
                await Task.Delay(1200).ConfigureAwait(false);
                try
                {
                    var resumed = await TalosClient.Connect(host, port, "ZZZZZZ", originalMode, identity, (_, _) => Task.FromResult(true), new CancellationTokenSource(10000).Token, resumeKey).ConfigureAwait(false);
                    client.Dispose(); client = resumed; Attach(client);
                    resumedOk = true;
                    Emit("resume-ok", new { mode = client.Mode.ToString(), cappedToOriginal = client.Mode == originalMode });
                }
                catch (Exception ex)
                {
                    Emit("resume-failed", new { error = ex.GetType().Name + ": " + ex.Message });
                }
            }
            await Task.Delay(200).ConfigureAwait(false);
        }
        if (shotPrefix.Length > 0) stats.SaveLatest(shotPrefix + "-last.png");
        Emit("summary", new { stats.TotalFrames, stats.H264Frames, stats.BgraFrames, stats.GenChanges, stats.MaxGapMs, stats.MinLumaSpread, stats.MaxLumaSpread, stats.LumaHashes.Count, client.IsAlive, client.CloseReason, client.CodecFallbackReason, activeCodec = client.ActiveCodec.ToString(), genTimeline = string.Join(" -> ", stats.GenTimeline), resumedOk, wrongResumeRejected });
        client.Dispose();
        AppLog.Shutdown();
    }

    private sealed class ClientStats
    {
        private long _frames, _h264, _bgra;
        private int _lastGen = -1, _genChanges;
        private long _lastFrameTs, _maxGapMs;
        private int _minSpread = 256, _maxSpread;
        private readonly HashSet<int> _lumaHashes = [];
        private readonly List<string> _timeline = new();
        private readonly object _gate = new();
        private byte[] _lastPixels = [];
        private int _lastW, _lastH;

        public long TotalFrames => Interlocked.Read(ref _frames);
        public long H264Frames => Interlocked.Read(ref _h264);
        public long BgraFrames => Interlocked.Read(ref _bgra);
        public int GenChanges => Volatile.Read(ref _genChanges);
        public long MaxGapMs => Interlocked.Read(ref _maxGapMs);
        public int MinLumaSpread => Volatile.Read(ref _minSpread);
        public int MaxLumaSpread => Volatile.Read(ref _maxSpread);
        public HashSet<int> LumaHashes { get { lock (_gate) return new HashSet<int>(_lumaHashes); } }
        public IReadOnlyList<string> GenTimeline { get { lock (_gate) return _timeline.ToArray(); } }

        public void OnFrame(TalosClient client, TalosDesk.Remote.RemoteFrame frame, string shotPrefix)
        {
            var now = Stopwatch.GetTimestamp();
            var previous = Interlocked.Exchange(ref _lastFrameTs, now);
            if (previous != 0) { var gap = (long)Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds; InterlockedMax(ref _maxGapMs, gap); }
            Interlocked.Increment(ref _frames);
            if (client.ActiveCodec == TalosCodec.H264) Interlocked.Increment(ref _h264); else Interlocked.Increment(ref _bgra);
            lock (_gate)
            {
                var pixels = frame.PixelSource;
                var w = frame.ScreenWidth; var h = frame.ScreenHeight; var stride = frame.PixelStride; var offset = frame.PixelOffset;
                if (pixels.Length < offset + stride * h || w < 1 || h < 1) return;
                var min = 255; var max = 0; long sum = 0; var samples = 0;
                for (var y = 0; y < h; y += Math.Max(1, h / 120))
                    for (var x = 0; x < w; x += Math.Max(1, w / 160))
                    {
                        var at = offset + y * stride + x * 4;
                        var luma = (pixels[at] + pixels[at + 1] + pixels[at + 2]) / 3;
                        if (luma < min) min = luma; if (luma > max) max = luma; sum += luma; samples++;
                    }
                var spread = max - min;
                if (spread < Volatile.Read(ref _minSpread)) Volatile.Write(ref _minSpread, spread);
                if (spread > Volatile.Read(ref _maxSpread)) Volatile.Write(ref _maxSpread, spread);
                if (samples > 0) _lumaHashes.Add(unchecked((int)(sum / samples)));
                var gen = client.StreamGeneration;
                if (gen != _lastGen)
                {
                    _lastGen = gen;
                    var changes = Interlocked.Increment(ref _genChanges);
                    if (_timeline.Count < 80) _timeline.Add($"gen{gen}:{client.ActiveCodec}@t{Stopwatch.GetTimestamp() % 1000000}");
                }
                _lastPixels = new byte[w * h * 4];
                for (var y = 0; y < h; y++) Array.Copy(pixels, offset + y * stride, _lastPixels, y * w * 4, w * 4);
                _lastW = w; _lastH = h;
                if (shotPrefix.Length > 0 && TotalFrames == 40) SavePng(shotPrefix + "-40.png", _lastPixels, _lastW, _lastH);
            }
        }

        public void SaveLatest(string path)
        {
            lock (_gate) { if (_lastW > 0) SavePng(path, _lastPixels, _lastW, _lastH); }
        }

        public object Snapshot(TalosClient client, double elapsed) => new
        {
            elapsed = Math.Round(elapsed, 1), alive = client.IsAlive, closeReason = client.CloseReason,
            frames = TotalFrames, h264 = H264Frames, bgra = BgraFrames, codec = client.ActiveCodec.ToString(),
            gen = client.StreamGeneration, genChanges = GenChanges, maxGapMs = MaxGapMs, fallback = client.CodecFallbackReason,
            mode = client.Mode.ToString(), minSpread = MinLumaSpread, maxSpread = MaxLumaSpread,
            decoded = client.Performance.Decoded,
        };

        private static void InterlockedMax(ref long target, long value)
        {
            long current;
            while (value > (current = Interlocked.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current) { }
        }

        private static void SavePng(string path, byte[] bgra, int width, int height)
        {
            using var raw = new MemoryStream();
            for (var y = 0; y < height; y++)
            {
                raw.WriteByte(0);
                for (var x = 0; x < width; x++)
                {
                    var at = (y * width + x) * 4;
                    raw.WriteByte(bgra[at + 2]); raw.WriteByte(bgra[at + 1]); raw.WriteByte(bgra[at]);
                }
            }
            byte[] compressed;
            using (var packed = new MemoryStream())
            {
                raw.Position = 0;
                using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, true)) raw.CopyTo(zlib);
                compressed = packed.ToArray();
            }
            using var file = File.Create(path);
            void Chunk(string type, byte[] data)
            {
                Span<byte> length = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
                file.Write(length);
                var typeBytes = Encoding.ASCII.GetBytes(type);
                file.Write(typeBytes); file.Write(data);
                var crcInput = new byte[typeBytes.Length + data.Length];
                typeBytes.CopyTo(crcInput, 0); data.CopyTo(crcInput, typeBytes.Length);
                Span<byte> crc = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(crcInput));
                file.Write(crc);
            }
            file.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            var ihdr = new byte[13];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), width);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
            ihdr[8] = 8; ihdr[9] = 2;
            Chunk("IHDR", ihdr); Chunk("IDAT", compressed); Chunk("IEND", []);
        }

        private static uint Crc32(byte[] data)
        {
            uint crc = 0xffffffff;
            foreach (var b in data)
            {
                crc ^= b;
                for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? 0xedb88320u ^ (crc >> 1) : crc >> 1;
            }
            return ~crc;
        }
    }

    private static void MotionWindow(Dictionary<string, string> options)
    {
        var seconds = int.Parse(Get(options, "seconds", "120"), CultureInfo.InvariantCulture);
        if (OperatingSystem.IsWindows()) MotionWin32(seconds);
        else if (OperatingSystem.IsLinux()) MotionX11(seconds);
        else throw new PlatformNotSupportedException();
    }

    private static void MotionWin32(int seconds)
    {
        var instance = GetModuleHandle(null);
        WndProcDelegate wndProc = (h, m, w, l) => m == 2 ? IntPtr.Zero : DefWindowProc(h, m, w, l);
        var cls = new WndClass { ClassName = "TalosMotionSource", WndProc = wndProc, Instance = instance, Brush = 6 };
        if (RegisterClass(ref cls) == 0) throw new InvalidOperationException("RegisterClass 失败 win32=" + Marshal.GetLastWin32Error());
        var hwnd = CreateWindowEx(0x8, cls.ClassName, "TalosLink Motion Source", 0x10cf0000, 10, 10, 960, 680, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx 失败 win32=" + Marshal.GetLastWin32Error());
        SetWindowPos(hwnd, new IntPtr(-1), 10, 10, 960, 680, 0x0040); // HWND_TOPMOST | SWP_SHOWWINDOW
        ShowWindow(hwnd, 5); UpdateWindow(hwnd);
        Console.WriteLine("motion-window-ready");
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < seconds)
        {
            while (PeekMessage(out var msg, hwnd, 0, 0, 1)) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
            var dc = GetDC(hwnd);
            var bg = CreateSolidBrush(0x00181818);
            var full = new NativeRect { Left = 0, Top = 0, Right = 940, Bottom = 645 };
            FillRect(dc, ref full, bg);
            DeleteObject(bg);
            var t = (int)(Stopwatch.GetElapsedTime(start).TotalMilliseconds / 25);
            for (var i = 0; i < 12; i++)
            {
                var color = (uint)(40 + ((t * (i + 3)) % 200)) | ((uint)(60 + ((t * 2 + i * 29) % 190)) << 8) | ((uint)(60 + ((i * 47 + t) % 190)) << 16);
                var brush = CreateSolidBrush(color);
                var col = i % 4; var row = i / 4;
                var phase = (t + i * 13) % 80;
                var left = 18 + col * 230 + phase; var top = 16 + row * 210 + (phase % 40);
                var rect = new NativeRect { Left = left, Top = top, Right = left + 150, Bottom = top + 130 };
                FillRect(dc, ref rect, brush);
                DeleteObject(brush);
            }
            ReleaseDC(hwnd, dc);
            Thread.Sleep(33);
        }
        DestroyWindow(hwnd);
    }

    private delegate IntPtr WndProcDelegate(IntPtr h, uint m, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass { public uint Style; public WndProcDelegate WndProc; public int ClsExtra; public int WinExtra; public IntPtr Instance; public IntPtr Icon; public IntPtr Cursor; public IntPtr Brush; public IntPtr MenuName; [MarshalAs(UnmanagedType.LPWStr)] public string ClassName; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeMsg { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WndClass cls);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out NativeMsg msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref NativeMsg msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref NativeMsg msg);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr dc, ref NativeRect rect, IntPtr brush);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);

    private static void MotionX11(int seconds)
    {
        var display = XOpenDisplay(GetEnvironmentVariableOrNull("DISPLAY"));
        if (display == IntPtr.Zero) throw new InvalidOperationException("XOpenDisplay 失败");
        var root = XDefaultRootWindow(display);
        var win = XCreateSimpleWindow(display, root, 40, 40, 1440, 920, 2, 0xffffff, 0x204080);
        XStoreName(display, win, "TalosLink Motion Source");
        XMapWindow(display, win); XSync(display, false);
        var gc = XCreateGC(display, win, 0, IntPtr.Zero);
        var eventBuffer = Marshal.AllocHGlobal(192);
        Console.WriteLine("motion-window-ready");
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < seconds)
        {
            XSetForeground(display, gc, 0x181818);
            XFillRectangle(display, win, gc, 0, 0, 1440, 920);
            var t = (int)(Stopwatch.GetElapsedTime(start).TotalMilliseconds / 25);
            for (var i = 0; i < 12; i++)
            {
                var color = (uint)(40 + ((t * (i + 3)) % 200)) | ((uint)(60 + ((t * 2 + i * 29) % 190)) << 8) | ((uint)(60 + ((i * 47 + t) % 190)) << 16);
                XSetForeground(display, gc, color);
                var col = i % 4; var row = i / 4;
                var phase = (t + i * 13) % 80;
                XFillRectangle(display, win, gc, 30 + col * 340 + phase, 30 + row * 290 + (phase % 40), 240, 180);
            }
            XSync(display, false);
            while (XPending(display) > 0) XNextEvent(display, eventBuffer);
            Thread.Sleep(33);
        }
        Marshal.FreeHGlobal(eventBuffer);
        XFreeGC(display, gc); XDestroyWindow(display, win); XCloseDisplay(display);
    }

    private static string? GetEnvironmentVariableOrNull(string name) => Environment.GetEnvironmentVariable(name);

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(string? name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XDestroyWindow(IntPtr display, nuint win);
    [DllImport("libX11.so.6")] private static extern nuint XDefaultRootWindow(IntPtr display);
    [DllImport("libX11.so.6")] private static extern nuint XCreateSimpleWindow(IntPtr d, nuint parent, int x, int y, uint w, uint h, uint border, nuint borderPixel, nuint background);
    [DllImport("libX11.so.6")] private static extern int XStoreName(IntPtr d, nuint win, string name);
    [DllImport("libX11.so.6")] private static extern int XMapWindow(IntPtr d, nuint win);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr d, bool discard);
    [DllImport("libX11.so.6")] private static extern IntPtr XCreateGC(IntPtr d, nuint win, nuint mask, IntPtr values);
    [DllImport("libX11.so.6")] private static extern int XFreeGC(IntPtr d, IntPtr gc);
    [DllImport("libX11.so.6")] private static extern int XSetForeground(IntPtr d, IntPtr gc, uint color);
    [DllImport("libX11.so.6")] private static extern int XFillRectangle(IntPtr d, nuint win, IntPtr gc, int x, int y, uint w, uint h);
    [DllImport("libX11.so.6")] private static extern int XPending(IntPtr d);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(IntPtr d, IntPtr ev);
}
