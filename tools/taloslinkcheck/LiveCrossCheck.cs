using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TalosDesk;
using TalosDesk.Platform;
using TalosDesk.PlatformSupport;
using TalosDesk.TalosLink;
#if TALOS_WINDOWS
using Windows.Win32;
#endif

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
            case "--capture-bench": CaptureBench(options); break;
            case "--pipe-probe": PipeProbe(options); break;
            case "--enc-info": EncInfo(options); break;
            case "--raw-check": RawCheck(options); break;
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
        var monitorIndex = int.Parse(Get(options, "monitor", "0"), CultureInfo.InvariantCulture);
        if (monitorIndex < 0 || monitorIndex >= desktop.Monitors.Count) throw new ArgumentOutOfRangeException(nameof(monitorIndex), $"显示器索引超出范围：{monitorIndex}（共 {desktop.Monitors.Count} 台）");
        var monitorId = desktop.Monitors[monitorIndex].Id;
        await using var server = new TalosServer(identity, desktop, monitorId,
            port, bind, TalosQuality.Auto, allowPublic: false, string.IsNullOrEmpty(verify) ? null : verify, rotate);
        server.Status += status => Emit("server-status", new { status });
        var syncPort = int.Parse(Get(options, "sync-port", "0"), CultureInfo.InvariantCulture);
        TcpListener? syncListener = null;
        using var syncCts = new CancellationTokenSource();
        if (syncPort > 0)
        {
            syncListener = new TcpListener(IPAddress.Any, syncPort);
            syncListener.Start();
            _ = Task.Run(async () =>
            {
                while (!syncCts.IsCancellationRequested)
                {
                    TcpClient accepted;
                    try { accepted = await syncListener.AcceptTcpClientAsync(syncCts.Token).ConfigureAwait(false); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        using (accepted)
                        using (var ns = accepted.GetStream())
                        {
                            var buf = new byte[8]; var reply = new byte[16];
                            try
                            {
                                while (!syncCts.IsCancellationRequested)
                                {
                                    var read = 0;
                                    while (read < 8) { var n = await ns.ReadAsync(buf.AsMemory(read, 8 - read)).ConfigureAwait(false); if (n == 0) return; read += n; }
                                    Array.Copy(buf, reply, 8);
                                    BinaryPrimitives.WriteInt64LittleEndian(reply.AsSpan(8), Stopwatch.GetTimestamp());
                                    await ns.WriteAsync(reply).ConfigureAwait(false);
                                }
                            }
                            catch { }
                        }
                    });
                }
            });
        }
        Emit("ready", new { port = server.Port, bind = bind.ToString(), assistCode = server.AssistCode, verify = server.VerifyCode, fingerprint = server.Fingerprint, desktop = desktop.Monitors[monitorIndex], monitors = desktop.Monitors, captureBackend = CaptureBackendOf(desktop) });
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000).ConfigureAwait(false);
            var perf = server.Performance;
            perf.Stages.TryGetValue("capture", out var capture);
            perf.Stages.TryGetValue("conversion", out var conversion);
            perf.Stages.TryGetValue("encoding", out var encoding);
            perf.Stages.TryGetValue("send", out var send);
            Emit("server", new
            {
                server.Connected, server.HasPeer, mode = server.Mode.ToString(), codec = server.ActiveCodec.ToString(),
                encoder = server.EncoderBackend, server.TargetBitrate, fallback = server.CodecFallbackReason, captureBackend = CaptureBackendOf(desktop),
                perf.Captured, perf.Sent, perf.Decoded, perf.Submitted, perf.PendingFrames, targetFps = perf.TargetFramesPerSecond,
                udpSent = Interlocked.Read(ref server.UdpFramesSent),
                captureP50 = capture?.P50Milliseconds ?? 0, captureP95 = capture?.P95Milliseconds ?? 0,
                convP50 = conversion?.P50Milliseconds ?? 0, convP95 = conversion?.P95Milliseconds ?? 0,
                encodeP50 = encoding?.P50Milliseconds ?? 0, encodeP95 = encoding?.P95Milliseconds ?? 0,
                sendP50 = send?.P50Milliseconds ?? 0, sendP95 = send?.P95Milliseconds ?? 0,
                stages = perf.Stages,
                approvals = 0, peerInfo = "", verify = server.VerifyCode,
            });
        }
        syncCts.Cancel();
        syncListener?.Stop();
        AppLog.Shutdown();
    }

    private static async Task SendRemoteRunCommand(TalosClient client, string command)
    {
        // 通过 TalosLink 自身键鼠注入唤起远端 Win+R 并输入 Unicode 命令，不触碰本机键鼠，也不依赖 RDP。
        client.SendKey(true, 0xFFEB); client.SendKey(true, 0x72);
        await Task.Delay(60).ConfigureAwait(false);
        client.SendKey(false, 0x72); client.SendKey(false, 0xFFEB);
        await Task.Delay(1600).ConfigureAwait(false);
        foreach (var chunk in Enumerable.Range(0, (command.Length + 1800 - 1) / 1800)
            .Select(i => command.Substring(i * 1800, Math.Min(1800, command.Length - i * 1800))))
        {
            client.SendText(chunk);
            await Task.Delay(150).ConfigureAwait(false);
        }
        await Task.Delay(250).ConfigureAwait(false);
        client.SendKey(true, 0xFF0D); client.SendKey(false, 0xFF0D);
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
        Emit("desktop-status", new { state = client.DesktopStatus.State.ToString(), epoch = client.DesktopStatus.Epoch, generation = client.DesktopStatus.Generation, detail = client.DesktopStatus.Detail });

        long offsetTicks = 0; double minRttMs = -1;
        var syncPort = int.Parse(Get(options, "sync-port", "0"), CultureInfo.InvariantCulture);
        if (syncPort > 0) (offsetTicks, minRttMs) = SyncClock(host, syncPort);
        Emit("clock-sync", new { offsetTicks, minRttMs });
        var stats = new ClientStats(offsetTicks);
        void Attach(TalosClient target)
        {
            target.Frame += frame => stats.OnFrame(target, frame, shotPrefix);
            target.Closed += code => Emit("client-closed", new { code, reason = target.CloseReason });
            target.DesktopStatusChanged += status => Emit("desktop-status", new { state = status.State.ToString(), epoch = status.Epoch, generation = status.Generation, detail = status.Detail });
            target.RequestFullUpdate();
        }
        Attach(client);
        var resize = Get(options, "resize");
        var resize2 = Get(options, "resize2");
        var resize2At = double.TryParse(Get(options, "resize2-at", "12"), out var r2at) ? r2at : 12;
        var resize2Sent = false;
        if (TryParseResize(resize, out var rw0, out var rh0))
        { client.Resize(rw0, rh0); Emit("resize-sent", new { at = 0, width = rw0, height = rh0 }); }

        var startedAt = Stopwatch.GetTimestamp();
        var nextReport = 1.0;
        var nextSnap = double.PositiveInfinity;
        var snapEvery = double.TryParse(Get(options, "snap-every", "0"), out var se) ? se : 0;
        if (shotPrefix.Length > 0 && snapEvery > 0) nextSnap = snapEvery;
        var steps = new List<(double At, string Cmd)>();
        var scriptFile = Get(options, "script");
        if (scriptFile.Length > 0)
        {
            foreach (var rawLine in await File.ReadAllLinesAsync(scriptFile))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var sep = line.IndexOf('|');
                if (sep < 1) continue;
                if (double.TryParse(line[..sep], out var at)) steps.Add((at, line[(sep + 1)..]));
            }
            steps.Sort((a, b) => a.At.CompareTo(b.At));
        }
        var stepIndex = 0;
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
            if (elapsed >= nextSnap)
            {
                var snapPath = $"{shotPrefix}-t{(int)Math.Round(elapsed)}.png";
                stats.SaveLatest(snapPath);
                Emit("snapshot", new { path = snapPath, w = client.Width, h = client.Height });
                nextSnap += snapEvery;
            }
            if (stepIndex < steps.Count && elapsed >= steps[stepIndex].At)
            {
                var (at, cmd) = steps[stepIndex];
                if (client.IsAlive && client.Mode == TalosMode.Control)
                {
                    stepIndex++;
                    await SendRemoteRunCommand(client, cmd).ConfigureAwait(false);
                    Emit("remote-cmd-sent", new { at, chars = cmd.Length });
                }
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
            if (!resize2Sent && resize2.Length > 0 && elapsed >= resize2At)
            {
                resize2Sent = true;
                if (TryParseResize(resize2, out var rw2, out var rh2))
                { client.Resize(rw2, rh2); Emit("resize-sent", new { at = Math.Round(elapsed, 1), width = rw2, height = rh2 }); }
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
        var finalSnap = stats.Snapshot(client, seconds);
        Emit("summary", new { stats.TotalFrames, stats.H264Frames, stats.BgraFrames, stats.GenChanges, stats.MaxGapMs, stats.MinLumaSpread, stats.MaxLumaSpread, stats.LumaHashes.Count, sizes = stats.Sizes.ToArray(), client.IsAlive, client.CloseReason, client.CodecFallbackReason, activeCodec = client.ActiveCodec.ToString(), finalSnap, resumedOk, wrongResumeRejected });
        client.Dispose();
        AppLog.Shutdown();
    }

    private static bool TryParseResize(string text, out int width, out int height)
    {
        width = height = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split('x', 'X', '*');
        return parts.Length == 2 && int.TryParse(parts[0], out width) && int.TryParse(parts[1], out height);
    }

    private static (long OffsetTicks, double MinRttMs) SyncClock(IPAddress host, int syncPort)
    {
        using var client = new TcpClient(host.AddressFamily) { NoDelay = true };
        client.Connect(host, syncPort);
        using var ns = client.GetStream();
        Span<byte> send = stackalloc byte[8], reply = stackalloc byte[16];
        long bestOffset = 0; double bestRtt = double.MaxValue;
        for (var i = 0; i < 40; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            BinaryPrimitives.WriteInt64LittleEndian(send, t0);
            ns.Write(send);
            var read = 0;
            while (read < 16) { var n = ns.Read(reply.Slice(read)); if (n == 0) throw new IOException("sync EOF"); read += n; }
            var t1 = Stopwatch.GetTimestamp();
            var serverTicks = BinaryPrimitives.ReadInt64LittleEndian(reply.Slice(8));
            var rtt = (t1 - t0) * 1000d / Stopwatch.Frequency;
            if (rtt < bestRtt) { bestRtt = rtt; bestOffset = (t0 + (t1 - t0) / 2) - serverTicks; }
            Thread.Sleep(5);
        }
        return (bestOffset, Math.Round(bestRtt, 3));
    }

    private sealed class ClientStats
    {
        private readonly long _offsetTicks;
        private readonly List<double> _gaps = [];
        private readonly List<double> _pipes = [];
        private long _frames, _h264, _bgra;
        private int _lastGen = -1, _genChanges;
        private long _lastFrameTs, _maxGapMs;
        private int _minSpread = 256, _maxSpread;
        private readonly HashSet<int> _lumaHashes = [];
        private readonly List<string> _timeline = new();
        private readonly object _gate = new();
        private byte[] _lastPixels = [];
        private int _lastW, _lastH;

        public ClientStats(long offsetTicks) { _offsetTicks = offsetTicks; }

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
            if (previous != 0)
            {
                var gap = (long)Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds;
                InterlockedMax(ref _maxGapMs, gap);
                lock (_gate)
                {
                    if (_gaps.Count < 20000) _gaps.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
                }
            }
            if (_offsetTicks != 0)
            {
                var capTicksLocal = client.LastCapturedMicroseconds * (Stopwatch.Frequency / 1000000L) + _offsetTicks;
                var pipeMs = (now - capTicksLocal) * 1000d / Stopwatch.Frequency;
                if (pipeMs is > -50 and < 30000)
                    lock (_gate) { if (_pipes.Count < 20000) _pipes.Add(pipeMs); }
            }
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
                var szKey = w + "x" + h;
                if (szKey != _lastSize)
                {
                    _lastSize = szKey;
                    if (_firstFrameTs == 0) _firstFrameTs = now;
                    _sizes.Add($"{szKey}@t{Stopwatch.GetElapsedTime(_firstFrameTs, now).TotalSeconds:F1}s(frame{TotalFrames})");
                }
                if (TotalFrames == 40 || Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastSnapCaptureTs)).TotalMilliseconds >= 400)
                {
                    Interlocked.Exchange(ref _lastSnapCaptureTs, Stopwatch.GetTimestamp());
                    if (_lastPixels.Length != w * h * 4) _lastPixels = new byte[w * h * 4];
                    for (var row = 0; row < h; row++) Array.Copy(pixels, offset + row * stride, _lastPixels, row * w * 4, w * 4);
                    _lastW = w; _lastH = h;
                }
                var gen = client.StreamGeneration;
                if (gen != _lastGen)
                {
                    _lastGen = gen;
                    var changes = Interlocked.Increment(ref _genChanges);
                    if (_timeline.Count < 80) _timeline.Add($"gen{gen}:{client.ActiveCodec}@t{Stopwatch.GetTimestamp() % 1000000}");
                }
                if (shotPrefix.Length > 0 && TotalFrames == 40)
                {
                    _lastPixels = new byte[w * h * 4];
                    for (var y = 0; y < h; y++) Array.Copy(pixels, offset + y * stride, _lastPixels, y * w * 4, w * 4);
                    _lastW = w; _lastH = h;
                    SavePng(shotPrefix + "-40.png", _lastPixels, _lastW, _lastH);
                }
            }
        }

        private string _lastSize = "";
        private readonly List<string> _sizes = new();
        private long _lastSnapCaptureTs;
        private long _firstFrameTs;
        public List<string> Sizes { get { lock (_gate) return new List<string>(_sizes); } }

        public void SaveLatest(string path)
        {
            lock (_gate) { if (_lastW > 0) SavePng(path, _lastPixels, _lastW, _lastH); }
        }

        public object Snapshot(TalosClient client, double elapsed)
        {
            double[] sortedGaps, sortedPipes;
            lock (_gate) { sortedGaps = _gaps.Order().ToArray(); sortedPipes = _pipes.Order().ToArray(); }
            static double Pct(double[] a, double p) => a.Length == 0 ? 0 : Math.Round(a[Math.Clamp((int)Math.Ceiling(p * a.Length) - 1, 0, a.Length - 1)], 2);
            var perf = client.Performance;
            perf.Stages.TryGetValue("decoding", out var dec);
            perf.Stages.TryGetValue("receive-copy", out var rc);
            return new
            {
                elapsed = Math.Round(elapsed, 1), alive = client.IsAlive, closeReason = client.CloseReason,
                frames = TotalFrames, h264 = H264Frames, bgra = BgraFrames, codec = client.ActiveCodec.ToString(),
                w = client.Width, h = client.Height, proto = client.ProtocolVersion,
                fps = Math.Round(TotalFrames / Math.Max(1.0, elapsed), 1),
                gen = client.StreamGeneration, genChanges = GenChanges, maxGapMs = MaxGapMs, fallback = client.CodecFallbackReason,
                gapP50 = Pct(sortedGaps, 0.5), gapP95 = Pct(sortedGaps, 0.95), gapP99 = Pct(sortedGaps, 0.99),
                pipeCount = sortedPipes.Length, pipeP50 = Pct(sortedPipes, 0.5), pipeP95 = Pct(sortedPipes, 0.95), pipeP99 = Pct(sortedPipes, 0.99),
                decP50 = dec?.P50Milliseconds ?? 0, decP95 = dec?.P95Milliseconds ?? 0,
                copyP50 = rc?.P50Milliseconds ?? 0, copyP95 = rc?.P95Milliseconds ?? 0,
                stages = perf.Stages,
                mode = client.Mode.ToString(), minSpread = MinLumaSpread, maxSpread = MaxLumaSpread,
                decoded = perf.Decoded,
            };
        }

        private static void InterlockedMax(ref long target, long value)
        {
            long current;
            while (value > (current = Interlocked.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current) { }
        }

        internal static void SavePng(string path, byte[] bgra, int width, int height)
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
        var x = int.Parse(Get(options, "x", "10"), CultureInfo.InvariantCulture);
        var y = int.Parse(Get(options, "y", "10"), CultureInfo.InvariantCulture);
        var w = int.Parse(Get(options, "w", "960"), CultureInfo.InvariantCulture);
        var h = int.Parse(Get(options, "h", "680"), CultureInfo.InvariantCulture);
        var interval = int.Parse(Get(options, "interval", "33"), CultureInfo.InvariantCulture);
        if (Get(options, "d3d") == "true") MotionD3D(seconds, x, y, w, h, int.Parse(Get(options, "d3d-adapter", "-2"), CultureInfo.InvariantCulture), Get(options, "d3d-warp") == "true");
        else if (OperatingSystem.IsWindows()) MotionWin32(seconds, x, y, w, h, Math.Max(1, interval));
        else if (OperatingSystem.IsLinux()) MotionX11(seconds);
        else throw new PlatformNotSupportedException();
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint ms);

    private static void MotionWin32(int seconds, int x, int y, int w, int h, int interval)
    {
        TimeBeginPeriod(1);
        var instance = GetModuleHandle(null);
        WndProcDelegate wndProc = (h, m, w, l) => m == 2 ? IntPtr.Zero : DefWindowProc(h, m, w, l);
        var cls = new WndClass { ClassName = "TalosMotionSource", WndProc = wndProc, Instance = instance, Brush = 6 };
        if (RegisterClass(ref cls) == 0) throw new InvalidOperationException("RegisterClass 失败 win32=" + Marshal.GetLastWin32Error());
        var hwnd = CreateWindowEx(0x8, cls.ClassName, "TalosLink Motion Source", 0x10cf0000, x, y, w, h, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx 失败 win32=" + Marshal.GetLastWin32Error());
        SetWindowPos(hwnd, new IntPtr(-1), x, y, w, h, 0x0040); // HWND_TOPMOST | SWP_SHOWWINDOW
        ShowWindow(hwnd, 5); UpdateWindow(hwnd);
        Console.WriteLine("motion-window-ready");
        var start = Stopwatch.GetTimestamp();
        var nextFrame = start;
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < seconds)
        {
            while (PeekMessage(out var msg, hwnd, 0, 0, 1)) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
            var dc = GetDC(hwnd);
            var bg = CreateSolidBrush(0x00181818);
            var full = new NativeRect { Left = 0, Top = 0, Right = w - 20, Bottom = h - 35 };
            FillRect(dc, ref full, bg);
            DeleteObject(bg);
            var t = (int)(Stopwatch.GetElapsedTime(start).TotalMilliseconds / Math.Max(4, interval));
            var cols = Math.Max(2, Math.Min(8, w / 240));
            var bw = Math.Min(180, (w - 60) / cols - 20);
            for (var i = 0; i < 24; i++)
            {
                var color = (uint)(40 + ((t * (i + 3)) % 200)) | ((uint)(60 + ((t * 2 + i * 29) % 190)) << 8) | ((uint)(60 + ((i * 47 + t) % 190)) << 16);
                var brush = CreateSolidBrush(color);
                var col = i % cols; var row = i / cols;
                var phase = (t + i * 13) % 80;
                var left = 18 + col * (bw + 40) + (phase * Math.Max(1, bw) / 150); var top = 16 + row * Math.Max(60, (h - 80) / 6) + (phase % 30);
                var rect = new NativeRect { Left = left, Top = top, Right = Math.Min(w - 10, left + bw), Bottom = Math.Min(h - 10, top + Math.Max(50, (h - 80) / 8)) };
                FillRect(dc, ref rect, brush);
                DeleteObject(brush);
            }
            ReleaseDC(hwnd, dc);
            nextFrame += interval * Stopwatch.Frequency / 1000L;
            while (true)
            {
                var remainingMs = (nextFrame - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency;
                if (remainingMs <= 0) break;
                if (remainingMs > 2.5) Thread.Sleep((int)(remainingMs - 2));
                else Thread.SpinWait(500);
            }
        }
        DestroyWindow(hwnd);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SwapChainDesc
    {
        public uint Width, Height, RefreshNumerator, RefreshDenominator;
        public int Format, ScanlineOrdering, Scaling;
        public uint SampleCount, SampleQuality, BufferUsage, BufferCount;
        public IntPtr OutputWindow;
        public int Windowed, SwapEffect;
        public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct D3DViewport { public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth; }

    /// <summary>D3D11 Discard 交换链 + 视口裁剪 Clear 运动色块：由 vsync Present 驱动 120/144Hz DWM 合成，不受 GDI 重绘耗时限制。</summary>
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    private static unsafe void MotionD3D(int seconds, int x, int y, int w, int h, int adapterIndex, bool useWarp = false)
    {
        TimeBeginPeriod(1);
        var prevDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        var instance = GetModuleHandle(null);
        WndProcDelegate wndProc = (hWnd, m, wp, lp) => m == 2 ? IntPtr.Zero : DefWindowProc(hWnd, m, wp, lp);
        var cls = new WndClass { ClassName = "TalosMotionD3D", WndProc = wndProc, Instance = instance, Brush = 6 };
        if (RegisterClass(ref cls) == 0) throw new InvalidOperationException("RegisterClass 失败 win32=" + Marshal.GetLastWin32Error());
        var hwnd = CreateWindowEx(0, cls.ClassName, "TalosLink D3D Motion Source", 0x80000000, x, y, w, h, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx 失败 win32=" + Marshal.GetLastWin32Error());
        SetWindowPos(hwnd, new IntPtr(-1), x, y, w, h, 0x0040); // HWND_TOPMOST | SWP_SHOWWINDOW
        ShowWindow(hwnd, 5); UpdateWindow(hwnd);

        Windows.Win32.Graphics.Dxgi.IDXGIFactory1? factory = null;
        Windows.Win32.PInvoke.CreateDXGIFactory1(out factory).ThrowOnFailure();
        Windows.Win32.Graphics.Dxgi.IDXGIAdapter1? chosenAdapter = null;
        if (adapterIndex != -1)
        {
            for (uint ai = 0; ai < 32; ai++)
            {
                if (factory!.EnumAdapters1(ai, out var ad).Failed || ad is null) break;
                var match = (int)ai == adapterIndex;
                if (adapterIndex == -2)
                {
                    for (uint oi = 0; oi < 16; oi++)
                    {
                        if (ad.EnumOutputs(oi, out var output).Failed || output is null) break;
                        var r = output.GetDesc().DesktopCoordinates;
                        if (x + w / 2 >= r.left && x + w / 2 < r.right && y + h / 2 >= r.top && y + h / 2 < r.bottom) { match = true; Marshal.ReleaseComObject(output); break; }
                        Marshal.ReleaseComObject(output);
                    }
                }
                if (match) { var d1 = ad.GetDesc1(); chosenAdapter = ad; Emit("d3d-adapter", new { index = ai, vendor = d1.VendorId, device = d1.DeviceId }); break; }
                Marshal.ReleaseComObject(ad);
            }
        }
        Windows.Win32.Graphics.Direct3D11.ID3D11Device? device = null;
        Windows.Win32.Graphics.Direct3D11.ID3D11DeviceContext? context = null;
        var created = false;
        if (useWarp)
        {
            Windows.Win32.PInvoke.D3D11CreateDevice(null, Windows.Win32.Graphics.Direct3D.D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, default,
                Windows.Win32.Graphics.Direct3D11.D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                ReadOnlySpan<Windows.Win32.Graphics.Direct3D.D3D_FEATURE_LEVEL>.Empty, 7, out device, out context);
            created = device is not null;
            Emit("d3d-adapter", new { index = -99, warp = true, ok = created });
        }
        else if (chosenAdapter is not null)
        {
            var hrDev = Windows.Win32.PInvoke.D3D11CreateDevice(chosenAdapter, Windows.Win32.Graphics.Direct3D.D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_UNKNOWN, default,
                Windows.Win32.Graphics.Direct3D11.D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                ReadOnlySpan<Windows.Win32.Graphics.Direct3D.D3D_FEATURE_LEVEL>.Empty, 7, out device, out context);
            created = hrDev.Succeeded;
            if (!created) Emit("d3d-adapter-fallback", new { hr = $"0x{hrDev.Value:X8}" });
        }
        if (!created)
        {
            Windows.Win32.PInvoke.D3D11CreateDevice(null, Windows.Win32.Graphics.Direct3D.D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, default,
                Windows.Win32.Graphics.Direct3D11.D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                ReadOnlySpan<Windows.Win32.Graphics.Direct3D.D3D_FEATURE_LEVEL>.Empty, 7, out device, out context).ThrowOnFailure();
        }
        if (chosenAdapter is not null) { Marshal.ReleaseComObject(chosenAdapter); chosenAdapter = null; }
        Windows.Win32.Graphics.Dxgi.IDXGISwapChain? swap = null;
        Windows.Win32.Graphics.Direct3D11.ID3D11Texture2D? tileTex = null;
        try
        {
            var scDesc = new Windows.Win32.Graphics.Dxgi.DXGI_SWAP_CHAIN_DESC
            {
                BufferDesc = new Windows.Win32.Graphics.Dxgi.Common.DXGI_MODE_DESC
                {
                    Width = (uint)w, Height = (uint)h,
                    RefreshRate = new Windows.Win32.Graphics.Dxgi.Common.DXGI_RATIONAL { Numerator = 0, Denominator = 1 },
                    Format = Windows.Win32.Graphics.Dxgi.Common.DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                },
                SampleDesc = new Windows.Win32.Graphics.Dxgi.Common.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                BufferUsage = Windows.Win32.Graphics.Dxgi.DXGI_USAGE.DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = 2,
                OutputWindow = new Windows.Win32.Foundation.HWND(hwnd),
                Windowed = true,
                SwapEffect = Windows.Win32.Graphics.Dxgi.DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_DISCARD,
            };
            factory.CreateSwapChain(device, scDesc, out swap);
            if (swap is null) throw new COMException("CreateSwapChain 返回空交换链");

            var dev = device!;
            var ctx = context!;
            var tileDesc = new Windows.Win32.Graphics.Direct3D11.D3D11_TEXTURE2D_DESC
            {
                Width = 256, Height = 256, MipLevels = 1, ArraySize = 1,
                Format = Windows.Win32.Graphics.Dxgi.Common.DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                Usage = Windows.Win32.Graphics.Direct3D11.D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                CPUAccessFlags = Windows.Win32.Graphics.Direct3D11.D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            };
            tileDesc.SampleDesc.Count = 1;
            tileDesc.BindFlags = Windows.Win32.Graphics.Direct3D11.D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
            dev.CreateTexture2D(tileDesc, null, out tileTex);
            if (tileTex is null) throw new COMException("运动块 tile 纹理创建失败");
            Console.WriteLine("motion-window-ready");
            var start = Stopwatch.GetTimestamp();
            var nextFrame = start;
            long frames = 0; var lastReport = start;
            var bg = new float[4] { 0.09f, 0.09f, 0.09f, 1f };
            var c = new float[4] { 0f, 0f, 0f, 1f };
            var rts = new Windows.Win32.Graphics.Direct3D11.ID3D11RenderTargetView[1];
            var vps = new Windows.Win32.Graphics.Direct3D11.D3D11_VIEWPORT[1];
            var rects = new Windows.Win32.Foundation.RECT[1];
            while (Stopwatch.GetElapsedTime(start).TotalSeconds < seconds)
            {
                while (PeekMessage(out var msg, hwnd, 0, 0, 1)) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
                swap.GetBuffer<Windows.Win32.Graphics.Direct3D11.ID3D11Texture2D>(0, out var tex);
                if (tex is not null)
                {
                    try
                    {
                        dev.CreateRenderTargetView(tex, null, out var rtv);
                        if (rtv is not null)
                        {
                            try
                            {
                                rts[0] = rtv;
                                ctx.OMSetRenderTargets(rts, null);
                                vps[0] = new Windows.Win32.Graphics.Direct3D11.D3D11_VIEWPORT { TopLeftX = 0, TopLeftY = 0, Width = w, Height = h, MinDepth = 0, MaxDepth = 1 };
                                ctx.RSSetViewports(vps);
                                rects[0] = new Windows.Win32.Foundation.RECT { left = 0, top = 0, right = w, bottom = h };
                                ctx.RSSetScissorRects(rects);
                                ctx.ClearRenderTargetView(rtv, bg);
                                var t = (int)(Stopwatch.GetElapsedTime(start).TotalMilliseconds * 144.0 / 1000);
                                var cols = Math.Max(2, Math.Min(8, w / 240));
                                var bw = Math.Min(180, (w - 60) / cols - 20);
                                var bh = Math.Max(60, (h - 80) / 6);
                                for (var i = 0; i < 24; i++)
                                {
                                    var r8 = (byte)(40 + ((t * (i + 3)) % 200));
                                    var g8 = (byte)(60 + ((t * 2 + i * 29) % 190));
                                    var b8 = (byte)(60 + ((i * 47 + t) % 190));
                                    var col = i % cols; var row = i / cols;
                                    var phase = (t + i * 13) % 80;
                                    var left = Math.Clamp(18 + col * (bw + 40) + (phase * Math.Max(1, bw) / 150), 0, Math.Max(0, w - 2));
                                    var top = Math.Clamp(16 + row * bh + (phase % 30), 0, Math.Max(0, h - 2));
                                    var rw = Math.Min(Math.Min(256, bw), Math.Max(1, w - 10 - left));
                                    var rh = Math.Min(Math.Min(256, Math.Max(50, bh - 20)), Math.Max(1, h - 10 - top));
                                    var mapped = new Windows.Win32.Graphics.Direct3D11.D3D11_MAPPED_SUBRESOURCE();
                                    ctx.Map(tileTex!, 0, Windows.Win32.Graphics.Direct3D11.D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped);
                                    unsafe
                                    {
                                        var dst0 = (byte*)mapped.pData;
                                        for (var yy = 0; yy < rh; yy++)
                                        {
                                            var rowp = (uint*) (dst0 + (long)yy * mapped.RowPitch);
                                            var px = (uint)(255 << 24 | b8 << 16 | g8 << 8 | r8);
                                            for (var xx = 0; xx < rw; xx++) rowp[xx] = px;
                                        }
                                    }
                                    ctx.Unmap(tileTex!, 0);
                                    var box = new Windows.Win32.Graphics.Direct3D11.D3D11_BOX { left = 0, top = 0, front = 0, right = (uint)rw, bottom = (uint)rh, back = 1 };
                                    ctx.CopySubresourceRegion(tex, 0, (uint)left, (uint)top, 0, tileTex!, 0, &box);
                                }
                            }
                            finally { Marshal.ReleaseComObject(rtv); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(tex); }
                }
                swap.Present(1, (Windows.Win32.Graphics.Dxgi.DXGI_PRESENT)0);
                frames++;
                if (Stopwatch.GetElapsedTime(lastReport).TotalSeconds >= 2)
                {
                    Emit("motion-d3d", new { fps = Math.Round(frames / Stopwatch.GetElapsedTime(lastReport).TotalSeconds, 1), w, h });
                    frames = 0; lastReport = Stopwatch.GetTimestamp();
                }
                // 软上限兜底：若虚拟屏 Present(1) 不阻塞也绝不空转超 240Hz。
                nextFrame += Stopwatch.Frequency / 240;
                var remainMs = (nextFrame - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency;
                if (remainMs > 1) Thread.Sleep(1);
            }
        }
        finally
        {
            if (tileTex is not null) Marshal.ReleaseComObject(tileTex);
            if (swap is not null) Marshal.ReleaseComObject(swap);
            if (context is not null) Marshal.ReleaseComObject(context);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (factory is not null) Marshal.ReleaseComObject(factory);
            DestroyWindow(hwnd);
            if (prevDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(prevDpi);
        }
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

    private static string CaptureBackendOf(ITalosDesktop desktop) =>
        desktop.GetType().GetProperty("CaptureBackend", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(desktop)?.ToString() ?? desktop.GetType().Name;

    private static void CaptureBench(Dictionary<string, string> options)
    {
        var seconds = int.Parse(Get(options, "seconds", "6"), CultureInfo.InvariantCulture);
        var refresh = new List<int>();
#if TALOS_WINDOWS
        using var desktop = new WindowsTalosDesktop();
        foreach (var m in desktop.Monitors) refresh.Add(desktop.RefreshRateFor(m.Id));
        var mon = desktop.Monitors[options.TryGetValue("monitor", out var mi) ? int.Parse(mi) : 0];
        Emit("env", new { monitors = desktop.Monitors, refresh, backend = CaptureBackendOf(desktop) });
        if (Get(options, "wgc-direct") == "true")
        {
            using var wgc = WindowsWgcCapture.TryCreate(nint.Parse(mon.Id), mon.Width, mon.Height);
            Emit("wgc-create", new { created = wgc is not null, mon.Width, mon.Height, diag = WindowsWgcCapture.LastDiagnostic });
            if (wgc is null) return;
            var wtimes = new List<double>(); var wmiss = new List<double>(); long wgot = 0; var wstart = Stopwatch.GetTimestamp();
            var wbuf = new byte[mon.Width * mon.Height * 4];
            while (Stopwatch.GetElapsedTime(wstart).TotalSeconds < seconds)
            {
                var t0 = Stopwatch.GetTimestamp();
                var ok = wgc.TryCapture(wbuf, mon.Width, mon.Height, 8, true);
                var dt = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (ok) { wgot++; wtimes.Add(dt); } else wmiss.Add(dt);
            }
            wtimes.Sort(); wmiss.Sort();
            Emit("wgc-bench", new { backend = "WGC-direct", got = wgot, fps = Math.Round(wgot / (double)seconds, 1), alive = wgc.Alive, msP50 = Math.Round(Pct(wtimes, .5), 2), msP95 = Math.Round(Pct(wtimes, .95), 2), missP50 = Math.Round(Pct(wmiss, .5), 2) });
            return;
        }
        var times = new List<double>(); long got = 0; var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < seconds)
        {
            var t0 = Stopwatch.GetTimestamp();
            using var c = desktop.CaptureIfUpdated(mon.Id) ?? desktop.Capture(mon.Id);
            times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            got++;
        }
        times.Sort();
        Emit("capture-bench", new { backend = CaptureBackendOf(desktop), got, fps = Math.Round(got / (double)seconds, 1), msP50 = Math.Round(Pct(times, .5), 2), msP95 = Math.Round(Pct(times, .95), 2) });
#else
        using var ld = new LinuxTalosDesktop(":1");
        Emit("capture-bench", new { backend = CaptureBackendOf(ld), refresh });
#endif
    }

    private static void RawCheck(Dictionary<string, string> options)
    {
#if TALOS_WINDOWS
        var prefix = Get(options, "prefix", "rawcheck");
        using var desktop = new WindowsTalosDesktop();
        var mon = desktop.Monitors[int.Parse(Get(options, "monitor", "0"))];
        Emit("raw-mon", new { mon, backend = CaptureBackendOf(desktop), refresh = desktop.RefreshRateFor(mon.Id) });
        using var wgc = WindowsWgcCapture.TryCreate(nint.Parse(mon.Id), mon.Width, mon.Height);
        Emit("raw-wgc", new { created = wgc is not null, diag = WindowsWgcCapture.LastDiagnostic });
        var video = new WindowsTalosVideo();
        var encoder = video.TryCreateEncoder(mon.Width, mon.Height, 144, 48_000_000, out var note);
        var decoder = video.TryCreateDecoder(mon.Width, mon.Height, out var dnote);
        Emit("raw-codec", new { enc = note, dec = dnote });
        var wbuf = new byte[mon.Width * mon.Height * 4];
        static string Stats(byte[] p)
        {
            int mn = 255, mx = 0; long r = 0, g = 0, b = 0; int n = 0;
            for (var i = 0; i + 3 < p.Length; i += 397 * 4) { var l = (p[i] + p[i + 1] + p[i + 2]) / 3; if (l < mn) mn = l; if (l > mx) mx = l; b += p[i]; g += p[i + 1]; r += p[i + 2]; n++; }
            return $"spread={mx - mn} rgb={r / n},{g / n},{b / n}";
        }
        for (var i = 0; i < 40; i++)
        {
            using var cap = desktop.Capture(mon.Id);
            var wgcOk = wgc is not null && wgc.TryCapture(wbuf, mon.Width, mon.Height, 8, false);
            var encPacket = encoder?.Encode(cap.Bgra, i * 1_000_000L / 144, i == 0);
            var decBytes = encPacket is not null ? decoder?.Decode(encPacket.AnnexB, i * 1_000_000L / 144) : null;
            if (i % 5 == 0 || i == 30)
                Emit("raw-stats", new { i, capSize = $"{cap.Width}x{cap.Height}", capStats = Stats(cap.Bgra), wgcOk, wgcStats = Stats(wbuf), decLen = decBytes?.Length ?? -1, decStats = decBytes is not null ? Stats(decBytes) : "", key = encPacket?.KeyFrame });
            if (i == 30)
            {
                ClientStats.SavePng(prefix + "-cap.png", cap.Bgra, cap.Width, cap.Height);
                ClientStats.SavePng(prefix + "-wgc.png", wbuf, mon.Width, mon.Height);
                if (decBytes is not null && decBytes.Length == cap.Width * cap.Height * 4)
                    ClientStats.SavePng(prefix + "-dec.png", decBytes, cap.Width, cap.Height);
            }
            Thread.Sleep(15);
        }
        encoder?.Dispose(); decoder?.Dispose();
#endif
    }

    private static unsafe void PipeProbe(Dictionary<string, string> options)
    {
        var seconds = double.Parse(Get(options, "seconds", "4"), CultureInfo.InvariantCulture);
        var monitorId = nint.Parse(Get(options, "monitor-id", "131073"), CultureInfo.InvariantCulture);
        if (monitorId != 0)
        {
            Windows.Win32.Graphics.Dxgi.IDXGIFactory1? factory = null;
            Windows.Win32.PInvoke.CreateDXGIFactory1(out factory).ThrowOnFailure();
            var found = false;
            for (uint ai = 0; ai < 32 && !found; ai++)
            {
                if (factory!.EnumAdapters1(ai, out var adapter).Failed) break;
                for (uint oi = 0; oi < 64; oi++)
                {
                    if (adapter.EnumOutputs(oi, out var output).Failed) break;
                    if ((nint)output.GetDesc().Monitor.Value == monitorId)
                    {
                        Windows.Win32.Graphics.Direct3D11.ID3D11Device? dev = null;
                        Windows.Win32.Graphics.Direct3D11.ID3D11DeviceContext? ctx = null;
                        Windows.Win32.PInvoke.D3D11CreateDevice(adapter, Windows.Win32.Graphics.Direct3D.D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_UNKNOWN, default, Windows.Win32.Graphics.Direct3D11.D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT, ReadOnlySpan<Windows.Win32.Graphics.Direct3D.D3D_FEATURE_LEVEL>.Empty, 7, out dev, out ctx).ThrowOnFailure();
                        Windows.Win32.Graphics.Dxgi.IDXGIOutputDuplication? dup = null;
                        ((Windows.Win32.Graphics.Dxgi.IDXGIOutput1)output).DuplicateOutput(dev, out dup);
                        long got = 0; var t0 = Stopwatch.GetTimestamp();
                        while (Stopwatch.GetElapsedTime(t0).TotalSeconds < seconds)
                        {
                            var info = new Windows.Win32.Graphics.Dxgi.DXGI_OUTDUPL_FRAME_INFO();
                            try
                            {
                                dup!.AcquireNextFrame(50, &info, out var res);
                                got++;
                                if (res is not null) Marshal.ReleaseComObject(res);
                                dup.ReleaseFrame();
                            }
                            catch (COMException) { }
                        }
                        Emit("dxgi-arrival", new { fps = Math.Round(got / seconds, 1), got, seconds });
                        found = true;
                    }
                    if (output is not null) Marshal.ReleaseComObject(output);
                    if (found) break;
                }
                if (adapter is not null) Marshal.ReleaseComObject(adapter);
            }
            if (factory is not null) Marshal.ReleaseComObject(factory);
        }
        // 枚举所有硬件 H.264 编码 MFT 名称
        var outputInfo = new Windows.Win32.Media.MediaFoundation.MFT_REGISTER_TYPE_INFO { guidMajorType = Windows.Win32.PInvoke.MFMediaType_Video, guidSubtype = Windows.Win32.PInvoke.MFVideoFormat_H264 };
        Windows.Win32.Media.MediaFoundation.IMFActivate_unmanaged** acts = null; uint actCount = 0;
        Windows.Win32.PInvoke.MFTEnumEx(Windows.Win32.PInvoke.MFT_CATEGORY_VIDEO_ENCODER, Windows.Win32.Media.MediaFoundation.MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE | Windows.Win32.Media.MediaFoundation.MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER, null, outputInfo, out acts, out actCount);
        var nameBuf = new char[256];
        for (uint i = 0; i < actCount; i++)
        {
            var name = "";
            try
            {
                var act = (Windows.Win32.Media.MediaFoundation.IMFActivate)Marshal.GetObjectForIUnknown((nint)acts[i]);
                try
                {
                    var key = new Guid("314FFBAE-5B41-4C95-9C75-6E9A5F7A2B28");
                    fixed (char* buf = nameBuf)
                    {
                        Array.Clear(nameBuf);
                        act.GetString(&key, buf, 256, null);
                    }
                    name = new string(nameBuf).TrimEnd('\0');
                }
                finally { Marshal.ReleaseComObject(act); }
            }
            catch (Exception ex) { name = "err:" + ex.Message; }
            Emit("hw-mft", new { index = i, name });
        }
        if (acts != null) { for (uint i = 0; i < actCount; i++) acts[i]->Release(); Marshal.FreeCoTaskMem((nint)acts); }

        if (Get(options, "skip-base") != "true")
        {
            PipeEncodeBench(2560, 1440, 144, 80_000_000, 240);
            PipeEncodeBench(3840, 2160, 120, 120_000_000, 180);
            Nv12AndSessionSplit(2560, 1440);
            Nv12AndSessionSplit(3840, 2160);
        }
        var matrixOnly = int.TryParse(Get(options, "matrix-width"), out var mw) ? mw : 0;
        if (matrixOnly is 0 or 2560) EncMatrix(2560, 1440, 80_000_000);
        if (matrixOnly is 0 or 3840) EncMatrix(3840, 2160, 120_000_000);
    }

        private static byte[]? s_probeOut;
    
        private static unsafe void EncInfo(Dictionary<string, string> options)
        {
            var w = int.Parse(Get(options, "w", "2560"), CultureInfo.InvariantCulture);
            var h = int.Parse(Get(options, "h", "1440"), CultureInfo.InvariantCulture);
            var br = int.Parse(Get(options, "br", "80000000"), CultureInfo.InvariantCulture);
            var fpsList = Get(options, "fps", "144,60").Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture));
            PlatformServices.TalosVideo = new WindowsTalosVideo();
            foreach (var fps in fpsList)
            {
                using var enc = PlatformServices.TalosVideo.TryCreateEncoder(w, h, fps, br, out var note);
                if (enc is null) { Emit("enc-perf", new { width = w, height = h, fps, ok = false, note }); continue; }
                var bgra = new byte[w * h * 4];
                for (var i = 0; i < bgra.Length; i += 4) { bgra[i] = 40; bgra[i + 1] = 60; bgra[i + 2] = 90; bgra[i + 3] = 255; }
                var times = new List<double>(); var produced = 0; var nulls = 0;
                for (var f = 0; f < 90; f++)
                {
                    for (var y = 50; y < Math.Min(h, 700); y += 8)
                        for (var x = (f * 13) % 400; x < (f * 13) % 400 + 300 && x + 4 < w; x += 4)
                        {
                            var o = (y * w + x) * 4;
                            bgra[o] = (byte)(f * 3); bgra[o + 1] = 220; bgra[o + 2] = 90;
                        }
                    var t0 = Stopwatch.GetTimestamp();
                    var pkt = enc.Encode(bgra, f * (1_000_000L / fps), f == 0);
                    var ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    if (f >= 10) times.Add(ms);
                    if (pkt is null) nulls++; else produced++;
                }
                times.Sort();
                var p50 = times.Count > 0 ? times[times.Count / 2] : 0;
                var p95 = times.Count > 0 ? times[Math.Min(times.Count - 1, times.Count * 95 / 100)] : 0;
                Emit("enc-perf", new { width = w, height = h, fps, ok = true, note, produced, nulls, msP50 = Math.Round(p50, 2), msP95 = Math.Round(p95, 2), maxFps = Math.Round(1000.0 / Math.Max(0.01, p50), 1) });
            }
            if (Get(options, "skip-mft-list") == "true") return;
            var outputInfo = new Windows.Win32.Media.MediaFoundation.MFT_REGISTER_TYPE_INFO { guidMajorType = Windows.Win32.PInvoke.MFMediaType_Video, guidSubtype = Windows.Win32.PInvoke.MFVideoFormat_H264 };
            Windows.Win32.Media.MediaFoundation.IMFActivate_unmanaged** acts = null; uint actCount = 0;
            Windows.Win32.PInvoke.MFTEnumEx(Windows.Win32.PInvoke.MFT_CATEGORY_VIDEO_ENCODER, Windows.Win32.Media.MediaFoundation.MFT_ENUM_FLAG.MFT_ENUM_FLAG_ALL | Windows.Win32.Media.MediaFoundation.MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER, null, outputInfo, out acts, out actCount);
            Emit("mft-count", new { actCount });
            for (uint ai = 0; ai < actCount && ai < 6; ai++)
            {
                Windows.Win32.Media.MediaFoundation.IMFTransform? t = null;
                try
                {
                    var raw = acts[ai]->ActivateObject(typeof(Windows.Win32.Media.MediaFoundation.IMFTransform).GUID);
                    t = (Windows.Win32.Media.MediaFoundation.IMFTransform)Marshal.GetObjectForIUnknown((nint)raw);
                    Marshal.Release((nint)raw);
                    var clsid = t.GetType().GUID;
                    t.GetAttributes(out var at); Marshal.ReleaseComObject(at);
                    var inputs = new List<string>(); var outputs = new List<string>();
                    for (uint i = 0; i < 32; i++)
                    {
                        try
                        {
                            t.GetInputAvailableType(0, i, out var mt);
                            try { mt.GetGUID(Windows.Win32.PInvoke.MF_MT_SUBTYPE, out var sub); mt.GetUINT64(Windows.Win32.PInvoke.MF_MT_FRAME_SIZE, out var fs); mt.GetUINT64(Windows.Win32.PInvoke.MF_MT_FRAME_RATE, out var fr); inputs.Add($"{sub.ToString().Substring(0,8)} {fs>>32}x{(uint)fs}@{fr>>32}"); }
                            finally { Marshal.ReleaseComObject(mt); }
                        }
                        catch { break; }
                    }
                    for (uint i = 0; i < 16; i++)
                    {
                        try
                        {
                            t.GetOutputAvailableType(0, i, out var mt);
                            try { mt.GetGUID(Windows.Win32.PInvoke.MF_MT_SUBTYPE, out var sub); outputs.Add(sub.ToString().Substring(0,8)); }
                            finally { Marshal.ReleaseComObject(mt); }
                        }
                        catch { break; }
                    }
                    bool async = false; try { t.GetAttributes(out var at2); at2.GetUINT32(Windows.Win32.PInvoke.MF_TRANSFORM_ASYNC, out var av); async = av != 0; Marshal.ReleaseComObject(at2); } catch { }
                    Emit("mft-types", new { index = ai, clsid = clsid.ToString(), async, inputs, outputs });
                }
                catch (Exception ex) { Emit("mft-types", new { index = ai, err = $"0x{ex.HResult:X8} {ex.Message}" }); }
                finally { if (t is not null) Marshal.ReleaseComObject(t); }
            }
            for (uint i = 0; i < actCount; i++) acts[i]->Release();
            Marshal.FreeCoTaskMem((nint)acts);
        }
    
    private static unsafe void EncMatrix(int width, int height, int bitrate)
    {
        var outputInfo = new Windows.Win32.Media.MediaFoundation.MFT_REGISTER_TYPE_INFO { guidMajorType = Windows.Win32.PInvoke.MFMediaType_Video, guidSubtype = Windows.Win32.PInvoke.MFVideoFormat_H264 };
        Windows.Win32.Media.MediaFoundation.IMFActivate_unmanaged** acts = null; uint actCount = 0;
        Windows.Win32.PInvoke.MFTEnumEx(Windows.Win32.PInvoke.MFT_CATEGORY_VIDEO_ENCODER, Windows.Win32.Media.MediaFoundation.MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE | Windows.Win32.Media.MediaFoundation.MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER, null, outputInfo, out acts, out actCount);
        var isHardwareList = actCount > 0;
        if (actCount == 0)
            Windows.Win32.PInvoke.MFTEnumEx(Windows.Win32.PInvoke.MFT_CATEGORY_VIDEO_ENCODER, Windows.Win32.Media.MediaFoundation.MFT_ENUM_FLAG.MFT_ENUM_FLAG_SYNCMFT | Windows.Win32.Media.MediaFoundation.MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER, null, outputInfo, out acts, out actCount);
        if (actCount == 0) { Emit("enc-matrix", new { width, height, err = "no mft" }); return; }
        var fnKey = new Guid("314FFBAE-5B41-4C95-9C75-6E9A5F7A2B28");
        var gLowLatency0 = new Guid("9D3ECD55-89E8-490A-970A-0C9548D5A56E");
        var gMaxRefs0 = new Guid("964829ED-94F9-43B4-B74D-EF40944B69A0");
        var gCabac0 = new Guid("EE6CAD62-D305-4248-A50E-E1B255F7CAF8");
        var gMaxBr0 = new Guid("9651EAE4-39B9-4EBF-85EF-D7F444EC7465");
        var gMeanBr0 = typeof(Windows.Win32.Media.MediaFoundation.CODECAPI_AVEncCommonMeanBitRate).GUID;
        var nameBuf = new char[256];
        s_probeOut ??= new byte[16 * 1024 * 1024];
        uint chosen = uint.MaxValue;
        var probeNotes = new List<string>();
        for (uint ai = 0; ai < actCount; ai++)
        {
            string fn = "";
            Windows.Win32.Media.MediaFoundation.IMFTransform? probeT = null;
            MfTalosSession? probeS = null;
            try
            {
                var a0 = (Windows.Win32.Media.MediaFoundation.IMFActivate)Marshal.GetObjectForIUnknown((nint)acts[ai]);
                try { fixed (char* b = nameBuf) { a0.GetString(&fnKey, b, 256, null); fn = new string(b).TrimEnd('\0'); } } catch { }
                Marshal.ReleaseComObject(a0);
                var raw = acts[ai]->ActivateObject(typeof(Windows.Win32.Media.MediaFoundation.IMFTransform).GUID);
                probeT = (Windows.Win32.Media.MediaFoundation.IMFTransform)Marshal.GetObjectForIUnknown((nint)raw);
                Marshal.Release((nint)raw);
                ConfigureMatrixCodec(probeT, 2, false, 0, null, bitrate, gLowLatency0, gMaxRefs0, gCabac0, gMaxBr0, gMeanBr0);
                SetMatrixMediaTypes(probeT, 100, width, height, bitrate, height == 2160 ? 120 : 144);
                probeS = new MfTalosSession(probeT, width * height * 3 / 2, 16 * 1024 * 1024);
                probeT = null;
                var nv12 = new byte[width * height * 3 / 2];
                Array.Fill(nv12, (byte)16, 0, width * height);
                Array.Fill(nv12, (byte)128, width * height, nv12.Length - width * height);
                var gotOne = false;
                for (var f = 0; f < 3 && !gotOne; f++)
                {
                    probeS.Push(nv12, f * 8333L, height == 2160 ? 120 : 144);
                    var tw = Stopwatch.GetTimestamp();
                    while (Stopwatch.GetElapsedTime(tw).TotalMilliseconds < 600)
                    {
                        if (probeS.TryTake(s_probeOut, out _)) { gotOne = true; break; }
                        Thread.Sleep(1);
                    }
                }
                Emit("enc-identity", new { width, height, index = ai, isHardwareList, name = fn, works = gotOne });
                if (gotOne && chosen == uint.MaxValue) chosen = ai;
                if (chosen != uint.MaxValue) { probeS.Dispose(); probeS = null; break; }
            }
            catch (Exception ex)
            {
                probeNotes.Add($"{ai}:{fn}:0x{ex.HResult:X8}");
            }
            finally
            {
                if (probeS is not null) probeS.Dispose(); else if (probeT is not null) Marshal.ReleaseComObject(probeT);
            }
        }
        if (chosen == uint.MaxValue)
        {
            Emit("enc-matrix", new { width, height, err = "no working mft", tried = string.Join(" | ", probeNotes) });
            for (uint i = 0; i < actCount; i++) acts[i]->Release();
            Marshal.FreeCoTaskMem((nint)acts);
            return;
        }

        // name, profile, rcMode, commonLowLatency, maxRefs, cabac
        var cases = new (string Name, uint Profile, uint Rc, bool CommonLl, uint Refs, bool? Cabac)[]
        {
            ("current-rc2", 100, 2, false, 0, null),
            ("rc4-lowdelay-ref1", 100, 4, true, 1, null),
            ("rc4-cavlc-ref1", 100, 4, true, 1, false),
            ("rc0-cbr-ref1", 100, 0, true, 1, null),
            ("rc6-globallowdelay-ref1", 100, 6, true, 1, null),
            ("rc4-baseline66", 66, 4, true, 1, null),
        };
        var gLowLatency = new Guid("9D3ECD55-89E8-490A-970A-0C9548D5A56E");
        var gMaxRefs = new Guid("964829ED-94F9-43B4-B74D-EF40944B69A0");
        var gCabac = new Guid("EE6CAD62-D305-4248-A50E-E1B255F7CAF8");
        var gMaxBr = new Guid("9651EAE4-39B9-4EBF-85EF-D7F444EC7465");
        var gMeanBr = typeof(Windows.Win32.Media.MediaFoundation.CODECAPI_AVEncCommonMeanBitRate).GUID;

        foreach (var c in cases)
        {
            var raw = acts[chosen]->ActivateObject(typeof(Windows.Win32.Media.MediaFoundation.IMFTransform).GUID);
            var transform = (Windows.Win32.Media.MediaFoundation.IMFTransform)Marshal.GetObjectForIUnknown((nint)raw);
            Marshal.Release((nint)raw);
            MfTalosSession? sess = null;
            var stage = "init";
            try
            {
                stage = "codec-props-1";
                ConfigureMatrixCodec(transform, c.Rc, c.CommonLl, c.Refs, c.Cabac, bitrate, gLowLatency, gMaxRefs, gCabac, gMaxBr, gMeanBr);
                stage = "media-types-1";
                SetMatrixMediaTypes(transform, c.Profile, width, height, bitrate, height == 2160 ? 120 : 144);

                stage = "session-1";
                sess = new MfTalosSession(transform, width * height * 3 / 2, 16 * 1024 * 1024);
                transform = null!;
                var bgra = new byte[width * height * 4];
                for (var i = 0; i < bgra.Length; i += 4) { bgra[i] = 40; bgra[i + 1] = 60; bgra[i + 2] = 90; bgra[i + 3] = 255; }
                var outBuf = new byte[16 * 1024 * 1024];
                // 串行 1入1出（SpinWait 轮询）延迟
                var serP50 = new List<double>(); var serPushP50 = new List<double>(); var serTakeP50 = new List<double>();
                for (var f = 0; f < 100; f++)
                {
                    for (var y = 100; y < 700; y += 4)
                        for (var x = (f * 19) % (width - 128); x < (f * 19) % (width - 128) + 120; x += 4)
                        { var at = (y * width + x) * 4; bgra[at] = (byte)(f * 7); bgra[at + 1] = (byte)(255 - f * 3); }
                    var t0 = Stopwatch.GetTimestamp();
                    sess.PushBgra(bgra, width, height, f * 6944L, 144);
                    var t1 = Stopwatch.GetTimestamp();
                    var sw = new SpinWait();
                    while (!sess.TryTake(outBuf, out _))
                    {
                        sw.SpinOnce(sleep1Threshold: -1);
                        if (Stopwatch.GetElapsedTime(t1).TotalMilliseconds > 200) throw new InvalidOperationException("take timeout");
                    }
                    var t2 = Stopwatch.GetTimestamp();
                    if (f >= 20)
                    {
                        serPushP50.Add(Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds);
                        serTakeP50.Add(Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds);
                        serP50.Add(Stopwatch.GetElapsedTime(t0, t2).TotalMilliseconds);
                    }
                }
                serPushP50.Sort(); serTakeP50.Sort(); serP50.Sort();
                sess.Dispose(); sess = null;

                // 流水模式：连续喂入并在每次喂入后非阻塞排空，测持续吞吐 fps 与在途滞后帧数
                var raw2 = acts[chosen]->ActivateObject(typeof(Windows.Win32.Media.MediaFoundation.IMFTransform).GUID);
                var t2ref = (Windows.Win32.Media.MediaFoundation.IMFTransform)Marshal.GetObjectForIUnknown((nint)raw2);
                Marshal.Release((nint)raw2);
                MfTalosSession? s2 = null;
                try
                {
                    stage = "pipeline-config";
                    ConfigureMatrixCodec(t2ref, c.Rc, c.CommonLl, c.Refs, c.Cabac, bitrate, gLowLatency, gMaxRefs, gCabac, gMaxBr, gMeanBr);
                    SetMatrixMediaTypes(t2ref, c.Profile, width, height, bitrate, height == 2160 ? 120 : 144);
                    stage = "pipeline-run";
                    s2 = new MfTalosSession(t2ref, width * height * 3 / 2, 16 * 1024 * 1024);
                    var totalPushed = 0; var totalTaken = 0; var maxInFlight = 0;
                    var steadyT0 = Stopwatch.GetTimestamp();
                    while (totalPushed < 150)
                    {
                        s2.PushBgra(bgra, width, height, totalPushed * 6944L, 144);
                        totalPushed++;
                        while (s2.TryTake(outBuf, out _)) totalTaken++;
                        var inflight = totalPushed - totalTaken;
                        if (inflight > maxInFlight) maxInFlight = inflight;
                    }
                    var steadyMs = Stopwatch.GetElapsedTime(steadyT0).TotalMilliseconds;
                    Emit("enc-matrix", new
                    {
                        width, height, name = c.Name,
                        serP50 = Math.Round(Pct(serP50, .5), 2), serP95 = Math.Round(Pct(serP50, .95), 2),
                        pushP50 = Math.Round(Pct(serPushP50, .5), 2), takeP50 = Math.Round(Pct(serTakeP50, .5), 2),
                        pipeFps = Math.Round(totalPushed * 1000.0 / steadyMs, 1), pipeMsPerFrame = Math.Round(steadyMs / totalPushed, 2), maxInFlight,
                    });
                }
                finally
                {
                    if (s2 is not null) s2.Dispose(); else if (t2ref is not null) Marshal.ReleaseComObject(t2ref);
                }
            }
            catch (Exception ex)
            {
                Emit("enc-matrix", new { width, height, name = c.Name, stage, hr = $"0x{ex.HResult:X8}", err = ex.Message });
            }
            finally
            {
                if (sess is not null) sess.Dispose(); else if (transform is not null) Marshal.ReleaseComObject(transform);
            }
        }
        for (uint i = 0; i < actCount; i++) acts[i]->Release();
        Marshal.FreeCoTaskMem((nint)acts);
    }

    private static void ConfigureMatrixCodec(Windows.Win32.Media.MediaFoundation.IMFTransform transform, uint rc, bool commonLl, uint refs, bool? cabac, int bitrate,
        Guid gLowLatency, Guid gMaxRefs, Guid gCabac, Guid gMaxBr, Guid gMeanBr, int fpsGop = 120)
    {
        transform.GetAttributes(out var attrs);
        try
        {
            try { attrs.GetUINT32(Windows.Win32.PInvoke.MF_TRANSFORM_ASYNC, out var av); if (av != 0) attrs.SetUINT32(Windows.Win32.PInvoke.MF_TRANSFORM_ASYNC_UNLOCK, 1); Console.Error.WriteLine($"[enc-matrix] async={av}"); } catch (Exception ex) { Console.Error.WriteLine("[enc-matrix] async-err=" + ex.Message); }
            attrs.SetUINT32(Windows.Win32.PInvoke.MF_LOW_LATENCY, 1);
        }
        catch { }
        Marshal.ReleaseComObject(attrs);
        var codec = (Windows.Win32.Media.MediaFoundation.ICodecAPI)transform;
        static void Try(Action a) { try { a(); } catch { } }
        Try(() => codec.SetValue(typeof(Windows.Win32.Media.MediaFoundation.CODECAPI_AVLowLatencyMode).GUID, true));
        Try(() => codec.SetValue(typeof(Windows.Win32.Media.MediaFoundation.CODECAPI_AVEncMPVDefaultBPictureCount).GUID, (uint)0));
        Try(() => codec.SetValue(typeof(Windows.Win32.Media.MediaFoundation.CODECAPI_AVEncCommonRateControlMode).GUID, rc));
        Try(() => codec.SetValue(typeof(Windows.Win32.Media.MediaFoundation.CODECAPI_AVEncMPVGOPSize).GUID, (uint)Math.Clamp(fpsGop * 2, 30, 600)));
    }

    private static void SetMatrixMediaTypes(Windows.Win32.Media.MediaFoundation.IMFTransform transform, uint profile, int width, int height, int bitrate, int fpsHint)
    {
        void Apply(int fps)
        {
            Windows.Win32.PInvoke.MFCreateMediaType(out var ot).ThrowOnFailure();
            Windows.Win32.PInvoke.MFCreateMediaType(out var it).ThrowOnFailure();
            try
            {
                ot.SetGUID(Windows.Win32.PInvoke.MF_MT_MAJOR_TYPE, Windows.Win32.PInvoke.MFMediaType_Video);
                ot.SetGUID(Windows.Win32.PInvoke.MF_MT_SUBTYPE, Windows.Win32.PInvoke.MFVideoFormat_H264);
                ot.SetUINT64(Windows.Win32.PInvoke.MF_MT_FRAME_SIZE, ((ulong)width << 32) | (uint)height);
                ot.SetUINT64(Windows.Win32.PInvoke.MF_MT_FRAME_RATE, ((ulong)fps << 32) | 1);
                ot.SetUINT64(Windows.Win32.PInvoke.MF_MT_PIXEL_ASPECT_RATIO, 1UL << 32 | 1);
                ot.SetUINT32(Windows.Win32.PInvoke.MF_MT_INTERLACE_MODE, 2);
                ot.SetUINT32(Windows.Win32.PInvoke.MF_MT_YUV_MATRIX, 1);
                ot.SetUINT32(Windows.Win32.PInvoke.MF_MT_VIDEO_NOMINAL_RANGE, 2);
                ot.SetUINT32(Windows.Win32.PInvoke.MF_MT_AVG_BITRATE, (uint)bitrate);
                ot.SetUINT32(Windows.Win32.PInvoke.MF_MT_MPEG2_PROFILE, profile);
                transform.SetOutputType(0, ot, 0);
                it.SetGUID(Windows.Win32.PInvoke.MF_MT_MAJOR_TYPE, Windows.Win32.PInvoke.MFMediaType_Video);
                it.SetGUID(Windows.Win32.PInvoke.MF_MT_SUBTYPE, Windows.Win32.PInvoke.MFVideoFormat_NV12);
                it.SetUINT64(Windows.Win32.PInvoke.MF_MT_FRAME_SIZE, ((ulong)width << 32) | (uint)height);
                it.SetUINT64(Windows.Win32.PInvoke.MF_MT_FRAME_RATE, ((ulong)fps << 32) | 1);
                it.SetUINT64(Windows.Win32.PInvoke.MF_MT_PIXEL_ASPECT_RATIO, 1UL << 32 | 1);
                it.SetUINT32(Windows.Win32.PInvoke.MF_MT_INTERLACE_MODE, 2);
                it.SetUINT32(Windows.Win32.PInvoke.MF_MT_YUV_MATRIX, 1);
                it.SetUINT32(Windows.Win32.PInvoke.MF_MT_VIDEO_NOMINAL_RANGE, 2);
                transform.SetInputType(0, it, 0);
            }
            finally { Marshal.ReleaseComObject(ot); Marshal.ReleaseComObject(it); }
        }
        try { Apply(Math.Clamp(fpsHint, 1, 240)); }
        catch (COMException) { Apply(Math.Min(Math.Clamp(fpsHint, 1, 240), 60)); }
    }

    private static unsafe void Nv12AndSessionSplit(int width, int height)
    {
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < bgra.Length; i++) bgra[i] = (byte)(i * 7);
        var nv12 = new byte[width * height * 3 / 2];
        var convTimes = new List<double>();
        for (var i = 0; i < 60; i++)
        {
            var t = Stopwatch.GetTimestamp();
            TalosYuv.ToNv12(bgra, nv12, width, height);
            convTimes.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }
        convTimes.Sort();
        Emit("tonv12-bench", new { width, height, p50 = Math.Round(Pct(convTimes, .5), 2), p95 = Math.Round(Pct(convTimes, .95), 2) });

        // 预转换 NV12 直接 Push vs PushBgra 对比，拆出 ToNv12 与 MFT 内部耗时。
        foreach (var preconverted in new[] { false, true })
        {
            var backend = new WindowsTalosVideo();
            using var enc = backend.TryCreateEncoder(width, height, 144, 80_000_000, out _);
            if (enc is null) return;
            var f = enc.GetType().GetField("_session", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var sess = (MfTalosSession)f.GetValue(enc)!;
            var pushTimes = new List<double>(); var takeTimes = new List<double>(); var outBuf = new byte[16 * 1024 * 1024];
            for (var i = 0; i < 120; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                if (preconverted) sess.Push(nv12, i * 6944L, 144); else sess.PushBgra(bgra, width, height, i * 6944L, 144);
                var t1 = Stopwatch.GetTimestamp();
                while (!sess.TryTake(outBuf, out _)) Thread.Sleep(0);
                var t2 = Stopwatch.GetTimestamp();
                if (i >= 20) { pushTimes.Add(Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds); takeTimes.Add(Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds); }
            }
            pushTimes.Sort(); takeTimes.Sort();
            Emit("session-split", new { width, height, preconverted, pushP50 = Math.Round(Pct(pushTimes, .5), 2), takeP50 = Math.Round(Pct(takeTimes, .5), 2), totalP50 = Math.Round(Pct(pushTimes, .5) + Pct(takeTimes, .5), 2) });
        }
    }

    private static unsafe void PipeEncodeBench(int width, int height, int fps, int bitrate, int frames)
    {
        var backend = new WindowsTalosVideo();
        using var enc = backend.TryCreateEncoder(width, height, fps, bitrate, out var note);
        Emit("enc-create", new { width, height, fps, note });
        if (enc is null) return;
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < bgra.Length; i += 4) { bgra[i] = 40; bgra[i + 1] = 60; bgra[i + 2] = 90; bgra[i + 3] = 255; }
        var times = new List<double>(); var totalBytes = 0L; var produced = 0;
        var packets = new List<byte[]>();
        var warm = 20;
        for (var f = 0; f < frames; f++)
        {
            // 移动亮条制造持续画面变化
            var barX = (f * 17) % (width - 128);
            for (var y = 100; y < 700; y += 2)
                for (var x = barX; x < barX + 120; x += 2)
                {
                    var at = (y * width + x) * 4;
                    var v = (byte)((f * 13) & 0xff);
                    bgra[at] = v; bgra[at + 1] = (byte)(255 - v); bgra[at + 2] = 200;
                }
            var t0 = Stopwatch.GetTimestamp();
            var pkt = enc.Encode(bgra, f * 1_000_000L / fps, f == 0);
            var ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (pkt is not null) packets.Add(pkt.AnnexB);
            if (f >= warm)
            {
                times.Add(ms);
                if (pkt is not null) { totalBytes += pkt.AnnexB.Length; produced++; }
            }
        }
        times.Sort();
        Emit("enc-bench", new { width, height, fps, note, p50 = Math.Round(Pct(times, .5), 2), p95 = Math.Round(Pct(times, .95), 2), avgBytes = produced > 0 ? totalBytes / produced : 0, produced });
        using var dec = backend.TryCreateDecoder(width, height, out var dnote);
        Emit("dec-create", new { width, height, note = dnote });
        if (dec is not null && packets.Count > 20)
        {
            var dtimes = new List<double>();
            foreach (var p in packets)
            {
                var dt = Stopwatch.GetTimestamp();
                dec.Decode(p, 0);
                dtimes.Add(Stopwatch.GetElapsedTime(dt).TotalMilliseconds);
            }
            dtimes.Sort();
            Emit("dec-bench", new { width, height, p50 = Math.Round(Pct(dtimes, .5), 2), p95 = Math.Round(Pct(dtimes, .95), 2), count = dtimes.Count });
        }
    }

    private static double Pct(List<double> sorted, double p) => sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)(sorted.Count * p), 0, sorted.Count - 1)];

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
