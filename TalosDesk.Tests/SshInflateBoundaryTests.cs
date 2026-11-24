using System.IO;
using System.IO.Compression;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 入向 inflate 的边界行为探针:SSH 包只有压缩后长度,明文长度要靠
/// 「压缩段解完」这个信号停下来。这里钉住 ZLibStream 在底层流暂时没数据时的行为:
/// 返回 0 且不锁死(后续喂数据还能继续解)才是可用的。
/// </summary>
public class SshInflateBoundaryTests
{
    private sealed class PushFeeder : Stream
    {
        private readonly Queue<byte[]> _chunks = new();
        private byte[] _current = Array.Empty<byte>();
        private int _offset;

        public void Push(byte[] data) => _chunks.Enqueue(data);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= _current.Length)
            {
                if (!_chunks.TryDequeue(out var next))
                    return 0;   // 暂时没数据:按 Stream 契约返回 0
                _current = next;
                _offset = 0;
            }
            var n = Math.Min(count, _current.Length - _offset);
            Buffer.BlockCopy(_current, _offset, buffer, offset, n);
            _offset += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    }

    [Fact]
    public void InflateStopsAtSegmentBoundaryAndContinuesAfterMoreFeed()
    {
        // 出向:两包,各自 Flush。
        var sink = new MemoryStream();
        var deflater = new ZLibStream(sink, CompressionLevel.Optimal, leaveOpen: true);
        var p1 = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("hello world ", 100)));
        deflater.Write(p1, 0, p1.Length);
        deflater.Flush();
        var c1 = sink.ToArray();
        sink.SetLength(0);
        var p2 = System.Text.Encoding.UTF8.GetBytes("second packet payload");
        deflater.Write(p2, 0, p2.Length);
        deflater.Flush();
        var c2 = sink.ToArray();

        // 入向:一条常驻 inflate,先喂第一包。
        var feeder = new PushFeeder();
        var inflater = new ZLibStream(feeder, CompressionMode.Decompress, leaveOpen: true);
        feeder.Push(c1);

        var got1 = new List<byte>();
        var buf = new byte[4096];
        while (true)
        {
            var n = inflater.Read(buf, 0, buf.Length);
            if (n <= 0)
                break;
            got1.AddRange(buf[..n]);
        }
        Assert.Equal(p1, got1.ToArray());

        // 关键:再喂第二包,同一条 inflate 流必须还能继续解。
        feeder.Push(c2);
        var got2 = new List<byte>();
        while (true)
        {
            var n = inflater.Read(buf, 0, buf.Length);
            if (n <= 0)
                break;
            got2.AddRange(buf[..n]);
        }
        Assert.Equal(p2, got2.ToArray());
    }
}