using System.Collections.Concurrent;
using System.Net;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

public sealed class TalosLinkResilienceTests
{
    [Fact]
    public async Task LockScreenPauseKeepsSessionAliveAndResumesCaptureAndInput()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var desktop = new SwitchableDesktop(160, 90);
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.Control, identity,
            (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);

        var frames = 0;
        client.Frame += _ => Interlocked.Increment(ref frames);
        client.RequestFullUpdate();
        await WaitAsync(() => Volatile.Read(ref frames) > 0, timeout.Token);
        // 等控制权限 epoch 生效后再测键鼠。
        await WaitAsync(() => client.Mode == TalosMode.Control, timeout.Token);

        desktop.Locked = true;
        Thread.Sleep(1200); // 远超旧实现 5 次 × 50ms = 250ms 的杀会话窗口
        client.SendKey(true, 0x41); client.SendKey(false, 0x41);
        client.SendText("锁屏期间"); client.SendPointer(10, 10, 0); client.SendWheel(0, 0, 0, -120);
        await Task.Delay(200, timeout.Token);

        Assert.True(client.IsAlive, "锁屏期间 TalosLink 会话必须保活");
        Assert.True(server.Connected, "锁屏期间服务端不得关闭会话");
        Assert.True(desktop.CaptureAttempts > 5, "锁屏期间必须持续退避重试捕获而不是放弃");

        var beforeUnlock = Volatile.Read(ref frames);
        desktop.Locked = false;
        client.SendKey(true, 0x42);
        using var resumeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await WaitAsync(() => Volatile.Read(ref frames) >= beforeUnlock + 2, resumeTimeout.Token);
        await WaitAsync(() => desktop.Writes.Contains("key:True:66"), resumeTimeout.Token);
        Assert.True(client.IsAlive);
    }

    [Fact]
    public async Task MonitorGeometryChangeIsFollowedWithoutReconnect()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var desktop = new SwitchableDesktop(160, 90);
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.View, identity,
            (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);

        var sizes = new ConcurrentQueue<(int W, int H)>();
        client.Frame += f => sizes.Enqueue((f.ScreenWidth, f.ScreenHeight));
        client.RequestFullUpdate();
        await WaitAsync(() => sizes.Any(s => s.W == 160 && s.H == 90), timeout.Token);

        desktop.ResizeMonitors(320, 180);
        await WaitAsync(() => sizes.Any(s => s.W == 320 && s.H == 180), timeout.Token);
        Assert.True(client.IsAlive && server.Connected);
        Assert.Equal(320, client.Width);
        Assert.Equal(180, client.Height);
    }

    [Fact]
    public void FitUsesBilinearInsteadOfNearestNeighbor()
    {
        var pixels = new byte[2 * 2 * 4];
        for (var y = 0; y < 2; y++)
        {
            pixels[(y * 2 + 1) * 4] = 255; pixels[(y * 2 + 1) * 4 + 1] = 255; pixels[(y * 2 + 1) * 4 + 2] = 255; pixels[(y * 2 + 1) * 4 + 3] = 255;
        }
        using var source = new TalosCapture(pixels, 2, 2);
        using var fitted = TalosFrames.Fit(source, 8, 2);
        Assert.Equal(8, fitted.Width);
        var mid = fitted.Bgra[3 * 4];
        Assert.InRange(mid, 1, 254); // 最近邻只会产出 0 或 255
        Assert.Equal(0, fitted.Bgra[0]);
        Assert.Equal(255, fitted.Bgra[7 * 4]);
        Assert.Equal(255, fitted.Bgra[3]);
        using var same = TalosFrames.Fit(source, 2, 2);
        Assert.Same(source, same);
    }

    [Fact]
    public void AdaptiveBitrateFloorProtectsDesktopText()
    {
        using var sender = new TalosVideoSender(null, false, 120);
        using var frame1080 = new TalosCapture(new byte[1920 * 1080 * 4], 1920, 1080);
        _ = sender.Encode(frame1080, 0, true, false);
        for (var i = 0; i < 200; i++) sender.ObserveWindow(100, true, 30);
        Assert.Equal(1920 * 1080 * 8, sender.TargetBitrate);
    }

    private static async Task WaitAsync(Func<bool> predicate, CancellationToken token)
    {
        while (!predicate()) await Task.Delay(25, token);
    }

    private sealed class SwitchableDesktop(int width, int height) : ITalosDesktop
    {
        private volatile bool _locked;
        private int _width = width, _height = height;
        private TalosMonitor[] _monitors = [new("test", "switchable", width, height)];
        public bool Locked { get => _locked; set => _locked = value; }
        public int CaptureAttempts;
        public readonly ConcurrentQueue<string> Writes = new();
        public IReadOnlyList<TalosMonitor> Monitors { get { lock (this) return _monitors; } }
        public TalosMonitor? RefreshMonitor(string monitorId)
        {
            lock (this) return Monitors.FirstOrDefault(m => m.Id == monitorId) ?? Monitors.FirstOrDefault();
        }
        public void ResizeMonitors(int w, int h)
        {
            lock (this) { _width = w; _height = h; _monitors = [new("test", "switchable", w, h)]; }
        }
        public TalosCapture Capture(string monitorId)
        {
            var attempt = Interlocked.Increment(ref CaptureAttempts);
            if (Locked) throw new InvalidOperationException("锁屏或安全桌面不能共享");
            int w, h;
            lock (this) { w = _width; h = _height; }
            var pixels = new byte[w * h * 4];
            // 模拟真实桌面存在细微像素更新，避免无损差分编码因零变化跳帧导致恢复后断言空等。
            pixels[0] = (byte)(attempt & 0xFF); pixels[1] = (byte)((attempt >> 8) & 0xFF);
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return new TalosCapture(pixels, w, h);
        }
        public TalosCapture? CaptureIfUpdated(string monitorId) => Capture(monitorId);
        private void GuardInput(string entry)
        { if (Locked) throw new InvalidOperationException("锁屏或安全桌面不能共享"); Writes.Enqueue(entry); }
        public void Key(bool down, int keysym) => GuardInput($"key:{down}:{keysym}");
        public void Text(string text) => GuardInput("text:" + text);
        public void Pointer(int x, int y, int buttons) => GuardInput($"pointer:{x}:{y}:{buttons}");
        public void Wheel(int delta, bool horizontal) => GuardInput($"wheel:{delta}:{horizontal}");
        public void ReleaseAll() { }
        public void Dispose() { }
    }
}
