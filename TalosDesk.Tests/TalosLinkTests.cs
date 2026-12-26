using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using TalosDesk.TalosLink;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

public sealed class TalosLinkTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("192.168.180.50", true)]
    [InlineData("169.254.1.2", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:192.168.1.2", true)]
    [InlineData("fe80::1234", true)]
    [InlineData("fd00::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("2001:4860:4860::8888", false)]
    public void AddressBoundary(string ip, bool expected) => Assert.Equal(expected, TalosWire.IsLan(IPAddress.Parse(ip)));

    [Fact]
    public void ProofBindsNonceModeAndBothIdentities()
    {
        var nonce = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var proof = TalosWire.Proof("test-password", nonce, TalosMode.View, "client", "server");
        Assert.Equal(proof, TalosWire.Proof("test-password", nonce, TalosMode.View, "client", "server"));
        Assert.NotEqual(proof, TalosWire.Proof("wrong", nonce, TalosMode.View, "client", "server"));
        Assert.NotEqual(proof, TalosWire.Proof("test-password", nonce, TalosMode.Control, "client", "server"));
        Assert.NotEqual(proof, TalosWire.Proof("test-password", nonce, TalosMode.View, "other", "server"));
        Assert.NotEqual(proof, TalosWire.Proof("test-password", nonce, TalosMode.View, "client", "other"));
        nonce[0] ^= 1;
        Assert.NotEqual(proof, TalosWire.Proof("test-password", nonce, TalosMode.View, "client", "server"));
    }

    [Fact]
    public void PermissionRejectsEveryWriteAndOldEpoch()
    {
        using var desktop = new FakeDesktop();
        var permission = new TalosPermission(desktop);
        var view = permission.Set(TalosMode.View);
        Assert.False(permission.EnableClipboard(true));
        Assert.False(permission.Execute(view, () => desktop.Key(true, 65)));
        var control = permission.Set(TalosMode.Control);
        Assert.False(permission.Execute(view, () => desktop.Key(true, 65)));
        Assert.False(permission.Execute(control, () => desktop.Text("clip"), clipboard: true));
        Assert.True(permission.Execute(control, () => desktop.Key(true, 65)));
        Assert.True(permission.EnableClipboard(true));
        var clip = permission.Snapshot.Epoch;
        Assert.True(clip > control);
        Assert.False(permission.Execute(control, () => desktop.Text("stale"), clipboard: true));
        Assert.True(permission.Execute(clip, () => desktop.Text("ok"), clipboard: true));
        permission.EnableClipboard(false);
        Assert.False(permission.Execute(clip, () => desktop.Text("late"), clipboard: true));
        permission.Set(TalosMode.View);
        var renewed = permission.Set(TalosMode.Control);
        Assert.False(permission.Execute(clip, () => desktop.Key(true, 65)));
        Assert.False(permission.Snapshot.Clipboard);
        Assert.True(permission.Execute(renewed, () => desktop.Key(false, 65)));
        Assert.Equal(new[] { "key:True:65", "text:ok", "key:False:65" }, desktop.Writes.ToArray());
        Assert.True(desktop.Releases >= 6);
    }

    [Fact]
    public void FrameRoundtripDeltaResizeAndRefresh()
    {
        var encoder = new TalosFrames(); var decoder = new TalosFrames();
        var pixels = Enumerable.Range(0, 130 * 70 * 4).Select(i => (byte)(i * 17)).ToArray();
        var first = encoder.Encode(new(pixels, 130, 70), false)!;
        Assert.Equal(pixels, decoder.Decode(first).Source);
        Assert.Null(encoder.Encode(new((byte[])pixels.Clone(), 130, 70), false));
        var changed = (byte[])pixels.Clone(); changed[^4] ^= 1;
        Assert.Equal(changed, decoder.Decode(encoder.Encode(new(changed, 130, 70), false)!).Source);
        Assert.Equal(changed, decoder.Decode(encoder.Encode(new(changed, 130, 70), true)!).Source);
        Assert.True(decoder.Decode(encoder.Encode(new(new byte[4], 1, 1), false)!).Resized);
        Assert.Throws<InvalidDataException>(() => encoder.Encode(new(new byte[3], 1, 1), false));
        Assert.Throws<InvalidDataException>(() => TalosFrames.Scale(new(new byte[4], int.MaxValue, 1), false));
    }

    [Theory]
    [InlineData(false, 1, 20)]
    [InlineData(true, 2, 20)]
    [InlineData(true, 1, int.MaxValue)]
    [InlineData(true, 1, 1)]
    public void FrameRejectsMissingFullAndDecompressionBomb(bool full, int count, int length)
    {
        var packet = TalosWire.Pack(w =>
        {
            w.Write(1); w.Write(1); w.Write(full); w.Write(count); w.Write(length);
            using var zip = new BrotliStream(w.BaseStream, CompressionLevel.Fastest, true);
            zip.Write(new byte[100]);
        });
        Assert.Throws<InvalidDataException>(() => new TalosFrames().Decode(packet));
    }

    [Fact]
    public async Task WireRejectsOversizeBeforeAllocatingAndStrictUtf8()
    {
        var header = new byte[] { 0x54, 0x4c, 0x4b, 1, (byte)TalosPacket.Key, 0, 0, 0, 0 };
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), int.MaxValue);
        using var wire = new TalosWire(new MemoryStream(header));
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.Read(CancellationToken.None));
        using var reader = TalosWire.Reader([1, 0, 0, 0, 0xff]);
        Assert.Throws<System.Text.DecoderFallbackException>(() => TalosWire.ReadText(reader, 10));
        using var memory = new MemoryStream(); using var writer = new TalosWire(memory);
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.Send(TalosPacket.Key, new byte[65537], CancellationToken.None));
    }

    [Fact]
    public async Task RealTlsViewHardRejectsAllWritesAndRequiresUpgradeApproval()
    {
        using var hostIdentity = TalosIdentity.Create(); using var peerIdentity = TalosIdentity.Create();
        using var desktop = new FakeDesktop(); var approvals = 0; var clipWrites = 0;
        await using var server = new TalosServer(hostIdentity, desktop, "test", (_, _) =>
        { Interlocked.Increment(ref approvals); return Task.FromResult(true); }, 0, IPAddress.Loopback);
        server.Status += output.WriteLine;
        server.SetClipboardText = (_, _) => Interlocked.Increment(ref clipWrites);
        using var peer = await Peer.Connect(server, peerIdentity, TalosMode.View);
        await peer.Read(TalosPacket.Frame);
        await peer.SendWrites(peer.Epoch);
        await peer.Wire.Send(TalosPacket.ModeRequest, [(byte)TalosMode.View], peer.Token);
        await peer.Permission(); // 同一读循环的权限响应作为输入处理屏障。
        Assert.Empty(desktop.Writes); Assert.Equal(0, clipWrites);
        await peer.Wire.Send(TalosPacket.ModeRequest, [(byte)TalosMode.Control], peer.Token);
        await peer.Permission();
        Assert.Equal(TalosMode.Control, peer.Mode); Assert.Equal(2, approvals);
        var old = peer.Epoch;
        await peer.Wire.Send(TalosPacket.Key, TalosWire.Pack(w => { w.Write(old); w.Write(true); w.Write(65); }), peer.Token);
        await Wait(() => desktop.Writes.Count == 1);
        server.Downgrade(); await peer.Permission();
        await peer.SendWrites(old);
        await peer.Wire.Send(TalosPacket.ModeRequest, [(byte)TalosMode.View], peer.Token);
        await peer.Permission();
        Assert.Single(desktop.Writes); Assert.Equal(0, clipWrites); Assert.True(desktop.Releases >= 3);
    }

    [Fact]
    public async Task RealTlsControlClipboardRequiresLocalOptInAndEpoch()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        var clipboard = new ConcurrentQueue<string>();
        await using var server = new TalosServer(host, desktop, "test", (_, _) => Task.FromResult(true), 0, IPAddress.Loopback);
        server.SetClipboardText = (text, _) => clipboard.Enqueue(text);
        using var peer = await Peer.Connect(server, identity, TalosMode.Control);
        await peer.Read(TalosPacket.Frame);
        await peer.Clipboard("blocked", peer.Epoch);
        server.SetClipboardEnabled(true); await peer.Permission();
        var allowed = peer.Epoch;
        await peer.Clipboard("ok", allowed); await Wait(() => clipboard.Count == 1);
        server.SetClipboardEnabled(false); await peer.Permission();
        await peer.Clipboard("late", allowed);
        await peer.Wire.Send(TalosPacket.ModeRequest, [(byte)TalosMode.View], peer.Token); await peer.Permission();
        Assert.Equal(new[] { "ok" }, clipboard.ToArray());
        Assert.False(server.IsClipboardAuthorized(allowed));
    }

    [Fact]
    public async Task ClientGetsFramesAndNeverLocallyUpgradesWithoutApproval()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", (r, _) => Task.FromResult(r.Mode == TalosMode.View), 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.Password, TalosMode.View, identity,
            (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        var frame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Frame += f => frame.TrySetResult(f.ScreenWidth == 128 && f.ScreenHeight == 72);
        client.RequestFullUpdate(); Assert.True(await frame.Task.WaitAsync(timeout.Token));
        client.SendKey(true, 65); client.SendText("中文"); client.OfferClipboardText("blocked");
        var denied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ModeChanged += mode => denied.TrySetResult(mode == TalosMode.View);
        client.RequestMode(TalosMode.Control);
        Assert.True(await denied.Task.WaitAsync(timeout.Token)); Assert.Empty(desktop.Writes);
        Assert.False(client.ClipboardEnabled);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("fingerprint")]
    [InlineData("approval")]
    public async Task RejectionNeverCapturesOrWrites(string kind)
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        var approvals = 0;
        await using var server = new TalosServer(host, desktop, "test", (_, _) =>
        { Interlocked.Increment(ref approvals); return Task.FromResult(kind != "approval"); }, 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Record.ExceptionAsync(async () =>
        {
            using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, kind == "password" ? "wrong" : server.Password,
                TalosMode.Control, identity, (_, _) => Task.FromResult(kind != "fingerprint"), timeout.Token);
        });
        Assert.NotNull(error); Assert.True(error is IOException or AuthenticationException, error.ToString());
        await Wait(() => !server.HasPeer);
        Assert.Equal(kind == "approval" ? 1 : 0, approvals); Assert.Equal(0, desktop.Captures); Assert.Empty(desktop.Writes);
    }

    [Fact]
    public async Task LocalDisconnectCancelsInitialApprovalAndReleasesInputs()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new TalosServer(host, desktop, "test", async (_, token) =>
        { entered.TrySetResult(true); await Task.Delay(Timeout.Infinite, token); return true; }, 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connect = TalosClient.Connect(IPAddress.Loopback, server.Port, server.Password, TalosMode.Control, identity, (_, _) => Task.FromResult(true), timeout.Token);
        await entered.Task.WaitAsync(timeout.Token); server.Disconnect();
        await Assert.ThrowsAnyAsync<IOException>(async () => { using var client = await connect; });
        await Wait(() => !server.HasPeer); Assert.Equal(0, desktop.Captures); Assert.True(desktop.Releases > 0);
    }

    [Fact]
    public void PageDefaultsToViewAndClipboardOffWithoutStartingListener() => AvaloniaUi.Run(() =>
    {
        var page = new TalosLinkView();
        Assert.False(page.Sharing);
        var controls = page.GetLogicalDescendants().OfType<Control>().ToArray();
        Assert.Equal(0, controls.OfType<ComboBox>().First().SelectedIndex);
        Assert.All(controls.OfType<CheckBox>(), c => { Assert.False(c.IsChecked == true); Assert.False(c.IsEnabled); });
        Assert.Contains(controls.OfType<Button>(), b => Equals(b.Content, "开启共享"));
        page.DisposeAsync().AsTask().GetAwaiter().GetResult();
    });

    [Theory]
    [InlineData("192.168.1.5", 36971)]
    [InlineData("192.168.1.5:12345", 12345)]
    [InlineData("[fd00::1]:36971", 36971)]
    public void ManualEndpoint(string address, int port) => Assert.Equal(port, TalosLinkView.ParseEndpoint(address).Port);

    [Fact]
    public async Task SingleConnectionAndReplayAreRejected()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        var approvals = 0;
        await using var server = new TalosServer(host, desktop, "test", (_, _) => { ++approvals; return Task.FromResult(true); }, 0, IPAddress.Loopback);
        byte[] proof;
        using (var peer = await Peer.Connect(server, identity, TalosMode.View))
        {
            proof = peer.Proof;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<IOException>(async () =>
            {
                using var extra = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.Password, TalosMode.View,
                    identity, (_, _) => Task.FromResult(true), timeout.Token);
            });
            Assert.Equal(1, approvals);
        }
        await Wait(() => !server.HasPeer);
        await Assert.ThrowsAnyAsync<IOException>(async () => { using var replay = await Peer.Connect(server, identity, TalosMode.View, proof); });
        await Wait(() => !server.HasPeer); Assert.Equal(1, approvals);
    }

    [Fact]
    public async Task DualStackAcceptsIpv6Loopback()
    {
        Assert.True(Socket.OSSupportsIPv6);
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", (_, _) => Task.FromResult(true), 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = await TalosClient.Connect(IPAddress.IPv6Loopback, server.Port, server.Password, TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        Assert.Equal(TalosMode.View, client.Mode);
    }

    [Fact]
    public async Task LocalDowngradeInvalidatesDelayedApproval()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new TalosServer(host, desktop, "test", (_, _) => { entered.TrySetResult(true); return allow.Task; }, 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var connect = TalosClient.Connect(IPAddress.Loopback, server.Port, server.Password, TalosMode.Control,
            identity, (_, _) => Task.FromResult(true), timeout.Token);
        await entered.Task.WaitAsync(timeout.Token); server.Downgrade(); allow.TrySetResult(true);
        await Assert.ThrowsAnyAsync<IOException>(async () => { using var client = await connect; });
        await Wait(() => !server.HasPeer); Assert.Empty(desktop.Writes); Assert.Equal(0, desktop.Captures);
    }

    [Fact]
    public async Task ClientDowngradeCannotBeUndoneByDelayedControlPermission()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", (_, _) => Task.FromResult(true), 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.Password, TalosMode.Control,
            identity, (_, _) => Task.FromResult(true), timeout.Token);
        var epoch = client.PermissionVersion;
        var modes = new List<TalosMode>(); client.ModeChanged += modes.Add;
        client.RequestMode(TalosMode.View);
        foreach (var delayed in new[] { epoch, epoch + 1 })
        {
            client.ApplyPermission(TalosWire.Pack(w => { w.Write((byte)TalosMode.Control); w.Write(delayed); w.Write(true); }));
            Assert.Equal(TalosMode.View, client.Mode); Assert.False(client.ClipboardEnabled);
        }
        Assert.All(modes, mode => Assert.Equal(TalosMode.View, mode));
        client.SendKey(true, 65); client.OfferClipboardText("late"); Assert.Empty(desktop.Writes);
        client.RequestMode(TalosMode.Control);
        Assert.Equal(TalosMode.View, client.Mode);
        client.ApplyPermission(TalosWire.Pack(w => { w.Write((byte)TalosMode.Control); w.Write(epoch + 2); w.Write(false); }));
        Assert.Equal(TalosMode.Control, client.Mode);
    }

    private static async Task Wait(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }

    private sealed class FakeDesktop : ITalosDesktop
    {
        public IReadOnlyList<TalosMonitor> Monitors { get; } = [new("test", "isolated fake", 128, 72)];
        public readonly ConcurrentQueue<string> Writes = new();
        public int Releases, Captures;
        public TalosCapture Capture(string monitorId) { Interlocked.Increment(ref Captures); return new(new byte[128 * 72 * 4], 128, 72); }
        public void Key(bool down, int keysym) => Writes.Enqueue($"key:{down}:{keysym}");
        public void Text(string text) => Writes.Enqueue("text:" + text);
        public void Pointer(int x, int y, int buttons) => Writes.Enqueue($"pointer:{x}:{y}:{buttons}");
        public void Wheel(int delta, bool horizontal) => Writes.Enqueue($"wheel:{delta}:{horizontal}");
        public void ReleaseAll() => Interlocked.Increment(ref Releases);
        public void Dispose() { }
    }

    private sealed class Peer(TcpClient tcp, TalosWire wire, CancellationTokenSource timeout) : IDisposable
    {
        public TalosWire Wire => wire;
        public CancellationToken Token => timeout.Token;
        public int Epoch { get; private set; }
        public TalosMode Mode { get; private set; }
        public byte[] Proof { get; private set; } = [];
        public static async Task<Peer> Connect(TalosServer server, TalosIdentity identity, TalosMode mode, byte[]? replay = null)
        {
            var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
            var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => cert is not null && TalosIdentity.FingerprintOf(cert) == server.Fingerprint);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "TalosLink", ClientCertificates = new X509CertificateCollection { identity.Certificate },
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, timeout.Token);
            var wire = new TalosWire(tls); var peer = new Peer(tcp, wire, timeout);
            var challenge = await peer.Read(TalosPacket.Challenge);
            peer.Proof = replay ?? TalosWire.Proof(server.Password, challenge, mode, identity.Fingerprint, server.Fingerprint);
            try
            {
                await wire.Send(TalosPacket.Authenticate, [(byte)mode, ..peer.Proof], timeout.Token);
                await peer.Permission(); return peer;
            }
            catch { peer.Dispose(); throw; }
        }
        public async Task<byte[]> Read(TalosPacket type)
        {
            while (true) { var packet = await wire.Read(Token); if (packet.Type == type) return packet.Data; }
        }
        public async Task Permission()
        {
            using var reader = TalosWire.Reader(await Read(TalosPacket.Permission));
            Mode = TalosWire.Mode(reader.ReadByte()); Epoch = reader.ReadInt32(); reader.ReadBoolean(); TalosWire.End(reader);
        }
        public Task Clipboard(string text, int epoch) => wire.Send(TalosPacket.Clipboard, TalosWire.Pack(w => { w.Write(epoch); TalosWire.Text(w, text); }), Token);
        public async Task SendWrites(int epoch)
        {
            await wire.Send(TalosPacket.Key, TalosWire.Pack(w => { w.Write(epoch); w.Write(true); w.Write(65); }), Token);
            await wire.Send(TalosPacket.Text, TalosWire.Pack(w => { w.Write(epoch); TalosWire.Text(w, "中文"); }), Token);
            await wire.Send(TalosPacket.Pointer, TalosWire.Pack(w => { w.Write(epoch); w.Write(10); w.Write(20); w.Write(1); }), Token);
            await wire.Send(TalosPacket.Wheel, TalosWire.Pack(w => { w.Write(epoch); w.Write(120); w.Write(false); }), Token);
            await Clipboard("blocked", epoch);
        }
        public void Dispose() { timeout.Cancel(); wire.Dispose(); tcp.Dispose(); timeout.Dispose(); }
    }
}
