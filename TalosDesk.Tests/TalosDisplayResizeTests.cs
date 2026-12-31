using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Security.Authentication;
using Avalonia;
using TalosDesk.Remote;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

public sealed class TalosDisplayResizeTests
{
    [Fact]
    public void V7IsPreferredAndNegotiatesVersion7()
    {
        Assert.Equal(new SslApplicationProtocol[] { TalosWire.V7, TalosWire.V6, TalosWire.V5 }, TalosWire.Protocols);
        Assert.Equal(7, TalosWire.NegotiatedVersion(TalosWire.V7));
        Assert.True(TalosWire.IsSupportedVersion(7));
        Assert.False(TalosWire.IsSupportedVersion(8));
        Assert.Throws<InvalidDataException>(() => TalosWire.NegotiatedVersion(new SslApplicationProtocol("taloslink/8")));

        var nonce = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var proof7 = TalosWire.Proof("code", nonce, TalosMode.View, "c", "s", 7);
        Assert.NotEqual(TalosWire.Proof("code", nonce, TalosMode.View, "c", "s", 6), proof7);
    }

    [Fact]
    public async Task ResizePacketIsGatedToV7AndRoundTrips()
    {
        var payload = TalosWire.Pack(w => { w.Write(960); w.Write(540); });
        using (var v6Stream = new MemoryStream())
        using (var v6 = new TalosWire(v6Stream, 6))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => v6.Send(TalosPacket.Resize, payload, CancellationToken.None));
            Assert.Equal(0, v6Stream.Length);
        }

        // v6 线上字节头里塞入 Resize(22) 必须被拒读,不能交给业务循环。
        var raw = new byte[9 + payload.Length];
        raw[0] = 0x54; raw[1] = 0x4c; raw[2] = 0x4b; raw[3] = 6; raw[4] = (byte)TalosPacket.Resize;
        raw[5] = 0; raw[6] = 0; raw[7] = 0; raw[8] = (byte)payload.Length;
        payload.CopyTo(raw, 9);
        using (var rawStream = new MemoryStream(raw))
        using (var reader6 = new TalosWire(rawStream, 6))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => reader6.Read(CancellationToken.None));
        }

        using var v7Stream = new MemoryStream();
        using var v7 = new TalosWire(v7Stream, 7);
        await v7.Send(TalosPacket.Resize, payload, CancellationToken.None);
        v7Stream.Position = 0;
        var packet = await v7.Read(CancellationToken.None);
        Assert.Equal(TalosPacket.Resize, packet.Type);
        Assert.Equal(payload, packet.Data);
    }

    [Fact]
    public async Task WorkerWireCarriesResizeMessage()
    {
        var payload = TalosWire.Pack(w => { w.Write(1712); w.Write(932); });
        using var stream = new MemoryStream();
        await TalosWorkerWire.SendAsync(stream, TalosWorkerMessage.Resize, payload, CancellationToken.None);
        stream.Position = 0;
        var message = await TalosWorkerWire.ReadAsync(stream, CancellationToken.None);
        Assert.NotNull(message);
        Assert.Equal(TalosWorkerMessage.Resize, message.Value.Type);
        Assert.Equal(payload, message.Value.Payload);
    }

    [Fact]
    public void NormalizeTargetAlignsEvenAndRejectsOutOfBounds()
    {
        Assert.Equal(((int Width, int Height)?)(1712, 932), TalosDisplayModePlanner.NormalizeTarget(1713, 933));
        Assert.Equal(((int Width, int Height)?)(1920, 1080), TalosDisplayModePlanner.NormalizeTarget(1920, 1080));
        Assert.Null(TalosDisplayModePlanner.NormalizeTarget(100, 100));
        Assert.Null(TalosDisplayModePlanner.NormalizeTarget(0, 800));
        Assert.Null(TalosDisplayModePlanner.NormalizeTarget(9000, 600));
        Assert.Null(TalosDisplayModePlanner.NormalizeTarget(8192, 8192));
    }

    [Fact]
    public void SelectBestModeMatchesAspectThenClosestPixels()
    {
        (int Width, int Height)[] modes = [(1280, 1024), (1920, 1080), (1280, 800)];
        Assert.Equal(((int Width, int Height)?)(1920, 1080), TalosDisplayModePlanner.SelectBestMode(modes, 1700, 930));
        Assert.Equal(((int Width, int Height)?)(1280, 800), TalosDisplayModePlanner.SelectBestMode(modes, 1280, 800));

        (int Width, int Height)[] sameRatio = [(3840, 2160), (1920, 1080), (1280, 720)];
        Assert.Equal(((int Width, int Height)?)(1920, 1080), TalosDisplayModePlanner.SelectBestMode(sameRatio, 1880, 1050));
        Assert.Null(TalosDisplayModePlanner.SelectBestMode([], 1920, 1080));
    }

    [Fact]
    public async Task ClientResizeRequestsRemoteDisplaySizeAndDeduplicates()
    {
        using var host = TalosIdentity.Create();
        using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var desktop = new ResizeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        Assert.Equal(7, client.ProtocolVersion);
        client.RequestFullUpdate();

        client.Resize(961, 541);
        await desktop.Resized.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.Equal(("test", 960, 540), desktop.Sizes[0]);

        // 相同归一化尺寸与非法小尺寸均不重复下发;合法新尺寸继续下发且会话保持存活。
        client.Resize(960, 540);
        client.Resize(100, 100);
        await Task.Delay(300, timeout.Token);
        Assert.Single(desktop.Sizes);

        client.Resize(1280, 720);
        await WaitAsync(() => desktop.Sizes.Count >= 2, timeout.Token);
        Assert.Equal(("test", 1280, 720), desktop.Sizes[1]);
        Assert.True(client.IsAlive);
    }

    [Fact]
    public async Task InitialResize_WaitsForMeasuredPaneBoundsInsteadOfFallbackSize()
    {
        using var host = TalosIdentity.Create();
        using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var desktop = new ResizeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);

        RemotePane pane = AvaloniaUi.Run(() =>
        {
            var p = new RemotePane("TalosLink", "127.0.0.1", (_, _) => client) { Protocol = "taloslink" };
            typeof(RemotePane).GetMethod("AttachSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(p, [client, null, 0]);
            return p;
        });

        try
        {
            Assert.Equal(0, pane.Bounds.Width);
            await Task.Delay(600, timeout.Token);
            lock (desktop.Sizes) Assert.Empty(desktop.Sizes);

            AvaloniaUi.Run(() =>
            {
                pane.Measure(new Size(1712, 932));
                pane.Arrange(new Rect(0, 0, 1712, 932));
            });
            AvaloniaUi.WaitUntil(() => { lock (desktop.Sizes) return desktop.Sizes.Count > 0; });
            lock (desktop.Sizes) Assert.Equal(("test", 1712, 932), Assert.Single(desktop.Sizes));
        }
        finally
        {
            AvaloniaUi.Run(() => pane.Dispose());
        }
    }

    private static async Task WaitAsync(Func<bool> predicate, CancellationToken token)
    {
        while (!predicate()) await Task.Delay(25, token);
    }

    private sealed class ResizeDesktop : ITalosDesktop, ITalosDisplayResize
    {
        private int _count;
        public TaskCompletionSource Resized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(string MonitorId, int Width, int Height)> Sizes { get; } = new();
        public IReadOnlyList<TalosMonitor> Monitors { get; } = [new("test", "resize fake", 1280, 800)];
        public TalosCapture Capture(string monitorId) => new(new byte[128 * 72 * 4], 128, 72);
        public void Key(bool down, int keysym) { }
        public void Text(string text) { }
        public void Pointer(int x, int y, int buttons) { }
        public void Wheel(int delta, bool horizontal) { }
        public void ReleaseAll() { }
        public void Dispose() { }
        public bool TrySetDisplaySize(string? monitorId, int width, int height)
        {
            lock (Sizes) Sizes.Add((monitorId ?? "", width, height));
            if (Interlocked.Increment(ref _count) == 1) Resized.TrySetResult();
            return true;
        }
    }
}
