using System.Buffers.Binary;
using System.IO;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>SSH 精确读取与取消关流的回归测试。</summary>
public class SshTransportTests
{
    [Fact]
    public void FragmentedPacketsAreReadExactly()
    {
        using var stream = new OneByteStream(Packet(2).Concat(Packet(52)).ToArray());
        using var transport = new SshTransport(stream);

        var message = transport.ReadMessage();

        Assert.Equal(52, message[0]);
    }

    [Fact]
    public async Task CancellationAbortsABlockedRead()
    {
        using var stream = new BlockingReadStream();
        using var transport = new SshTransport(stream);
        using var cancellation = new CancellationTokenSource();

        // 被测的是同步阻塞读的取消，不能把线程池在整套压力下的排队时间算作读取超时。
        var read = Task.Factory.StartNew(() => transport.ReadMessage(cancellation.Token), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(await stream.Entered.WaitAsync(TimeSpan.FromSeconds(2)));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(stream.Disposed);
    }

    private static byte[] Packet(byte type)
    {
        const byte padding = 10;
        var length = 1 + padding + 1;
        var packet = new byte[4 + length];
        BinaryPrimitives.WriteUInt32BigEndian(packet, (uint)length);
        packet[4] = padding;
        packet[5] = type;
        return packet;
    }

    private sealed class OneByteStream(byte[] data) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= data.Length)
                return 0;
            buffer[offset] = data[_offset++];
            return 1;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BlockingReadStream : Stream
    {
        private readonly object _sync = new();
        private readonly TaskCompletionSource<bool> _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _disposed;

        public Task<bool> Entered => _entered.Task;
        public bool Disposed => Volatile.Read(ref _disposed);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _entered.TrySetResult(true);
            lock (_sync)
            {
                while (!_disposed)
                    Monitor.Wait(_sync);
            }
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            lock (_sync)
            {
                _disposed = true;
                Monitor.PulseAll(_sync);
            }
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
