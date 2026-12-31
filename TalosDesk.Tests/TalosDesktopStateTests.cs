using System.Net;
using TalosDesk.Platform;
using TalosDesk.Remote;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

public sealed class TalosDesktopStateTests
{
    [Fact]
    public void StatusRoundtripsBoundsDetailAndRejectsInvalidPayloads()
    {
        var status = new TalosDesktopStatus(TalosDesktopState.SessionDisconnected, 3, 7, "detail");
        Assert.Equal(status, TalosDesktopStatus.Parse(status.Pack()));
        Assert.Throws<InvalidDataException>(() => TalosDesktopStatus.Parse(TalosWire.Pack(w =>
        {
            w.Write((byte)99); w.Write(1); w.Write(1); TalosWire.Text(w, "");
        })));
        Assert.Throws<InvalidDataException>(() => TalosDesktopStatus.Parse(TalosWire.Pack(w =>
        {
            w.Write((byte)TalosDesktopState.Ready); w.Write(-1); w.Write(1); TalosWire.Text(w, "");
        })));
        var longDetail = new string('中', 300);
        var truncated = TalosDesktopStatus.Parse(new TalosDesktopStatus(TalosDesktopState.CaptureFailed, 1, 2, longDetail).Pack());
        Assert.Equal(TalosDesktopState.CaptureFailed, truncated.State);
        Assert.StartsWith(truncated.Detail, longDetail, StringComparison.Ordinal);
        Assert.True(truncated.Detail.Length < longDetail.Length);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(truncated.Detail) <= TalosDesktopStatus.MaxDetailBytes);
    }

    [Fact]
    public void StatusTextsExplainEachStateInBothLanguages()
    {
        var cases = new (TalosDesktopState State, string Key, bool Failure)[]
        {
            (TalosDesktopState.Ready, "已连接", false),
            (TalosDesktopState.SessionDisconnected, "会话已断开", true),
            (TalosDesktopState.Recovering, "正在恢复桌面…", false),
            (TalosDesktopState.NoMonitor, "没有可用显示器", true),
            (TalosDesktopState.CaptureFailed, "捕获失败", true),
            (TalosDesktopState.SignInRequired, "需要登录", false),
        };
        foreach (var (state, key, failure) in cases)
        {
            Assert.Equal(Loc.T(key), TalosDesktopText.Describe(state));
            Assert.Equal(failure, TalosDesktopText.IsFailure(state));
            Assert.NotEqual(key, Loc.Translate(key, true));
        }
    }

    [Fact]
    public async Task DefaultClientSeesReadyDesktopStatusAfterDecodedFrame()
    {
        using var host = TalosIdentity.Create();
        using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var desktop = new StateDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        Assert.Equal(7, client.ProtocolVersion);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DesktopStatusChanged += status =>
        {
            if (status.State == TalosDesktopState.Ready) ready.TrySetResult();
        };
        client.RequestFullUpdate();
        await ready.Task.WaitAsync(timeout.Token);
        Assert.Equal(TalosDesktopState.Ready, client.DesktopStatus.State);
        Assert.True(client.DesktopStatus.Epoch > 0);
    }

    [Fact]
    public void ProofBindsProtocolVersionAndCapabilitiesLayoutIsShared()
    {
        var nonce = new byte[32];
        for (var i = 0; i < nonce.Length; i++) nonce[i] = (byte)i;
        var v5 = TalosWire.Proof("code", nonce, TalosMode.View, "client-fp", "server-fp", 5);
        var v6 = TalosWire.Proof("code", nonce, TalosMode.View, "client-fp", "server-fp", 6);
        Assert.NotEqual(v5, v6);
        Assert.Equal(v5, TalosWire.Proof("code", nonce, TalosMode.View, "client-fp", "server-fp"));
        Assert.Throws<InvalidDataException>(() => TalosWire.Proof("code", nonce, TalosMode.View, "client-fp", "server-fp", 4));
        Assert.NotEqual(v6, TalosWire.Proof("code", nonce, TalosMode.View, "client-fp", "server-fp", 7));
        Assert.Throws<InvalidDataException>(() => TalosWire.Proof("code", nonce, TalosMode.View, "client-fp", "server-fp", 8));
        var capabilities = new TalosCapabilities(1, 3, 7680, 4320, 120);
        Assert.Equal(capabilities.Pack(5), capabilities.Pack(6));
        Assert.Equal(capabilities, TalosCapabilities.Parse(capabilities.Pack(6), 6));
        Assert.Equal(capabilities, TalosCapabilities.Parse(capabilities.Pack(5), 5));
        Assert.Throws<InvalidDataException>(() => TalosCapabilities.Parse(capabilities.Pack(5), 4));
    }

    private sealed class StateDesktop : ITalosDesktop
    {
        public IReadOnlyList<TalosMonitor> Monitors { get; } = [new("test", "state fake", 64, 64)];
        public TalosCapture Capture(string monitorId) => new(new byte[64 * 64 * 4], 64, 64);
        public void Key(bool down, int keysym) { }
        public void Text(string text) { }
        public void Pointer(int x, int y, int buttons) { }
        public void Wheel(int delta, bool horizontal) { }
        public void ReleaseAll() { }
        public void Dispose() { }
    }
}
