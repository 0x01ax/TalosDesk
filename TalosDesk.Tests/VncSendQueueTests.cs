using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using TalosDesk.Vnc;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// VNC 发送队列:运行期 SendKey/SendPointer/SendWheel/RequestUpdate 只入队,
/// 由独立写线程写流 —— 服务端卡顿或连接半开导致 socket 写阻塞时,调用方(UI 线程
/// 与 VNC 读线程)不能再被一起钉死,否则 Windows 直接判「未响应」。
/// </summary>
public class VncSendQueueTests
{
    /// <summary>
    /// 握手从脚本读;写默认进捕获缓冲,打开 <see cref="BlockWrites"/> 后
    /// 每次 Write 会停住直到 <see cref="ReleaseWrites"/>,模拟发送缓冲写满的 socket。
    /// 脚本读完后的 Read 也停住直到 <see cref="ReleaseReads"/>,让 Pump 活着。
    /// </summary>
    private sealed class GatedStream : Stream
    {
        private readonly MemoryStream _script;
        private readonly MemoryStream _sink = new();
        private readonly ManualResetEventSlim _releaseWrite = new(false);
        private readonly ManualResetEventSlim _releaseRead = new(false);
        public volatile bool BlockWrites;
        public int WriteStarted;

        public bool WriteStartedNow => Volatile.Read(ref WriteStarted) == 1;

        public GatedStream(byte[] script) => _script = new MemoryStream(script);

        public byte[] SinkBytes()
        {
            lock (_sink)
                return _sink.ToArray();
        }

        public void ReleaseWrites() => _releaseWrite.Set();
        public void ReleaseReads() => _releaseRead.Set();

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _script.Read(buffer, offset, count);
            if (n > 0)
                return n;
            _releaseRead.Wait();
            return 0;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (BlockWrites)
            {
                Interlocked.Exchange(ref WriteStarted, 1);
                _releaseWrite.Wait();
            }

            lock (_sink)
                _sink.Write(buffer, offset, count);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static byte[] Script(int width, int height)
    {
        var s = new List<byte>();
        s.AddRange(Encoding.ASCII.GetBytes("RFB 003.008\n"));
        s.Add(1);      // 一种安全类型
        s.Add(1);      // None
        s.AddRange(new byte[] { 0, 0, 0, 0 }); // SecurityResult OK
        s.Add((byte)(width >> 8));
        s.Add((byte)width);
        s.Add((byte)(height >> 8));
        s.Add((byte)height);
        s.AddRange(new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
        s.AddRange(new byte[] { 0, 0, 0, 0 }); // 名字长度 0
        return s.ToArray();
    }

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
                return true;
        }

        return false;
    }

    [Fact]
    public void SendCallsReturnImmediatelyWhenStreamWriteStalls()
    {
        var stream = new GatedStream(Script(64, 48));
        var client = new VncClient(stream, _ => { });
        client.Handshake(string.Empty);

        // 握手阶段同步直写;进入运行期后把流切到「写阻塞」,模拟服务端卡住/连接半开。
        stream.BlockWrites = true;
        client.Start();

        // 写线程已被 Start 里的首条 RequestUpdate 卡在 Write 里。
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!stream.WriteStartedNow && DateTime.UtcNow < deadline)
            Thread.Sleep(5);
        Assert.True(stream.WriteStartedNow);

        // 写端停住时,所有发送调用都必须立刻返回(旧实现会在调用线程上同步 Flush 卡死)。
        var sw = Stopwatch.StartNew();
        client.SendKey(true, 0x41);
        client.SendKey(false, 0x41);
        client.SendPointer(10, 10, 1);
        client.SendPointer(10, 10, 0);
        client.SendWheel(10, 10, 0, 120);
        client.RequestFullUpdate();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 500, $"发送不应被写阻塞拖住,实际耗时 {sw.ElapsedMilliseconds}ms");

        // 放行写端:排队的输入消息随后由写线程按序送达。
        stream.BlockWrites = false;
        stream.ReleaseWrites();

        var keyDown = new byte[] { 4, 1, 0, 0, 0, 0, 0, 0x41 };
        var keyUp = new byte[] { 4, 0, 0, 0, 0, 0, 0, 0x41 };
        deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            var sink = stream.SinkBytes();
            if (Contains(sink, keyDown) && Contains(sink, keyUp))
                break;
            Thread.Sleep(5);
        }

        var delivered = stream.SinkBytes();
        Assert.True(Contains(delivered, keyDown), "排队的按键按下应在解除阻塞后送达");
        Assert.True(Contains(delivered, keyUp), "排队的按键抬起应在解除阻塞后送达");

        stream.ReleaseReads();
        client.Dispose();
    }
}
