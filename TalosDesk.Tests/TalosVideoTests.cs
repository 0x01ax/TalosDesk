using System.Buffers.Binary;
using TalosDesk.Platform;
using TalosDesk.PlatformSupport;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

public sealed class TalosVideoTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void NativePersistentCodecProducesDistinctFrames()
    {
#if TALOS_WINDOWS
        ITalosVideoBackend backend = new WindowsTalosVideo();
#else
        ITalosVideoBackend backend = new LinuxTalosVideo();
#endif
        using var encoder = backend.TryCreateEncoder(128, 96, 120, 24000000, out var encodingNote);
        output.WriteLine("encoder: " + encodingNote);
        // 没有系统组件的环境只验证明确的不可用结果，不能算编解码吞吐通过。
        if (encoder is null) { Assert.NotEmpty(encodingNote); return; }
        using var decoder = backend.TryCreateDecoder(128, 96, out var decodingNote);
        output.WriteLine("decoder: " + decodingNote); Assert.NotNull(decoder);
#if TALOS_WINDOWS
        // 错误画幅必须在输入 MFT 前拒绝，随后仍可正常使用同一持久会话。
        Assert.Throws<InvalidDataException>(() => encoder.Encode([], 0, false));
        Assert.Throws<InvalidDataException>(() => encoder.Encode(new byte[128 * 96 * 4 - 4], 0, false));
        Assert.Throws<InvalidDataException>(() => encoder.Encode(new byte[128 * 96 * 4 + 4], 0, false));
#endif
        var pixels = new byte[128 * 96 * 4]; var previous = -1;
        for (var frame = 0; frame < 12; frame++)
        {
            for (var at = 0; at < pixels.Length; at += 4)
            { pixels[at] = pixels[at + 1] = pixels[at + 2] = (byte)(24 + frame * 16); pixels[at + 3] = 255; }
            var packet = encoder.Encode(pixels, frame * 1000000L / 120, frame == 0);
            Assert.NotNull(packet);
            if (frame == 0) { Assert.True(packet.KeyFrame); Assert.True(TalosVideoFrame.HasIdrAndParameters(packet.AnnexB)); }
            var decoded = decoder.Decode(packet.AnnexB, frame * 1000000L / 120);
            Assert.NotNull(decoded); Assert.Equal(pixels.Length, decoded.Length);
            Assert.InRange((int)decoded[0], 20 + frame * 16, 28 + frame * 16);
            Assert.True(decoded[0] > previous); previous = decoded[0]; Assert.Equal(255, decoded[3]);
        }
        output.WriteLine("12 独立访问单元常驻编解码通过；不是 1080p/120Hz 吞吐验收");
    }

    [Fact]
    public void MftDecoderCropsMacroblockAlignedHeightWithoutLosingChroma()
    {
#if TALOS_WINDOWS
        ITalosVideoBackend backend = new WindowsTalosVideo();
        using var encoder = backend.TryCreateEncoder(1920, 1080, 120, 24000000, out var encodingNote);
        output.WriteLine("encoder: " + encodingNote);
        if (encoder is null) { Assert.NotEmpty(encodingNote); return; }
        using var decoder = backend.TryCreateDecoder(1920, 1080, out var decodingNote);
        output.WriteLine("decoder: " + decodingNote); Assert.NotNull(decoder);

        // 1080 非 16 的倍数,MFT 解码输出常补齐为 1920×1088:上下半屏异色可同时验证不抛画幅不符、
        // 左上裁剪正确,以及色度平面按输出补齐高度(1088)而非可见高度(1080)定位。
        var pixels = new byte[1920 * 1080 * 4];
        for (var y = 0; y < 1080; y++)
        {
            var top = y < 540;
            for (var x = 0; x < 1920; x++)
            {
                var at = (y * 1920 + x) * 4;
                pixels[at] = (byte)(top ? 210 : 30);
                pixels[at + 1] = (byte)(top ? 40 : 50);
                pixels[at + 2] = (byte)(top ? 30 : 220);
                pixels[at + 3] = 255;
            }
        }
        var decodedAny = false;
        for (var frame = 0; frame < 16; frame++)
        {
            var packet = encoder.Encode(pixels, frame * 1000000L / 120, frame is 0 or 8);
            Assert.NotNull(packet);
            var decoded = decoder.Decode(packet.AnnexB, frame * 1000000L / 120);
            if (decoded is null) continue; // 解码器首帧前可能需要更多输入
            decodedAny = true;
            Assert.Equal(1920 * 1080 * 4, decoded.Length);
            var topAt = (200 * 1920 + 960) * 4;
            var bottomAt = (880 * 1920 + 960) * 4;
            output.WriteLine($"frame {frame}: top B={decoded[topAt]} R={decoded[topAt + 2]}, bottom R={decoded[bottomAt + 2]} B={decoded[bottomAt]}");
            Assert.True(decoded[topAt] - decoded[topAt + 2] > 100, "上半屏蓝色丢失或色度取错平面");
            Assert.True(decoded[bottomAt + 2] - decoded[bottomAt] > 120, "下半屏红色丢失或色度取错平面");
        }
        Assert.True(decodedAny, "16 帧输入未产出任何解码帧");
#endif
    }

    [Fact]
    public void ObsoleteAuthenticationVersionsAreRejected()
    {
        var nonce = new byte[32];
        foreach (var version in new[] { 1, 2, 3, 4 })
            Assert.Throws<InvalidDataException>(() => TalosWire.Proof("test", nonce, TalosMode.View, "a", "b", version));
    }

    [Fact]
    public void WireValidatesFrameBeforeDecode()
    {
        var original = new TalosVideoFrame(TalosCodec.Bgra, 1, 1, 9, 2, 2, true, [1]);
        var packed = original.Pack(); Assert.Equal(TalosVideoFrame.HeaderLength + 1, packed.Length);
        var parsed = TalosVideoFrame.Parse(packed); Assert.Equal(original.Sequence, parsed.Sequence); Assert.Equal(original.Payload, parsed.Payload);
        foreach (var at in new[] { 0, 29, 30, 31, 32 })
        { var broken = (byte[])packed.Clone(); broken[at] = 255; Assert.Throws<InvalidDataException>(() => TalosVideoFrame.Parse(broken)); }
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(21), int.MaxValue);
        Assert.Throws<InvalidDataException>(() => TalosVideoFrame.Parse(packed));
        Assert.Throws<InvalidDataException>(() => TalosCapabilities.Parse(new TalosCapabilities(1, 1, FramesPerSecond: 241).Pack()));
    }

    [Fact]
    public void SequenceRejectsMissingDependenciesAndSkippedGenerations()
    {
        var sequence = new TalosReceiveSequence();
        var first = new TalosVideoFrame(TalosCodec.Bgra, 1, 1, 0, 2, 2, true, [1]);
        Assert.True(sequence.Accept(first)); Assert.True(sequence.Accept(first with { Sequence = 2, KeyFrame = false }));
        Assert.Throws<InvalidDataException>(() => sequence.Accept(first with { Sequence = 4, KeyFrame = false }));
        Assert.Throws<InvalidDataException>(() => sequence.Accept(first with { Generation = 3, Sequence = 3 }));
        Assert.Throws<InvalidDataException>(() => sequence.Accept(first with { Generation = 2, Sequence = 3, Codec = TalosCodec.H264 }));
        Assert.True(sequence.Accept(first with { Generation = 2, Sequence = 3 }));
        Assert.False(sequence.Accept(first));
    }

    [Fact]
    public async Task WindowBoundsPendingAndIgnoresRepeatedAcknowledgements()
    {
        using var window = new TalosFrameWindow();
        using var one = await window.Acquire(CancellationToken.None); one.Commit(1, 1);
        using var two = await window.Acquire(CancellationToken.None); two.Commit(1, 2);
        Assert.Equal(2, window.Pending);
        using var stop = new CancellationTokenSource(); var waiting = window.Acquire(stop.Token);
        Assert.False(waiting.IsCompleted); stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(window.Acknowledge(new(1, 1, 1))); Assert.False(window.Acknowledge(new(1, 1, 1)));
        Assert.True(window.Acknowledge(new(1, 1, 2))); Assert.False(window.Acknowledge(new(1, 1, 2)));
        Assert.Throws<InvalidDataException>(() => window.Acknowledge(new(2, 2, 1)));
        Assert.Throws<InvalidDataException>(() => window.Acknowledge(new(1, 3, 1)));
        using var three = await window.Acquire(CancellationToken.None); Assert.Equal(1, window.Pending);
    }

    [Fact]
    public async Task MergedDecodeAcknowledgementReleasesEarlierPendingFramesOfSameGeneration()
    {
        using var window = new TalosFrameWindow();
        using var one = await window.Acquire(CancellationToken.None); one.Commit(1, 1);
        using var two = await window.Acquire(CancellationToken.None); two.Commit(1, 2);
        Assert.True(window.Acknowledge(new TalosAck(1, 2, 1)));
        Assert.Equal(2, window.Released);
        Assert.Equal(0, window.Pending);
        Assert.False(window.Acknowledge(new TalosAck(1, 2, 1)));
        Assert.False(window.Acknowledge(new TalosAck(1, 1, 1)));
        // 两份信用都已归还，可重新占满两槽。
        using var three = await window.Acquire(CancellationToken.None); three.Commit(2, 3);
        using var four = await window.Acquire(CancellationToken.None); four.Commit(1, 4);
        // 累计释放只覆盖同一世代且不晚于确认序号的待确认帧。
        Assert.True(window.Acknowledge(new TalosAck(1, 4, 1)));
        Assert.Equal(1, window.Released);
        Assert.Equal(1, window.Pending);
    }

    [Fact]
    public async Task ExpiredDecodeCreditsRecoverAndLateAcksCannotOverRelease()
    {
        using var window = new TalosFrameWindow();
        using var one = await window.AcquireResponsive(() => Assert.Fail("unexpected expiry"), CancellationToken.None); one.Commit(1, 1);
        using var two = await window.AcquireResponsive(() => Assert.Fail("unexpected expiry"), CancellationToken.None); two.Commit(1, 2);
        Assert.True(window.Expire(Environment.TickCount64 + 3000)); Assert.Equal(0, window.Pending);
        Assert.False(window.Expire(Environment.TickCount64 + 3000));
        Assert.False(window.Acknowledge(new(1, 1, 1))); Assert.False(window.Acknowledge(new(1, 2, 5)));
        using var three = await window.AcquireResponsive(() => { }, CancellationToken.None); three.Commit(1, 3);
        using var four = await window.AcquireResponsive(() => { }, CancellationToken.None); four.Commit(1, 4);
        using var cancelled = new CancellationTokenSource(); var blocked = window.Acquire(cancelled.Token);
        Assert.False(blocked.IsCompleted); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        Assert.True(window.Acknowledge(new(1, 3, 5))); Assert.True(window.Acknowledge(new(1, 4, 1)));
    }

    [Fact]
    public void NativeLowLatencyUsesEncoderBooleanAndDecoderUnsignedVariant()
    {
#if TALOS_WINDOWS
        var calls = new List<(Guid, object)>();
        WindowsTalosVideo.SetLowLatency((id, value) => calls.Add((id, value)), decoder: false);
        WindowsTalosVideo.SetLowLatency((id, value) => calls.Add((id, value)), decoder: true);
        Assert.Equal(calls[0].Item1, calls[1].Item1);
        Assert.True(Assert.IsType<bool>(calls[0].Item2)); Assert.Equal(1u, Assert.IsType<uint>(calls[1].Item2));
        WindowsTalosVideo.SetLowLatency((_, _) => throw new System.Runtime.InteropServices.COMException("unsupported"), decoder: false);
#endif
    }

    [Fact]
    public void FractionalPacerNeverAccumulatesIntegerMillisecondDrift()
    {
        var pacer = new TalosPacer(10000000, 0);
        for (var index = 1; index <= 12000; index++)
        { Assert.Equal(index * 10000000L / 120, pacer.Deadline); pacer.Advance(pacer.Deadline); }
        pacer.Advance(10000000000); Assert.True(pacer.Deadline > 10000000000);
        pacer.SetRate(60, 10000000000); Assert.Equal(10000000000 + 10000000L / 60, pacer.Deadline);
    }

    [Fact]
    public void RateNeedsTwoBadAndThreeGoodWindows()
    {
        var rate = new TalosRateController(); rate.Observe(10, false); Assert.Equal(120, rate.Rate);
        rate.Observe(10, false); Assert.Equal(90, rate.Rate);
        rate.Observe(1, false); rate.Observe(1, false); Assert.Equal(90, rate.Rate);
        rate.Observe(1, false); Assert.Equal(120, rate.Rate);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(55)]
    [InlineData(75)]
    [InlineData(100)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(240)]
    public void RateHonoursNonStandardPeerLimitAndRecovers(int maximum)
    {
        var rate = new TalosRateController(maximum);
        Assert.Equal(maximum, rate.Rate);
        for (var i = 0; i < 20; i++) rate.Observe(2000, true);
        Assert.InRange(rate.Rate, 1, maximum);
        for (var i = 0; i < 20; i++) rate.Observe(0, false);
        Assert.Equal(maximum, rate.Rate);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TalosRateController(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TalosRateController(241));
    }

    [Theory]
    [InlineData(TalosQuality.Auto, 240, 48000000, 200000000)]
    [InlineData(TalosQuality.Responsive, 120, 20000000, 60000000)]
    [InlineData(TalosQuality.Detail, 120, 60000000, 240000000)]
    public void QualityBoundsAdaptiveBitrate(TalosQuality quality, int fps, int initial, int maximum)
    {
        Assert.Equal(fps, TalosQualityLimits.For(quality).FramesPerSecond);
        using var sender = new TalosVideoSender(null, false, fps, quality);
        Assert.Equal(initial, sender.TargetBitrate);
        for (var i = 0; i < 200; i++) sender.ObserveWindow(0, false, fps);
        Assert.Equal(maximum, sender.TargetBitrate);
        for (var i = 0; i < 200; i++) sender.ObserveWindow(100, true, 30);
        Assert.Equal(12_000_000, sender.TargetBitrate);
        Assert.Throws<ArgumentOutOfRangeException>(() => TalosQualityLimits.For((TalosQuality)99));
    }

    [Fact]
    public void SparseTilesStaticFramesAndRefreshKeepIndependentBaseline()
    {
        using var sender = new TalosVideoSender(null, false, 60);
        using var capture = new TalosCapture(new byte[130 * 70 * 4], 130, 70);
        var receiver = new TalosReceiveSequence(); var decoder = new TalosFrames();
        var first = sender.Encode(capture, 0, false, false)!;
        Assert.True(receiver.Accept(first)); decoder.Decode(first.Payload);
        foreach (var at in new[] { 0, 64 * 4, (64 * 130 + 129) * 4, capture.Bgra.Length - 4, 0 })
        {
            capture.Bgra[at]++;
            var delta = sender.Encode(capture, first.Sequence * 10000, false, false)!;
            Assert.True(receiver.Accept(delta)); Assert.False(delta.KeyFrame);
            Assert.Equal(capture.Bgra, decoder.Decode(delta.Payload).Source);
            Assert.Null(sender.Encode(capture, 100000, false, false));
        }
        var refresh = sender.Encode(capture, 200000, true, false)!;
        Assert.True(refresh.KeyFrame); Assert.True(receiver.Accept(refresh));
        Assert.Equal(capture.Bgra, decoder.Decode(refresh.Payload).Source);
    }

    [Fact]
    public void CaptureReturnIsIdempotentAndBaselineDoesNotAliasPool()
    {
        using var pool = new TalosCapturePool(); var capture = pool.Rent(64, 64); var bytes = capture.Bgra;
        Array.Fill(bytes, (byte)8); var encode = new TalosFrames(); var decode = new TalosFrames();
        decode.Decode(encode.Encode(capture, true)!); capture.Dispose(); capture.Dispose();
        Assert.Throws<ObjectDisposedException>(() => capture.Bgra);
        using var next = pool.Rent(64, 64); Assert.Same(bytes, next.Bgra); next.Bgra[0] = 12;
        Assert.Equal(12, decode.Decode(encode.Encode(next, false)!).Source![0]);
    }

    [Fact]
    public void LosslessStreamingReusesBuffersWithoutFullFrameAllocations()
    {
        using var capture = new TalosCapture(new byte[640 * 360 * 4], 640, 360);
        var encoder = new TalosFrames(); var decoder = new TalosFrames();
        decoder.Decode(encoder.Encode(capture, true)!);
        long encodingBytes = 0, decodingBytes = 0;
        for (var i = 1; i <= 20; i++)
        {
            Array.Fill(capture.Bgra, (byte)i);
            var before = GC.GetAllocatedBytesForCurrentThread(); var packet = encoder.Encode(capture, true)!;
            encodingBytes += GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread(); var decoded = decoder.Decode(packet);
            decodingBytes += GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(capture.Bgra, decoded.Source);
        }
        output.WriteLine($"20 帧编码分配 {encodingBytes} 字节，解码分配 {decodingBytes} 字节");
        Assert.InRange(encodingBytes, 0, 20L * 256 * 1024);
        Assert.InRange(decodingBytes, 0, 20L * 128 * 1024);
        // 大原始缓冲之后的小增量仍按声明长度解析，不能读取上帧残留字节。
        capture.Bgra[0] = 99;
        Assert.Equal(capture.Bgra, decoder.Decode(encoder.Encode(capture, false)!).Source);
        Assert.Null(encoder.Encode(capture, false));
        using var smaller = new TalosCapture(new byte[65 * 67 * 4], 65, 67);
        Assert.Equal(smaller.Bgra, decoder.Decode(encoder.Encode(smaller, false)!).Source);
    }

    [Fact]
    public void DuplicateFailureAckDoesNotCreateAnEmptyGeneration()
    {
        using var sender = new TalosVideoSender(null, false, 120); var capture = new TalosCapture(new byte[16], 2, 2);
        var first = sender.Encode(capture, 0, false, false)!; Assert.Equal(1, first.Generation);
        var second = sender.Encode(capture, 1, false, true)!; Assert.Equal(1, second.Generation);
        var third = sender.Encode(capture, 2, false, true)!; Assert.Equal(1, third.Generation);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(240)]
    public void PresentationFollowsDisplayButNeverExceeds240(int refresh)
    {
        var clock = new TalosPresentationClock(720000); var submitted = 0;
        for (var frame = 0; frame < refresh * 10; frame++)
            if (clock.TryPresent(frame * 720000L / refresh)) submitted++;
        Assert.Equal(Math.Min(refresh, 240) * 10, submitted);
        Assert.True(clock.TryPresent(72000000)); Assert.False(clock.TryPresent(72000000));
        clock.Reset(); Assert.True(clock.TryPresent(0));
    }

    [Fact]
    public void BitrateAdjustsAfterFrameRateAndStaysBounded()
    {
        using var sender = new TalosVideoSender(null, false, 120);
        sender.ObserveWindow(100, true, 90); sender.ObserveWindow(100, true, 60);
        sender.ObserveWindow(100, true, 30); Assert.Equal(48000000, sender.TargetBitrate);
        sender.ObserveWindow(100, true, 30); Assert.Equal(48000000, sender.TargetBitrate);
        sender.ObserveWindow(100, true, 30); Assert.Equal(38400000, sender.TargetBitrate);
        for (var i = 0; i < 100; i++) sender.ObserveWindow(100, true, 30);
        Assert.Equal(12_000_000, sender.TargetBitrate);
        for (var i = 0; i < 200; i++) sender.ObserveWindow(1, false, 120);
        Assert.Equal(200000000, sender.TargetBitrate);
    }

    [Fact]
    public void CodecFailureAndReconfigurationKeepGenerationsContiguous()
    {
        var backend = new FakeVideoBackend(); using var sender = new TalosVideoSender(backend, true, 120);
        using var capture = new TalosCapture(new byte[64], 4, 4); var receiver = new TalosReceiveSequence();
        for (var i = 0; i < 3; i++)
        {
            Array.Fill(capture.Bgra, (byte)i); var packet = sender.Encode(capture, i * 9000, false, false)!;
            Assert.True(receiver.Accept(packet));
        }
        Assert.Equal(TalosCodec.H264, sender.Codec); Assert.Equal(1, backend.Created);
        // 帧率/码率自适应不再重建编码器，也不改变 generation。
        var h264Generation = receiver.Generation;
        sender.ObserveWindow(100, true, 90); sender.ObserveWindow(100, true, 60); sender.ObserveWindow(10, false, 30);
        for (var i = 0; i < 20; i++) sender.ObserveWindow(100, true, 30);
        Array.Fill(capture.Bgra, (byte)4);
        var tuned = sender.Encode(capture, 2_000_000, false, false)!;
        Assert.True(receiver.Accept(tuned)); Assert.Equal(TalosCodec.H264, tuned.Codec);
        Assert.Equal(h264Generation, tuned.Generation); Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);
        // 分辨率真实变化才递增代次并重建编码器。
        using var resized = new TalosCapture(new byte[8 * 8 * 4], 8, 8);
        var resizedPacket = sender.Encode(resized, 2_100_000, false, false)!;
        Assert.True(receiver.Accept(resizedPacket)); Assert.Equal(h264Generation + 1, resizedPacket.Generation);
        Assert.Equal(2, backend.Created); Assert.Equal(1, backend.Disposed);
        // 编码器硬异常立即冷却回退无损，冷却后可恢复。
        backend.Fail = true; Array.Fill(resized.Bgra, (byte)5);
        var fallback = sender.Encode(resized, 2_200_000, false, false)!;
        Assert.True(receiver.Accept(fallback)); Assert.Equal(TalosCodec.Bgra, fallback.Codec); Assert.True(fallback.KeyFrame);
        Assert.Equal(2, backend.Disposed); Assert.NotEmpty(sender.FallbackReason);
        var repeated = sender.Encode(resized, 2_250_000, false, true)!;
        Assert.True(receiver.Accept(repeated)); Assert.Equal(fallback.Generation, repeated.Generation);
        backend.Fail = false; var tick = 2_300_000L;
        for (var i = 0; i < 3; i++)
        {
            Array.Fill(resized.Bgra, (byte)(10 + i));
            Assert.Equal(TalosCodec.Bgra, sender.Encode(resized, tick += 9000, false, false)!.Codec); // 冷却未结束不切回
        }
        tick = 33_000_000;
        TalosVideoFrame? recovered = null;
        for (var i = 0; i < 6 && recovered is null; i++)
        {
            Array.Fill(resized.Bgra, (byte)(30 + i)); tick += 9000;
            var candidate = sender.Encode(resized, tick, false, false);
            if (candidate?.Codec == TalosCodec.H264) recovered = candidate;
        }
        Assert.NotNull(recovered); Assert.True(recovered.KeyFrame); Assert.True(receiver.Accept(recovered));
        Assert.True(recovered.Generation > fallback.Generation);
    }

    [Fact]
    public void SkipCoverageV3KeepsEncoderAndGenerationUntilRealResize()
    {
        var backend = new FakeVideoBackend(); using var sender = new TalosVideoSender(backend, true, 144);
        using var capture = new TalosCapture(new byte[256 * 144 * 4], 256, 144); var receiver = new TalosReceiveSequence();
        for (var i = 0; i < 12; i++)
        {
            Array.Fill(capture.Bgra, (byte)(i + 1));
            var frame = sender.Encode(capture, i * 6944L, false, false, checkCoverage: false)!;
            Assert.True(receiver.Accept(frame));
            Assert.Equal(1, frame.Generation);
            Assert.Equal(i == 0, backend.LastKeyRequested);
        }
        Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);
        using var bigger = new TalosCapture(new byte[320 * 180 * 4], 320, 180);
        var resized = sender.Encode(bigger, 100_000, false, false, checkCoverage: false)!;
        Assert.Equal(2, resized.Generation); Assert.Equal(2, backend.Created); Assert.Equal(1, backend.Disposed);
        Assert.True(resized.KeyFrame); Assert.True(receiver.Accept(resized));
        // 从 v3 切回覆盖率扫描也不得因基线缓冲缺失而抛异常。
        Array.Fill(bigger.Bgra, (byte)77);
        Assert.NotNull(sender.Encode(bigger, 120_000, false, false, checkCoverage: true));
    }

    [Fact]
    public void TransientEncoderNullSkipsWithoutFallbackAndForcesNextKeyFrame()
    {
        var backend = new FakeVideoBackend(); using var sender = new TalosVideoSender(backend, true, 120);
        using var capture = new TalosCapture(new byte[64], 4, 4); var receiver = new TalosReceiveSequence();
        TalosVideoFrame? current = null;
        for (var i = 0; i < 3; i++)
        {
            Array.Fill(capture.Bgra, (byte)(i + 1)); current = sender.Encode(capture, i * 9000, false, false)!;
            Assert.True(receiver.Accept(current));
        }
        Assert.Equal(TalosCodec.H264, sender.Codec); var generation = current!.Generation;
        backend.NullRemaining = 2;
        Array.Fill(capture.Bgra, (byte)50); Assert.Null(sender.Encode(capture, 2_000_000, false, false));
        Array.Fill(capture.Bgra, (byte)60); Assert.Null(sender.Encode(capture, 2_010_000, false, false));
        Assert.Equal(TalosCodec.H264, sender.Codec); Assert.Equal(0, backend.Disposed);
        // 非连续第 3 次空输出不触发回退；上一帧被跳过后下一帧强制请求关键帧并沿用同一代次。
        Array.Fill(capture.Bgra, (byte)70); var next = sender.Encode(capture, 2_020_000, false, false)!;
        Assert.True(backend.LastKeyRequested); Assert.True(next.KeyFrame); Assert.Equal(generation, next.Generation);
        Assert.True(receiver.Accept(next));
        // 连续 3 次未输出才按编码异常进入冷却回退。
        backend.NullRemaining = 3;
        Array.Fill(capture.Bgra, (byte)80); Assert.Null(sender.Encode(capture, 2_030_000, false, false));
        Array.Fill(capture.Bgra, (byte)90); Assert.Null(sender.Encode(capture, 2_040_000, false, false));
        Array.Fill(capture.Bgra, (byte)100); var fallback = sender.Encode(capture, 2_050_000, false, false)!;
        Assert.Equal(TalosCodec.Bgra, fallback.Codec); Assert.True(receiver.Accept(fallback));
        Assert.True(fallback.Generation > generation);
    }

    [Fact]
    public void PeerFallbackCooldownBlocksStaleAcksAndAutoRecovers()
    {
        var backend = new FakeVideoBackend(); using var sender = new TalosVideoSender(backend, true, 120);
        using var capture = new TalosCapture(new byte[64], 4, 4); var receiver = new TalosReceiveSequence();
        TalosVideoFrame? current = null;
        for (var i = 0; i < 3; i++)
        {
            Array.Fill(capture.Bgra, (byte)(i + 1)); current = sender.Encode(capture, i * 9000, false, false)!;
            Assert.True(receiver.Accept(current));
        }
        Assert.Equal(TalosCodec.H264, sender.Codec);
        Array.Fill(capture.Bgra, (byte)10);
        var fallback = sender.Encode(capture, 2_000_000, false, true)!;
        Assert.Equal(TalosCodec.Bgra, fallback.Codec); Assert.True(receiver.Accept(fallback));
        // 冷却期间持续运动与迟到旧世代重复 stage 4 都不再切 H.264，也不延长冷却。
        for (var i = 0; i < 10; i++)
        {
            Array.Fill(capture.Bgra, (byte)(20 + i));
            var frame = sender.Encode(capture, 5_000_000 + i * 1_000_000, false, i % 3 == 0)!;
            Assert.Equal(TalosCodec.Bgra, frame.Codec); Assert.Equal(fallback.Generation, frame.Generation);
            Assert.True(receiver.Accept(frame));
        }
        // 30 秒冷却到期后持续运动自动重试 H.264，不永久锁死无损。
        TalosVideoFrame? recovered = null; var tick = 32_100_000L;
        for (var i = 0; i < 8 && recovered is null; i++)
        {
            Array.Fill(capture.Bgra, (byte)(80 + i)); tick += 9000;
            var candidate = sender.Encode(capture, tick, false, false);
            if (candidate is not null) { Assert.True(receiver.Accept(candidate)); if (candidate.Codec == TalosCodec.H264) recovered = candidate; }
        }
        Assert.NotNull(recovered); Assert.True(recovered.KeyFrame); Assert.NotEmpty(sender.FallbackReason);
    }

    [Fact]
    public async Task StageFiveAckParsesAndReleasesWindowCreditOnly()
    {
        var parsed = TalosAck.Parse(new TalosAck(3, 9, 5).Pack());
        Assert.Equal((byte)5, parsed.Stage); Assert.Equal(3, parsed.Generation); Assert.Equal(9, parsed.Sequence);
        foreach (var invalid in new byte[] { 0, 3, 6, 255 })
            Assert.Throws<InvalidDataException>(() => TalosAck.Parse(new TalosAck(1, 1, invalid).Pack()));
        using var window = new TalosFrameWindow();
        using var one = await window.Acquire(CancellationToken.None); one.Commit(1, 1);
        using var two = await window.Acquire(CancellationToken.None); two.Commit(1, 2);
        Assert.Equal(2, window.Pending);
        Assert.True(window.Acknowledge(new TalosAck(1, 1, 5))); Assert.Equal(1, window.Pending);
        Assert.False(window.Acknowledge(new TalosAck(1, 1, 5)));
        Assert.True(window.Acknowledge(new TalosAck(1, 2, 4))); Assert.Equal(0, window.Pending);
    }

    [Fact]
    public void FourKAutoCongestionNeverRaisesTargetBitrate()
    {
        var backend = new FakeVideoBackend();
        using var sender = new TalosVideoSender(backend, true, 240, TalosQuality.Auto);
        using var capture = new TalosCapture(new byte[3840 * 2160 * 4], 3840, 2160);
        var first = sender.Encode(capture, 0, true, false, checkCoverage: false)!;
        Assert.Equal(48_000_000, sender.TargetBitrate); Assert.Equal(1, first.Generation);
        // 帧率先降到 30 FPS（帧率变化窗口不计拥塞预算），再进入连续拥塞窗口。
        sender.ObserveWindow(100, true, 60); sender.ObserveWindow(100, true, 30);
        var tick = 1_000_000L; var budgetBefore = sender.TargetBitrate;
        for (var i = 0; i < 200; i++)
        {
            AssertCongestedEncodeStep(sender, capture, backend, 200_000_000, ref tick);
            Assert.True(sender.TargetBitrate <= 48_000_000);
        }
        // 适用条件：现行公式只含像素下限、尚无网络交付/重传预算输入；P01b 接入网络预算后允许持续拥塞跌破该值。
        Assert.Equal(budgetBefore, sender.TargetBitrate);
        Assert.True(backend.DynamicBitrateCalls == 0, "目标码率未变化时不应调用 SetTargetBitrate");
    }

    [Fact]
    public void FourKResponsiveCongestionNeverExceedsModeMaximumOrOscillates()
    {
        var backend = new FakeVideoBackend();
        using var sender = new TalosVideoSender(backend, true, 120, TalosQuality.Responsive);
        using var capture = new TalosCapture(new byte[3840 * 2160 * 4], 3840, 2160);
        sender.Encode(capture, 0, true, false, checkCoverage: false);
        Assert.Equal(20_000_000, sender.TargetBitrate);
        sender.ObserveWindow(100, true, 30); sender.ObserveWindow(100, true, 30);
        var tick = 1_000_000L;
        for (var i = 0; i < 100; i++)
        {
            AssertCongestedEncodeStep(sender, capture, backend, 60_000_000, ref tick);
            Assert.Equal(20_000_000, sender.TargetBitrate); // 不因拥塞跳到 66.3552M 或发生振荡。
        }
        // 健康恢复逐步 +4Mbps 直至 60M 上限；恢复后再拥塞也不得突破 60M。
        for (var i = 0; i < 60; i++) sender.ObserveWindow(1, false, 30);
        Assert.Equal(60_000_000, sender.TargetBitrate);
        for (var i = 0; i < 20; i++) AssertCongestedEncodeStep(sender, capture, backend, 60_000_000, ref tick);
        // 适用条件：同上，60M 上限 + 66.3552M 像素下限组合在现行公式下维持 60M，不代表网络预算充足。
        Assert.Equal(60_000_000, sender.TargetBitrate);
    }

    [Fact]
    public void FourKRecoveredTargetsHoldUnderCongestionOnlyWithoutDeliveryBudgetInput()
    {
        // 适用条件：尚无 M01/P02 交付与重传预算输入，仅像素下限参与拥塞公式。P01b 引入可信网络预算后可跌破像素下限。
        var autoBackend = new FakeVideoBackend();
        using (var auto = new TalosVideoSender(autoBackend, true, 30, TalosQuality.Auto))
        using (var uhd = new TalosCapture(new byte[3840 * 2160 * 4], 3840, 2160))
        {
            auto.Encode(uhd, 0, false, false, checkCoverage: false);
            for (var i = 0; i < 3; i++) auto.ObserveWindow(1, false, 30);
            Assert.Equal(52_000_000, auto.TargetBitrate); // 48M 健康恢复一档到 52M。
            for (var i = 0; i < 200; i++)
            {
                auto.ObserveWindow(100, true, 30);
                Assert.Equal(52_000_000, auto.TargetBitrate); // 52M < 66.3552M 像素下限，拥塞维持 52M 而非回落到 48M。
            }
        }

        var responsiveBackend = new FakeVideoBackend();
        using var responsive = new TalosVideoSender(responsiveBackend, true, 30, TalosQuality.Responsive);
        using var frame = new TalosCapture(new byte[3840 * 2160 * 4], 3840, 2160);
        responsive.Encode(frame, 0, false, false, checkCoverage: false);
        for (var i = 0; i < 30; i++) responsive.ObserveWindow(1, false, 30); // 20M 经 10 次 +4M 到 60M 上限。
        Assert.Equal(60_000_000, responsive.TargetBitrate);
        for (var i = 0; i < 200; i++)
        {
            responsive.ObserveWindow(100, true, 30);
            Assert.Equal(60_000_000, responsive.TargetBitrate); // 上限 60M 低于像素下限 66.3552M，拥塞仍维持 60M。
        }
    }

    [Fact]
    public void FourKDetailCongestionNeverRisesToPixelFloorAndRecovers()
    {
        var backend = new FakeVideoBackend();
        using var sender = new TalosVideoSender(backend, true, 120, TalosQuality.Detail);
        using var capture = new TalosCapture(new byte[3840 * 2160 * 4], 3840, 2160);
        sender.Encode(capture, 0, true, false, checkCoverage: false);
        Assert.Equal(60_000_000, sender.TargetBitrate);
        sender.ObserveWindow(100, true, 30); sender.ObserveWindow(100, true, 30);
        var tick = 1_000_000L;
        for (var i = 0; i < 50; i++)
        {
            AssertCongestedEncodeStep(sender, capture, backend, 240_000_000, ref tick);
            Assert.Equal(60_000_000, sender.TargetBitrate);
        }
        // 健康窗口仍按原规则每次 +4Mbps 渐进恢复，不被像素下限卡死也不超上限。
        for (var i = 0; i < 3; i++) sender.ObserveWindow(1, false, 30);
        Assert.Equal(64_000_000, sender.TargetBitrate);
        for (var i = 0; i < 300; i++) sender.ObserveWindow(1, false, 30);
        Assert.Equal(240_000_000, sender.TargetBitrate);
    }

    [Fact]
    public void FullHdAutoCongestionFirstStepAndPixelFloorRegression()
    {
        var backend = new FakeVideoBackend();
        using var sender = new TalosVideoSender(backend, true, 120, TalosQuality.Auto);
        using var capture = new TalosCapture(new byte[1920 * 1080 * 4], 1920, 1080);
        sender.Encode(capture, 0, true, false, checkCoverage: false);
        sender.ObserveWindow(100, true, 30); // 120 -> 30 帧率变化窗口，不降码率。
        Assert.Equal(48_000_000, sender.TargetBitrate);
        sender.ObserveWindow(100, true, 30); // 第 1 个拥塞窗口，预算未达 2。
        Assert.Equal(48_000_000, sender.TargetBitrate);
        sender.ObserveWindow(100, true, 30); // 第 2 个拥塞窗口，首次有效降档。
        Assert.Equal(38_400_000, sender.TargetBitrate);
        var tick = 1_000_000L;
        for (var i = 0; i < 200; i++) AssertCongestedEncodeStep(sender, capture, backend, 200_000_000, ref tick);
        Assert.Equal(1920 * 1080 * 8, sender.TargetBitrate); // 16.5888M 文字清晰度下限保持有效。
        Assert.True(backend.DynamicBitrateCalls > 0, "码率变化应通过 ITalosDynamicBitrate 原地生效");
        Assert.Equal(sender.TargetBitrate, backend.LastDynamicBitrate);
    }

    [Fact]
    public void TwoKResponsiveCongestionNeverJumpsToPixelFloor()
    {
        var backend = new FakeVideoBackend();
        using var sender = new TalosVideoSender(backend, true, 120, TalosQuality.Responsive);
        using var capture = new TalosCapture(new byte[2560 * 1440 * 4], 2560, 1440);
        sender.Encode(capture, 0, true, false, checkCoverage: false);
        Assert.Equal(20_000_000, sender.TargetBitrate);
        sender.ObserveWindow(100, true, 30); sender.ObserveWindow(100, true, 30);
        var tick = 1_000_000L;
        for (var i = 0; i < 50; i++)
        {
            AssertCongestedEncodeStep(sender, capture, backend, 60_000_000, ref tick);
            Assert.Equal(20_000_000, sender.TargetBitrate); // 不跳到 29.4912M。
        }
        // 恢复到像素下限之上后，拥塞降档仍受像素清晰度下限保护。
        for (var i = 0; i < 12; i++) sender.ObserveWindow(1, false, 30); // 20M -> 36M（4 次 +4Mbps）
        Assert.Equal(36_000_000, sender.TargetBitrate);
        for (var i = 0; i < 30; i++) AssertCongestedEncodeStep(sender, capture, backend, 60_000_000, ref tick);
        Assert.Equal(29_491_200, sender.TargetBitrate);
    }

    [Fact]
    public void EightKRealEncodeCapsPixelMinimumAtOneHundredMbps()
    {
        // 单块 8K 缓冲顺序复用于三个档位，checkCoverage=false 不分配 Coverage 基线，控制峰值内存。
        using var capture = new TalosCapture(new byte[7680 * 4320 * 4], 7680, 4320);
        foreach (var (quality, maximum) in new[] { (TalosQuality.Auto, 200_000_000), (TalosQuality.Responsive, 60_000_000), (TalosQuality.Detail, 240_000_000) })
        {
            var backend = new FakeVideoBackend();
            using var sender = new TalosVideoSender(backend, true, 120, quality);
            sender.Encode(capture, 0, true, false, checkCoverage: false);
            var initial = sender.TargetBitrate;
            sender.ObserveWindow(100, true, 30); sender.ObserveWindow(100, true, 30);
            var tick = 1_000_000L;
            for (var i = 0; i < 20; i++) AssertCongestedEncodeStep(sender, capture, backend, maximum, ref tick);
            Assert.True(sender.TargetBitrate <= initial);
        }
    }

    [Fact]
    public void DynamicResolutionSwitchesKeepCongestionBoundsAndEncoderLifecycle()
    {
        var backend = new FakeVideoBackend();
        using var sender = new TalosVideoSender(backend, true, 120, TalosQuality.Responsive);
        using var hd = new TalosCapture(new byte[1920 * 1080 * 4], 1920, 1080);
        using var qhd = new TalosCapture(new byte[2560 * 1440 * 4], 2560, 1440);
        using var uhd = new TalosCapture(new byte[3840 * 2160 * 4], 3840, 2160);
        using var low = new TalosCapture(new byte[1280 * 720 * 4], 1280, 720);
        var receiver = new TalosReceiveSequence();
        long tick = 1_000_000;
        var first = sender.Encode(hd, tick, false, false, checkCoverage: false)!;
        Assert.True(first.KeyFrame); Assert.True(receiver.Accept(first));
        var generation = first.Generation;

        void SwitchAndVerify(TalosCapture next)
        {
            var previousGeneration = generation; var previousCreated = backend.Created; var previousDisposed = backend.Disposed;
            var resized = sender.Encode(next, tick += 100_000, false, false, checkCoverage: false)!;
            Assert.Equal(previousGeneration + 1, resized.Generation);
            Assert.Equal(previousCreated + 1, backend.Created); Assert.Equal(previousDisposed + 1, backend.Disposed);
            Assert.True(resized.KeyFrame); Assert.True(backend.LastKeyRequested);
            Assert.Equal(next.Width, resized.Width); Assert.Equal(next.Height, resized.Height);
            Assert.True(receiver.Accept(resized));
            generation = resized.Generation;
            for (var i = 0; i < 3; i++)
            {
                next.Bgra[0] = (byte)(next.Bgra[0] + 1 + i);
                var delta = sender.Encode(next, tick += 33_333, false, false, checkCoverage: false)!;
                Assert.False(delta.KeyFrame); Assert.False(backend.LastKeyRequested);
                Assert.Equal(generation, delta.Generation); Assert.True(receiver.Accept(delta));
            }
            Assert.Equal(previousCreated + 1, backend.Created); Assert.Equal(previousDisposed + 1, backend.Disposed);
        }

        // 1) 1080p -> 4K（低码率切高分辨率：像素下限高于当前码率）。
        SwitchAndVerify(uhd);
        var created = backend.Created; var disposed = backend.Disposed;
        for (var i = 0; i < 20; i++) AssertCongestedStepKeepsEncoder(sender, uhd, backend, 60_000_000, generation, created, disposed, ref tick);

        // 2) 4K -> 1080p（恢复正常码率后切换，像素下限回落后重新具备降码空间）。
        SwitchAndVerify(hd);
        created = backend.Created; disposed = backend.Disposed;
        for (var i = 0; i < 30; i++) AssertCongestedStepKeepsEncoder(sender, hd, backend, 60_000_000, generation, created, disposed, ref tick);

        // 3) 1080p -> 2K -> 4K。
        SwitchAndVerify(qhd);
        created = backend.Created; disposed = backend.Disposed;
        for (var i = 0; i < 20; i++) AssertCongestedStepKeepsEncoder(sender, qhd, backend, 60_000_000, generation, created, disposed, ref tick);
        SwitchAndVerify(uhd);
        created = backend.Created; disposed = backend.Disposed;
        for (var i = 0; i < 20; i++) AssertCongestedStepKeepsEncoder(sender, uhd, backend, 60_000_000, generation, created, disposed, ref tick);

        // 4) 高码率状态（先恢复到 60M）切到低分辨率 720p，拥塞可跌破 720p 像素下限但不破 12M。
        for (var i = 0; i < 90; i++) sender.ObserveWindow(1, false, 30);
        Assert.Equal(60_000_000, sender.TargetBitrate);
        SwitchAndVerify(low);
        created = backend.Created; disposed = backend.Disposed;
        for (var i = 0; i < 30; i++) AssertCongestedStepKeepsEncoder(sender, low, backend, 60_000_000, generation, created, disposed, ref tick);
        Assert.Equal(12_000_000, sender.TargetBitrate);

        // 5) 低码率状态（720p 降到 12M）切到 4K，拥塞不得借像素下限抬升码率。
        SwitchAndVerify(uhd);
        created = backend.Created; disposed = backend.Disposed;
        for (var i = 0; i < 20; i++) AssertCongestedStepKeepsEncoder(sender, uhd, backend, 60_000_000, generation, created, disposed, ref tick);
        Assert.Equal(12_000_000, sender.TargetBitrate);
    }

    [Fact]
    public void SustainedCongestionAndRepeatedRecoveryNeverExceedBoundsOrRecreateEncoder()
    {
        foreach (var (quality, fps, maximum) in new[]
        {
            (TalosQuality.Auto, 240, 200_000_000),
            (TalosQuality.Responsive, 120, 60_000_000),
            (TalosQuality.Detail, 120, 240_000_000)
        })
        {
            var backend = new FakeVideoBackend();
            using var sender = new TalosVideoSender(backend, true, fps, quality);
            using var capture = new TalosCapture(new byte[3840 * 2160 * 4], 3840, 2160);
            var generation = sender.Encode(capture, 0, true, false, checkCoverage: false)!.Generation;
            long tick = 1_000_000;
            for (var cycle = 0; cycle < 3; cycle++)
            {
                // 健康网络：高帧率下良好窗口恢复码率。
                for (var i = 0; i < 15; i++) sender.ObserveWindow(1, false, fps);
                Assert.InRange(sender.TargetBitrate, 1, maximum);
                // 帧率逐级下调后进入长拥塞。
                for (var rate = 90; rate >= 30; rate -= 30)
                    for (var w = 0; w < 3; w++)
                    {
                        var before = sender.TargetBitrate;
                        sender.ObserveWindow(100, true, rate);
                        Assert.InRange(sender.TargetBitrate, 1, Math.Min(before, maximum));
                    }
                for (var i = 0; i < 600; i++)
                {
                    AssertCongestedStepKeepsEncoder(sender, capture, backend, maximum, generation, 1, 0, ref tick);
                }
                // 渐进恢复：每次有效升档不超过 +4Mbps，且不超档位上限。
                for (var i = 0; i < 90; i++)
                {
                    var before = sender.TargetBitrate;
                    sender.ObserveWindow(1, false, 30);
                    Assert.True(sender.TargetBitrate >= before, "健康窗口不应降低码率");
                    Assert.True(sender.TargetBitrate <= before + 4_000_000, "单次恢复增量不得超过 4Mbps");
                    Assert.True(sender.TargetBitrate <= maximum);
                }
            }
            Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);
            Assert.Equal(generation, sender.Encode(capture, tick += 100_000, true, false, checkCoverage: false)!.Generation);
        }
    }

    [Fact]
    public void NormalBitrateAdjustmentsUpdateEncoderInPlaceWithoutGenerationChange()
    {
        var backend = new FakeVideoBackend();
        using var sender = new TalosVideoSender(backend, true, 120, TalosQuality.Auto);
        using var capture = new TalosCapture(new byte[1920 * 1080 * 4], 1920, 1080);
        var first = sender.Encode(capture, 0, true, false, checkCoverage: false)!;
        Assert.Equal(48_000_000, sender.TargetBitrate);
        // 原地降码率并下发给编码器（普通增量帧 force=false，不强制关键帧）。
        sender.ObserveWindow(100, true, 30);
        sender.ObserveWindow(100, true, 30);
        sender.ObserveWindow(100, true, 30);
        Assert.Equal(38_400_000, sender.TargetBitrate);
        capture.Bgra[0] = 1;
        var tuned = sender.Encode(capture, 1_000_000, false, false, checkCoverage: false)!;
        Assert.False(tuned.KeyFrame); Assert.Equal(first.Generation, tuned.Generation);
        Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);
        Assert.Equal(1, backend.DynamicBitrateCalls); Assert.Equal(38_400_000, backend.LastDynamicBitrate);
        Assert.Equal(38_400_000, sender.ConfirmedBitrate); Assert.Equal(38_400_000, sender.RequestedBitrate);
        // 原地升码率同样不重建编码器、不改 generation。
        for (var i = 0; i < 3; i++) sender.ObserveWindow(1, false, 30);
        Assert.Equal(42_400_000, sender.TargetBitrate);
        capture.Bgra[0] = 2;
        var raised = sender.Encode(capture, 2_000_000, false, false, checkCoverage: false)!;
        Assert.False(raised.KeyFrame); Assert.Equal(first.Generation, raised.Generation);
        Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);
        Assert.Equal(2, backend.DynamicBitrateCalls); Assert.Equal(42_400_000, backend.LastDynamicBitrate);
        Assert.Equal(42_400_000, sender.ConfirmedBitrate);
        // 编码器回退冷却与恢复行为不受普通调参影响。
        var fallback = sender.Encode(capture, 3_000_000, true, true, checkCoverage: false)!;
        Assert.Equal(TalosCodec.Bgra, fallback.Codec);
        Assert.Equal(TalosCodec.Bgra, sender.Encode(capture, 4_000_000, true, false, checkCoverage: false)!.Codec);
        var recovered = sender.Encode(capture, 34_000_000, true, false, checkCoverage: false)!;
        Assert.Equal(TalosCodec.H264, recovered.Codec);
    }

    [Theory]
    [InlineData(1280, 720, TalosQuality.Auto)]
    [InlineData(1280, 720, TalosQuality.Responsive)]
    [InlineData(1280, 720, TalosQuality.Detail)]
    [InlineData(1920, 1080, TalosQuality.Auto)]
    [InlineData(1920, 1080, TalosQuality.Responsive)]
    [InlineData(1920, 1080, TalosQuality.Detail)]
    [InlineData(2560, 1440, TalosQuality.Auto)]
    [InlineData(2560, 1440, TalosQuality.Responsive)]
    [InlineData(2560, 1440, TalosQuality.Detail)]
    [InlineData(3440, 1440, TalosQuality.Auto)]
    [InlineData(3440, 1440, TalosQuality.Responsive)]
    [InlineData(3440, 1440, TalosQuality.Detail)]
    [InlineData(3840, 2160, TalosQuality.Auto)]
    [InlineData(3840, 2160, TalosQuality.Responsive)]
    [InlineData(3840, 2160, TalosQuality.Detail)]
    [InlineData(5120, 1440, TalosQuality.Auto)]
    [InlineData(5120, 1440, TalosQuality.Responsive)]
    [InlineData(5120, 1440, TalosQuality.Detail)]
    [InlineData(7680, 4320, TalosQuality.Auto)]
    [InlineData(7680, 4320, TalosQuality.Responsive)]
    [InlineData(7680, 4320, TalosQuality.Detail)]
    public void AllResolutionsAndQualitiesCongestionRecoveryUsesRealPolicyWindows(int width, int height, TalosQuality quality)
    {
        var limits = TalosQualityLimits.For(quality);
        var minimum = TalosVideoSender.ComputeMinimumBitrate(width, height);
        Assert.Equal((int)Math.Clamp((long)width * height * 8, 12_000_000L, 100_000_000L), minimum);
        Assert.InRange(minimum, 12_000_000, 100_000_000);
        var backend = new FakeVideoBackend();
        using var sender = new TalosVideoSender(backend, true, limits.FramesPerSecond, quality);
        using var capture = new TalosCapture(new byte[(int)((long)width * height * 4)], width, height);
        sender.Encode(capture, 0, false, false, checkCoverage: false);
        Assert.Equal(limits.InitialBitrate, sender.TargetBitrate);

        // 降到 30fps 的首个窗口只切帧率、不累计码率预算；之后在 30fps 稳定帧率下走真实 ObserveWindow 拥塞降档。
        sender.ObserveWindow(100, true, 30);
        Assert.Equal(limits.InitialBitrate, sender.TargetBitrate);
        sender.ObserveWindow(100, true, 30);
        Assert.Equal(limits.InitialBitrate, sender.TargetBitrate); // 帧率稳定后第 1 个坏窗口仍未达阈值 2。
        for (var i = 0; i < 200; i++)
        {
            var before = sender.TargetBitrate;
            sender.ObserveWindow(100, true, 30);
            Assert.InRange(sender.TargetBitrate, 1, before);
            Assert.True(sender.TargetBitrate <= limits.MaximumBitrate);
        }
        Assert.Equal(Math.Min(limits.InitialBitrate, minimum), sender.TargetBitrate);

        // 网络恢复走真实策略：帧率稳定在 30 且未到上限时，前两个健康窗口不升、第三个才 +4Mbps（封顶于档位上限）。
        var guard = 0;
        while (sender.TargetBitrate < limits.MaximumBitrate)
        {
            Assert.True(++guard <= 1000, "健康恢复未按 3 窗口节奏到达档位上限");
            var before = sender.TargetBitrate;
            sender.ObserveWindow(1, false, 30); Assert.Equal(before, sender.TargetBitrate);
            sender.ObserveWindow(1, false, 30); Assert.Equal(before, sender.TargetBitrate);
            sender.ObserveWindow(1, false, 30);
            Assert.Equal(Math.Min(limits.MaximumBitrate, before + 4_000_000), sender.TargetBitrate);
            Assert.True(sender.TargetBitrate > before);
        }

        // 再次拥塞仍走 ObserveWindow：单调不增、不超上限，收敛于 min(像素下限, 档位上限)。
        for (var i = 0; i < 200; i++)
        {
            var before = sender.TargetBitrate;
            sender.ObserveWindow(100, true, 30);
            Assert.InRange(sender.TargetBitrate, 1, Math.Min(before, limits.MaximumBitrate));
        }
        Assert.Equal(Math.Min(minimum, limits.MaximumBitrate), sender.TargetBitrate);
        var tail = sender.Encode(capture, 10_000_000, false, false, checkCoverage: false)!;
        Assert.Equal(TalosCodec.H264, tail.Codec); Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);
        Assert.Equal(sender.TargetBitrate, sender.ConfirmedBitrate);
    }

    [Theory]
    [InlineData(48_000_000, 66_355_200, 200_000_000, 48_000_000)] // 4K Auto：像素下限高于当前值时维持当前值。
    [InlineData(20_000_000, 66_355_200, 60_000_000, 20_000_000)]  // 4K Responsive：不反向升也不超上限。
    [InlineData(60_000_000, 66_355_200, 240_000_000, 60_000_000)] // 4K Detail：不跳到像素下限。
    [InlineData(48_000_000, 16_588_800, 200_000_000, 38_400_000)] // 1080p Auto：首次 0.8 倍降档。
    [InlineData(16_588_800, 16_588_800, 200_000_000, 16_588_800)] // 恰好等于像素下限时不再下降。
    [InlineData(80_000_000, 66_355_200, 200_000_000, 66_355_200)] // 高于像素下限时触底于像素下限。
    [InlineData(20_000_000, 29_491_200, 60_000_000, 20_000_000)]  // 2K Responsive：不跳到 29.4912M。
    [InlineData(12_000_000, 100_000_000, 60_000_000, 12_000_000)] // 8K 像素下限高于 Responsive 上限时仍不破上限。
    public void CongestedBitratePureMathHandlesBoundaryRelationships(int current, int minimum, int maximum, int expected)
    {
        var next = TalosVideoSender.ComputeCongestedBitrate(current, minimum, maximum);
        Assert.Equal(expected, next);
        Assert.InRange(next, 1, Math.Min(current, maximum));
    }

    [Fact]
    public void PixelMinimumMathClampsAndDoesNotOverflow()
    {
        Assert.Equal(12_000_000, TalosVideoSender.ComputeMinimumBitrate(1280, 720));
        Assert.Equal(16_588_800, TalosVideoSender.ComputeMinimumBitrate(1920, 1080));
        Assert.Equal(29_491_200, TalosVideoSender.ComputeMinimumBitrate(2560, 1440));
        Assert.Equal(66_355_200, TalosVideoSender.ComputeMinimumBitrate(3840, 2160));
        Assert.Equal(100_000_000, TalosVideoSender.ComputeMinimumBitrate(7680, 4320));
        Assert.Equal(100_000_000, TalosVideoSender.ComputeMinimumBitrate(TalosFrames.MaxDimension, TalosFrames.MaxDimension));
    }

    private static void AssertCongestedEncodeStep(TalosVideoSender sender, TalosCapture capture, FakeVideoBackend backend, int maximum, ref long tick)
        => AssertCongestedStepKeepsEncoder(sender, capture, backend, maximum, 1, 1, 0, ref tick);

    private static void AssertCongestedStepKeepsEncoder(TalosVideoSender sender, TalosCapture capture, FakeVideoBackend backend,
        int maximum, int generation, int created, int disposed, ref long tick)
    {
        var before = sender.TargetBitrate;
        sender.ObserveWindow(100, true, 30);
        Assert.True(sender.TargetBitrate > 0, "目标码率必须为正");
        Assert.True(sender.TargetBitrate <= before, $"拥塞降档反向升码率：{before} -> {sender.TargetBitrate}");
        Assert.True(sender.TargetBitrate <= maximum, $"码率 {sender.TargetBitrate} 突破档位上限 {maximum}");
        capture.Bgra[0] = (byte)(capture.Bgra[0] + 1);
        tick += 33_333;
        var frame = sender.Encode(capture, tick, false, false, checkCoverage: false)!;
        Assert.Equal(TalosCodec.H264, frame.Codec); Assert.False(frame.KeyFrame); Assert.False(backend.LastKeyRequested);
        Assert.Equal(generation, frame.Generation);
        Assert.Equal(created, backend.Created); Assert.Equal(disposed, backend.Disposed);
        Assert.Equal(sender.TargetBitrate, backend.LastDynamicBitrate);
        Assert.Equal(sender.ConfirmedBitrate, backend.LastAppliedBitrate);
    }

    [Fact]
    public void AlternatingGoodBadAndRateChangeWindowsResetConsecutiveBudgets()
    {
        using var sender = new TalosVideoSender(null, false, 30, TalosQuality.Auto);
        for (var i = 0; i < 20; i++)
        {
            sender.ObserveWindow(1, false, 30); Assert.Equal(48_000_000, sender.TargetBitrate);
            sender.ObserveWindow(100, true, 30); Assert.Equal(48_000_000, sender.TargetBitrate);
        }
        sender.ObserveWindow(1, false, 30); sender.ObserveWindow(1, false, 30);
        sender.ObserveWindow(100, true, 30); // 好坏交替，两个好预算已被清零。
        sender.ObserveWindow(1, false, 30); sender.ObserveWindow(1, false, 30);
        Assert.Equal(48_000_000, sender.TargetBitrate);
        sender.ObserveWindow(1, false, 30); // 本段第 3 个连续好窗口才升。
        Assert.Equal(52_000_000, sender.TargetBitrate);

        sender.ObserveWindow(1, false, 30); sender.ObserveWindow(1, false, 30);
        sender.ObserveWindow(1, false, 60); // 帧率同窗变化窗口不计健康也不计坏。
        Assert.Equal(52_000_000, sender.TargetBitrate);
        sender.ObserveWindow(100, true, 60); sender.ObserveWindow(100, true, 60);
        Assert.Equal(52_000_000, sender.TargetBitrate); // 非 30fps 窗口不由码率公式处理。
    }

    [Fact]
    public void NoSampleWindowsClearBudgetsInsteadOfCountingAsHealthyOrBad()
    {
        using var sender = new TalosVideoSender(null, false, 30, TalosQuality.Auto);
        sender.ObserveWindow(1, false, 30); sender.ObserveWindow(1, false, 30);
        for (var i = 0; i < 10; i++) sender.ObserveWindow(0, i % 2 == 0, 30, sampleCount: 0);
        Assert.Equal(48_000_000, sender.TargetBitrate);
        sender.ObserveWindow(1, false, 30); sender.ObserveWindow(1, false, 30);
        Assert.Equal(48_000_000, sender.TargetBitrate); // 空窗口前的 2 个好预算已被清空。
        sender.ObserveWindow(1, false, 30);
        Assert.Equal(52_000_000, sender.TargetBitrate);

        sender.ObserveWindow(100, true, 30); // 1 个坏窗口。
        sender.ObserveWindow(100, true, 30, sampleCount: 0); sender.ObserveWindow(0, true, 30, sampleCount: 0);
        Assert.Equal(52_000_000, sender.TargetBitrate);
        sender.ObserveWindow(100, true, 30);
        Assert.Equal(52_000_000, sender.TargetBitrate); // 空窗口后重新计数，第 1 个坏窗口不降。
        sender.ObserveWindow(100, true, 30);
        Assert.Equal(41_600_000, sender.TargetBitrate); // 52 * 0.8 = 41.6 Mbps。
    }

    [Fact]
    public void ResizeBetweenWindowsAppliesNewPixelFloorOnNextCongestionAndKeepsLifecycleExact()
    {
        var backend = new FakeVideoBackend();
        using var sender = new TalosVideoSender(backend, true, 30, TalosQuality.Auto);
        using var hd = new TalosCapture(new byte[1920 * 1080 * 4], 1920, 1080);
        using var uhd = new TalosCapture(new byte[3840 * 2160 * 4], 3840, 2160);
        var first = sender.Encode(hd, 0, false, false, checkCoverage: false)!;
        Assert.True(first.KeyFrame);
        sender.ObserveWindow(1, false, 30); sender.ObserveWindow(1, false, 30); // 切屏前累计 2 个好预算。

        var resized = sender.Encode(uhd, 33_333, false, false, checkCoverage: false)!; // 窗口之间发生切屏。
        Assert.Equal(first.Generation + 1, resized.Generation); Assert.True(resized.KeyFrame);
        Assert.Equal(2, backend.Created); Assert.Equal(1, backend.Disposed);
        Assert.Equal(48_000_000, sender.TargetBitrate);

        long tick = 1_000_000;
        for (var i = 0; i < 20; i++) AssertCongestedStepKeepsEncoder(sender, uhd, backend, 200_000_000, resized.Generation, 2, 1, ref tick);
        Assert.Equal(48_000_000, sender.TargetBitrate); // 4K 像素下限 66.3552M 高于当前目标，拥塞不抬升也不继承好预算升码。
        Assert.Equal(0, backend.DynamicBitrateCalls);

        // 切屏后健康恢复仍走真实策略，52M 低于 66.3552M 像素下限也可升，原地生效且不重建。
        sender.ObserveWindow(1, false, 30); sender.ObserveWindow(1, false, 30); Assert.Equal(48_000_000, sender.TargetBitrate);
        sender.ObserveWindow(1, false, 30); Assert.Equal(52_000_000, sender.TargetBitrate);
        uhd.Bgra[0] = 9;
        var tuned = sender.Encode(uhd, tick + 33_333, false, false, checkCoverage: false)!;
        Assert.False(tuned.KeyFrame); Assert.Equal(52_000_000, sender.ConfirmedBitrate);
        Assert.Equal(2, backend.Created); Assert.Equal(1, backend.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaptureLoopOrderAdjustsFrameRateBeforeBitrateForCongestionAndRecovery(bool isV3)
    {
        var backend = new FakeVideoBackend();
        var rate = new TalosRateController(120);
        using var sender = new TalosVideoSender(backend, true, rate.Rate, TalosQuality.Auto);
        using var capture = new TalosCapture(new byte[1920 * 1080 * 4], 1920, 1080);
        sender.Encode(capture, 0, false, false, checkCoverage: false);

        var expectedRates = new[] { 120, 90, 90, 60, 60, 30, 30, 30 };
        for (var i = 0; i < expectedRates.Length; i++)
        {
            TalosServer.ObserveCaptureWindow(rate, sender, 100, true, isV3, sampleCount: 60);
            Assert.Equal(expectedRates[i], rate.Rate);
            Assert.Equal(i == expectedRates.Length - 1 ? 38_400_000 : 48_000_000, sender.TargetBitrate);
        }
        var firstTarget = sender.Encode(capture, 1_000_000, false, false, checkCoverage: false)!;
        Assert.Equal(38_400_000, sender.ConfirmedBitrate);

        // 好窗口先推帧率 30->60->90->120；每次帧率变化同窗码率预算重置，因此升帧率阶段码率始终保持 38.4M。
        var guard = 0;
        while (rate.Rate < 120)
        {
            Assert.True(++guard <= 30, "帧率未按 3 个健康窗口恢复");
            TalosServer.ObserveCaptureWindow(rate, sender, 1, false, isV3, sampleCount: 60);
            Assert.Equal(38_400_000, sender.TargetBitrate);
        }
        TalosServer.ObserveCaptureWindow(rate, sender, 1, false, isV3, sampleCount: 0);
        Assert.Equal(120, rate.Rate); Assert.Equal(38_400_000, sender.TargetBitrate); // 无样本窗口不改帧率也不升码率。
        TalosServer.ObserveCaptureWindow(rate, sender, 1, false, isV3, sampleCount: 60); Assert.Equal(38_400_000, sender.TargetBitrate);
        TalosServer.ObserveCaptureWindow(rate, sender, 1, false, isV3, sampleCount: 60); Assert.Equal(38_400_000, sender.TargetBitrate);
        TalosServer.ObserveCaptureWindow(rate, sender, 1, false, isV3, sampleCount: 60); Assert.Equal(42_400_000, sender.TargetBitrate);
        Assert.Equal(120, rate.Rate);
        var secondTarget = sender.Encode(capture, 2_000_000, false, false, checkCoverage: false)!;
        Assert.False(secondTarget.KeyFrame); Assert.Equal(firstTarget.Generation, secondTarget.Generation);
        Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);
        Assert.Equal(42_400_000, sender.ConfirmedBitrate);
    }

    [Fact]
    public void DynamicBitrateAcceptedRecordsRequestAndConfirmedWithoutPerFrameCallsOrRebuild()
    {
        var backend = new FakeVideoBackend();
        using var sender = new TalosVideoSender(backend, true, 30, TalosQuality.Auto);
        using var capture = new TalosCapture(new byte[1920 * 1080 * 4], 1920, 1080);
        sender.Encode(capture, 0, false, false, checkCoverage: false);
        Assert.Equal(48_000_000, sender.ConfirmedBitrate); Assert.Null(sender.RequestedBitrate);
        Assert.Equal(TalosBitrateAdjustmentStatus.NotRequested, sender.BitrateAdjustmentStatus);

        sender.ObserveWindow(100, true, 30); sender.ObserveWindow(100, true, 30);
        Assert.Equal(38_400_000, sender.TargetBitrate);
        for (var i = 0; i < 8; i++)
        {
            capture.Bgra[i] = (byte)(i + 1);
            var frame = sender.Encode(capture, 1_000_000 + i * 33_333L, false, false, checkCoverage: false)!;
            Assert.False(frame.KeyFrame); Assert.Equal(1, frame.Generation);
        }
        Assert.Equal(1, backend.DynamicBitrateCalls);
        Assert.Equal(38_400_000, sender.RequestedBitrate); Assert.Equal(38_400_000, sender.ConfirmedBitrate);
        Assert.Equal(TalosBitrateAdjustmentStatus.Accepted, sender.BitrateAdjustmentStatus);
        Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);

        // 重建编码器后以新实例建流码率为已确认值，并清空旧实例的请求记录。
        using var other = new TalosCapture(new byte[1280 * 720 * 4], 1280, 720);
        sender.Encode(other, 2_000_000, false, false, checkCoverage: false);
        Assert.Equal(38_400_000, sender.ConfirmedBitrate); Assert.Null(sender.RequestedBitrate);
        Assert.Equal(TalosBitrateAdjustmentStatus.NotRequested, sender.BitrateAdjustmentStatus);
        Assert.Equal(2, backend.Created); Assert.Equal(1, backend.Disposed);
    }

    [Theory]
    [InlineData(TalosBitrateAdjustmentStatus.Rejected)]
    [InlineData(TalosBitrateAdjustmentStatus.Unconfirmed)]
    public void DynamicBitrateUnacceptedKeepsLastConfirmedAndRetriesOnlyAfterCooldown(TalosBitrateAdjustmentStatus failureStatus)
    {
        var backend = new FakeVideoBackend { DynamicBitrateHandler = _ => new(failureStatus, "模拟未确认采纳") };
        using var sender = new TalosVideoSender(backend, true, 30, TalosQuality.Auto);
        using var capture = new TalosCapture(new byte[1920 * 1080 * 4], 1920, 1080);
        sender.Encode(capture, 0, false, false, checkCoverage: false);
        sender.ObserveWindow(100, true, 30); sender.ObserveWindow(100, true, 30);
        Assert.Equal(38_400_000, sender.TargetBitrate);

        const long firstAttempt = 1_000_000;
        sender.Encode(capture, firstAttempt, false, false, checkCoverage: false);
        Assert.Equal(1, backend.DynamicBitrateCalls); Assert.Equal(38_400_000, backend.LastDynamicBitrate);
        Assert.Equal(48_000_000, sender.ConfirmedBitrate); Assert.Equal(38_400_000, sender.RequestedBitrate);
        Assert.Equal(failureStatus, sender.BitrateAdjustmentStatus); Assert.Equal("模拟未确认采纳", sender.BitrateAdjustmentDetail);
        Assert.Equal(TalosCodec.H264, sender.Codec); Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);

        var cooldownEnd = firstAttempt + TalosVideoSender.BitrateRetryCooldownMicroseconds;
        for (var i = 1; i <= 10; i++)
        {
            capture.Bgra[0] = (byte)i;
            sender.Encode(capture, firstAttempt + i * 300_000L, false, false, checkCoverage: false);
            Assert.Equal(1, backend.DynamicBitrateCalls); // 冷却期内不逐帧重试。
        }
        // 冷却期内策略目标再次变化也不绕过冷却，目标值与末次请求值清晰分离。
        sender.ObserveWindow(100, true, 30); sender.ObserveWindow(100, true, 30);
        Assert.Equal(30_720_000, sender.TargetBitrate); Assert.Equal(38_400_000, sender.RequestedBitrate);
        sender.Encode(capture, cooldownEnd - 1, false, false, checkCoverage: false);
        Assert.Equal(1, backend.DynamicBitrateCalls);

        backend.DynamicBitrateHandler = _ => new(TalosBitrateAdjustmentStatus.Accepted);
        sender.Encode(capture, cooldownEnd, false, false, checkCoverage: false);
        Assert.Equal(2, backend.DynamicBitrateCalls);
        Assert.Equal(30_720_000, sender.RequestedBitrate); Assert.Equal(30_720_000, sender.ConfirmedBitrate);
        Assert.Equal(30_720_000, backend.LastAppliedBitrate); Assert.Equal(TalosBitrateAdjustmentStatus.Accepted, sender.BitrateAdjustmentStatus);
        sender.Encode(capture, cooldownEnd + 1_000_000, false, false, checkCoverage: false);
        Assert.Equal(2, backend.DynamicBitrateCalls); Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);
    }

    [Fact]
    public void DynamicBitrateUnsupportedBackendNeverCallsOrOverwritesCreationSetting()
    {
        var backend = new FakeVideoBackend { SupportsDynamicBitrate = false };
        using var sender = new TalosVideoSender(backend, true, 30, TalosQuality.Auto);
        using var capture = new TalosCapture(new byte[1920 * 1080 * 4], 1920, 1080);
        sender.Encode(capture, 0, false, false, checkCoverage: false);
        Assert.Equal(TalosBitrateAdjustmentStatus.Unsupported, sender.BitrateAdjustmentStatus);
        for (var i = 0; i < 30; i++)
        {
            sender.ObserveWindow(100, true, 30);
            sender.Encode(capture, 10_000_000L + i * 60_000_000L, false, false, checkCoverage: false);
        }
        Assert.Equal(0, backend.DynamicBitrateCalls);
        Assert.Null(sender.RequestedBitrate); Assert.Equal(48_000_000, sender.ConfirmedBitrate);
        Assert.True(sender.TargetBitrate < 48_000_000); // 策略目标仍独立自适应。
        Assert.Equal(TalosBitrateAdjustmentStatus.Unsupported, sender.BitrateAdjustmentStatus);
        Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);
    }

    [Fact]
    public void SetTargetBitrateThrowingIsContainedWithoutFallbackOrGenerationChange()
    {
        var backend = new FakeVideoBackend { BeforeSetBitrate = _ => throw new InvalidOperationException("模拟 MFT 调参异常") };
        using var sender = new TalosVideoSender(backend, true, 120, TalosQuality.Auto);
        using var capture = new TalosCapture(new byte[64 * 64 * 4], 64, 64);
        var first = sender.Encode(capture, 0, false, false, checkCoverage: false)!;
        sender.ObserveWindow(100, true, 30); sender.ObserveWindow(100, true, 30); sender.ObserveWindow(100, true, 30);
        Assert.Equal(38_400_000, sender.TargetBitrate);
        capture.Bgra[0] = 1;
        var tuned = sender.Encode(capture, 1_000_000, false, false, checkCoverage: false)!;
        Assert.Equal(TalosCodec.H264, tuned.Codec); Assert.Equal(first.Generation, tuned.Generation);
        Assert.Equal(1, backend.Created); Assert.Equal(0, backend.Disposed);
        Assert.Equal(TalosBitrateAdjustmentStatus.Rejected, sender.BitrateAdjustmentStatus);
        Assert.Contains("模拟 MFT 调参异常", sender.BitrateAdjustmentDetail);
        Assert.Equal(48_000_000, sender.ConfirmedBitrate); Assert.Equal(38_400_000, sender.RequestedBitrate);
        sender.Encode(capture, 2_000_000, false, false, checkCoverage: false);
        Assert.Equal(1, backend.DynamicBitrateCalls); // 异常后同样进入冷却，不逐帧重试。
    }

    [Theory]
    [InlineData(TalosRoute.Lan, 240, 48_000_000, 200_000_000)]
    [InlineData(TalosRoute.Wan, 120, 20_000_000, 60_000_000)]
    [InlineData(TalosRoute.Relay, 60, 12_000_000, 24_000_000)]
    public void RouteBudgetsCapBothCreationAndRecovery(TalosRoute route, int fps, int initial, int maximum)
    {
        var backend = new FakeVideoBackend();
        var limits = TalosQualityLimits.For(TalosQuality.Auto, route);
        Assert.Equal(fps, limits.FramesPerSecond);
        using var sender = new TalosVideoSender(backend, true, fps, route: route);
        using var capture = new TalosCapture(new byte[64 * 64 * 4], 64, 64);
        sender.Encode(capture, 0, false, false);
        Assert.Equal(initial, backend.LastAppliedBitrate);
        for (var i = 0; i < 200; i++) sender.ObserveWindow(1, false, fps);
        sender.Encode(capture, 1_000_000, false, false);
        Assert.Equal(maximum, backend.LastAppliedBitrate);
    }

    [Fact]
    public void RealNetworkPressureCanReduceUhdBelowClarityFloorWithoutRestart()
    {
        var backend = new FakeVideoBackend();
        var rate = new TalosRateController(120);
        using var sender = new TalosVideoSender(backend, true, rate.Rate);
        using var capture = new TalosCapture(new byte[3840 * 2160 * 4], 3840, 2160);
        var first = sender.Encode(capture, 0, false, false, false)!;
        void Sample(int count) => TalosServer.ObserveCaptureWindow(rate, sender, 2, false, true, count, true);
        Sample(60); Sample(0); Sample(60);
        Assert.Equal(48_000_000, sender.TargetBitrate);
        Sample(60);
        Assert.Equal(38_400_000, sender.TargetBitrate);
        for (var i = 0; i < 30; i++) Sample(60);
        var next = sender.Encode(capture, 1_000_000, false, false, false)!;
        Assert.Equal(8_000_000, sender.ConfirmedBitrate);
        Assert.Equal(first.Generation, next.Generation);
        Assert.Equal(1, backend.Created);
        Assert.Equal((1920, 810), TalosServer.FitSize(5120, 2160, 1920, 1080));
        Assert.Equal((606, 1080), TalosServer.FitSize(2160, 3840, 1920, 1080));
    }

    private sealed class FakeVideoBackend : ITalosVideoBackend
    {
        public int Created, Disposed, NullRemaining, DynamicBitrateCalls, LastDynamicBitrate, LastAppliedBitrate;
        public bool Fail, LastKeyRequested, SupportsDynamicBitrate = true;
        public Action<int>? BeforeSetBitrate;
        public Func<int, TalosBitrateAdjustmentResult>? DynamicBitrateHandler;
        public ITalosVideoEncoder? TryCreateEncoder(int width, int height, int framesPerSecond, int bitrate, out string note)
        {
            Created++; LastDynamicBitrate = bitrate; LastAppliedBitrate = bitrate; note = "fake";
            return SupportsDynamicBitrate ? new DynamicEncoder(this) : new PlainEncoder(this);
        }
        public ITalosVideoDecoder? TryCreateDecoder(int width, int height, out string note) { note = "fake"; return null; }
        private class PlainEncoder(FakeVideoBackend owner) : ITalosVideoEncoder
        {
            protected readonly FakeVideoBackend Owner = owner;
            public TalosVideoPacket? Encode(ReadOnlySpan<byte> bgra, long timestampMicroseconds, bool requestKeyFrame)
            {
                Owner.LastKeyRequested = requestKeyFrame;
                if (Owner.NullRemaining > 0) { Owner.NullRemaining--; return null; }
                if (Owner.Fail) throw new InvalidOperationException("模拟编码失败");
                return new([0, 0, 1, 7, 1, 0, 0, 1, 8, 1, 0, 0, 1, 5, 1], requestKeyFrame);
            }
            public void Dispose() => Owner.Disposed++;
        }
        private sealed class DynamicEncoder(FakeVideoBackend owner) : PlainEncoder(owner), ITalosDynamicBitrate
        {
            public TalosBitrateAdjustmentResult SetTargetBitrate(int bitrate)
            {
                Owner.DynamicBitrateCalls++; Owner.LastDynamicBitrate = bitrate;
                Owner.BeforeSetBitrate?.Invoke(bitrate);
                var result = Owner.DynamicBitrateHandler?.Invoke(bitrate) ?? new(TalosBitrateAdjustmentStatus.Accepted);
                if (result.Status == TalosBitrateAdjustmentStatus.Accepted) Owner.LastAppliedBitrate = bitrate;
                return result;
            }
        }
    }

#if TALOS_WINDOWS
    [Theory]
    [InlineData(1, 3, 2, new uint[] { 1, 2, 3, 4, 5, 6 })]
    [InlineData(2, 2, 3, new uint[] { 4, 1, 5, 2, 6, 3 })]
    [InlineData(3, 3, 2, new uint[] { 6, 5, 4, 3, 2, 1 })]
    [InlineData(4, 2, 3, new uint[] { 3, 6, 2, 5, 1, 4 })]
    public void DxgiRotatesNonSquarePixelsAndRejectsChangedSize(int rotation, int width, int height, uint[] expected)
    {
        var pixels = new byte[24]; var destination = new byte[24];
        for (var i = 0; i < 6; i++) BinaryPrimitives.WriteUInt32LittleEndian(pixels.AsSpan(i * 4), (uint)i + 1);
        WindowsDxgiCapture.CopyPixels(pixels, destination, 3, 2, width, height, (Windows.Win32.Graphics.Dxgi.Common.DXGI_MODE_ROTATION)rotation);
        Assert.Equal(expected, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(destination).ToArray());
        Assert.Throws<InvalidOperationException>(() => WindowsDxgiCapture.CopyPixels(pixels, destination, 2, 2, width, height,
            (Windows.Win32.Graphics.Dxgi.Common.DXGI_MODE_ROTATION)rotation));
    }
#endif

    [Theory]
    [InlineData(0, 16)]
    [InlineData(255, 235)]
    [InlineData(128, 126)]
    public void Bt709LimitedNeutralRoundTrip(int gray, int luma)
    {
        var pixels = new byte[16]; for (var at = 0; at < 16; at += 4)
        { pixels[at] = pixels[at + 1] = pixels[at + 2] = (byte)gray; pixels[at + 3] = 255; }
        var nv12 = new byte[6]; TalosYuv.ToNv12(pixels, nv12, 2, 2);
        Assert.InRange((int)nv12[0], luma - 1, luma + 1); Assert.Equal(128, nv12[4]); Assert.Equal(128, nv12[5]);
        var decoded = new byte[16]; TalosYuv.ToBgra(nv12, decoded, 2, 2);
        Assert.InRange((int)decoded[0], Math.Max(0, gray - 1), Math.Min(255, gray + 1)); Assert.Equal(255, decoded[3]);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(16)]
    [InlineData(48)]
    [InlineData(50)]
    [InlineData(64)]
    public void VectorYuvMatchesScalarReferenceAcrossFullWidth(int width)
    {
        const int height = 4;
        var random = new Random(7);
        var nv12 = new byte[width * height * 3 / 2]; random.NextBytes(nv12);
        var decoded = new byte[width * height * 4]; TalosYuv.ToBgra(nv12, decoded, width, height);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var chroma = width * height + (y / 2) * width + (x & ~1);
                var u = nv12[chroma] - 128; var v = nv12[chroma + 1] - 128;
                var luma = Math.Max(0, nv12[y * width + x] - 16) * 298;
                var at = (y * width + x) * 4;
                Assert.Equal((byte)Math.Clamp((luma + 541 * u + 128) >> 8, 0, 255), decoded[at]);
                Assert.Equal((byte)Math.Clamp((luma - 55 * u - 136 * v + 128) >> 8, 0, 255), decoded[at + 1]);
                Assert.Equal((byte)Math.Clamp((luma + 459 * v + 128) >> 8, 0, 255), decoded[at + 2]);
                Assert.Equal(255, decoded[at + 3]);
            }
        var bgra = new byte[width * height * 4]; random.NextBytes(bgra);
        for (var i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
        var reference = new byte[width * height * 3 / 2];
        for (var y = 0; y < height; y += 2)
            for (var x = 0; x < width; x += 2)
            {
                int red = 0, green = 0, blue = 0;
                for (var dy = 0; dy < 2; dy++)
                    for (var dx = 0; dx < 2; dx++)
                    {
                        var pixel = ((y + dy) * width + x + dx) * 4;
                        var b = bgra[pixel]; var g = bgra[pixel + 1]; var r = bgra[pixel + 2];
                        reference[(y + dy) * width + x + dx] = (byte)Math.Clamp(16 + ((47 * r + 157 * g + 16 * b + 128) >> 8), 0, 255);
                        red += r; green += g; blue += b;
                    }
                var chroma = width * height + (y / 2) * width + x;
                reference[chroma] = (byte)Math.Clamp(128 + ((-26 * red - 86 * green + 112 * blue + 512) >> 10), 0, 255);
                reference[chroma + 1] = (byte)Math.Clamp(128 + ((112 * red - 102 * green - 10 * blue + 512) >> 10), 0, 255);
            }
        var encoded = new byte[width * height * 3 / 2]; TalosYuv.ToNv12(bgra, encoded, width, height);
        Assert.Equal(reference, encoded);
    }
}
