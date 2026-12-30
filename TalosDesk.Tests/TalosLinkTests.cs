using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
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
    public void PermissionTypedMethodsRejectViewAndStaleEpoch()
    {
        using var desktop = new FakeDesktop();
        var permission = new TalosPermission(desktop);
        var view = permission.Set(TalosMode.View);
        Assert.False(permission.Key(view, true, 65));
        Assert.False(permission.Text(view, "ab"));
        Assert.False(permission.Pointer(view, 1, 2, 1));
        Assert.False(permission.Wheel(view, -120, false));
        var control = permission.Set(TalosMode.Control);
        Assert.True(permission.Key(control, true, 65));
        Assert.True(permission.Text(control, "ab"));
        Assert.True(permission.Pointer(control, 1, 2, 1));
        Assert.True(permission.Wheel(control, -120, false));
        permission.Set(TalosMode.Control);
        Assert.False(permission.Key(control, false, 65)); // 同模式重设也会推进世代，旧包装必须失效。
        Assert.True(permission.Key(permission.Snapshot.Epoch, false, 65));
        Assert.Equal(new[] { "key:True:65", "text:ab", "pointer:1:2:1", "wheel:-120:False", "key:False:65" }, desktop.Writes.ToArray());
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
        var header = new byte[] { 0x54, 0x4c, 0x4b, 5, (byte)TalosPacket.Key, 0, 0, 0, 0 };
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), int.MaxValue);
        using var wire = new TalosWire(new MemoryStream(header));
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.Read(CancellationToken.None));
        using var reader = TalosWire.Reader([1, 0, 0, 0, 0xff]);
        Assert.Throws<System.Text.DecoderFallbackException>(() => TalosWire.ReadText(reader, 10));
        using var memory = new MemoryStream(); using var writer = new TalosWire(memory);
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.Send(TalosPacket.Key, new byte[65537], CancellationToken.None));
    }

    [Theory]
    [InlineData(5, 0, 1)]
    [InlineData(5, 4096, 1)]
    [InlineData(5, 4097, 2)]
    public async Task WireCoalescesSmallPayloadWithoutChangingBytes(int version, int size, int writes)
    {
        using var memory = new DelayedWriteStream(); using var wire = new TalosWire(memory, version);
        var payload = Enumerable.Range(0, size).Select(i => (byte)i).ToArray();
        await wire.Send(TalosPacket.Frame, payload, CancellationToken.None);
        Assert.Equal(writes, memory.Writes); Assert.Equal(size + 9, memory.Length);
        memory.Position = 0;
        var packet = await wire.Read(CancellationToken.None);
        Assert.Equal(TalosPacket.Frame, packet.Type); Assert.Equal(payload, packet.Data);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        var length = memory.Length;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wire.Send(TalosPacket.Key, [1], canceled.Token));
        Assert.Equal(length, memory.Length);
    }

    [Fact]
    public async Task ConcurrentWireWritesDoNotAliasReusableBuffer()
    {
        using var memory = new DelayedWriteStream(); using var wire = new TalosWire(memory, 5);
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => wire.Send(TalosPacket.Key, [(byte)i], CancellationToken.None)));
        Assert.Equal(50, memory.Writes); memory.Position = 0;
        var values = new HashSet<byte>();
        for (var i = 0; i < 50; i++)
        {
            var packet = await wire.Read(CancellationToken.None);
            Assert.Equal(TalosPacket.Key, packet.Type); Assert.Single(packet.Data); Assert.True(values.Add(packet.Data[0]));
        }
        Assert.Equal(50, values.Count);
    }

    private sealed class DelayedWriteStream : MemoryStream
    {
        public int Writes;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield(); cancellationToken.ThrowIfCancellationRequested(); Writes++;
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task RealTlsViewHardRejectsWritesUntilRequestedUpgradeWithoutApproval()
    {
        using var hostIdentity = TalosIdentity.Create(); using var peerIdentity = TalosIdentity.Create();
        using var desktop = new FakeDesktop(); var clipWrites = 0;
        await using var server = new TalosServer(hostIdentity, desktop, "test", 0, IPAddress.Loopback);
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
        Assert.Equal(TalosMode.Control, peer.Mode);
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
    public async Task RealTlsControlClipboardAutoEnabledAndRevokedOnDowngrade()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        var clipboard = new ConcurrentQueue<string>();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        server.SetClipboardText = (text, _) => clipboard.Enqueue(text);
        using var peer = await Peer.Connect(server, identity, TalosMode.Control);
        Assert.True(peer.ClipboardAllowed);
        Assert.True(server.IsClipboardEnabled);
        await peer.Read(TalosPacket.Frame);
        await peer.Clipboard("stale", peer.Epoch - 1);
        await peer.Clipboard("ok", peer.Epoch); await Wait(() => clipboard.Count == 1);
        server.SetClipboardEnabled(false); await peer.Permission();
        await peer.Clipboard("late", peer.Epoch);
        await peer.Wire.Send(TalosPacket.ModeRequest, [(byte)TalosMode.Control], peer.Token); await peer.Permission();
        // 同模式请求不能覆盖共享方的撤权；只有共享方再次开启后才恢复同步。
        Assert.False(peer.ClipboardAllowed);
        await peer.Clipboard("still blocked", peer.Epoch);
        server.SetClipboardEnabled(true); await peer.Permission();
        Assert.True(peer.ClipboardAllowed);
        await peer.Clipboard("restored", peer.Epoch); await Wait(() => clipboard.Count == 2);
        await peer.Wire.Send(TalosPacket.ModeRequest, [(byte)TalosMode.View], peer.Token); await peer.Permission();
        Assert.False(peer.ClipboardAllowed);
        Assert.Equal(new[] { "ok", "restored" }, clipboard.ToArray());
        Assert.False(server.IsClipboardAuthorized(peer.Epoch));
    }

    [Fact]
    public async Task RealTlsClipboardAutoSyncsWhenDesktopIdleWithoutEcho()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop { Static = true };
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        string? hostClip = "host-before-connect";
        var hostReceived = new ConcurrentQueue<string>();
        server.GetClipboardText = () => Volatile.Read(ref hostClip);
        server.SetClipboardText = (text, _) => { Volatile.Write(ref hostClip, text); hostReceived.Enqueue(text); };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.Control, identity, (_, _) => Task.FromResult(true), timeout.Token);
        var fromRemote = new ConcurrentQueue<string>();
        client.ClipboardFromRemote += (text, _) => fromRemote.Enqueue(text);
        client.RequestFullUpdate();
        Assert.True(client.ClipboardEnabled);
        // 首基线不推旧剪贴板,桌面静止下也照常推送后续变化。
        await Task.Delay(1000, timeout.Token);
        Assert.Empty(fromRemote);
        Volatile.Write(ref hostClip, "远端第一行\r\n远端第二行");
        await Wait(() => fromRemote.Count == 1);
        Assert.Equal("远端第一行\r\n远端第二行", fromRemote.Single());
        // 客户端上行 -> 服务端写入 -> 本机剪贴板出现 \r\n 归一化形式也不应回发给客户端。
        client.OfferClipboardText("from-client\n中文");
        await Wait(() => hostReceived.Count == 1);
        Assert.Equal("from-client\n中文", hostReceived.Single());
        Volatile.Write(ref hostClip, "from-client\r\n中文");
        await Task.Delay(1200, timeout.Token);
        Assert.Single(fromRemote);
        Assert.Equal("from-client\n中文", Volatile.Read(ref hostClip) is { } current ? TalosServer.NormalizeClipboard(current) : null);
    }

    [Theory]
    [InlineData(TalosQuality.Auto)]
    [InlineData(TalosQuality.Responsive)]
    [InlineData(TalosQuality.Detail)]
    public async Task ClientGetsFramesAndUpgradesWithoutApprovalViaServerPermission(TalosQuality quality)
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback, quality);
        Assert.Equal(quality, server.Quality);
        Assert.Equal(TalosQualityLimits.For(quality).InitialBitrate, server.TargetBitrate);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.View, identity,
            (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        var frame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Frame += f => frame.TrySetResult(f.ScreenWidth == 128 && f.ScreenHeight == 72);
        client.RequestFullUpdate(); Assert.True(await frame.Task.WaitAsync(timeout.Token));
        client.SendKey(true, 65); client.SendText("中文"); client.OfferClipboardText("blocked");
        await Task.Delay(100, timeout.Token);
        Assert.Empty(desktop.Writes); Assert.Equal(TalosMode.View, client.Mode);
        var upgraded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ModeChanged += mode => { if (mode == TalosMode.Control) upgraded.TrySetResult(true); };
        client.RequestMode(TalosMode.Control);
        Assert.True(await upgraded.Task.WaitAsync(timeout.Token));
        Assert.Equal(TalosMode.Control, client.Mode);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("fingerprint")]
    public async Task RejectionNeverCapturesOrWrites(string kind)
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Record.ExceptionAsync(async () =>
        {
            using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, kind == "password" ? "wrong" : server.VerifyCode,
                TalosMode.Control, identity, (_, _) => Task.FromResult(kind != "fingerprint"), timeout.Token);
        });
        Assert.NotNull(error); Assert.True(error is IOException or AuthenticationException, error.ToString());
        await Wait(() => !server.HasPeer);
        Assert.Equal(0, desktop.Captures); Assert.Empty(desktop.Writes);
    }

    [Fact]
    public async Task WrongVerifyCodeNotifiesClientWithoutRotatingShortCode()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback, verifyCode: "654321", rotateVerifyOnUse: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Record.ExceptionAsync(() => TalosClient.Connect(IPAddress.Loopback, server.Port, "123456", TalosMode.Control, identity,
            (_, _) => Task.FromResult(true), timeout.Token));
        Assert.IsType<AuthenticationException>(error);
        Assert.Equal("验证码错误", error!.Message);
        Assert.Equal("654321", server.VerifyCode);
        await Wait(() => !server.HasPeer);
        Assert.Equal(0, desktop.Captures);

        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, "654321", TalosMode.Control, identity,
            (_, _) => Task.FromResult(true), timeout.Token);
        Assert.True(client.IsAlive);
        await Wait(() => server.VerifyCode != "654321");
    }

    [Fact]
    public async Task LocalDisconnectReleasesSessionAndRevokesResume()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback, verifyCode: "654321", rotateVerifyOnUse: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.Control, identity, (_, _) => Task.FromResult(true), timeout.Token);
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Closed += _ => closed.TrySetResult(true);
        var resumeKey = client.ResumeKey;
        client.RequestFullUpdate();
        client.SendKey(true, 65);
        await Wait(() => desktop.Writes.Count >= 1 && server.HasPeer);
        server.Disconnect();
        await closed.Task.WaitAsync(timeout.Token);
        client.Dispose();
        await Wait(() => !server.HasPeer); Assert.True(desktop.Releases > 0);
        await AssertAuthRejected(() => TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token, resumeKey));
    }

    [Fact]
    public void PageDefaultsToShareAndPartnerCardsWithoutFingerprint() => AvaloniaUi.Run(() =>
    {
        var page = new TalosLinkView();
        Assert.False(page.Sharing);
        Assert.True(page.HomeVisible);
        Assert.False(page.ShareDetailsVisible);
        Assert.True(page.ShareCodeDisplay == "…" || System.Text.RegularExpressions.Regex.IsMatch(page.ShareCodeDisplay, "^[A-Z0-9]{4}-[A-Z0-9]{4}-[A-Z0-9]{4}$"));
        Assert.Matches("^[A-Z0-9]{6}$", page.VerifyCodeDisplay);
        Assert.False(page.VerifyLongTerm);
        Assert.False(page.CopyShareEnabled);
        Assert.Equal("允许他人协助本机", page.AllowAssistText);
        Assert.True(page.AllowAssistChecked);
        Assert.Equal("连接", page.ConnectButtonText);
        Assert.False(page.ConnectStatusVisible);
        Assert.Equal("", page.ConnectStatusText);
        Assert.False(page.ConnectViewOnly);
        var controls = page.GetLogicalDescendants().OfType<Control>().ToArray();
        var exitIp = Assert.Single(controls.OfType<ComboBox>());
        Assert.Equal(0, exitIp.SelectedIndex);
        var addresses = Assert.IsAssignableFrom<IList<string>>(exitIp.ItemsSource);
        Assert.NotEmpty(addresses);
        Assert.All(addresses, a => Assert.True(IPAddress.TryParse(a, out _)));
        Assert.Contains(controls.OfType<TextBlock>(), t => Equals(t.Text, "本机协助码"));
        Assert.Contains(controls.OfType<TextBlock>(), t => Equals(t.Text, "验证码"));
        Assert.Contains(controls.OfType<TextBlock>(), t => Equals(t.Text, "本设备"));
        Assert.Contains(controls.OfType<TextBlock>(), t => Equals(t.Text, "远控伙伴设备"));
        Assert.DoesNotContain(controls.OfType<TextBlock>(), t => Equals(t.Text, "连接他人主机"));
        Assert.DoesNotContain(controls.OfType<TextBlock>(), t => Equals(t.Text, "地址（可选：IP / 域名）"));
        Assert.DoesNotContain(controls.OfType<Button>(), b => Equals(b.Content, "连接他人主机"));
        Assert.Contains(controls.OfType<Button>(), b => Equals(b.Content, "短期") && Equals(b.Tag, "active"));
        Assert.Contains(controls.OfType<Button>(), b => Equals(b.Content, "长期") && b.Tag is null);
        Assert.Contains(controls.OfType<Button>(), b => Equals(b.Content, "远程操作") && Equals(b.Tag, "active"));
        Assert.Contains(controls.OfType<Button>(), b => Equals(b.Content, "仅观看") && b.Tag is null);
        Assert.Contains(controls.OfType<Button>(), b => Equals(b.Content, "连接"));
        Assert.All(controls.OfType<TextBox>().Where(t => t.Classes.Contains("selectable")), t => Assert.True(t.IsReadOnly));
        var connectInput = Assert.Single(controls.OfType<TextBox>(), t => Equals(t.Name, "ConnectInput"));
        Assert.False(connectInput.IsReadOnly);
        Assert.Equal("", connectInput.Text);
        Assert.Equal("请输入协助码、IP 地址或粘贴共享信息", connectInput.PlaceholderText);
        Assert.Equal(1, controls.OfType<TextBox>().Count(t => t.Name == "ConnectInput"));
        var checks = controls.OfType<CheckBox>().ToArray();
        Assert.All(checks.Where(c => !Equals(c.Content, "允许他人协助本机")), c => Assert.False(c.IsChecked == true));
        var allowAssist = Assert.Single(checks, c => c.IsVisible && Equals(c.Content, "允许他人协助本机"));
        Assert.Contains("switch", allowAssist.Classes);
        var allowPublic = Assert.Single(checks, c => c.IsVisible && Equals(c.Content, "允许外网连接"));
        Assert.True(page.ExitIpEnabled);
        Assert.True(page.AllowPublicEnabled);
        Assert.True(page.DdnsConfigEnabled);
        Assert.False(page.DdnsSummaryVisible);
        var configure = Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "配置"));
        Assert.True(configure.IsEnabled);
        allowPublic.IsChecked = true;
        Assert.True(page.DdnsSummaryVisible);
        Assert.Equal("未配置 DDNS", page.DdnsSummaryText);
        Assert.Equal("", page.DdnsStateText);
        allowPublic.IsChecked = false;
        Assert.False(page.DdnsSummaryVisible);
        Assert.DoesNotContain(controls.OfType<Button>(), b => Equals(b.Content, "开始协助") || Equals(b.Content, "停止协助"));
        var copy = Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "复制"));
        var refresh = Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "换一个"));
        Assert.False(copy.IsEnabled);
        Assert.True(refresh.IsVisible);
        Assert.Equal(copy.Width, refresh.Width);
        Assert.Equal(copy.Height, refresh.Height);
        var shortCode = page.VerifyCodeDisplay;
        for (var i = 0; i < 4 && page.VerifyCodeDisplay == shortCode; i++)
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.NotEqual(shortCode, page.VerifyCodeDisplay);
        Assert.Matches("^[A-Z0-9]{6}$", page.VerifyCodeDisplay);
        Assert.DoesNotContain(controls.OfType<Button>(), b => Equals(b.Content, "控制远程") || Equals(b.Content, "开启共享"));
        Assert.DoesNotContain(controls.OfType<ComboBox>(), c => c.ItemsSource is string[] choices && choices.Contains("高清"));
        Assert.DoesNotContain(controls.OfType<TextBlock>(), t => Equals(t.Text, "设备指纹") || Equals(t.Text, "请与共享方核对 SHA-256 指纹"));
        Assert.Equal(2, controls.OfType<Border>().Count(b => b.Classes.Contains("card")));
        AvaloniaUi.PumpUntil(page.DisposeAsync().AsTask());
    });

    [Fact]
    public async Task AutoStartOnInitializeAllowsRemoteConnectionBeforeTabIsShown()
    {
        var previousFactory = TalosDesk.Platform.PlatformServices.TalosDesktop;
        TalosDesk.Platform.PlatformServices.TalosDesktop = () => new FakeDesktop();
        try
        {
            var task = AvaloniaUi.Run(async () =>
            {
                var page = new TalosLinkView { SharePort = 0 };
                try
                {
                    Assert.False(page.Sharing);
                    Assert.True(page.AllowAssistChecked);
                    // 不开远程协助标签、不点开关:软件启动初始化后本机已在监听并允许连接。
                    await page.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.True(page.Sharing);
                    Assert.True(page.AllowAssistChecked);
                    Assert.True(page.ShareServerPort > 0);
                    Assert.Matches("^[A-Z0-9]{6}$", page.ActiveVerifyCode);

                    using var peerIdentity = TalosIdentity.Create();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    using var client = await TalosClient.Connect(IPAddress.Loopback, page.ShareServerPort, page.ActiveVerifyCode,
                        TalosMode.Control, peerIdentity, (fp, _) => Task.FromResult(fp == page.ShareFingerprint), timeout.Token);
                    Assert.Equal(TalosMode.Control, client.Mode);
                }
                finally
                {
                    await page.DisposeAsync();
                }
                Assert.False(page.Sharing);
            });
            AvaloniaUi.WaitUntil(() => task.IsCompleted, timeoutMs: 25000);
            await task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            TalosDesk.Platform.PlatformServices.TalosDesktop = previousFactory;
        }
    }

    [Fact]
    public void PageAlignsCardsOnSharedGrid() => AvaloniaUi.Run(() =>
    {
        var page = new TalosLinkView { SharePort = 0 };
        try
        {
            var controls = page.GetLogicalDescendants().OfType<Control>().ToArray();
            var cards = controls.OfType<Border>().Where(b => b.Classes.Contains("card")).ToArray();
            Assert.Equal(2, cards.Length);
            Assert.All(cards, card =>
            {
                Assert.Equal(500, card.Width);
                Assert.Equal(new Thickness(20, 16), card.Padding);
                Assert.Equal(new Thickness(0), card.Margin);
            });
            // 标题行 24、凭据槽与主操作 40、分段页签 20、窄按钮 64:两卡共用同一套横平竖直网格。
            Assert.Equal(4, controls.OfType<Grid>().Count(g => g.Height == 24));
            var copy = Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "复制"));
            var refresh = Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "换一个"));
            var connect = Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "连接"));
            var input = Assert.Single(controls.OfType<TextBox>(), t => Equals(t.Name, "ConnectInput"));
            Assert.Equal(40, copy.Height); Assert.Equal(40, refresh.Height); Assert.Equal(40, connect.Height); Assert.Equal(40, input.Height);
            Assert.Equal(64, copy.Width); Assert.Equal(64, refresh.Width);
            Assert.Equal(new Thickness(8, 0, 0, 0), copy.Margin);
            Assert.Equal(new Thickness(8, 0, 0, 0), refresh.Margin);
            Assert.Equal(new Thickness(8, 0, 0, 0), connect.Margin);
            var codesRow = Assert.Single(controls.OfType<Grid>(), g => g.ColumnSpacing == 16 && g.ColumnDefinitions.Count == 2);
            Assert.All(codesRow.ColumnDefinitions, c => Assert.Equal(GridUnitType.Star, c.Width.GridUnitType));
            var wells = controls.OfType<Border>().Where(b => b.Classes.Contains("codeWell")).ToArray();
            Assert.Equal(2, wells.Length);
            Assert.All(wells, well => Assert.Equal(40, well.Height));
            var host = new Window { Content = page, Width = 800, Height = 800 };
            try
            {
                host.Show();
                page.Measure(new Size(800, 800));
                page.Arrange(new Rect(0, 0, 800, 800));
                Assert.Equal(wells[0].Bounds.Width, wells[1].Bounds.Width);
                // 完整 14 位分组协助码(XXXX-XXXX-XXXX)必须整串显示,不得在末尾截断字符。
                var shareBox = Assert.IsType<TextBox>(wells[0].Child);
                shareBox.Text = "NTJ6-C4SV-KRDM";
                var probe = new TextBlock { Text = shareBox.Text, FontFamily = shareBox.FontFamily, FontSize = shareBox.FontSize, FontWeight = shareBox.FontWeight };
                probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(probe.DesiredSize.Width <= shareBox.Bounds.Width, $"协助码宽 {probe.DesiredSize.Width} 超出文本框 {shareBox.Bounds.Width}");
            }
            finally { host.Close(); }
            var tabs = controls.OfType<Button>().Where(b => b.Classes.Contains("paneTab")).ToArray();
            Assert.Equal(4, tabs.Length);
            Assert.DoesNotContain(tabs, b => Equals(b.Content, "IP 直连") || Equals(b.Content, "协助码"));
            Assert.All(tabs, tab => Assert.Equal(20, tab.Height));
            Assert.Contains("IP", input.PlaceholderText);
            var dividers = controls.OfType<Border>().Where(b => b.Height == 1).ToArray();
            Assert.Equal(2, dividers.Count(d => d.Margin == new Thickness(0, 8, 0, 12)));
            Assert.Single(dividers, d => d.Margin == new Thickness(0, 12, 0, 12));
            var statuses = controls.OfType<TextBlock>()
                .Where(t => t.Classes.Contains("caption") && t.TextWrapping == Avalonia.Media.TextWrapping.Wrap).ToArray();
            Assert.Equal(2, statuses.Length);
            Assert.All(statuses, t => Assert.Equal(new Thickness(0, 10, 0, 0), t.Margin));
        }
        finally
        {
            AvaloniaUi.PumpUntil(page.DisposeAsync().AsTask());
        }
    });

    [Fact]
    public void PartnerInputSplitsPastedShareInfoOnConnect() => AvaloniaUi.Run(() =>
    {
        var page = new TalosLinkView();
        try
        {
            var controls = page.GetLogicalDescendants().OfType<Control>().ToArray();
            var input = Assert.Single(controls.OfType<TextBox>(), t => Equals(t.Name, "ConnectInput"));
            var connect = Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "连接"));
            var requests = new List<(string Code, string Verify, string Address, TalosMode Mode)>();
            page.ConnectRequested += (c, v, a, m) => requests.Add((c, v, a, m));

            input.Text = "TalosLink\nhome.example.com:36971\n协助码: abcd-2345-efgh\n验证码: 12ab-cd";
            Dispatcher.UIThread.RunJobs(null);
            Assert.Equal("TalosLink\nhome.example.com:36971\n协助码: abcd-2345-efgh\n验证码: 12ab-cd", page.ConnectInputText);
            connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(("ABCD2345EFGH", "12ABCD", "home.example.com:36971", TalosMode.Control), Assert.Single(requests));

            input.Text = "TalosLink\n192.168.1.8:36971\nAssist code: ABCD-2345-EFGH\nVerification code: 654321";
            Dispatcher.UIThread.RunJobs(null);
            connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2, requests.Count);
            Assert.Equal(("ABCD2345EFGH", "654321", "192.168.1.8:36971", TalosMode.Control), requests[^1]);
        }
        finally
        {
            AvaloniaUi.PumpUntil(page.DisposeAsync().AsTask());
        }
    });

    [Fact]
    public void PartnerInputValidatesAndRaisesConnectRequested() => AvaloniaUi.Run(() =>
    {
        var page = new TalosLinkView();
        try
        {
            var controls = page.GetLogicalDescendants().OfType<Control>().ToArray();
            var input = Assert.Single(controls.OfType<TextBox>(), t => Equals(t.Name, "ConnectInput"));
            var connect = Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "连接"));
            var viewOnly = Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "仅观看"));
            var requests = new List<(string Code, string Verify, string Address, TalosMode Mode)>();
            page.ConnectRequested += (c, v, a, m) => requests.Add((c, v, a, m));

            connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(page.ConnectStatusVisible);
            Assert.Equal("请输入协助码", page.ConnectStatusText);

            input.Text = "12@#";
            Dispatcher.UIThread.RunJobs(null);
            Assert.False(page.ConnectStatusVisible);
            connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("请输入协助码", page.ConnectStatusText);
            Assert.Empty(requests);

            // 只填协助码:无头环境没有窗口可弹验证码输入框,不会发出连接请求。
            input.Text = "abcd-2345-efgh";
            Dispatcher.UIThread.RunJobs(null);
            connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(requests);
            Assert.False(page.ConnectStatusVisible);

            viewOnly.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(page.ConnectViewOnly);
            Assert.Equal("active", viewOnly.Tag);
            Assert.Null(Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "远程操作")).Tag);

            input.Text = "TalosLink\nhome.example.com:36971\n协助码: ABCD-2345-EFGH\n验证码: 654321";
            Dispatcher.UIThread.RunJobs(null);
            connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(("ABCD2345EFGH", "654321", "home.example.com:36971", TalosMode.View), Assert.Single(requests));
        }
        finally
        {
            AvaloniaUi.PumpUntil(page.DisposeAsync().AsTask());
        }
    });

    [Fact]
    public void SingleInputAutoDetectsAddressRejectsBadPortAndReadsCodeOnlyCard() => AvaloniaUi.Run(() =>
    {
        var page = new TalosLinkView();
        try
        {
            var controls = page.GetLogicalDescendants().OfType<Control>().ToArray();
            var input = Assert.Single(controls.OfType<TextBox>(), t => t.Name == "ConnectInput");
            void Click(string text) => Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, text))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.DoesNotContain(controls.OfType<Button>(), b => Equals(b.Content, "IP 直连"));
            var requests = new List<(string Code, string Verify, string Address)>();
            page.ConnectRequested += (c, v, a, _) => requests.Add((c, v, a));
            input.Text = "[::1]:99999";
            Click("连接");
            Assert.Empty(requests);
            Assert.Equal("请输入有效的地址", page.ConnectStatusText);
            Assert.Equal("[::1]:99999", input.Text);
            input.Text = "TalosLink\n192.168.1.9:36971\n协助码: ABCD-2345-EFGH\n验证码: 112233";
            Click("连接");
            Assert.Equal(("ABCD2345EFGH", "112233", "192.168.1.9:36971"), Assert.Single(requests));
            input.Text = TalosLinkView.FormatShareCardText("", "ABCD2345EFGH", "ABC123");
            Click("连接");
            Assert.Equal(2, requests.Count);
            Assert.Equal(("ABCD2345EFGH", "ABC123", ""), requests[^1]);
        }
        finally { page.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    });

    [Fact]
    public void RelayDialogHasNoExplanatoryCaption() => AvaloniaUi.Run(() =>
    {
        var dialog = new TalosRelayDialog(null);
        try
        {
            var labels = dialog.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").Where(t => t.Length > 0).ToArray();
            Assert.Equal(new[] { "中继地址和端口", "中继访问令牌" }, labels);
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public void SessionViewStartsConnectingWithDisconnectAction() => AvaloniaUi.Run(() =>
    {
        var view = new TalosLinkSessionView("ABCD2345EFGH", "123456", "192.168.1.5", TalosMode.Control);
        Assert.Equal("正在连接…", view.StatusDisplay);
        Assert.False(view.RetryVisible);
        Assert.Equal("断开", view.ExitText);
        view.DisposeAsync().AsTask().GetAwaiter().GetResult();
    });

    [Theory]
    [InlineData("192.168.1.5", 36971)]
    [InlineData("192.168.1.5:12345", 12345)]
    [InlineData("[fd00::1]:36971", 36971)]
    public void ManualEndpoint(string address, int port) => Assert.Equal(port, TalosLinkView.ParseEndpoint(address).Port);

    [Fact]
    public void EndpointFormatBracketsIpv6()
    {
        Assert.Equal("192.168.1.5:36971", TalosLinkView.FormatEndpoint(IPAddress.Parse("192.168.1.5"), 36971));
        Assert.Equal("[fd00::1]:36971", TalosLinkView.FormatEndpoint(IPAddress.Parse("fd00::1"), 36971));
        Assert.Equal(36971, TalosLinkView.ParseEndpoint(TalosLinkView.FormatEndpoint(IPAddress.Parse("fd00::1"), 36971)).Port);
    }

    [Theory]
    [InlineData("TalosLink\n192.168.180.50:36971\n协助码: ABCD-2345-EFGH\n验证码: 123456\nSHA-256: 00112233 44556677", "192.168.180.50:36971", "ABCD2345EFGH", "123456")]
    [InlineData("TalosLink\n192.168.180.50:36971\n协助码: ABCD-2345-EFGH\n验证码: 654-321", "192.168.180.50:36971", "ABCD2345EFGH", "654321")]
    [InlineData("TalosLink\nhome.example.com:36971\n协助码: ABCD-2345-EFGH", "home.example.com:36971", "ABCD2345EFGH", "")]
    [InlineData("TalosLink\n8.8.8.8\n协助码: ABCD-2345-EFGH", "8.8.8.8", "ABCD2345EFGH", "")]
    [InlineData("Temporary password: abcd2345efgh\n192.168.1.9", "192.168.1.9", "ABCD2345EFGH", "")]
    [InlineData("Assist code: abcd-2345-efgh\n来自 192.168.1.8", "192.168.1.8", "ABCD2345EFGH", "")]
    [InlineData("Assist code: abcd-2345-efgh\nVerification code: 112233\n来自 192.168.1.8", "192.168.1.8", "ABCD2345EFGH", "112233")]
    [InlineData("来自 192.168.1.7\n远程操作\n临时密码 ABCD2345EFGH", "192.168.1.7", "ABCD2345EFGH", "")]
    public void ParsesSharedConnectionCard(string text, string address, string code, string verifyCode)
    {
        Assert.True(TalosLinkView.TryParseSharedInfo(text, out var parsedAddress, out var parsedCode, out var parsedVerify));
        Assert.Equal(address, parsedAddress);
        Assert.Equal(code, parsedCode);
        Assert.Equal(verifyCode, parsedVerify);
    }

    [Fact]
    public void IgnoresIncompleteOrInvalidSharedText()
    {
        Assert.False(TalosLinkView.TryParseSharedInfo("192.168.1.5:36971", out _, out _, out _));
        Assert.False(TalosLinkView.TryParseSharedInfo("临时密码: ABCD2345EFGH", out _, out _, out _));
        Assert.False(TalosLinkView.TryParseSharedInfo("256.1.1.1 临时密码: ABCD2345EFGH", out _, out _, out _));
        Assert.False(TalosLinkView.TryParseSharedInfo("192.168.1.5 临时密码: 12", out _, out _, out _));
    }

    [Theory]
    [InlineData("192.168.1.5", "192.168.1.5", 36971)]
    [InlineData("192.168.1.5:12345", "192.168.1.5", 12345)]
    [InlineData("home.example.com", "home.example.com", 36971)]
    [InlineData("home.example.com:36971", "home.example.com", 36971)]
    [InlineData("[fd00::1]:36971", "fd00::1", 36971)]
    [InlineData("fd00::1", "fd00::1", 36971)]
    public void AddressParsesHostAndPort(string text, string host, int port)
    {
        Assert.True(TalosAddress.TryParse(text, out var parsedHost, out var parsedPort));
        Assert.Equal(host, parsedHost);
        Assert.Equal(port, parsedPort);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0.0.0.0")]
    [InlineData("[::]:36971")]
    [InlineData("256.1.1.1")]
    [InlineData("192.168.1.5:0")]
    [InlineData("192.168.1.5:65536")]
    [InlineData("192.168.1.5:abc")]
    [InlineData("bad host:36971")]
    [InlineData("-bad.example.com")]
    public void AddressRejectsInvalidInput(string text) => Assert.False(TalosAddress.TryParse(text, out _, out _));

    [Fact]
    public void AddressFormatsIpv6WithBrackets()
    {
        Assert.Equal("home.example.com:36971", TalosAddress.FormatHost("home.example.com", 36971));
        Assert.Equal("[fd00::1]:36971", TalosAddress.FormatHost("fd00::1", 36971));
    }

    [Fact]
    public void AssistCodeNormalizesAndGroupsByFour()
    {
        Assert.Equal("ABCD2345EFGH", TalosAssistCode.Normalize(" abcd-2345 efgh "));
        Assert.Equal("ABCD-2345-EFGH", TalosAssistCode.Format("abcd2345efgh"));
        Assert.Equal("ABCD-2345-EFGH", TalosAssistCode.Format("abcd-2345-efgh"));
        Assert.Equal("AB", TalosAssistCode.Format("ab"));
        Assert.Equal("ABCD", TalosAssistCode.Format("abcd"));
        Assert.Equal(TalosAssistCode.Hash("abcd-2345-efgh"), TalosAssistCode.Hash("ABCD2345EFGH"));
    }

    [Theory]
    [InlineData("ABCD-2345-EFGH", "ABCD2345EFGH")]
    [InlineData("abcd 2345 efgh", "ABCD2345EFGH")]
    [InlineData("协助码: ABCD-2345-EFGH", "ABCD2345EFGH")]
    [InlineData("", "")]
    [InlineData("AB", "")]
    [InlineData("ABCD2345!@#", "")]
    public void ReadsAssistCodeFromInput(string input, string expected) => Assert.Equal(expected, TalosLinkView.ReadCode(input));

    [Fact]
    public void AssistCodeDerivedFromIdentityIsStable()
    {
        using var first = TalosIdentity.Create();
        using var second = TalosIdentity.Create();
        Assert.Equal(TalosAssistCode.Length, first.AssistCode.Length);
        Assert.Equal(first.AssistCode, TalosAssistCode.FromIdentity(first.Certificate));
        Assert.Equal(TalosAssistCode.Format(first.AssistCode), TalosAssistCode.Format(TalosAssistCode.FromIdentity(first.Certificate)));
        Assert.NotEqual(first.AssistCode, second.AssistCode);
        Assert.Equal(TalosAssistCode.Hash(first.AssistCode), TalosAssistCode.Hash(TalosAssistCode.Format(first.AssistCode)));
    }

    [Fact]
    public void VerifyCodeGeneratesSixMixedCharsAndNormalizes()
    {
        var codes = Enumerable.Range(0, 16).Select(_ => TalosVerifyCode.Generate()).ToArray();
        Assert.All(codes, c =>
        {
            Assert.Matches("^[A-Z0-9]{6}$", c);
            Assert.True(c.Any(char.IsAsciiLetter) && c.Any(char.IsAsciiDigit));
        });
        Assert.True(codes.Distinct().Count() > 1);
        Assert.Equal("123456", TalosVerifyCode.Normalize(" 12-34 56 "));
        Assert.Equal("12A456", TalosVerifyCode.Normalize("12a456"));
        Assert.True(TalosVerifyCode.IsValid("654321"));
        Assert.True(TalosVerifyCode.IsValid("ab12cd"));
        Assert.False(TalosVerifyCode.IsValid("12345"));
        Assert.False(TalosVerifyCode.IsValid("1234567"));
        Assert.False(TalosVerifyCode.IsValid(""));
        Assert.False(TalosVerifyCode.IsValid("ABC12!"));
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData(" 12-34 56 ", "123456")]
    [InlineData("ab12cd", "AB12CD")]
    [InlineData("ab-12 cd", "AB12CD")]
    [InlineData("abcdef", "ABCDEF")]
    [InlineData("验证码: 123456", "123456")]
    [InlineData("验证码: 12ab-CD", "12ABCD")]
    [InlineData("Verification code: 654-321", "654321")]
    [InlineData("", "")]
    [InlineData("12345", "")]
    [InlineData("1234567", "")]
    [InlineData("abc-12!", "")]
    [InlineData("验证码: 12345", "")]
    public void ReadsVerifyCodeFromInput(string input, string expected) => Assert.Equal(expected, TalosLinkView.ReadVerify(input));

    [Fact]
    public async Task ServerUsesIdentityAssistCodeAndConfigurableVerifyCode()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var first = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        await using var second = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        await using var fixedCode = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback, verifyCode: " 654-321 ");
        Assert.Equal(host.AssistCode, first.AssistCode);
        Assert.Equal(first.AssistCode, second.AssistCode);
        Assert.Equal("654321", fixedCode.VerifyCode);
        Assert.NotEqual(first.VerifyCode, second.VerifyCode);
        Assert.Throws<ArgumentException>(() => fixedCode.SetVerifyCode("12"));
        fixedCode.SetVerifyCode("111 222");
        Assert.Equal("111222", fixedCode.VerifyCode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = await TalosClient.Connect(IPAddress.Loopback, fixedCode.Port, "111222", TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        Assert.Equal(TalosMode.View, client.Mode);
        Assert.Equal("111222", fixedCode.VerifyCode);
    }

    [Fact]
    public async Task ShortTermVerifyCodeRotatesAfterSingleUse()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        var changes = new List<string>();
        await using var server = new TalosServer(host, desktop, "test",
            0, IPAddress.Loopback, verifyCode: "AB12CD", rotateVerifyOnUse: true);
        server.VerifyCodeChanged += code => { lock (changes) changes.Add(code); };
        using (var first = await Peer.Connect(server, identity, TalosMode.View))
        {
            await Wait(() => { lock (changes) return changes.Count >= 1; });
            string next; lock (changes) next = changes[0];
            Assert.True(TalosVerifyCode.IsValid(next));
            Assert.NotEqual("AB12CD", next);
            Assert.Equal(next, server.VerifyCode);
        }
        await Wait(() => !server.HasPeer);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            var error = await Record.ExceptionAsync(async () =>
            {
                using var stale = await TalosClient.Connect(IPAddress.Loopback, server.Port, "AB12CD", TalosMode.View,
                    identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
            });
            Assert.NotNull(error); Assert.True(error is IOException or AuthenticationException, error.ToString());
        }
        await Wait(() => !server.HasPeer);
        var secondCode = server.VerifyCode;
        using (var second = await Peer.Connect(server, identity, TalosMode.View))
        {
            await Wait(() => { lock (changes) return changes.Count >= 2; });
            string next; lock (changes) next = changes[1];
            Assert.True(TalosVerifyCode.IsValid(next));
            Assert.NotEqual(secondCode, next);
            Assert.Equal(next, server.VerifyCode);
        }
        await Wait(() => !server.HasPeer);
        server.RotateVerifyOnUse = false; server.SetVerifyCode("XY34ZW");
        using (var third = await Peer.Connect(server, identity, TalosMode.View))
            Assert.Equal("XY34ZW", server.VerifyCode);
        await Wait(() => !server.HasPeer);
    }

    [Fact]
    public async Task WrongVerifyCodeKeepsShortCodeAndCorrectCodeConnectsWithoutApproval()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        var changes = 0;
        await using var server = new TalosServer(host, desktop, "test",
            0, IPAddress.Loopback, verifyCode: "AB12CD", rotateVerifyOnUse: true);
        server.VerifyCodeChanged += _ => Interlocked.Increment(ref changes);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await AssertAuthRejected(() => TalosClient.Connect(IPAddress.Loopback, server.Port, "ZZ99ZZ", TalosMode.Control,
            identity, (_, _) => Task.FromResult(true), timeout.Token));
        await Wait(() => !server.HasPeer);
        Assert.Equal("AB12CD", server.VerifyCode); Assert.Equal(0, changes);
        using (var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, "AB12CD", TalosMode.Control,
            identity, (_, _) => Task.FromResult(true), timeout.Token))
        {
            Assert.Equal(TalosMode.Control, client.Mode);
            await Wait(() => Volatile.Read(ref changes) >= 1);
            Assert.NotEqual("AB12CD", server.VerifyCode);
        }
        await Wait(() => !server.HasPeer);
    }

    [Fact]
    public async Task SessionResumeKeyReconnectsAfterRotationWithoutConsumingCode()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test",
            0, IPAddress.Loopback, verifyCode: "AB12CD", rotateVerifyOnUse: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var first = await TalosClient.Connect(IPAddress.Loopback, server.Port, "AB12CD", TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        var firstKey = first.ResumeKey;
        Assert.NotEmpty(firstKey);
        await Wait(() => server.VerifyCode != "AB12CD");
        var rotated = server.VerifyCode;
        first.Dispose();
        await Wait(() => !server.HasPeer);

        // 6 位旧短码本身仍然单次作废,不能拿旧短码直接重放。
        await AssertAuthRejected(() => TalosClient.Connect(IPAddress.Loopback, server.Port, "AB12CD", TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token));
        await Wait(() => !server.HasPeer);

        // 会话续期凭据直接重连:不消耗新短码、权限不超过原授权(View 续期请求 Control 仍只给 View)。
        var resumed = await TalosClient.Connect(IPAddress.Loopback, server.Port, rotated, TalosMode.Control,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token, firstKey);
        Assert.Equal(TalosMode.View, resumed.Mode);
        Assert.NotEqual(firstKey, resumed.ResumeKey);
        Assert.Equal(rotated, server.VerifyCode);
        var secondKey = resumed.ResumeKey;
        resumed.Dispose();
        await Wait(() => !server.HasPeer);
        Assert.Equal(rotated, server.VerifyCode);

        // 另一台设备(不同 mTLS 指纹)拿到续期凭据也不能续期。
        using var other = TalosIdentity.Create();
        await AssertAuthRejected(() => TalosClient.Connect(IPAddress.Loopback, server.Port, rotated, TalosMode.View,
            other, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token, secondKey));
        await Wait(() => !server.HasPeer);

        // 共享方手动换码立即撤销旧续期凭据。
        server.SetVerifyCode("ZX99QW");
        await AssertAuthRejected(() => TalosClient.Connect(IPAddress.Loopback, server.Port, rotated, TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token, secondKey));
        await Wait(() => !server.HasPeer);
    }

    [Fact]
    public async Task SessionResumeKeyRevokedByHostDisconnectAndKeepsGrantedControl()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test",
            0, IPAddress.Loopback, verifyCode: "654321", rotateVerifyOnUse: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var first = await TalosClient.Connect(IPAddress.Loopback, server.Port, "654321", TalosMode.Control,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        var firstKey = first.ResumeKey;
        Assert.Equal(TalosMode.Control, first.Mode);
        first.Dispose();
        await Wait(() => !server.HasPeer);

        // 长期码未变时,原授权为 Control 的会话续期仍可保持 Control。
        var resumed = await TalosClient.Connect(IPAddress.Loopback, server.Port, "654321", TalosMode.Control,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token, firstKey);
        Assert.Equal(TalosMode.Control, resumed.Mode);
        Assert.Equal("654321", server.VerifyCode);

        // 共享方点「断开对方」立即撤销续期凭据,对方不能静默续回。
        var secondKey = resumed.ResumeKey;
        server.Disconnect();
        resumed.Dispose();
        await Wait(() => !server.HasPeer);
        await AssertAuthRejected(() => TalosClient.Connect(IPAddress.Loopback, server.Port, "654321", TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token, secondKey));
        await Wait(() => !server.HasPeer);
    }

    private static async Task AssertAuthRejected(Func<Task> connect)
    {
        var error = await Record.ExceptionAsync(connect);
        Assert.NotNull(error);
        Assert.True(error is IOException or AuthenticationException, error.ToString());
    }

    [Fact]
    public async Task OutOfRangePointerIsIgnoredWithoutDroppingSession()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var peer = await Peer.Connect(server, identity, TalosMode.Control);
        await peer.Read(TalosPacket.Frame);
        await peer.Wire.Send(TalosPacket.Pointer, TalosWire.Pack(w => { w.Write(peer.Epoch); w.Write(9999); w.Write(9999); w.Write(1); }), peer.Token);
        await peer.Wire.Send(TalosPacket.Pointer, TalosWire.Pack(w => { w.Write(peer.Epoch); w.Write(-5); w.Write(3); w.Write(0); }), peer.Token);
        await peer.Wire.Send(TalosPacket.ModeRequest, [(byte)TalosMode.View], peer.Token);
        await peer.Permission(); // 权限响应作为输入处理屏障:若越界指针会断会话,这里读不到权限包。
        Assert.Equal(TalosMode.View, peer.Mode);
        Assert.True(server.HasPeer); Assert.True(server.Connected);
    }
    
    [Fact]
    public async Task BlockedInputInjectionDoesNotStallFrameAcknowledgementsOrReadLoop()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var desktop = new BlockingDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var peer = await Peer.Connect(server, identity, TalosMode.Control);
        await peer.Read(TalosPacket.Frame);
        await Wait(() => server.Performance.Decoded >= 1);
        try
        {
            await peer.Wire.Send(TalosPacket.Key, TalosWire.Pack(w => { w.Write(peer.Epoch); w.Write(true); w.Write(65); }), peer.Token);
            Assert.True(desktop.Entered.Wait(5000));
            var decodedBefore = server.Performance.Decoded;
            // 注入线程阻塞期间，读循环仍处理画面 ACK：窗口信用正常归还，不依赖超时兜底。
            for (var i = 0; i < 3 && server.Performance.Decoded <= decodedBefore; i++) await peer.Read(TalosPacket.Frame);
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (server.Performance.Decoded <= decodedBefore && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.True(server.Performance.Decoded > decodedBefore);
            Assert.True(desktop.Blocked);
        }
        finally { desktop.Release.Set(); }
        await Wait(() => desktop.Writes.Contains("key:True:65"));
        Assert.True(server.Connected);
    }

    [Fact]
    public async Task PeerDisconnectProducesNonEmptyCloseReasonAndClosedEvent()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.View,
            identity, (_, _) => Task.FromResult(true), timeout.Token);
        var closed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Closed += code => closed.TrySetResult(code);
        client.RequestFullUpdate();
        server.Disconnect();
        var codeResult = await closed.Task.WaitAsync(timeout.Token);
        Assert.NotEqual(0, codeResult);
        Assert.False(string.IsNullOrWhiteSpace(client.CloseReason));
        Assert.NotEqual(client.CloseReason, Loc.Translate(client.CloseReason, true));
    }
    
    [Theory]
    [InlineData("开启协助失败，请重试")]
    [InlineData("切换协助状态失败，请重试")]
    [InlineData("身份验证失败")]
    [InlineData("连接数据异常，会话已结束")]
    [InlineData("桌面协助中断，请检查捕获与编码器")]
    [InlineData("画面发送超时，连接已中断")]
    [InlineData("网络连接中断，请检查网络后重试")]
    [InlineData("连接数据异常，会话已中断")]
    [InlineData("对方结束了协助会话")]
    [InlineData(TalosWire.VersionMismatchMessage)]
    public void DisconnectStatusKeysHaveEnglishTranslations(string key)
        => Assert.NotEqual(key, Loc.Translate(key, true));

    [Fact]
    public void VersionMismatchFailureExplainsUpgradeInsteadOfGenericDataError()
    {
        var error = Assert.Throws<InvalidDataException>(() => TalosWire.NegotiatedVersion(default));
        Assert.Equal(TalosWire.VersionMismatchMessage, error.Message);
        Assert.NotEqual(TalosWire.VersionMismatchMessage, Loc.Translate(TalosWire.VersionMismatchMessage, true));
    }

    [Fact]
    public void ConnectErrorDescribesVersionMismatchExplicitly()
    {
        var method = typeof(TalosLinkSessionView).GetMethod("DescribeConnectError", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var message = (string)method.Invoke(null, [new InvalidDataException(TalosWire.VersionMismatchMessage)])!;
        Assert.Equal(Loc.T(TalosWire.VersionMismatchMessage), message);
        Assert.NotEqual(Loc.T("连接数据异常，会话已中断"), message);
        var generic = (string)method.Invoke(null, [new InvalidDataException("坏包")])!;
        Assert.Equal(Loc.T("连接数据异常，会话已中断"), generic);
    }
    
    [Fact]
    public async Task DiscoveryAnswersOnlyMatchingCodeAndTracksAdvertise()     
    {
        await using var discovery = new TalosDiscovery(36971, "test-host", "ABCD-2345-EFGH", IPAddress.Parse("192.168.1.20"), 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var found = await TalosDiscovery.Resolve("abcd-2345-efgh", timeout.Token, discovery.Port, [IPAddress.Loopback], TimeSpan.FromSeconds(3));
        Assert.NotNull(found);
        Assert.Equal("test-host", found!.Name);
        Assert.Equal(36971, found.Port);
        Assert.Equal(IPAddress.Parse("192.168.1.20"), found.Address);
        discovery.Advertise = IPAddress.Parse("192.168.1.21");
        var updated = await TalosDiscovery.Resolve("ABCD2345EFGH", timeout.Token, discovery.Port, [IPAddress.Loopback], TimeSpan.FromSeconds(3));
        Assert.NotNull(updated);
        Assert.Equal(IPAddress.Parse("192.168.1.21"), updated!.Address);
        var unknown = await TalosDiscovery.Resolve("ZZZZ-9999-ZZZZ", timeout.Token, discovery.Port, [IPAddress.Loopback], TimeSpan.FromMilliseconds(300));
        Assert.Null(unknown);
    }

    [Fact]
    public async Task DiscoveryFallsBackToResponseAddressWhenAdvertiseIsNotLan()
    {
        await using var discovery = new TalosDiscovery(36971, "test-host", "ABCD2345EFGH", IPAddress.Parse("8.8.8.8"), 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var found = await TalosDiscovery.Resolve("ABCD2345EFGH", timeout.Token, discovery.Port, [IPAddress.Loopback], TimeSpan.FromSeconds(3));
        Assert.NotNull(found);
        Assert.Equal(IPAddress.Loopback, found!.Address);
    }

    [Fact]
    public async Task DiscoverySurvivesUnreachableProbeAndStillFindsPeer()
    {
        // 模拟真实多网卡环境:部分探测地址同一端口无人监听回 ICMP 不可达,另一目标共享方正常应答。
        var lanIp = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                        && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        if (lanIp is null) return;

        const string code = "ABCD-2345-EFGH";
        var queryPrefix = "TLK2-DISCOVER"u8.ToArray();
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
        var hash = TalosAssistCode.Hash(code);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var responder = Task.Run(async () =>
        {
            var deadline = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < deadline && !cts.IsCancellationRequested)
            {
                UdpReceiveResult received;
                try { received = await listener.ReceiveAsync(cts.Token); }
                catch (OperationCanceledException) { break; }
                if (!received.Buffer.AsSpan().StartsWith(queryPrefix)) continue;
                var response = TalosWire.Pack(w =>
                {
                    w.Write(queryPrefix); w.Write(hash); w.Write(36971);
                    TalosWire.Text(w, "127.0.0.1"); TalosWire.Text(w, "icmp-survivor");
                });
                try { await listener.SendAsync(response, received.RemoteEndPoint, cts.Token); }
                catch (OperationCanceledException) { break; }
            }
        });

        try
        {
            var found = await TalosDiscovery.Resolve(code, cts.Token, port, [lanIp, IPAddress.Loopback], TimeSpan.FromSeconds(3));
            Assert.NotNull(found);
            Assert.Equal("icmp-survivor", found!.Name);
            Assert.Equal(36971, found.Port);
            Assert.Equal(IPAddress.Loopback, found.Address);
        }
        finally
        {
            cts.Cancel();
            try { await responder; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task SingleConnectionAndReplayAreRejected()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        byte[] proof;
        using (var peer = await Peer.Connect(server, identity, TalosMode.View))
        {
            proof = peer.Proof;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<IOException>(async () =>
            {
                using var extra = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.View,
                    identity, (_, _) => Task.FromResult(true), timeout.Token);
            });
        }
        await Wait(() => !server.HasPeer);
        await Assert.ThrowsAnyAsync<IOException>(async () => { using var replay = await Peer.Connect(server, identity, TalosMode.View, proof); });
        await Wait(() => !server.HasPeer);
    }

    [Fact]
    public async Task DualStackAcceptsIpv6Loopback()
    {
        Assert.True(Socket.OSSupportsIPv6);
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = await TalosClient.Connect(IPAddress.IPv6Loopback, server.Port, server.VerifyCode, TalosMode.View,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        Assert.Equal(TalosMode.View, client.Mode);
    }

    [Fact]
    public async Task LocalDowngradeRevokesControlImmediatelyWithoutApprovalPrompt()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var peer = await Peer.Connect(server, identity, TalosMode.Control);
        Assert.Equal(TalosMode.Control, peer.Mode);
        var oldEpoch = peer.Epoch;
        server.Downgrade(); await peer.Permission();
        Assert.Equal(TalosMode.View, peer.Mode);
        await peer.Wire.Send(TalosPacket.Key, TalosWire.Pack(w => { w.Write(oldEpoch); w.Write(true); w.Write(65); }), peer.Token);
        await peer.Wire.Send(TalosPacket.ModeRequest, [(byte)TalosMode.Control], peer.Token);
        await peer.Permission();
        Assert.Equal(TalosMode.View, peer.Mode);
        Assert.False(peer.ClipboardAllowed);
        await peer.SendWrites(peer.Epoch);
        await peer.Wire.Send(TalosPacket.ModeRequest, [(byte)TalosMode.Control], peer.Token);
        await peer.Permission();
        Assert.Empty(desktop.Writes); Assert.True(server.Connected);
    }

    [Fact]
    public async Task ClientDowngradeCannotBeUndoneByDelayedControlPermission()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create(); using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.Control,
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

    [Fact]
    public async Task ExplicitAddressSkipsDiscoveryAndConnectsWithoutApproval()
    {
        using var host = TalosIdentity.Create();
        using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var client = await TalosConnector.Connect("",
            $"127.0.0.1:{server.Port}", server.VerifyCode, TalosMode.Control, identity, null, timeout.Token,
            discover: (_, _) => throw new InvalidOperationException("direct mode discovered a peer"));
        Assert.Equal(TalosRoute.Lan, client.Route);
        Assert.Equal(TalosMode.Control, client.Mode);
        Assert.Equal(host.Fingerprint, client.Fingerprint);
        Assert.True(client.ClipboardEnabled);
    }

    [Fact]
    public async Task InvitationPrefersLanAndRejectsWrongIdentityBeforeSendingProof()
    {
        using var host = TalosIdentity.Create();
        using var other = TalosIdentity.Create();
        using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        var verify = server.VerifyCode;
        Task<TalosClient> Connect(string code, string? pin = null) => TalosConnector.Connect(code, "127.0.0.1:1",
            verify, TalosMode.View, identity, null, timeout.Token, pin,
            discover: (_, _) => Task.FromResult<TalosDiscoveredPeer?>(new("test", IPAddress.Loopback, server.Port)));
        await Assert.ThrowsAsync<AuthenticationException>(() => Connect(other.AssistCode));
        await Wait(() => !server.HasPeer);
        await Assert.ThrowsAsync<AuthenticationException>(() => Connect(host.AssistCode, other.Fingerprint));
        await Wait(() => !server.HasPeer);
        Assert.Equal(0, desktop.Captures);
        using var client = await Connect(TalosAssistCode.Format(host.AssistCode));
        Assert.Equal(TalosRoute.Lan, client.Route);
        Assert.Equal(host.Fingerprint, client.Fingerprint);
    }

    [Fact]
    public async Task InvitationCardAddressRacesSlowLanDiscovery()
    {
        using var host = TalosIdentity.Create();
        using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new TalosServer(host, new FakeDesktop(), "test", 0, IPAddress.Loopback);
        var discovery = new TaskCompletionSource<TalosDiscoveredPeer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveryStarted = false;
        using var client = await TalosConnector.Connect(host.AssistCode, $"127.0.0.1:{server.Port}", server.VerifyCode,
            TalosMode.View, identity, null, timeout.Token,
            discover: (_, ct) => { discoveryStarted = true; return discovery.Task.WaitAsync(ct); });
        Assert.Equal(TalosRoute.Lan, client.Route);
        Assert.Equal(host.Fingerprint, client.Fingerprint);
        Assert.True(discoveryStarted);
        // 发现任务始终没有结果，直连仍须成功；不把 TLS 认证和系统调度误当成选路串行等待。
        Assert.False(discovery.Task.IsCompleted);
    }

    [Fact]
    public async Task InvitationFallsBackToCardAddressWhenLanCandidateFailsIdentity()
    {
        using var host = TalosIdentity.Create();
        using var wrongHost = TalosIdentity.Create();
        using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var wrongDesktop = new FakeDesktop();
        await using var wrongServer = new TalosServer(wrongHost, wrongDesktop, "test", 0, IPAddress.Loopback);
        await using var server = new TalosServer(host, new FakeDesktop(), "test", 0, IPAddress.Loopback);
        using var client = await TalosConnector.Connect(host.AssistCode, $"127.0.0.1:{server.Port}", server.VerifyCode,
            TalosMode.View, identity, null, timeout.Token,
            discover: (_, _) => Task.FromResult<TalosDiscoveredPeer?>(new("test", IPAddress.Loopback, wrongServer.Port)));
        Assert.Equal(TalosRoute.Lan, client.Route);
        Assert.Equal(host.Fingerprint, client.Fingerprint);
        await Wait(() => !wrongServer.HasPeer);
        Assert.Equal(0, wrongDesktop.Captures);
    }

    [Fact]
    public async Task InvitationParallelRaceLeavesSingleLiveSession()
    {
        using var host = TalosIdentity.Create();
        using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var lanDesktop = new FakeDesktop();
        var cardDesktop = new FakeDesktop();
        await using var lanServer = new TalosServer(host, lanDesktop, "test", 0, IPAddress.Loopback, verifyCode: "V4B8N2");
        await using var cardServer = new TalosServer(host, cardDesktop, "test", 0, IPAddress.Loopback, verifyCode: "V4B8N2");
        using var client = await TalosConnector.Connect(host.AssistCode, $"127.0.0.1:{cardServer.Port}", "V4B8N2",
            TalosMode.Control, identity, null, timeout.Token,
            discover: async (_, ct) =>
            {
                await Task.Delay(260, ct);
                return new TalosDiscoveredPeer("test", IPAddress.Loopback, lanServer.Port);
            });
        Assert.Equal(TalosRoute.Lan, client.Route);
        Assert.Equal(host.Fingerprint, client.Fingerprint);
        // 落败候选即便已完成会话建立也必须被释放,不能残留第二条占用共享方的会话。
        client.RequestFullUpdate();
        await Wait(() => lanServer.HasPeer != cardServer.HasPeer);
        await Task.Delay(400);
        Assert.True(lanServer.HasPeer != cardServer.HasPeer);
        var winnerDesktop = lanServer.HasPeer ? lanDesktop : cardDesktop;
        var loserDesktop = lanServer.HasPeer ? cardDesktop : lanDesktop;
        client.SendKey(true, 65);
        await Wait(() => winnerDesktop.Writes.Count > 0);
        Assert.Empty(loserDesktop.Writes);
    }

    [Fact]
    public async Task RelayWorksWithoutAllowPublicAndAuthorizesControlWithoutApproval()
    {
        using var broker = TalosIdentity.Create();
        using var host = TalosIdentity.Create();
        using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = new TalosRelaySettings(listener.LocalEndpoint.ToString()!, Guid.NewGuid().ToString("N"))
            { TestCertificateFingerprint = broker.Fingerprint };
        var hub = new RelayHub(broker.Certificate, settings.AccessToken).Run(listener, timeout.Token);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => TalosRelay.Open(
                settings with { AccessToken = Guid.NewGuid().ToString("N") }, host.AssistCode, false, timeout.Token));
            var desktop = new FakeDesktop();
            await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback, relay: settings);
            while (!server.RelayReady) await Task.Delay(10, timeout.Token);
            using var client = await TalosConnector.Connect(host.AssistCode, "127.0.0.1:1", server.VerifyCode,
                TalosMode.Control, identity, settings, timeout.Token,
                discover: (_, _) => Task.FromResult<TalosDiscoveredPeer?>(null));
            Assert.Equal(TalosRoute.Relay, client.Route);
            Assert.Equal(TalosMode.Control, client.Mode);
            Assert.Equal(host.Fingerprint, client.Fingerprint);
            var frame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Frame += f => frame.TrySetResult(f.ScreenWidth == 128);
            client.RequestFullUpdate();
            Assert.True(await frame.Task.WaitAsync(timeout.Token));
            var downgraded = new TaskCompletionSource<TalosMode>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.ModeChanged += mode => { if (mode == TalosMode.View) downgraded.TrySetResult(mode); };
            client.RequestMode(TalosMode.View);
            Assert.Equal(TalosMode.View, await downgraded.Task.WaitAsync(timeout.Token));
            var upgraded = new TaskCompletionSource<TalosMode>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.ModeChanged += mode => { if (mode == TalosMode.Control) upgraded.TrySetResult(mode); };
            client.RequestMode(TalosMode.Control);
            Assert.Equal(TalosMode.Control, await upgraded.Task.WaitAsync(timeout.Token));
            Assert.False(client.VideoOverUdp);
            Assert.Equal(0, server.UdpFramesSent);
            Assert.InRange(server.Performance.TargetFramesPerSecond, 1, 60);
            Assert.InRange(server.TargetBitrate, 8_000_000, 24_000_000);
            Assert.True(server.IsClipboardEnabled);
        }
        finally
        {
            await timeout.CancelAsync();
            await hub.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RelayNewRegistrationReplacesStaleSameRoomRegistration()
    {
        using var broker = TalosIdentity.Create();
        using var host = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = new TalosRelaySettings(listener.LocalEndpoint.ToString()!, Guid.NewGuid().ToString("N"))
            { TestCertificateFingerprint = broker.Fingerprint };
        var hub = new RelayHub(broker.Certificate, settings.AccessToken).Run(listener, timeout.Token);
        using var firstStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        try
        {
            var firstRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var staleOpen = Task.Run(async () =>
            {
                try { using var pair = await TalosRelay.Open(settings, host.AssistCode, true, firstStop.Token, () => firstRegistered.TrySetResult()); }
                catch { /* 被新注册顶掉而关闭属预期 */ }
            });
            await firstRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // 同一协助码的新注册必须立即顶替旧注册,不能返回 Unavailable 或等 45s 租约过期。
            using var freshStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var secondRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var freshOpen = TalosRelay.Open(settings, host.AssistCode, true, freshStop.Token, () => secondRegistered.TrySetResult());
            await secondRegistered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await firstStop.CancelAsync();
            var join = TalosRelay.Open(settings, host.AssistCode, false, timeout.Token);
            using var fresh = await freshOpen.WaitAsync(TimeSpan.FromSeconds(5));
            using var peer = await join.WaitAsync(TimeSpan.FromSeconds(5));
            await fresh.Transport.WriteAsync(new byte[] { 0x42 }, timeout.Token);
            var buf = new byte[1];
            await peer.Transport.ReadExactlyAsync(buf, timeout.Token);
            Assert.Equal(0x42, buf[0]);
            await staleOpen.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await timeout.CancelAsync();
            await hub.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RelayRateLimitCountsClientFingerprintNotSharedRelayIp()
    {
        using var broker = TalosIdentity.Create();
        using var host = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = new TalosRelaySettings(listener.LocalEndpoint.ToString()!, Guid.NewGuid().ToString("N"))
            { TestCertificateFingerprint = broker.Fingerprint };
        var hub = new RelayHub(broker.Certificate, settings.AccessToken).Run(listener, timeout.Token);
        try
        {
            var desktop = new FakeDesktop();
            await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback, relay: settings);
            Task<TalosClient> Connect(TalosIdentity client, string verify) => TalosConnector.Connect(host.AssistCode, "", verify,
                TalosMode.View, client, settings, timeout.Token, discover: (_, _) => Task.FromResult<TalosDiscoveredPeer?>(null));
            async Task Ready()
            {
                while (server.HasPeer || !server.RelayReady) await Task.Delay(20, timeout.Token);
            }
            // 10 个不同客户端指纹各连一次失败:不得把中继服务器 IP 配额用光而误伤后续新客户端。
            for (var i = 0; i < 10; i++)
            {
                await Ready();
                using var peer = TalosIdentity.Create();
                await Assert.ThrowsAnyAsync<Exception>(() => Connect(peer, "WRONG1"));
            }
            await Ready();
            using var newcomer = TalosIdentity.Create();
            using var ok = await Connect(newcomer, server.VerifyCode);
            Assert.Equal(TalosRoute.Relay, ok.Route);
            Assert.Equal(TalosMode.View, ok.Mode);
            // 释放正常会话后,同一指纹连续失败超过配额必须被限流(哪怕第 11 次填对验证码)。
            ok.Dispose();
            await Ready();
            using var abuser = TalosIdentity.Create();
            for (var i = 0; i < 10; i++)
            {
                await Ready();
                await Assert.ThrowsAnyAsync<Exception>(() => Connect(abuser, "WRONG1"));
            }
            await Ready();
            await Assert.ThrowsAnyAsync<Exception>(() => Connect(abuser, server.VerifyCode));
        }
        finally
        {
            await timeout.CancelAsync();
            await hub.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task StaticDesktopResendsCompleteBaselineWhenFinalFrameAcknowledgementIsLost()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var desktop = new FakeDesktop { Static = true };
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var peer = await Peer.Connect(server, identity, TalosMode.View);
        var chunks = new TalosFrameChunkReader();
        async Task<TalosVideoFrame> NextVideo()
        {
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var packet = await peer.Wire.Read(bound.Token);
                if (packet.Type == TalosPacket.FrameChunk && chunks.Push(packet.Data) is { } bytes)
                    return TalosVideoFrame.Parse(bytes);
            }
        }
        var first = await NextVideo(); Assert.True(first.KeyFrame);
        // Deliberately omit the ACK and produce no desktop changes.
        var recovered = await NextVideo(); Assert.True(recovered.KeyFrame);
        Assert.True(recovered.Sequence > first.Sequence);
        Assert.Equal(first.Generation, recovered.Generation);
        Assert.True(server.HasPeer);
    }

    private sealed class FakeDesktop : ITalosDesktop
    {
        public IReadOnlyList<TalosMonitor> Monitors { get; } = [new("test", "isolated fake", 128, 72)];
        public readonly ConcurrentQueue<string> Writes = new();
        public int Releases, Captures;
        public bool Static;
        public TalosCapture Capture(string monitorId) { Interlocked.Increment(ref Captures); return new(new byte[128 * 72 * 4], 128, 72); }
        public TalosCapture? CaptureIfUpdated(string monitorId) => Static ? null : Capture(monitorId);
        public void Key(bool down, int keysym) => Writes.Enqueue($"key:{down}:{keysym}");
        public void Text(string text) => Writes.Enqueue("text:" + text);
        public void Pointer(int x, int y, int buttons) => Writes.Enqueue($"pointer:{x}:{y}:{buttons}");
        public void Wheel(int delta, bool horizontal) => Writes.Enqueue($"wheel:{delta}:{horizontal}");
        public void ReleaseAll() => Interlocked.Increment(ref Releases);
        public void Dispose() { }
    }

    private sealed class BlockingDesktop : ITalosDesktop
    {
        private int _frame;
        internal readonly ManualResetEventSlim Entered = new();
        internal readonly ManualResetEventSlim Release = new();
        internal readonly ConcurrentQueue<string> Writes = new();
        internal volatile bool Blocked;
        public IReadOnlyList<TalosMonitor> Monitors { get; } = [new("test", "blocking fake", 128, 72)];
        public TalosCapture Capture(string monitorId)
        {
            var pixels = new byte[128 * 72 * 4];
            Array.Fill(pixels, (byte)(Interlocked.Increment(ref _frame) & 0xff));
            return new(pixels, 128, 72);
        }
        public void Key(bool down, int keysym)
        {
            if (down && keysym == 65)
            {
                Entered.Set();
                Blocked = true;
                try { Release.Wait(8000); }
                finally { Blocked = false; }
            }
            Writes.Enqueue($"key:{down}:{keysym}");
        }
        public void Text(string text) { }
        public void Pointer(int x, int y, int buttons) { }
        public void Wheel(int delta, bool horizontal) { }
        public void ReleaseAll() { }
        public void Dispose() => Release.Set();
    }

    [Fact]
    public async Task V5PeerStillConnectsToV6ServerWithoutDesktopState()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var desktop = new FakeDesktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var peer = await Peer.Connect(server, identity, TalosMode.View, protocols: [TalosWire.V5]);
        Assert.Equal(5, peer.Wire.Version);
        await peer.Read(TalosPacket.Frame);
        Assert.False(peer.SawDesktopState);
    }

    private sealed class Peer(TcpClient tcp, TalosWire wire, CancellationTokenSource timeout) : IDisposable
    {
        private readonly TalosFrameChunkReader _chunks = new();
        public TalosWire Wire => wire;
        public CancellationToken Token => timeout.Token;
        public int Epoch { get; private set; }
        public TalosMode Mode { get; private set; }
        public byte[] Proof { get; private set; } = [];
        public bool ClipboardAllowed { get; private set; }
        // v5 对端不认识桌面状态消息：记录是否收到，供 v5 兼容测试断言服务端不发。
        public bool SawDesktopState { get; private set; }
        public static async Task<Peer> Connect(TalosServer server, TalosIdentity identity, TalosMode mode, byte[]? replay = null, SslApplicationProtocol[]? protocols = null)
        {
            var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
            var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => cert is not null && TalosIdentity.FingerprintOf(cert) == server.Fingerprint);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "TalosLink", ClientCertificates = new X509CertificateCollection { identity.Certificate },
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, ApplicationProtocols = protocols is null ? TalosWire.Protocols : [.. protocols]
            }, timeout.Token);
            var version = TalosWire.NegotiatedVersion(tls.NegotiatedApplicationProtocol);
            var wire = new TalosWire(tls, version); var peer = new Peer(tcp, wire, timeout);
            var challenge = await peer.Read(TalosPacket.Challenge);
            peer.Proof = replay ?? TalosWire.Proof(server.VerifyCode, challenge, mode, identity.Fingerprint, server.Fingerprint, version);
            try
            {
                await wire.Send(TalosPacket.Authenticate, [(byte)mode, ..peer.Proof], timeout.Token);
                await peer.Permission();
                await peer.Read(TalosPacket.Capabilities);
                await wire.Send(TalosPacket.Capabilities, new TalosCapabilities(1, 1, 7680, 4320).Pack(version), timeout.Token);
                return peer;
            }
            catch { peer.Dispose(); throw; }
        }
        public async Task<byte[]> Read(TalosPacket type)
        {
            while (true)
            {
                var packet = await wire.Read(Token);
                if (packet.Type == TalosPacket.DesktopState) SawDesktopState = true;
                if (packet.Type == type) return packet.Data;
                if (packet.Type == TalosPacket.FrameChunk && _chunks.Push(packet.Data) is { } bytes)
                {
                    var frame = TalosVideoFrame.Parse(bytes);
                    await wire.Send(TalosPacket.Acknowledge, new TalosAck(frame.Generation, frame.Sequence, 1).Pack(), Token);
                    if (type == TalosPacket.Frame) return frame.Payload;
                }
            }
        }
        public async Task Permission()
        {
            using var reader = TalosWire.Reader(await Read(TalosPacket.Permission));
            Mode = TalosWire.Mode(reader.ReadByte()); Epoch = reader.ReadInt32(); ClipboardAllowed = reader.ReadBoolean(); TalosWire.End(reader);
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
