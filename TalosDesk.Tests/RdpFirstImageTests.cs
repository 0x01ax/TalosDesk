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
        SetClient("_sendLock", new object());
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
        Set(pane, "_firstFrameSince", DateTime.UtcNow.AddSeconds(-2));
        for (var i = 0; i < 100; i++) Call(pane, "TickFirstScreen");
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref session.Refreshes) == 2, 3000));
        Present(pane);
        Assert.Equal(0, pane.Presents);
        Assert.Equal(2, session.Refreshes);
    });

    [Theory]
    [InlineData(0x000000)]
    [InlineData(0xffffff)]
    [InlineData(0x0078d7)]
    public void RealSolidDesktopIsPresentedOnlyAfterFreshFullRedraw(int color) => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        var frame = new RdpFramebuffer(64, 64);
        void Receive()
        {
            OnFrame(pane, session, new RemoteFrame
            {
                Width = 64, Height = 64, ScreenWidth = 64, ScreenHeight = 64,
                Source = frame.Pixels, SourceStride = 256, CompleteImage = frame.CommitImage()
            });
            Present(pane);
        }
        Receive(); // 空缓冲不能当成黑色桌面。
        ApplySolid(frame, 0, 64, color); Receive(); // 第一轮纯色只成为候选。
        ApplySolid(frame, 0, 64, color); Receive(); // 重复帧不能代替主动刷新。
        Assert.Equal(0, pane.Presents);
        frame.BeginFirstImageRefresh();
        Receive(); // 仅发请求和重复提交不能确认。
        ApplySolid(frame, 0, 32, color); Receive();
        Assert.Equal(0, pane.Presents);
        ApplySolid(frame, 32, 32, color); Receive();
        Assert.Equal(1, pane.Presents);
        Assert.True((bool)Field(pane, "_sawFrame")!);
    });

    [Fact]
    public void ChangedSolidCandidateRequiresItsOwnRefreshAndOldCoverageCannotCompleteIt()
    {
        var frame = new RdpFramebuffer(64, 64);
        frame.BeginFirstImageRefresh(); // 没有候选时的预先请求不能授权后来的占位屏。
        ApplySolid(frame, 0, 64, 0);
        Assert.False(frame.CommitImage());
        ApplySolid(frame, 0, 32, 0);
        frame.BeginFirstImageRefresh();
        ApplySolid(frame, 32, 32, 0);
        Assert.False(frame.CommitImage()); // 请求前的左半图不算新一轮重绘。
        ApplySolid(frame, 0, 64, 0x0078d7);
        Assert.False(frame.CommitImage()); // 不同颜色仍是新候选。
        frame.BeginFirstImageRefresh();
        ApplySolid(frame, 0, 64, 0x0078d7);
        Assert.True(frame.CommitImage());
    }

    [Fact]
    public void RepeatedRefreshDoesNotDiscardPixelsFromPendingConfirmation()
    {
        var frame = new RdpFramebuffer(64, 64);
        ApplySolid(frame, 0, 64, 0);
        Assert.False(frame.CommitImage());
        frame.BeginFirstImageRefresh();
        ApplySolid(frame, 0, 32, 0);
        Assert.False(frame.CommitImage());
        frame.BeginFirstImageRefresh();
        ApplySolid(frame, 32, 32, 0);
        Assert.True(frame.CommitImage());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlySuccessfullyWrittenRefreshArmsReceiveThreadConfirmation(bool failWrite)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var output = new MemoryStream();
        if (failWrite) output.Dispose();
        var frame = new RdpFramebuffer(64, 64);
        var client = ClientFor(frame, output);
        ApplySolid(frame, 0, 64, 0);
        Assert.False(frame.CommitImage());
        client.RequestFullUpdate();
        var target = typeof(RdpClient).GetField("_firstImageRefreshTarget", flags)!.GetValue(client);
        if (failWrite) Assert.Null(target);
        else
        {
            Assert.Same(frame, target);
            Assert.Equal(3, output.ToArray()[0]); // 完整 Refresh Rect 已写出 TPKT。
        }
        typeof(RdpClient).GetMethod("BeginRequestedFirstImageRefresh", flags)!.Invoke(client, null);
        ApplySolid(frame, 0, 64, 0);
        Assert.Equal(!failWrite, frame.CommitImage());
    }

    [Fact]
    public async Task FastResponseCannotConsumeConfirmationBeforeRefreshWriteCompletes()
    {
        using var output = new PausedFlushStream();
        var frame = new RdpFramebuffer(64, 64);
        var client = ClientFor(frame, output);
        ApplySolid(frame, 0, 64, 0);
        Assert.False(frame.CommitImage());
        var send = Task.Run(client.RequestFullUpdate);
        Task receive = Task.CompletedTask;
        try
        {
            Assert.True(output.Entered.Wait(5000));
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            receive = Task.Run(() =>
            {
                started.SetResult();
                typeof(RdpClient).GetMethod("BeginRequestedFirstImageRefresh", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(client, null);
            });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotSame(receive, await Task.WhenAny(receive, Task.Delay(100)));
        }
        finally
        {
            output.Continue.Set();
            await Task.WhenAll(send, receive).WaitAsync(TimeSpan.FromSeconds(5));
        }
        ApplySolid(frame, 0, 64, 0);
        Assert.True(frame.CommitImage());
    }

    private static RdpClient ClientFor(RdpFramebuffer frame, Stream output)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var connection = (RdpConnection)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RdpConnection));
        typeof(RdpConnection).GetField("<Stream>k__BackingField", flags)!.SetValue(connection, output);
        var client = (RdpClient)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RdpClient));
        void SetClient(string name, object value) => typeof(RdpClient).GetField(name, flags)!.SetValue(client, value);
        SetClient("_frame", frame); SetClient("_alive", true); SetClient("_shareId", 1u);
        SetClient("_sendLock", new object()); SetClient("_conn", connection);
        SetClient("_log", (Action<string>)(_ => { }));
        SetClient("_idleHeal", new RdpIdleHealPolicy());
        return client;
    }

    private sealed class PausedFlushStream : MemoryStream
    {
        internal readonly ManualResetEventSlim Entered = new(), Continue = new();
        public override void Flush()
        {
            Entered.Set();
            if (!Continue.Wait(5000)) throw new TimeoutException("refresh write was not released");
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Entered.Dispose(); Continue.Dispose(); }
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void FailedOrOldCanvasRefreshCannotAuthorizeSolidImage()
    {
        var client = (RdpClient)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RdpClient));
        var frame = new RdpFramebuffer(64, 64);
        ApplySolid(frame, 0, 64, 0);
        Assert.False(frame.CommitImage());
        void SetClient(string name, object value) => typeof(RdpClient).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, value);
        void Begin() => typeof(RdpClient).GetMethod("BeginRequestedFirstImageRefresh", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(client, null);
        SetClient("_frame", frame);
        SetClient("_sendLock", new object());
        client.RequestFullUpdate(); // 无活动连接，发送失败不能投递确认标记。
        Assert.Null(typeof(RdpClient).GetField("_firstImageRefreshTarget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client));
        Begin();
        ApplySolid(frame, 0, 64, 0);
        Assert.False(frame.CommitImage());
        SetClient("_firstImageRefreshTarget", new RdpFramebuffer(32, 32));
        Begin();
        ApplySolid(frame, 0, 64, 0);
        Assert.False(frame.CommitImage());
        SetClient("_firstImageRefreshTarget", frame);
        Begin();
        ApplySolid(frame, 0, 64, 0);
        Assert.True(frame.CommitImage());
    }

    [Fact]
    public void MissingRedrawShowsRetryWithoutPresentingBlackAndLateValidFrameRecovers() => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        OnFrame(pane, session, Image(64, false, true));
        Set(pane, "_firstFrameSince", DateTime.UtcNow.AddSeconds(-9));
        Call(pane, "TickFirstScreen");
        Present(pane);
        Assert.Equal(0, pane.Presents);
        var button = Field(pane, "_reconnectButton");
        Assert.NotNull(button);
        Assert.True((bool)Field(pane, "_rdpFirstImageFailed")!);
        Assert.False((bool)Field(pane, "_closed")!);
        Call(pane, "TickFirstScreen");
        Assert.Same(button, Field(pane, "_reconnectButton"));
        OnFrame(pane, session, Image(64, true));
        Present(pane);
        Assert.Equal(1, pane.Presents);
        Assert.Null(Field(pane, "_reconnectButton"));
        Assert.False((bool)Field(pane, "_rdpFirstImageFailed")!);
    });

    [Fact]
    public void ResizeTimeoutRetainsOldBitmapAndLateReplacementClearsRetryOverlay() => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        OnFrame(pane, session, Image(64, true)); Present(pane);
        var bitmap = Field(pane, "_bitmap");
        OnFrame(pane, session, Image(128, false, true));
        Set(pane, "_firstFrameSince", DateTime.UtcNow.AddSeconds(-9));
        Call(pane, "TickFirstScreen"); Present(pane);
        Assert.Equal(1, pane.Presents);
        Assert.Same(bitmap, Field(pane, "_bitmap"));
        Assert.NotNull(Field(pane, "_reconnectButton"));
        OnFrame(pane, session, Image(128, true)); Present(pane);
        Assert.Equal(2, pane.Presents);
        Assert.Null(Field(pane, "_reconnectButton"));
    });

    private static void ApplySolid(RdpFramebuffer frame, int x, int width, int color)
    {
        var pixels = new byte[width * frame.Height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)color; pixels[i + 1] = (byte)(color >> 8);
            pixels[i + 2] = (byte)(color >> 16); pixels[i + 3] = 255;
        }
        frame.Apply(new RdpBitmapRect
        {
            DestLeft = (ushort)x, DestRight = (ushort)(x + width - 1), DestBottom = (ushort)(frame.Height - 1),
            Width = (ushort)width, Height = (ushort)frame.Height, BitsPerPixel = 32, Data = pixels
        });
    }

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

    [Fact]
    public void MissingFirstFrameStillTimesOutAndLatePartialFrameCannotRestartDeadline() => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = new RemotePane("rdp", "", (_, _) => session) { Protocol = "rdp" };
        Set(pane, "_started", true);
        Call(pane, "AttachSession", session, null!, 0);
        Assert.True((bool)Field(pane, "_rdpAwaitingImage")!);
        var expired = DateTime.UtcNow.AddSeconds(-9);
        Set(pane, "_firstFrameSince", expired);
        OnFrame(pane, session, Image(64, false));
        Assert.Equal(expired, Field(pane, "_firstFrameSince"));
        Call(pane, "TickFirstScreen"); Present(pane);
        Assert.Equal(0, pane.Presents);
        Assert.NotNull(Field(pane, "_reconnectButton"));
        OnFrame(pane, session, Image(64, true)); Present(pane);
        Assert.Equal(1, pane.Presents);
        Assert.Null(Field(pane, "_reconnectButton"));
    });

    [Fact]
    public void BlockedInitialRefreshDoesNotBlockUiOrTimeoutFeedback() => AvaloniaUi.Run(() =>
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var ended = new ManualResetEventSlim();
        var session = new Session
        {
            Refresh = () =>
            {
                entered.Set();
                try { if (!release.Wait(5000)) throw new InvalidOperationException("refresh blocked UI"); }
                finally { ended.Set(); }
            }
        };
        using var pane = new RemotePane("rdp", "", (_, _) => session) { Protocol = "rdp" };
        Set(pane, "_started", true);
        try
        {
            Call(pane, "AttachSession", session, null!, 0);
            Assert.True(entered.Wait(3000));
            Assert.False(ended.IsSet);
            Set(pane, "_firstFrameSince", DateTime.UtcNow.AddSeconds(-9));
            Call(pane, "TickFirstScreen");
            Assert.NotNull(Field(pane, "_reconnectButton"));
        }
        finally { release.Set(); Assert.True(ended.Wait(3000)); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameSizeIncompleteOrTruncatedUpdateKeepsLastValidBitmap(bool truncated) => AvaloniaUi.Run(() =>
    {
        var session = new Session();
        using var pane = Pane(session);
        OnFrame(pane, session, Image(64, true)); Present(pane);
        var bitmap = Field(pane, "_bitmap");
        OnFrame(pane, session, Image(64, truncated, true, truncated)); Present(pane);
        Assert.Equal(1, pane.Presents);
        Assert.Same(bitmap, Field(pane, "_bitmap"));
        Assert.True((bool)Field(pane, "_rdpAwaitingImage")!);
        OnFrame(pane, session, Image(64, true)); Present(pane);
        Assert.Equal(2, pane.Presents);
    });

    [Fact]
    public void SameSizeReactivationStartsNewPixelCoverageAndRejectsOldPureColorProof()
    {
        using var output = new MemoryStream();
        var old = new RdpFramebuffer(64, 64);
        ApplySolid(old, 0, 64, 0);
        Assert.False(old.CommitImage());
        old.BeginFirstImageRefresh(); ApplySolid(old, 0, 64, 0);
        Assert.True(old.CommitImage());
        var client = ClientFor(old, output);
        var demand = new RdpWriter().UInt16(18).UInt16(0x11).UInt16(1003).UInt32(2)
            .UInt16(0).UInt16(4).UInt16(0).UInt16(0).ToArray();
        typeof(RdpClient).GetMethod("ConfirmActive", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(client, [demand, (ushort)1003]);
        var current = (RdpFramebuffer)typeof(RdpClient).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        Assert.NotSame(old, current);
        Assert.False(current.CommitImage());
        ApplySolid(current, 0, 64, 0);
        Assert.False(current.CommitImage());
    }

    [Fact]
    public void OldSessionCannotSupplyFrameOrCloseNewSession() => AvaloniaUi.Run(() =>
    {
        var old = new Session(); var current = new Session();
        using var pane = Pane(current);
        OnFrame(pane, old, Image(64, true));
        Call(pane, "OnSessionClosed", old, -1); Present(pane);
        Assert.Equal(0, pane.Presents);
        Assert.False((bool)Field(pane, "_closed")!);
        OnFrame(pane, current, Image(64, true)); Present(pane);
        Assert.Equal(1, pane.Presents);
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
        internal Action? Refresh;
        public event Action<RemoteFrame>? Frame { add { } remove { } }
        public event Action<string>? Status { add { } remove { } }
        public event Action<int>? Closed { add { } remove { } }
        public bool IsAlive => true;
        public int Width => 64;
        public int Height => 64;
        public void RequestFullUpdate() { Interlocked.Increment(ref Refreshes); Refresh?.Invoke(); }
        public void Resize(int width, int height) { }
        public void SendKey(bool down, int keysym) { }
        public void SendPointer(int x, int y, int buttons) { }
        public void SendWheel(int x, int y, int buttons, int delta) { }
        public void Dispose() { }
    }
}
