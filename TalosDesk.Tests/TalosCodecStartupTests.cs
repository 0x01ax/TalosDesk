using System.Net;
using TalosDesk.Platform;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

[CollectionDefinition("Talos video backend", DisableParallelization = true)]
public sealed class TalosVideoBackendCollection;

[Collection("Talos video backend")]
public sealed class TalosCodecStartupTests
{
    [Fact]
    public async Task CapabilityProbeAndFirstFrameUseSameEncoderAndDecoder()
    {
        var previous = PlatformServices.TalosVideo;
        var backend = new Backend();
        PlatformServices.TalosVideo = backend;
        try
        {
            using var host = TalosIdentity.Create();
            using var identity = TalosIdentity.Create();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var server = new TalosServer(host, new Desktop(), "test", 0, IPAddress.Loopback);
            using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.View,
                identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Frame += _ => received.TrySetResult();
            client.RequestFullUpdate();
            await received.Task.WaitAsync(timeout.Token);
            Assert.Equal(1, backend.Encoders);
            Assert.Equal(1, backend.Decoders);
            client.Dispose();
            while (server.HasPeer) await Task.Delay(10, timeout.Token);
            while (Volatile.Read(ref backend.DecoderDisposed) == 0) await Task.Delay(10, timeout.Token);
            Assert.Equal(1, backend.EncoderDisposed);
            Assert.Equal(1, backend.DecoderDisposed);
        }
        finally { PlatformServices.TalosVideo = previous; }
    }

    private sealed class Backend : ITalosVideoBackend
    {
        internal int Encoders, Decoders, EncoderDisposed, DecoderDisposed;
        public ITalosVideoEncoder TryCreateEncoder(int width, int height, int framesPerSecond, int bitrate, out string note)
        { note = "startup test"; Interlocked.Increment(ref Encoders); return new Encoder(this); }
        public ITalosVideoDecoder TryCreateDecoder(int width, int height, out string note)
        { note = "startup test"; Interlocked.Increment(ref Decoders); return new Decoder(this); }
        private sealed class Encoder(Backend owner) : ITalosVideoEncoder
        {
            public TalosVideoPacket Encode(ReadOnlySpan<byte> bgra, long timestampMicroseconds, bool requestKeyFrame) =>
                new([0, 0, 1, 7, 1, 0, 0, 1, 8, 1, 0, 0, 1, 5, 1], true);
            public void Dispose() => Interlocked.Increment(ref owner.EncoderDisposed);
        }
        private sealed class Decoder(Backend owner) : ITalosVideoDecoder
        {
            public byte[] Decode(ReadOnlySpan<byte> annexB, long timestampMicroseconds) => new byte[64 * 64 * 4];
            public void Dispose() => Interlocked.Increment(ref owner.DecoderDisposed);
        }
    }

    private sealed class Desktop : ITalosDesktop
    {
        public IReadOnlyList<TalosMonitor> Monitors { get; } = [new("test", "isolated", 64, 64)];
        public TalosCapture Capture(string monitorId) => new(new byte[64 * 64 * 4], 64, 64);
        public TalosCapture? CaptureIfUpdated(string monitorId) => null;
        public void Key(bool down, int keysym) { }
        public void Text(string text) { }
        public void Pointer(int x, int y, int buttons) { }
        public void Wheel(int delta, bool horizontal) { }
        public void ReleaseAll() { }
        public void Dispose() { }
    }
}
