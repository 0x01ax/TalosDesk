using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TalosDesk.Remote;
using TalosDesk.Vnc;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Hextile 解码的两条协议规矩,用脚本流钉死:
///   1. 背景/前景色跨 tile、跨矩形、跨更新持久 —— 服务端只在颜色变化时才发,
///      没发就沿用上一次的值。以前每矩形清零,纯色桌面整片画成黑。
///   2. 不带 SubrectsColoured 时子矩形用前景色,不是背景色。
/// </summary>
public class VncHextileDecodeTests
{
    /// <summary>读走脚本、写进捕获 —— 两个方向的内存流拼成一条假连接。</summary>
    private sealed class SplitStream : Stream
    {
        private readonly MemoryStream _script;
        private readonly MemoryStream _sink;

        public SplitStream(byte[] script)
        {
            _script = new MemoryStream(script);
            _sink = new MemoryStream();
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _script.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => _sink.Write(buffer, offset, count);
        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static void U16(List<byte> sink, int value)
    {
        sink.Add((byte)(value >> 8));
        sink.Add((byte)value);
    }

    private static void U32(List<byte> sink, int value)
    {
        sink.Add((byte)(value >> 24));
        sink.Add((byte)(value >> 16));
        sink.Add((byte)(value >> 8));
        sink.Add((byte)value);
    }

    /// <summary>一个 16x16 的 hextile 矩形头。</summary>
    private static void Rect(List<byte> sink, int x, int y)
    {
        U16(sink, x);
        U16(sink, y);
        U16(sink, 16);
        U16(sink, 16);
        U32(sink, 5); // Hextile
    }

    /// <summary>
    /// 32x16 桌面,三个矩形:
    ///   A(0,0):报背景(40,30,20 BGR)+ 前景(白)+ 一个单色子矩形(2,3 起 4x2);
    ///   B(16,0):sub=0,什么都不报 —— 整块沿用 A 的背景;
    ///   第二条更新 C(16,0):sub=8 单色子矩形(0,0 起 1x1),不报前景 —— 沿用 A 的白。
    /// </summary>
    private static byte[] Script()
    {
        var s = new List<byte>();
        s.AddRange(Encoding.ASCII.GetBytes("RFB 003.008\n"));
        s.Add(1); // 一种安全类型
        s.Add(1); // None
        U32(s, 0); // SecurityResult OK
        U16(s, 32);
        U16(s, 16);
        s.AddRange(new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
        U32(s, 0); // 名字长度 0

        // 更新 1:两个矩形。消息类型 0 由 Pump 读,这里直喂 ReadFramebufferUpdate,
        // 脚本里只摆 padding 起头的部分。
        s.Add(0);
        U16(s, 2);
        Rect(s, 0, 0);
        s.Add(2 | 4 | 8); // BackgroundSpecified | ForegroundSpecified | AnySubrects
        s.AddRange(new byte[] { 0x40, 0x30, 0x20, 0 }); // 背景 BGR
        s.AddRange(new byte[] { 0xFF, 0xFF, 0xFF, 0 }); // 前景 白
        s.Add(1);          // 一个子矩形
        s.Add(0x23);       // x=2, y=3
        s.Add(0x31);       // w=4, h=2
        Rect(s, 16, 0);
        s.Add(0); // 纯色 tile,背景沿用

        // 更新 2:一个矩形,单色子矩形沿用前景。
        s.Add(0);
        U16(s, 1);
        Rect(s, 16, 0);
        s.Add(8); // AnySubrects,不带 Coloured
        s.Add(1);
        s.Add(0x00); // x=0, y=0
        s.Add(0x00); // w=1, h=1
        return s.ToArray();
    }

    private static (VncClient Client, List<RemoteFrame> Frames) Arrange()
    {
        var client = new VncClient(new SplitStream(Script()), _ => { });
        var frames = new List<RemoteFrame>();
        client.Frame += frames.Add;
        client.Handshake(string.Empty);
        return (client, frames);
    }

    private static void AssertPixel(byte[] block, int stride, int x, int y, byte b, byte g, byte r)
    {
        var i = (y * stride + x) * 4;
        Assert.Equal(b, block[i]);
        Assert.Equal(g, block[i + 1]);
        Assert.Equal(r, block[i + 2]);
        Assert.Equal(0xFF, block[i + 3]); // 上屏前 alpha 必须补成不透明
    }

    [Fact]
    public void BackgroundPersistsAcrossRectsAndUpdates()
    {
        var (client, frames) = Arrange();
        client.ReadFramebufferUpdate();
        client.ReadFramebufferUpdate();

        // 更新 1 的并集是整幅 32x16。
        var f = frames[0];
        Assert.Equal(32, f.Width);
        Assert.Equal(16, f.Height);
        AssertPixel(f.Block, 32, 8, 8, 0x40, 0x30, 0x20);   // A 报过的背景
        AssertPixel(f.Block, 32, 20, 8, 0x40, 0x30, 0x20);  // B 没报,沿用 —— 以前这里是黑
        AssertPixel(f.Block, 32, 3, 4, 0xFF, 0xFF, 0xFF);   // A 的单色子矩形 = 前景

        // 更新 2 只碰 (16,0) 那块:背景还是沿用,子矩形用沿用的前景。
        var g = frames[1];
        Assert.Equal(16, g.X);
        AssertPixel(g.Block, 16, 8, 8, 0x40, 0x30, 0x20);
        AssertPixel(g.Block, 16, 0, 0, 0xFF, 0xFF, 0xFF);
    }

    [Fact]
    public void MonoSubrectsUseForegroundNotBackground()
    {
        var (client, frames) = Arrange();
        client.ReadFramebufferUpdate();

        var f = frames[0];
        // 子矩形(2,3)-(5,4)是前景白;子矩形外一格仍是背景。
        AssertPixel(f.Block, 32, 5, 4, 0xFF, 0xFF, 0xFF);
        AssertPixel(f.Block, 32, 6, 4, 0x40, 0x30, 0x20);
        AssertPixel(f.Block, 32, 2, 2, 0x40, 0x30, 0x20);
    }
}