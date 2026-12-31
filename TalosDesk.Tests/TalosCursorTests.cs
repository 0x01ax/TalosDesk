using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Platform;
using TalosDesk.Remote;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

[Collection("Talos pointer stress")]
public sealed class TalosCursorTests
{
    private static readonly RemotePointerShape Shape = new([0, 0, 0, 255, 255, 255, 255, 128, 0, 0, 0, 0, 0, 0, 0, 255], 2, 2, 1, 1);

    [Fact]
    public void V5RequiresIndependentCursorAndRejectsOldCapabilities()
    {
        var capabilities = new TalosCapabilities(1, 1, Features: TalosFeatures.SeparateCursor);
        Assert.Equal(18, capabilities.Pack().Length);
        Assert.Equal(TalosFeatures.SeparateCursor, TalosCapabilities.Parse(capabilities.Pack()).Features);
        for (var version = 1; version < 5; version++)
        {
            Assert.Throws<InvalidDataException>(() => capabilities.Pack(version));
            Assert.Throws<InvalidDataException>(() => TalosCapabilities.Parse(capabilities.Pack(), version));
        }
        Assert.Throws<InvalidDataException>(() => TalosCapabilities.Parse((capabilities with { Features = TalosFeatures.None }).Pack()));
        Assert.Equal(3, TalosWire.Protocols.Count); Assert.Equal(TalosWire.V7, TalosWire.Protocols[0]); Assert.Equal(TalosWire.V6, TalosWire.Protocols[1]); Assert.Equal(TalosWire.V5, TalosWire.Protocols[2]);
        Assert.Equal(7, TalosWire.NegotiatedVersion(TalosWire.V7)); Assert.Equal(6, TalosWire.NegotiatedVersion(TalosWire.V6)); Assert.Equal(5, TalosWire.NegotiatedVersion(TalosWire.V5));
        Assert.Throws<InvalidDataException>(() => TalosWire.NegotiatedVersion(default));
    }

    [Fact]
    public async Task OldWireRejectsCursorWhileNewWireAllowsBoundedShape()
    {
        using var stream = new MemoryStream();
        using var old = new TalosWire(stream, 3);
        await Assert.ThrowsAsync<InvalidDataException>(() => old.Send(TalosPacket.Cursor, [], CancellationToken.None));
        using var currentStream = new MemoryStream();
        using var current = new TalosWire(currentStream, 5);
        var pixels = new byte[128 * 128 * 4];
        var packet = new TalosCursorPacket(1, new(2, 3, 64, 64, true, new(pixels, 128, 128, 4, 5)), true);
        await current.Send(TalosPacket.Cursor, packet.Pack(), CancellationToken.None);
        currentStream.Position = 0;
        var received = await current.Read(CancellationToken.None);
        Assert.Equal(TalosPacket.Cursor, received.Type);
        Assert.Equal(pixels, TalosCursorPacket.Parse(received.Data).Cursor.Shape!.Bgra);
    }

    [Fact]
    public void CursorCacheAcceptsMovesWithoutResendingShapeAndDropsOldSequences()
    {
        var cache = new TalosCursorCache();
        RemoteCursorUpdate? Receive(long seq, int x, bool shape, bool visible = true, int width = 64, long id = 1) =>
            cache.Accept(TalosCursorPacket.Parse(new TalosCursorPacket(seq,
                new(x, 1, width, 64, visible, shape ? Shape : null), shape, id).Pack()));
        var first = Receive(1, 1, true)!; var moved = Receive(2, 2, false)!;
        Assert.Null(Receive(1, 9, true));
        Assert.Equal(1, first.X); Assert.Equal(2, moved.X);
        Assert.Same(first.State.Shape, moved.State.Shape);
        Assert.False(Receive(3, 3, false, false)!.State.Visible);
        var resized = Receive(4, 4, false, true, 128)!;
        Assert.Equal(128, resized.State.DesktopWidth); Assert.Same(first.State.Shape, resized.State.Shape);
        Assert.Null(Receive(5, 5, false, id: 2)); Assert.True(cache.NeedsShape);
        Assert.Same(resized, cache.Latest);
        var repaired = Receive(6, 6, true, id: 2)!;
        Assert.False(cache.NeedsShape); Assert.Equal(6, repaired.X); Assert.Same(repaired, cache.Latest);
    }

    [Fact]
    public void MalformedCursorCannotAllocateUnboundedShapeOrUseInvalidHotspot()
    {
        var packet = new TalosCursorPacket(1, new(0, 0, 64, 64, true, Shape), true).Pack();
        var huge = packet.ToArray(); huge[33] = huge[34] = 255;
        Assert.Throws<InvalidDataException>(() => TalosCursorPacket.Parse(huge));
        var hotspot = packet.ToArray(); hotspot[37] = 9;
        Assert.Throws<InvalidDataException>(() => TalosCursorPacket.Parse(hotspot));
        Assert.Throws<InvalidDataException>(() => TalosCursorPacket.Parse(packet[..^1]));
        Assert.Throws<InvalidDataException>(() => new TalosCursorPacket(0, new(0, 0, 64, 64, true, Shape), true).Pack());
        Assert.Throws<InvalidDataException>(() => new TalosCursorPacket(1, new(64, 0, 64, 64, true, null), false).Pack());
    }

    [Fact]
    public void OutsideSharedMonitorIsDistinctFromExplicitCursorHide()
    {
        var outside = new TalosCursorPacket(1, new(0, 10, 64, 64, true, null, OutsideSharedDesktop: true), false);
        var received = TalosCursorPacket.Parse(outside.Pack());
        Assert.True(received.Cursor.Visible); Assert.True(received.Cursor.OutsideSharedDesktop);
        var hidden = TalosCursorPacket.Parse(new TalosCursorPacket(2, received.Cursor with { Visible = false }, false).Pack());
        Assert.False(hidden.Cursor.Visible);
    }

    [Fact]
    public void CursorRasterPreservesTransparencyAlphaAndContrastingMonochromePixels()
    {
        byte[] black = [0, 0, 0, 0, 128, 0, 0, 0, 255, 255, 255, 0, 0, 0, 0, 0];
        byte[] white = [255, 255, 255, 0, 255, 127, 127, 0, 0, 0, 0, 0, 255, 255, 255, 0];
        var shape = TalosCursorPixels.Compose(black, white, 4, 1, 1, 0);
        Assert.Equal(128, shape.Bgra[7]);
        Assert.Equal(255, shape.Bgra[4]);
        Assert.Equal(0, shape.Bgra[8]); Assert.Equal(255, shape.Bgra[11]);
        Assert.Equal(255, shape.Bgra[12]); Assert.Equal(255, shape.Bgra[15]); // 反色点旁白边。
        Assert.Equal(0, shape.Bgra[3]);
        Assert.Equal(1, shape.HotspotX);
    }

    [Fact]
    public async Task CursorMessageCanInterleaveInsideLargeTlsVideoWithoutCorruptingReassembly()
    {
        using var stream = new PausedWriteStream();
        using var wire = new TalosWire(stream, 5);
        var payload = new byte[100000]; Random.Shared.NextBytes(payload);
        var frame = new TalosVideoFrame(TalosCodec.Bgra, 1, 1, 0, 64, 64, true, payload).Pack();
        var send = TalosFrameChunks.Send(wire, frame, CancellationToken.None);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var cursor = wire.Send(TalosPacket.Cursor, new TalosCursorPacket(1, new(1, 2, 64, 64, true, Shape), true).Pack(), CancellationToken.None);
        stream.Continue.TrySetResult();
        await Task.WhenAll(send, cursor).WaitAsync(TimeSpan.FromSeconds(3));
        stream.Position = 0;
        var assembler = new TalosFrameChunkReader(); byte[]? result = null;
        var types = new List<TalosPacket>();
        while (stream.Position < stream.Length)
        {
            var packet = await wire.Read(CancellationToken.None); types.Add(packet.Type);
            if (packet.Type == TalosPacket.FrameChunk) result = assembler.Push(packet.Data) ?? result;
            else Assert.Equal(Shape.Bgra, TalosCursorPacket.Parse(packet.Data).Cursor.Shape!.Bgra);
        }
        Assert.Equal(TalosPacket.FrameChunk, types[0]); Assert.Equal(TalosPacket.Cursor, types[1]);
        Assert.Equal(frame, result);
    }

    [Fact]
    public void MissingOversizedAndOutOfOrderVideoChunksFailClosed()
    {
        byte[] Chunk(int total, int offset, int count) => TalosWire.Pack(w => { w.Write(total); w.Write(offset); w.Write(new byte[count]); });
        Assert.Throws<InvalidDataException>(() => new TalosFrameChunkReader().Push(Chunk(TalosWire.MaxPayload + 1, 0, 1)));
        Assert.Throws<InvalidDataException>(() => new TalosFrameChunkReader().Push(Chunk(100, 1, 10)));
        var reader = new TalosFrameChunkReader(); Assert.Null(reader.Push(Chunk(100, 0, 10)));
        Assert.Throws<InvalidDataException>(() => reader.Push(Chunk(100, 11, 10)));
    }

    [Theory]
    [InlineData(TalosMode.Control)]
    [InlineData(TalosMode.View)]
    public async Task RealTlsCursorKeepsUpdatingWhileVideoIsUnavailableAndNoCursorIsBurned(TalosMode mode)
    {
        // 断言的是干净帧像素逐字节送达;有硬件 H.264 编码器的机器会走有损压缩产生 ±1 量化,
        // 这里强制无编码器后端走无损 BGRA,避免测试结果依赖宿主机是否装有编码器 MFT。
        var previousVideo = PlatformServices.TalosVideo;
        PlatformServices.TalosVideo = new LosslessOnlyVideo();
        try
        {
            using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var desktop = new CursorDesktop { VideoUnavailable = true };
            await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
            using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, mode,
                identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
            Assert.Equal(7, client.ProtocolVersion); Assert.True(client.HasIndependentCursor);
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hidden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new TaskCompletionSource<RemoteFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.CursorUpdate += u =>
            {
                if (u.State.Available && u.State.Visible) seen.TrySetResult();
                if (!u.State.Available) hidden.TrySetResult();
                if (u.X == 40 && u.Y == 41) moved.TrySetResult();
            };
            client.Frame += f => frame.TrySetResult(f);
            client.RequestFullUpdate();
            await seen.Task.WaitAsync(timeout.Token);
            desktop.Cursor = desktop.Cursor! with { X = 40, Y = 41 };
            await moved.Task.WaitAsync(timeout.Token);
            RemoteCursorUpdate? replay = null;
            client.CursorUpdate += u => replay = u;
            client.RequestFullUpdate();
            Assert.NotNull(replay); Assert.Equal(40, replay.X); Assert.Equal(41, replay.Y);
            Assert.False(frame.Task.IsCompleted);
            var monitors = desktop.Monitors; desktop.Monitors = [];
            desktop.Cursor = null;
            await hidden.Task.WaitAsync(timeout.Token);
            desktop.Monitors = monitors;
            desktop.VideoUnavailable = false;
            var pixels = await frame.Task.WaitAsync(timeout.Token);
            Assert.Equal(0x22, (pixels.Source ?? pixels.Block)[0]);
            Assert.True(desktop.CleanCalls > 0); Assert.Equal(0, desktop.BurnedCalls);
        }
        finally { PlatformServices.TalosVideo = previousVideo; }
    }

    private sealed class LosslessOnlyVideo : ITalosVideoBackend
    {
        public ITalosVideoEncoder? TryCreateEncoder(int width, int height, int framesPerSecond, int bitrate, out string note)
        { note = "test lossless"; return null; }
        public ITalosVideoDecoder? TryCreateDecoder(int width, int height, out string note)
        { note = "test lossless"; return null; }
    }

    [Fact]
    public async Task NewClientRejectsLegacyTlsServerWithoutNegotiationFallback()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync(timeout.Token);
            using var tls = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = host.Certificate, ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, ApplicationProtocols = [new SslApplicationProtocol("taloslink/3")]
                }, timeout.Token);
                // Windows may complete TLS with no ALPN instead of rejecting the handshake.
                Assert.Throws<InvalidDataException>(() => TalosWire.NegotiatedVersion(tls.NegotiatedApplicationProtocol));
            }
            catch (Exception e) when (e is AuthenticationException or IOException) { }
        });
        var error = await Record.ExceptionAsync(async () =>
        {
            using var client = await TalosClient.Connect(IPAddress.Loopback, port, "test", TalosMode.View, identity,
                (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        });
        Assert.NotNull(error);
        Assert.True(error is AuthenticationException or IOException or InvalidDataException, error.ToString());
        await server.WaitAsync(timeout.Token);
    }

    [Fact]
    public void LocalControllerCannotBePulledBackByServerAndViewerUsesNativeDesktopCoordinates() => AvaloniaUi.Run(() =>
    {
        var session = new CursorSession(); using var pane = Pane(session);
        Set(pane, "_serverPointer", (10, 15)); Call(pane, "TrackLocalPointer", 50, 60);
        Assert.Equal((10, 15), ((int, int))Field(pane, "_serverPointer")!);
        Call(pane, "ApplyPointer", new RemotePointerState(Shape, true, 128, 128));
        var translate = (TranslateTransform)Field(pane, "_cursorTranslate")!;
        Assert.Equal(50d, translate.X); Assert.Equal(60d, translate.Y);
        Call(pane, "ApplyPointer", new RemotePointerState(Shape, true, 128, 128, OutsideSharedDesktop: true));
        Assert.True(((Control)Field(pane, "_cursorLayer")!).IsVisible); Assert.Equal(50d, translate.X);
        session.Local = false; Call(pane, "UpdateCursorOverlay");
        Assert.False(((Control)Field(pane, "_cursorLayer")!).IsVisible);
        Call(pane, "ApplyPointer", new RemotePointerState(Shape, true, 128, 128));
        session.Local = false; Call(pane, "UpdateCursorOverlay");
        Assert.Equal(5d, translate.X); Assert.Equal(7.5, translate.Y); Assert.NotNull(pane.Cursor);
        session.Local = true; Call(pane, "ApplyPointer", new RemotePointerState(Shape, false, 128, 128));
        Assert.False(((Control)Field(pane, "_cursorLayer")!).IsVisible); Assert.NotNull(pane.Cursor);
    });

    [Fact]
    public void CursorPositionsCoalesceAndOldSessionMailboxCannotOverwriteNewOne() => AvaloniaUi.Run(() =>
    {
        var old = new CursorSession(); using var pane = Pane(old);
        old.Move(1, 30, 31);
        var current = new CursorSession(); Call(pane, "AttachSession", current, null!, 0);
        for (var i = 0; i < 10000; i++) current.Move(i + 1, i % 64, (i + 1) % 64);
        current.Move(3, 1, 2); old.Move(2, 1, 2); Dispatcher.UIThread.RunJobs(null);
        Assert.Equal((15, 16), ((int, int))Field(pane, "_serverPointer")!);
    });

    [Theory]
    [InlineData(1d)]
    [InlineData(1.25d)]
    [InlineData(1.5d)]
    [InlineData(2d)]
    public void LayoutUsesActualPhysicalPixelsForBothNativeAndOverlayHotspots(double dpi)
    {
        var shape = new RemotePointerShape(new byte[3 * 5 * 4], 3, 5, 1, 3);
        Assert.True(CursorLayout.TryCreate(shape, 2d / (3 * dpi), 3d / (5 * dpi), dpi, out var layout));
        Assert.Equal(2, layout.Width); Assert.Equal(3, layout.Height);
        Assert.Equal(1, layout.HotspotX); Assert.Equal(2, layout.HotspotY);
        Assert.Equal(layout.HotspotX, layout.DipHotspotX * dpi);
        Assert.Equal(layout.HotspotY, layout.DipHotspotY * dpi);
        Assert.False(CursorLayout.TryCreate(shape, double.NaN, 1, dpi, out _));
        Assert.False(CursorLayout.TryCreate(shape, 1, 1, 0, out _));
    }

    [Fact]
    public void AtomicCursorMailboxCannotMixShapesWithOldPositionsOrApplyReplayBackwards() => AvaloniaUi.Run(() =>
    {
        var session = new CursorSession { Local = false }; using var pane = Pane(session);
        session.Move(5, 10, 11); Dispatcher.UIThread.RunJobs(null);
        var changed = Shape with { HotspotX = 0 };
        session.Move(7, 30, 31, new(changed, true, 128, 128));
        session.Move(6, 20, 21); Dispatcher.UIThread.RunJobs(null);
        Assert.Same(changed, ((RemotePointerState)Field(pane, "_pointer")!).Shape);
        Assert.Equal((30, 31), Field(pane, "_serverPointer"));
        session.Move(5, 0, 1); Dispatcher.UIThread.RunJobs(null);
        Assert.Equal((30, 31), Field(pane, "_serverPointer"));
    });

    [Fact]
    public void ReattachClearsCursorPixelsFailureFlagsAndAcceptsNewSequenceOne() => AvaloniaUi.Run(() =>
    {
        var old = new CursorSession { Local = false }; using var pane = Pane(old);
        old.Move(100, 10, 11); Dispatcher.UIThread.RunJobs(null);
        Assert.True(((Control)Field(pane, "_cursorLayer")!).IsVisible);
        var fresh = new CursorSession { Local = false };
        Call(pane, "AttachSession", fresh, null!, 0);
        Assert.Null(Field(pane, "_pointer")); Assert.Null(Field(pane, "_serverPointer"));
        Assert.Null(((Image)Field(pane, "_cursorImage")!).Source);
        Assert.False((bool)Field(pane, "_nativeCursorFailed")!);
        fresh.Move(1, 4, 5); old.Move(101, 50, 51); Dispatcher.UIThread.RunJobs(null);
        Assert.Equal((4, 5), Field(pane, "_serverPointer"));
        Assert.True(((Control)Field(pane, "_cursorLayer")!).IsVisible);
    });

    [Fact]
    public void ControllerCreatesNativeCursorBeforeFirstMoveAndSurvivesUnavailableRemoteCursor() => AvaloniaUi.Run(() =>
    {
        using var pane = Pane(new CursorSession());
        Set(pane, "_nativeCursorFailed", false);
        Call(pane, "UpdateCursorOverlay");
        Assert.Null(Field(pane, "_localPointer"));
        Assert.NotNull(Field(pane, "_nativeCursor")); Assert.NotNull(pane.Cursor);
        Call(pane, "ApplyPointer", new RemotePointerState(Shape, false, 64, 64, Available: false));
        Assert.NotNull(Field(pane, "_nativeCursor"));
        Assert.False(((Control)Field(pane, "_cursorLayer")!).IsVisible);
    });

    [Fact]
    public void ViewerDoesNotShowOverlayIfLocalCursorCannotBeHidden() => AvaloniaUi.Run(() =>
    {
        var session = new CursorSession { Local = false }; using var pane = Pane(session);
        Set(pane, "_hiddenCursorTried", true);
        session.Move(1, 10, 11); Dispatcher.UIThread.RunJobs(null);
        Assert.False(((Control)Field(pane, "_cursorLayer")!).IsVisible);
        Assert.Null(pane.Cursor);
    });

    [Fact]
    public void ScalingChangeRetriesNativeCursorAndDisposeUnsubscribesFromWindow() => AvaloniaUi.Run(() =>
    {
        using var pane = Pane(new CursorSession());
        var window = new Window();
        Call(pane, "ObserveScaling", window);
        Assert.Same(window, Field(pane, "_scalingSource"));
        Call(pane, "OnRenderScalingChanged", window, EventArgs.Empty);
        Assert.False((bool)Field(pane, "_nativeCursorFailed")!);
        Assert.NotNull(Field(pane, "_nativeCursor"));
        pane.Dispose(); Assert.Null(Field(pane, "_scalingSource"));
        window.Close();
    });

    private static RemotePane Pane(CursorSession session)
    {
        var pane = new RemotePane("cursor", "", (_, _) => session) { Protocol = "taloslink" };
        Set(pane, "_started", true); Call(pane, "AttachSession", session, null!, 0);
        Set(pane, "_width", 64); Set(pane, "_height", 64);
        Set(pane, "_appliedScaleX", 1d); Set(pane, "_appliedScaleY", 1d); Set(pane, "_nativeCursorFailed", true);
        return pane;
    }
    private static object? Field(RemotePane pane, string name) => typeof(RemotePane).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pane);
    private static void Set(RemotePane pane, string name, object value) => typeof(RemotePane).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pane, value);
    private static void Call(RemotePane pane, string name, params object[] values) => typeof(RemotePane).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pane, values);

    private sealed class PausedWriteStream : MemoryStream
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously), Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _first = true;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_first) { _first = false; Entered.TrySetResult(); await Continue.Task.WaitAsync(cancellationToken); }
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class CursorDesktop : ITalosDesktop, ITalosCursorSource
    {
        internal volatile bool VideoUnavailable;
        internal int CleanCalls;
        internal int BurnedCalls => 0;
        internal TalosCursorSnapshot? Cursor = new(1, 2, 64, 64, true, Shape);
        public IReadOnlyList<TalosMonitor> Monitors { get; set; } = [new("test", "cursor", 64, 64)];
        public TalosCapture Capture(string id) => CaptureWithoutCursor(id, false);
        public TalosCapture CaptureWithoutCursor(string id, bool onlyNew)
        {
            Interlocked.Increment(ref CleanCalls);
            if (VideoUnavailable) throw new InvalidOperationException("video deliberately unavailable");
            return CapturePixels(0x22);
        }
        private static TalosCapture CapturePixels(byte color) => new(Enumerable.Repeat(color, 64 * 64 * 4).ToArray(), 64, 64);
        public TalosCursorSnapshot? CaptureCursor(string id) => Volatile.Read(ref Cursor);
        public void Key(bool down, int keysym) { } public void Text(string text) { } public void Pointer(int x, int y, int buttons) { }
        public void Wheel(int delta, bool horizontal) { } public void ReleaseAll() { } public void Dispose() { }
    }

    private sealed class CursorSession : IRemoteSession
    {
        internal bool Local = true;
        public bool HasIndependentCursor => true;
        public bool PreferLocalPointer => Local;
        public event Action<RemoteFrame>? Frame { add { } remove { } }
        public event Action<string>? Status { add { } remove { } }
        public event Action<int>? Closed { add { } remove { } }
        public event Action<RemoteCursorUpdate>? CursorUpdate;
        internal void Move(long seq, int x, int y, RemotePointerState? state = null) =>
            CursorUpdate?.Invoke(new(seq, state ?? new(Shape, true, 64, 64), x, y));
        public bool IsAlive => true; public int Width => 64; public int Height => 64;
        public void RequestFullUpdate() { } public void Resize(int width, int height) { } public void SendKey(bool down, int keysym) { }
        public void SendPointer(int x, int y, int buttons) { } public void SendWheel(int x, int y, int buttons, int delta) { } public void Dispose() { }
    }
}
