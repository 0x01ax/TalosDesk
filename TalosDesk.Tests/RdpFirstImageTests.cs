using System.Reflection;
using Avalonia.Threading;
using TalosDesk.Rdp;
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

public sealed class RdpFirstImageTests
{
    [Fact]
    public void PixelCoverageRequiresEveryPixelIncludingSmallHolesAndOddEdges()
    {
        var coverage = new RdpPixelCoverage(131, 67);
        coverage.Mark(new(0, 0, 131, 66));
        coverage.Mark(new(0, 66, 130, 1));
        Assert.False(coverage.Complete);
        Assert.False(coverage.Contains(new(130, 66, 1, 1)));
        coverage.Mark(new(130, 66, 1, 1));
        Assert.True(coverage.Complete);
        coverage.Mark(new(0, 0, 131, 67));
        Assert.True(coverage.Complete);
    }

    [Fact]
    public void SurfaceDirtyBoundingBoxAndAlphaDoNotInitializeMissingPixels()
    {
        var surface = new RdpGfxSurface(1, 64, 64);
        surface.Fill(0xff0000, new(0, 0, 8, 8));
        surface.Fill(0x0000ff, new(56, 56, 8, 8));
        Assert.Equal(new GfxRect(0, 0, 64, 64), surface.Dirty);
        Assert.False(surface.Initialized);
        surface.BlitAlpha(new byte[64 * 64], 64, 64, 0, 0);
        Assert.False(surface.Initialized);
        var cache = surface.StoreToCache(new(0, 0, 64, 64))!;
        var target = new RdpGfxSurface(2, 64, 64);
        target.BlitCached(cache, 0, 0);
        Assert.False(target.Initialized);
        target.BlitFrom(surface, new(0, 0, 64, 64), 0, 0);
        Assert.False(target.Initialized);
        target.Fill(0xff0000, new(0, 0, 64, 64));
        Assert.True(target.Initialized);
    }

    [Fact]
    public void BitmapFramebufferNeedsSuccessfulCoverageAcrossAllRectangles()
    {
        var frame = new RdpFramebuffer(64, 64);
        void Apply(ushort x, ushort y, ushort w, ushort h) => frame.Apply(new RdpBitmapRect
        {
            DestLeft = x, DestTop = y, DestRight = (ushort)(x + w - 1), DestBottom = (ushort)(y + h - 1),
            Width = w, Height = h, BitsPerPixel = 32, Data = Enumerable.Range(0, w * h * 4).Select(i => (byte)i).ToArray()
        });
        Apply(0, 0, 32, 32); Apply(32, 32, 32, 32);
        Assert.False(frame.CompleteImage);
        Apply(32, 0, 32, 32); Apply(0, 32, 32, 32);
        Assert.True(frame.CompleteImage);
    }

    [Fact]
    public void CompleteContentIsPresentedImmediatelyWithoutQuietPeriod() => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        OnFrame(pane, session, Image(64, true));
        Present(pane);
        Assert.Equal(1, pane.Presents);
        Assert.True((bool)Field(pane, "_sawFrame")!);
        Assert.False((bool)Field(pane, "_rdpAwaitingImage")!);
    });

    [Fact]
    public void CompleteSourceCanPresentWhenDirtyRectangleIsOnlyASmallPart() => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        var pixels = Image(64, true).Block;
        OnFrame(pane, session, new RemoteFrame
        {
            X = 12, Y = 12, Width = 4, Height = 4, ScreenWidth = 64, ScreenHeight = 64,
            Source = pixels, SourceStride = 256, CompleteImage = true
        });
        Present(pane);
        Assert.Equal(1, pane.Presents);
    });

    [Fact]
    public void AlmostWhiteCompleteDesktopWithSmallTextIsNotMistakenForPlaceholder() => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        var pixels = Enumerable.Repeat((byte)255, 64 * 64 * 4).ToArray();
        pixels[^4] = pixels[^3] = pixels[^2] = 0;
        OnFrame(pane, session, new RemoteFrame
        {
            Width = 64, Height = 64, ScreenWidth = 64, ScreenHeight = 64,
            Block = pixels, CompleteImage = true
        });
        Present(pane);
        Assert.Equal(1, pane.Presents);
    });

    [Fact]
    public void RequestedUnchangedFrameIsDeliveredAfterSubscriberMissedInitialImage()
    {
        var client = (RdpClient)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RdpClient));
        var framebuffer = new RdpFramebuffer(64, 64);
        framebuffer.Apply(new RdpBitmapRect
        {
            Width = 64, Height = 64, DestRight = 63, DestBottom = 63,
            BitsPerPixel = 32, Data = Image(64, true).Block
        });
        void SetClient(string name, object value) => typeof(RdpClient).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, value);
        SetClient("_frame", framebuffer); SetClient("_idleHeal", new RdpIdleHealPolicy()); SetClient("_log", (Action<string>)(_ => { }));
        void Emit(bool changed) => typeof(RdpClient).GetMethod("Emit", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(client, [0, 0, 64, 64, false, changed, null]);
        Emit(true); // 初始图先于事件订阅到达。
        var frames = new List<RemoteFrame>();
        client.Frame += frames.Add;
        Emit(false);
        Assert.Empty(frames);
        client.RequestFullUpdate(); // 未运行连接，RequestRefresh 会安全返回。
        Emit(false);
        Assert.True(Assert.Single(frames).CompleteImage);
        Emit(false);
        Assert.Single(frames);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public void IncompletePlaceholderAndTruncatedFramesNeverEscapeAfterOldTimeout(bool placeholder, bool complete, bool truncated) => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        var image = Image(64, complete, placeholder, truncated);
        OnFrame(pane, session, image);
        Set(pane, "_firstFrameSince", DateTime.UtcNow.AddSeconds(-10));
        Call(pane, "TickFirstScreen");
        Present(pane);
        Assert.Equal(0, pane.Presents);
        Assert.False((bool)Field(pane, "_sawFrame")!);
    });

    [Fact]
    public void ResizeKeepsLastBitmapUntilCompleteReplacementArrives() => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        OnFrame(pane, session, Image(64, true)); Present(pane);
        var bitmap = Field(pane, "_bitmap");
        OnFrame(pane, session, Image(128, false)); Present(pane);
        Assert.Same(bitmap, Field(pane, "_bitmap"));
        Assert.Equal(1, pane.Presents);
        OnFrame(pane, session, Image(128, true)); Present(pane);
        Assert.NotSame(bitmap, Field(pane, "_bitmap"));
        Assert.Equal(2, pane.Presents);
    });

    [Fact]
    public void RecoveryRefreshIsBoundedAndNeverUnlocksIncompleteImage() => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        OnFrame(pane, session, Image(64, false));
        Set(pane, "_firstFrameSince", DateTime.UtcNow.AddSeconds(-10));
        for (var i = 0; i < 100; i++) Call(pane, "TickFirstScreen");
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref session.Refreshes) == 2, 3000));
        Present(pane);
        Assert.Equal(0, pane.Presents);
        Assert.Equal(2, session.Refreshes);
    });

    [Fact]
    public void ImmediatePresentationUsesCopiedPixelsAfterDecoderReusesItsBuffer() => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        var image = Image(64, true);
        var expected = image.Block.ToArray();
        OnFrame(pane, session, image);
        Array.Clear(image.Block);
        Present(pane);
        var bitmap = (Avalonia.Media.Imaging.WriteableBitmap)Field(pane, "_bitmap")!;
        using var pixels = bitmap.Lock();
        var actual = new byte[expected.Length];
        for (var y = 0; y < 64; y++)
            System.Runtime.InteropServices.Marshal.Copy(pixels.Address + y * pixels.RowBytes, actual, y * 256, 256);
        Assert.Equal(expected, actual);
    });

    private static RemotePane Pane(Session session)
    {
        var pane = new RemotePane("first image", "", (_, _) => session) { Protocol = "rdp" };
        Set(pane, "_started", true); Set(pane, "_session", session);
        return pane;
    }
    private static RemoteFrame Image(int size, bool complete, bool solid = false, bool truncated = false)
    {
        var pixels = new byte[size * size * 4];
        if (!solid)
            for (var i = 0; i < pixels.Length; i += 4)
            { pixels[i] = (byte)(i / 4); pixels[i + 1] = (byte)(i / (size * 4)); pixels[i + 3] = 255; }
        return new RemoteFrame
        {
            Width = size, Height = size, ScreenWidth = size, ScreenHeight = size, CompleteImage = complete,
            Block = truncated ? pixels[..16] : pixels
        };
    }
    private static void OnFrame(RemotePane pane, Session session, RemoteFrame frame) => Call(pane, "OnFrame", session, frame);
    private static void Present(RemotePane pane) { Call(pane, "PresentCore"); Dispatcher.UIThread.RunJobs(null); }
    private static object? Field(RemotePane pane, string name) => typeof(RemotePane).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pane);
    private static void Set(RemotePane pane, string name, object value) => typeof(RemotePane).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(pane, value);
    private static void Call(RemotePane pane, string name, params object[] args) => typeof(RemotePane).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pane, args);
    private sealed class Session : IRemoteSession
    {
        internal int Refreshes;
        public event Action<RemoteFrame>? Frame { add { } remove { } }
        public event Action<string>? Status { add { } remove { } }
        public event Action<int>? Closed { add { } remove { } }
        public bool IsAlive => true;
        public int Width => 64;
        public int Height => 64;
        public void RequestFullUpdate() => Interlocked.Increment(ref Refreshes);
        public void Resize(int width, int height) { }
        public void SendKey(bool down, int keysym) { }
        public void SendPointer(int x, int y, int buttons) { }
        public void SendWheel(int x, int y, int buttons, int delta) { }
        public void Dispose() { }
    }
}
