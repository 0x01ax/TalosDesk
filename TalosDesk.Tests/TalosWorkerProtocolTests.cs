using System.IO.Pipes;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 服务进程与桌面工作进程之间的本机管道帧协议回归测试。
/// Windows 命名管道的 FlushFileBuffers 会阻塞到对端把数据读走：双方各自先发首条消息（服务端 Configure、工作进程 Hello）时
/// 若在 SendAsync 末尾 Flush，会形成 5 秒超时死锁并触发管道丢弃与工作进程重建循环。这里钉住「发送不 Flush」与「双方先发后读不死锁」。
/// </summary>
public class TalosWorkerProtocolTests
{
    [Fact]
    public async Task SendAsync_DoesNotFlushUnderlyingStream()
    {
        var stream = new RecordingStream();
        byte[] payload = [0x2A, 0x01, 0x02, 0x7E];
        await TalosWorkerWire.SendAsync(stream, TalosWorkerMessage.Configure, payload, CancellationToken.None);
        Assert.Equal(0, stream.FlushCalls);
        Assert.Equal(0, stream.FlushAsyncCalls);
        stream.Position = 0;
        var read = await TalosWorkerWire.ReadAsync(stream, CancellationToken.None);
        Assert.NotNull(read);
        Assert.Equal(TalosWorkerMessage.Configure, read.Value.Type);
        Assert.Equal(payload, read.Value.Payload);
    }

    [Fact]
    public async Task SendAsync_LargePayloadSplitsWritesWithoutFlushAndRoundTrips()
    {
        var stream = new RecordingStream();
        var payload = new byte[8192];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 31 + 7);
        await TalosWorkerWire.SendAsync(stream, TalosWorkerMessage.Frame, payload, CancellationToken.None);
        Assert.Equal(0, stream.FlushCalls);
        Assert.Equal(0, stream.FlushAsyncCalls);
        Assert.Equal(TalosWorkerWire.HeaderLength + payload.Length, (int)stream.Length);
        stream.Position = 0;
        var read = await TalosWorkerWire.ReadAsync(stream, CancellationToken.None);
        Assert.NotNull(read);
        Assert.Equal(TalosWorkerMessage.Frame, read.Value.Type);
        Assert.Equal(payload, read.Value.Payload);
    }

    [Fact]
    public async Task FirstMessagesFromBothSidesBeforeReading_DoNotDeadlockOnNamedPipe()
    {
        var name = "TalosDesk.Tests.Worker." + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // 与生产 TalosSessionWorkerConnection 一致：显式 65536 缓冲；默认 0 缓冲是写读 rendezvous，写入会等对端读取。
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token);
        await accept;

        byte[] configure = [1, 2, 3, 4, 5];
        byte[] hello = [9, 8, 7, 6];
        // 复现生产握手：服务端写完 Configure 才读，工作进程写完 Hello 才读；双方都在发送完成前不进入读循环。
        var serverSend = Task.Run(() => TalosWorkerWire.SendAsync(server, TalosWorkerMessage.Configure, configure, timeout.Token));
        var clientSend = Task.Run(() => TalosWorkerWire.SendAsync(client, TalosWorkerMessage.Hello, hello, timeout.Token));
        var both = Task.WhenAll(serverSend, clientSend);
        var finished = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(finished == both, $"worker wire send stalled: server={serverSend.Status} client={clientSend.Status}");
        await both;

        var atServer = await TalosWorkerWire.ReadAsync(server, timeout.Token);
        var atClient = await TalosWorkerWire.ReadAsync(client, timeout.Token);
        Assert.NotNull(atServer);
        Assert.NotNull(atClient);
        Assert.Equal(TalosWorkerMessage.Hello, atServer.Value.Type);
        Assert.Equal(hello, atServer.Value.Payload);
        Assert.Equal(TalosWorkerMessage.Configure, atClient.Value.Type);
        Assert.Equal(configure, atClient.Value.Payload);
    }

    /// <summary>内存流替身：记录 Flush/FlushAsync 调用次数，用于断言发送路径不触发刷新。</summary>
    private sealed class RecordingStream : Stream
    {
        private readonly MemoryStream _inner = new();
        public int FlushCalls { get; private set; }
        public int FlushAsyncCalls { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => FlushCalls++;
        public override Task FlushAsync(CancellationToken cancellationToken) { FlushAsyncCalls++; return Task.CompletedTask; }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
