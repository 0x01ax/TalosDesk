using System.IO;
using System.IO.Compression;

namespace TalosDesk.Ssh;

/// <summary>
/// SSH  zlib 压缩的出向半边(RFC 4253 §6.2)。
///
/// 【为什么不是每包独立压缩】SSH 的 zlib 是**一条连续流**:压缩窗口跨包保留,
/// 每个包后只做 SYNC_FLUSH(吐干净内部状态,但不收尾)。所以 ZLibStream 必须
/// 常驻,每包 Write + Flush 后把「这一包新产出的字节」取走。
///
/// 【平台前提】.NET 10 的 ZLibStream.Flush 是真 SYNC_FLUSH(Flush 后立刻可解),
/// 由 SshZlibTests 钉住。.NET Framework 时代 Flush 是空操作,那套不能用。
/// </summary>
internal sealed class SshDeflater : IDisposable
{
    private readonly MemoryStream _sink = new();
    private readonly ZLibStream _zlib;

    public SshDeflater()
    {
        // CompressionLevel.Optimal:终端流量以文本为主,级别 6 的比率/耗时平衡最好。
        // leaveOpen:true —— _sink 的生命周期归本类管,不随 ZLibStream 收尾。
        _zlib = new ZLibStream(_sink, CompressionLevel.Optimal, leaveOpen: true);
    }

    /// <summary>压一个包的 payload,返回线上要发的压缩字节。</summary>
    public byte[] Compress(byte[] payload)
    {
        _sink.SetLength(0);
        _zlib.Write(payload, 0, payload.Length);
        _zlib.Flush();
        return _sink.ToArray();
    }

    public void Dispose() => _zlib.Dispose();
}

/// <summary>
/// SSH zlib 压缩的入向半边:一条常驻 inflate 流,按包喂压缩字节、解到段边界为止。
///
/// 【为什么需要喂食管】ZLibStream 是「拉」模型(它向底层 Stream 要字节),
/// 而传输层是「推」模型(解密出一包压缩 payload 才有字节)。Feeder 把推转成拉:
/// Feed 把字节排进队列,ZLibStream.Read 时按量取走;队列空了返回 0。
///
/// 【为什么明文长度不用提前知道】SSH 包只带压缩后长度。每包后 SYNC_FLUSH,
/// 一段压缩字节恰好解出完整 payload;食管返回 0 时 ZLibStream.Read 也返回 0
/// (不锁死、后续喂数据还能继续解)—— 「读到 0」就是包边界。
/// 这个行为由 SshInflateBoundaryTests 钉住,运行时变了那里先红。
/// </summary>
internal sealed class SshInflater : IDisposable
{
    private readonly Feeder _feeder = new();
    private readonly ZLibStream _zlib;

    public SshInflater()
    {
        _zlib = new ZLibStream(_feeder, CompressionMode.Decompress, leaveOpen: true);
    }

    /// <summary>把一包压缩 payload 排进食管(解密后、解压前调用)。</summary>
    public void Feed(byte[] compressed) => _feeder.Push(compressed);

    /// <summary>解出本包的全部明文(读到食管空为止)。</summary>
    public byte[] Inflate()
    {
        var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var n = _zlib.Read(buffer, 0, buffer.Length);
            if (n <= 0)
                break;
            output.Write(buffer, 0, n);
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        _zlib.Dispose();
        _feeder.Dispose();
    }

    /// <summary>
    /// 推转拉的食管。空了返回 0(「暂时没数据」),ZLibStream 据此停在包边界;
    /// 下一包 Feed 后同一对象继续解 —— 不能抛异常,也不能让 inflate 状态锁死。
    /// </summary>
    private sealed class Feeder : Stream
    {
        private readonly Queue<byte[]> _chunks = new();
        private byte[] _current = Array.Empty<byte>();
        private int _offset;

        public void Push(byte[] data)
        {
            if (data.Length > 0)
                _chunks.Enqueue(data);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= _current.Length)
            {
                if (!_chunks.TryDequeue(out var next))
                    return 0;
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
}