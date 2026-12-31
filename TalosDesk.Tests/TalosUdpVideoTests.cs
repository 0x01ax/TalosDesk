using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

public sealed class TalosUdpVideoTests
{
    [Fact]
    public void DeliveryStaleAckOnlyRequestsRefreshAndNeverFailsOrDropsLateAck()
    {
        var delivery = new TalosDelivery();
        Assert.False(delivery.TakeStaleRefresh(10_000));
        for (var sequence = 1; sequence <= 10; sequence++) delivery.Sent(sequence, 10_000);
        Assert.False(delivery.Confirm(11, 10_010));
        for (var sequence = 9; sequence > 0; sequence--) Assert.True(delivery.Confirm(sequence, 10_050));
        Assert.Null(delivery.TakeWindow(10_100));
        Assert.True(delivery.TakeWindow(10_501));
        Assert.False(delivery.Confirm(9, 11_000));
        // 单帧 1.5s 未确认只触发限频的关键帧刷新请求,绝不判死 UDP;迟到 ACK 依然被接受。
        Assert.False(delivery.TakeStaleRefresh(11_549));
        Assert.True(delivery.TakeStaleRefresh(11_550));
        Assert.False(delivery.TakeStaleRefresh(11_560));
        Assert.False(delivery.Failed);
        delivery.Sent(11, 11_600);
        Assert.True(delivery.Confirm(11, 11_700));
        Assert.False(delivery.TakeStaleRefresh(13_200));
    }

    [Fact]
    public async Task HelloKeepAlivePreventsFallbackAndOnlyUplinkLossFallsBackOnce()
    {
        using var server = new TalosUdpServerChannel(0);
        Assert.True(TalosUdpClientChannel.TryParseOffer(server.Offer(), out var port, out var id, out var key));
        using var aes = new AesGcm(key, TalosUdpPacket.TagSize);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        var target = new IPEndPoint(IPAddress.Loopback, port);
        var switches = 0;
        server.Fallback += () => Interlocked.Increment(ref switches);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        long hello = 0;
        async Task KeepAlive()
        {
            var bytes = TalosUdpPacket.Seal(aes, TalosUdpPacket.KindHello, false, id, ++hello, 0, 1, 0, []);
            await udp.SendAsync(bytes, target, timeout.Token);
            await Task.Delay(100, timeout.Token);
        }
        while (!server.Active) await KeepAlive();
        Assert.True(server.SendFrame(1, [1, 2, 3], false));
        // 持续 2.2s 有 Hello 上行但故意不回帧 ACK:不得回退锁死 UDP,而应请求关键帧刷新。
        var until = Environment.TickCount64 + 2200;
        var seq = 1L;
        while (Environment.TickCount64 < until)
        {
            Assert.True(server.Active);
            await KeepAlive();
        }
        Assert.True(server.Active);
        Assert.True(server.SendFrame(++seq, [4, 5, 6], true));
        Assert.True(Volatile.Read(ref switches) >= 1);
        // 上行彻底静默超过活性窗口后才回退一次,回退后不再因补发 Hello 而复活 UDP。
        var lostDeadline = Environment.TickCount64 + 8000;
        while (server.Active && Environment.TickCount64 < lostDeadline) await Task.Delay(50, timeout.Token);
        Assert.False(server.Active);
        Assert.False(server.SendFrame(99, [1, 2], true));
        await Task.Delay(250, timeout.Token); // 保持静默让回退循环落定 _failed 锁,再补发 Hello 不应复活。
        for (var i = 0; i < 5; i++) await KeepAlive();
        Assert.False(server.Active);
    }

    [Fact]
    public void UdpSealOpenRoundTripsAndRejectsTampering()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var sender = new AesGcm(key, TalosUdpPacket.TagSize);
        using var receiver = new AesGcm(key, TalosUdpPacket.TagSize);
        const uint session = 0x12345678;
        const long sequence = 98765;
        var total = TalosUdpPacket.ChunkSize * 3 + 77;
        var source = RandomNumberGenerator.GetBytes(total);
        var count = (ushort)((total + TalosUdpPacket.ChunkSize - 1) / TalosUdpPacket.ChunkSize);
        var reassembled = new byte[total];
        for (ushort index = 0; index < count; index++)
        {
            var offset = index * TalosUdpPacket.ChunkSize;
            var size = Math.Min(TalosUdpPacket.ChunkSize, total - offset);
            var datagram = TalosUdpPacket.Seal(sender, TalosUdpPacket.KindFrame, true, session, sequence, index, count, total, source.AsSpan(offset, size));
            Assert.True(TalosUdpPacket.Open(receiver, datagram, datagram.Length, session, out var kind, out var keyFrame,
                out var openedSequence, out var openedIndex, out var openedCount, out var totalLength, out var body));
            Assert.Equal(TalosUdpPacket.KindFrame, kind); Assert.True(keyFrame);
            Assert.Equal(sequence, openedSequence); Assert.Equal(index, openedIndex);
            Assert.Equal(count, openedCount); Assert.Equal(total, totalLength);
            body.CopyTo(reassembled.AsSpan(offset, body.Length));

            // 密文翻转、头部 AAD 篡改、flags 高位、错误 session 都必须被 GCM/校验拒绝。
            var tampered = (byte[])datagram.Clone(); tampered[TalosUdpPacket.HeaderSize] ^= 1;
            Assert.False(TalosUdpPacket.Open(receiver, tampered, tampered.Length, session, out _, out _, out _, out _, out _, out _, out _));
            tampered = (byte[])datagram.Clone(); tampered[3] |= 2;
            Assert.False(TalosUdpPacket.Open(receiver, tampered, tampered.Length, session, out _, out _, out _, out _, out _, out _, out _));
            tampered = (byte[])datagram.Clone(); tampered[4] ^= 1;
            Assert.False(TalosUdpPacket.Open(receiver, tampered, tampered.Length, session, out _, out _, out _, out _, out _, out _, out _));
            Assert.False(TalosUdpPacket.Open(receiver, datagram, datagram.Length, session + 1, out _, out _, out _, out _, out _, out _, out _));
        }
        Assert.Equal(source, reassembled);

        // 非尾片不足 MTU 块长、分片数与总长不符、seq=0 都必须在解密前拒绝。
        var shortNonTail = TalosUdpPacket.Seal(sender, TalosUdpPacket.KindFrame, false, session, 1, 0, 2, 1500, new byte[100]);
        Assert.False(TalosUdpPacket.Open(receiver, shortNonTail, shortNonTail.Length, session, out _, out _, out _, out _, out _, out _, out _));
        var badCount = TalosUdpPacket.Seal(sender, TalosUdpPacket.KindFrame, false, session, 1, 0, 3, 1500, new byte[TalosUdpPacket.ChunkSize]);
        Assert.False(TalosUdpPacket.Open(receiver, badCount, badCount.Length, session, out _, out _, out _, out _, out _, out _, out _));
        var zeroSeq = TalosUdpPacket.Seal(sender, TalosUdpPacket.KindFrame, false, session, 0, 0, 1, 4, new byte[4]);
        Assert.False(TalosUdpPacket.Open(receiver, zeroSeq, zeroSeq.Length, session, out _, out _, out _, out _, out _, out _, out _));

        var ack = TalosUdpPacket.Seal(sender, TalosUdpPacket.KindAck, false, session, sequence, 0, 1, 0, ReadOnlySpan<byte>.Empty);
        Assert.True(TalosUdpPacket.Open(receiver, ack, ack.Length, session, out var ackKind, out _, out var ackSeq, out _, out _, out _, out var ackBody));
        Assert.Equal(TalosUdpPacket.KindAck, ackKind); Assert.Equal(sequence, ackSeq); Assert.Empty(ackBody);
    }

    [Fact]
    public void OpenWithDisposedKeyIsRejectedInsteadOfEscapingTheReceiveThread()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var sender = new AesGcm(key, TalosUdpPacket.TagSize);
        const uint session = 0x12345678;
        var datagram = TalosUdpPacket.Seal(sender, TalosUdpPacket.KindAck, false, session, 1, 0, 1, 0, ReadOnlySpan<byte>.Empty);
        var receiver = new AesGcm(key, TalosUdpPacket.TagSize);
        receiver.Dispose();
        // 通道释放先取消再释放密钥,接收线程可能拿着已释放的 AesGcm 解密;
        // 原生线程上的未捕获异常会终止进程,所以这里必须按拒绝返回。
        Assert.False(TalosUdpPacket.Open(receiver, datagram, datagram.Length, session, out _, out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void FrameLimitsAndFitSupport2K4KWithoutDownscale()
    {
        TalosFrames.ValidateSize(2560, 1440);
        TalosFrames.ValidateSize(3840, 2160);
        TalosFrames.ValidateSize(5120, 1440);
        Assert.Throws<InvalidDataException>(() => TalosFrames.ValidateSize(8193, 100));
        Assert.Throws<InvalidDataException>(() => TalosFrames.ValidateSize(8000, 5000));

        using var capture4K = new TalosCapture(new byte[3840 * 2160 * 4], 3840, 2160);
        capture4K.Bgra[0] = 11; capture4K.Bgra[^1] = 22;
        using var fitted = TalosFrames.Fit(capture4K, 3840, 2160);
        Assert.Same(capture4K, fitted);
        Assert.Equal(3840, fitted.Width); Assert.Equal(2160, fitted.Height);
        Assert.Equal(11, fitted.Bgra[0]); Assert.Equal(22, fitted.Bgra[^1]);

        Assert.True(TalosUdpClientChannel.TryParseOffer(TalosWire.Pack(w => { w.Write(47901); w.Write(77u); w.Write(new byte[32]); }),
            out var port, out var sessionId, out var key));
        Assert.Equal(47901, port); Assert.Equal(77u, sessionId); Assert.Equal(32, key.Length);
        Assert.False(TalosUdpClientChannel.TryParseOffer(TalosWire.Pack(w => { w.Write(0); w.Write(77u); w.Write(new byte[32]); }),
            out _, out _, out _));
        Assert.False(TalosUdpClientChannel.TryParseOffer([1, 2, 3], out _, out _, out _));
    }

    [Fact]
    public async Task UdpChannelsDeliverLargeFrameEndToEnd()
    {
        using var serverChannel = new TalosUdpServerChannel(0);
        Assert.False(serverChannel.SendFrame(1, [1, 2, 3], true)); // 尚未收到客户端 Hello 时不盲目发向未知端点
        Assert.True(TalosUdpClientChannel.TryParseOffer(serverChannel.Offer(), out var port, out var sessionId, out var key));
        var received = new TaskCompletionSource<TalosVideoFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clientChannel = new TalosUdpClientChannel(IPAddress.Loopback, port, sessionId, key, frame => received.TrySetResult(frame));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!serverChannel.Active) await Task.Delay(10, timeout.Token);

        // 2560×1440 一帧约 350KB H.264 数据 -> 近 300 个 UDP 分片重组，并包含非整块尾片。
        var payload = new byte[350_321];
        RandomNumberGenerator.Fill(payload);
        var original = new TalosVideoFrame(TalosCodec.H264, 1, 42, 123456, 2560, 1440, true, payload);
        Assert.True(serverChannel.SendFrame(original.Sequence, original.Pack(), original.KeyFrame));
        TalosVideoFrame decoded;
        try { decoded = await received.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex)
        {
            throw new Xunit.Sdk.XunitException($"UDP 直连超时：服务端 TxDatagrams={serverChannel.TxDatagrams} TxErrors={serverChannel.TxErrors} LastSendError={serverChannel.LastSendError}；" +
                $"客户端 RxDatagrams={clientChannel.RxDatagrams} RxOpened={clientChannel.RxOpened} RxCompleted={clientChannel.RxCompleted} RxSourceMismatch={clientChannel.RxSourceMismatch}(srcPort={clientChannel.LastSourcePort},expPort={clientChannel.ExpectedPort}) RxGcmFail={clientChannel.RxGcmFail} RxCallback={clientChannel.RxCallback}，原异常 {ex.GetType().Name}");
        }
        Assert.Equal(original.Sequence, decoded.Sequence); Assert.True(decoded.KeyFrame);
        Assert.Equal(original.Width, decoded.Width); Assert.Equal(original.Height, decoded.Height);
        Assert.Equal(payload, decoded.Payload);
        await Task.Delay(80, timeout.Token);
        Assert.Equal(1, serverChannel.UdpFramesSent); // 关键帧收到 ACK 后不再重复补发
    }

    [Theory]
    [InlineData(2560, 1440, 144)]
    [InlineData(3840, 2160, 120)]
    public async Task V3SessionStreamsNativeResolutionOverUdpAndKeepsClicks(int width, int height, int refresh)
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var desktop = new LargeFakeDesktop(width, height, refresh);
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.Control,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        Assert.Equal(7, client.ProtocolVersion);
        var frameSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Frame += f =>
        {
            if (f.ScreenWidth == width && f.ScreenHeight == height) frameSignal.TrySetResult(true);
        };
        client.RequestFullUpdate();
        Assert.True(await frameSignal.Task.WaitAsync(timeout.Token));
        // 4K 硬件编码器重建与首批 IDR 编码在低端 GPU 上可达数百毫秒，按超时轮询而非固定 300ms 窗口。
        var udpDeadline = DateTime.UtcNow.AddSeconds(10);
        while (Interlocked.Read(ref server.UdpFramesSent) < 2 && DateTime.UtcNow < udpDeadline)
            await Task.Delay(25, timeout.Token);
        Assert.True(Interlocked.Read(ref server.UdpFramesSent) >= 2, $"UDP 通道发送帧数不足：{Interlocked.Read(ref server.UdpFramesSent)}，回退原因：{client.CodecFallbackReason}");
        Assert.Equal(width, client.Width); Assert.Equal(height, client.Height);
        Assert.InRange(server.Performance.TargetFramesPerSecond, 1, refresh);

        if (client.Mode != TalosMode.Control) client.RequestMode(TalosMode.Control);
        while (client.Mode != TalosMode.Control) await Task.Delay(10, timeout.Token);
        // 连续快速纯移动会被合并，但按下与抬起切换绝不能丢。
        for (var i = 0; i < 100; i++) client.SendPointer(i, i * 2, 0);
        client.SendPointer(500, 600, 1);
        client.SendPointer(500, 600, 0);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var writes = desktop.Writes.ToArray();
            if (writes.Contains("pointer:500:600:1") && writes.Contains("pointer:500:600:0")) break;
            await Task.Delay(20, timeout.Token);
        }
        var finalWrites = desktop.Writes.ToArray();
        Assert.Contains("pointer:500:600:1", finalWrites);
        Assert.Contains("pointer:500:600:0", finalWrites);
        Assert.True(client.IsAlive, $"会话异常断开：{client.CloseReason}");
    }

    [Fact]
    public async Task ServerChannelPortAndHelloReceiveStaySafeAcrossConcurrentDispose()
    {
        for (var round = 0; round < 12; round++)
        {
            var channel = new TalosUdpServerChannel(0);
            var port = channel.Port;
            Assert.True(port > 0);
            Assert.True(TalosUdpClientChannel.TryParseOffer(channel.Offer(), out var offerPort, out var sessionId, out var key));
            Assert.Equal(port, offerPort);

            byte[] hello;
            using (var aes = new AesGcm(key, TalosUdpPacket.TagSize))
                hello = TalosUdpPacket.Seal(aes, TalosUdpPacket.KindHello, false, sessionId, 1, 0, 1, 0, ReadOnlySpan<byte>.Empty);

            using var sender = new UdpClient();
            var target = new IPEndPoint(IPAddress.Loopback, port);
            var blasting = Task.Run(() =>
            {
                for (var i = 0; i < 400; i++)
                {
                    try { sender.Client.SendTo(hello, target); }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { break; }
                }
            });
            await Task.Delay(3);
            channel.Dispose();
            await blasting.WaitAsync(TimeSpan.FromSeconds(5));

            // 释放后端口缓存与 Offer 仍可安全读取，不再触碰已释放的 Socket。
            Assert.Equal(port, channel.Port);
            Assert.True(TalosUdpClientChannel.TryParseOffer(channel.Offer(), out var afterPort, out _, out _));
            Assert.Equal(port, afterPort);
        }
    }

    [Fact]
    public void ClientControlSendSurvivesSocketCloseBeforeChannelCancellation()
    {
        using var server = new TalosUdpServerChannel(0);
        Assert.True(TalosUdpClientChannel.TryParseOffer(server.Offer(), out var port, out var id, out var key));
        using var channel = new TalosUdpClientChannel(IPAddress.Loopback, port, id, key, _ => { });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var udp = (UdpClient)typeof(TalosUdpClientChannel).GetField("_udp", flags)!.GetValue(channel)!;
        // 确定性重现：关闭已清空 UdpClient.Client，但接收线程仍可能正在回 ACK。
        udp.Dispose();
        typeof(TalosUdpClientChannel).GetMethod("SendControl", flags)!
            .Invoke(channel, [TalosUdpPacket.KindAck, 1L]);
    }

    private sealed class LargeFakeDesktop(int width, int height, int refresh) : ITalosDesktop, ITalosRefreshRate
    {
        private readonly byte[] _pixels = new byte[width * height * 4];
        private int _tick;
        public IReadOnlyList<TalosMonitor> Monitors { get; } = [new("test", "large fake", width, height)];
        public ConcurrentQueue<string> Writes { get; } = new();
        public int RefreshRateFor(string monitorId) => refresh;
        public TalosCapture Capture(string monitorId)
        {
            var tick = Interlocked.Increment(ref _tick);
            // 每次捕获改变左上角一个小块，保证持续产生新帧；其余区域结构化以便 Brotli/H.264 都快。
            for (var i = 0; i < 1024; i++) _pixels[i] = (byte)(tick + i);
            return new(_pixels, width, height);
        }
        public void Key(bool down, int keysym) => Writes.Enqueue($"key:{down}:{keysym}");
        public void Text(string text) => Writes.Enqueue("text:" + text);
        public void Pointer(int x, int y, int buttons) => Writes.Enqueue($"pointer:{x}:{y}:{buttons}");
        public void Wheel(int delta, bool horizontal) => Writes.Enqueue($"wheel:{delta}:{horizontal}");
        public void ReleaseAll() { }
        public void Dispose() { }
    }
}
