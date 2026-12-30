using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Reflection;
using System.Runtime.CompilerServices;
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
    public void V4CapabilityExtensionKeepsV3WireBytesUnchanged()
    {
        var capabilities = new TalosCapabilities(1, 1, Features: TalosFeatures.SeparateCursor);
        Assert.Equal(14, capabilities.Pack(3).Length);
        Assert.Equal(TalosFeatures.None, TalosCapabilities.Parse(capabilities.Pack(3), 3).Features);
        Assert.Equal(18, capabilities.Pack(4).Length);
        Assert.Equal(TalosFeatures.SeparateCursor, TalosCapabilities.Parse(capabilities.Pack(4), 4).Features);
        Assert.Throws<InvalidDataException>(() => TalosCapabilities.Parse(capabilities.Pack(4), 3));
    }

    [Fact]
    public async Task OldWireRejectsCursorWhileNewWireAllowsBoundedShape()
    {
        using var stream = new MemoryStream();
        using var old = new TalosWire(stream, 3);
        await Assert.ThrowsAsync<InvalidDataException>(() => old.Send(TalosPacket.Cursor, [], CancellationToken.None));
        using var currentStream = new MemoryStream();
        using var current = new TalosWire(currentStream, 4);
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
        var client = (TalosClient)RuntimeHelpers.GetUninitializedObject(typeof(TalosClient));
        var states = new List<RemotePointerState>(); var positions = new List<(int, int)>();
        client.Pointer += states.Add; client.PointerPosition += (x, y) => positions.Add((x, y));
        void Receive(long seq, int x, bool shape, bool visible = true, int width = 64) =>
            typeof(TalosClient).GetMethod("ReceiveCursor", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(client, [new TalosCursorPacket(seq, new(x, 1, width, 64, visible, shape ? Shape : null), shape).Pack()]);
        Receive(1, 1, true); Receive(2, 2, false); Receive(1, 9, true);
        Assert.Single(states); Assert.Equal(2, positions.Count);
        Assert.Equal(Shape.Bgra, states[0].Shape!.Bgra);
        Receive(3, 3, false, false); Assert.False(states[^1].Visible);
        Receive(4, 4, false, true, 128); Assert.Equal(128, states[^1].DesktopWidth);
        Assert.Equal(Shape.Bgra, states[^1].Shape!.Bgra);
    }

    [Fact]
    public void MalformedCursorCannotAllocateUnboundedShapeOrUseInvalidHotspot()
    {
        var packet = new TalosCursorPacket(1, new(0, 0, 64, 64, true, Shape), true).Pack();
        var huge = packet.ToArray(); huge[25] = huge[26] = 255;
        Assert.Throws<InvalidDataException>(() => TalosCursorPacket.Parse(huge));
        var hotspot = packet.ToArray(); hotspot[29] = 9;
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
        using var wire = new TalosWire(stream, 4);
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
            Assert.Equal(4, client.ProtocolVersion); Assert.True(client.HasIndependentCursor);
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hidden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new TaskCompletionSource<RemoteFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Pointer += p => { if (p.Visible) seen.TrySetResult(); else hidden.TrySetResult(); };
            client.PointerPosition += (x, y) => { if (x == 40 && y == 41) moved.TrySetResult(); };
            client.Frame += f => frame.TrySetResult(f);
            client.RequestFullUpdate();
            await seen.Task.WaitAsync(timeout.Token);
            desktop.Cursor = desktop.Cursor! with { X = 40, Y = 41 };
            await moved.Task.WaitAsync(timeout.Token);
            Assert.False(frame.Task.IsCompleted);
            desktop.Cursor = null;
            await hidden.Task.WaitAsync(timeout.Token);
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

    [Theory]
    [InlineData(3, 1)]
    [InlineData(4, 0)]
    public async Task PeerWithoutCursorCapabilityKeepsEmbeddedCursor(int version, int features)
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var desktop = new CursorDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        var tcp = new TcpClient { NoDelay = true }; await tcp.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        using var client = await TalosClient.Authenticate(tcp, null, server.VerifyCode, TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token, null, maximumProtocolVersion: version, supportedFeatures: (TalosFeatures)features);
        Assert.Equal(version, client.ProtocolVersion); Assert.False(client.HasIndependentCursor);
        var frame = new TaskCompletionSource<RemoteFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Frame += f => frame.TrySetResult(f); client.RequestFullUpdate();
        var pixels = await frame.Task.WaitAsync(timeout.Token);
        Assert.Equal(0x88, (pixels.Source ?? pixels.Block)[0]); Assert.True(desktop.BurnedCalls > 0);
        Assert.Equal(0, desktop.CleanCalls);
    }

    [Fact]
    public async Task NewClientNegotiatesV3WithLegacyTlsServer()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync(timeout.Token);
            using var tls = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = host.Certificate, ClientCertificateRequired = true,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, ApplicationProtocols = [TalosWire.V3]
            }, timeout.Token);
            using var wire = new TalosWire(tls, 3);
            var nonce = Enumerable.Repeat((byte)7, 32).ToArray();
            await wire.Send(TalosPacket.Challenge, nonce, timeout.Token);
            var auth = await wire.Read(timeout.Token);
            Assert.Equal(TalosPacket.Authenticate, auth.Type);
            Assert.Equal(TalosWire.Proof("test", nonce, TalosMode.View, identity.Fingerprint, host.Fingerprint, 3), auth.Data[1..]);
            await wire.Send(TalosPacket.Permission, TalosWire.Pack(w => { w.Write((byte)TalosMode.View); w.Write(1); w.Write(false); }), timeout.Token);
            await wire.Send(TalosPacket.Capabilities, new TalosCapabilities(1, 1, 64, 64).Pack(3), timeout.Token);
            var reply = await wire.Read(timeout.Token); Assert.Equal(14, reply.Data.Length);
            using var capture = new TalosCapture(new byte[64 * 64 * 4], 64, 64);
            var frame = new TalosVideoFrame(TalosCodec.Bgra, 1, 1, 0, 64, 64, true, new TalosFrames().Encode(capture, true)!).Pack();
            await wire.Send(TalosPacket.Frame, frame, timeout.Token);
            await done.Task.WaitAsync(timeout.Token);
        });
        try
        {
            using var client = await TalosClient.Connect(IPAddress.Loopback, port, "test", TalosMode.View, identity,
                (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Frame += _ => received.TrySetResult(); client.RequestFullUpdate();
            await received.Task.WaitAsync(timeout.Token);
            Assert.Equal(3, client.ProtocolVersion); Assert.False(client.HasIndependentCursor);
        }
        finally { done.TrySetResult(); await server.WaitAsync(timeout.Token); }
    }

    [Fact]
    public void LocalControllerCannotBePulledBackByServerAndViewerUsesNativeDesktopCoordinates() => AvaloniaUi.Run(() =>
    {
        var session = new CursorSession(); using var pane = Pane(session);
        Set(pane, "_serverPointer", (10, 15)); Call(pane, "TrackLocalPointer", 50, 60);
        Assert.Equal((10, 15), ((int, int))Field(pane, "_serverPointer")!);
        Call(pane, "ApplyPointer", new RemotePointerState(Shape, true, 128, 128));
        var translate = (TranslateTransform)Field(pane, "_cursorTranslate")!;
        Assert.Equal(49.5, translate.X); Assert.Equal(59.5, translate.Y);
        Call(pane, "ApplyPointer", new RemotePointerState(Shape, true, 128, 128, OutsideSharedDesktop: true));
        Assert.True(((Control)Field(pane, "_cursorLayer")!).IsVisible); Assert.Equal(49.5, translate.X);
        session.Local = false; Call(pane, "UpdateCursorOverlay");
        Assert.False(((Control)Field(pane, "_cursorLayer")!).IsVisible);
        Call(pane, "ApplyPointer", new RemotePointerState(Shape, true, 128, 128));
        session.Local = false; Call(pane, "UpdateCursorOverlay");
        Assert.Equal(4.5, translate.X); Assert.Equal(6.5, translate.Y); Assert.Null(pane.Cursor);
        session.Local = true; Call(pane, "ApplyPointer", new RemotePointerState(Shape, false, 128, 128));
        Assert.False(((Control)Field(pane, "_cursorLayer")!).IsVisible); Assert.NotNull(pane.Cursor);
    });

    [Fact]
    public void CursorPositionsCoalesceAndOldSessionMailboxCannotOverwriteNewOne() => AvaloniaUi.Run(() =>
    {
        var old = new CursorSession(); using var pane = Pane(old);
        old.Move(30, 31);
        var current = new CursorSession(); Call(pane, "AttachSession", current, null!, 0);
        for (var i = 0; i < 10000; i++) current.Move(i % 64, (i + 1) % 64);
        old.Move(1, 2); Dispatcher.UIThread.RunJobs(null);
        Assert.Equal((15, 16), ((int, int))Field(pane, "_serverPointer")!);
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
        internal int CleanCalls, BurnedCalls;
        internal TalosCursorSnapshot? Cursor = new(1, 2, 64, 64, true, Shape);
        public IReadOnlyList<TalosMonitor> Monitors { get; } = [new("test", "cursor", 64, 64)];
        public TalosCapture Capture(string id) { Interlocked.Increment(ref BurnedCalls); return CapturePixels(0x88); }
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
        public event Action<int, int>? PointerPosition;
        internal void Move(int x, int y) => PointerPosition?.Invoke(x, y);
        public bool IsAlive => true; public int Width => 64; public int Height => 64;
        public void RequestFullUpdate() { } public void Resize(int width, int height) { } public void SendKey(bool down, int keysym) { }
        public void SendPointer(int x, int y, int buttons) { } public void SendWheel(int x, int y, int buttons, int delta) { } public void Dispose() { }
    }
}
