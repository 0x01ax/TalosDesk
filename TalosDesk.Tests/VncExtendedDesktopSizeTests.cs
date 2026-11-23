using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TalosDesk.Remote;
using TalosDesk.Vnc;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// ExtendedDesktopSize(-228) / SetDesktopSize(251):VNC 主动改远端分辨率做到 1:1 清晰。
/// 用脚本流钉死四条协议规矩:
///   1. 收到 -228 就学到「服务端支持改分辨率」,初次上报当前尺寸不算变(不重建画布);
///   2. 学到支持后 Resize 发一条 SetDesktopSize(251),回填服务端给的屏幕 id;
///   3. 支持还没确认时 Resize 先挂起,首个 -228 到达后补发;
///   4. 服务端用 -228 回了新尺寸 → 帧缓冲改尺寸并推一帧 resized。
/// </summary>
public class VncExtendedDesktopSizeTests
{
    /// <summary>读走脚本、写进可查的捕获流 —— 两个方向的内存流拼成一条假连接。</summary>
    private sealed class CapturingStream : Stream
    {
        private readonly MemoryStream _script;

        public CapturingStream(byte[] script) => _script = new MemoryStream(script);

        public MemoryStream Sink { get; } = new();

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
        public override void Write(byte[] buffer, int offset, int count) => Sink.Write(buffer, offset, count);
        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private const int ScreenId = 0x1234;

    private static void U16(List<byte> s, int value)
    {
        s.Add((byte)(value >> 8));
        s.Add((byte)value);
    }

    private static void S16(List<byte> s, int value) => U16(s, value);

    private static void U32(List<byte> s, int value)
    {
        s.Add((byte)(value >> 24));
        s.Add((byte)(value >> 16));
        s.Add((byte)(value >> 8));
        s.Add((byte)value);
    }

    private static void S32(List<byte> s, int value) => U32(s, value);

    /// <summary>
    /// 握手出 fbW x fbH 的桌面,再摆一条只含一个 -228 矩形的更新,矩形头报 rectW x rectH、
    /// 屏幕表里一张覆盖全屏的屏幕(id=<see cref="ScreenId"/>)。
    /// </summary>
    private static byte[] Script(int fbW, int fbH, int rectW, int rectH)
    {
        var s = new List<byte>();
        s.AddRange(Encoding.ASCII.GetBytes("RFB 003.008\n"));
        s.Add(1);      // 一种安全类型
        s.Add(1);      // None
        U32(s, 0);     // SecurityResult OK
        U16(s, fbW);
        U16(s, fbH);
        s.AddRange(new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
        U32(s, 0);     // 名字长度 0

        // 更新:消息类型 0 由 Pump 读,这里直喂 ReadFramebufferUpdate,脚本从 padding 起。
        s.Add(0);      // padding
        U16(s, 1);     // 一个矩形
        U16(s, 0);     // x = 结果码(0 成功)
        U16(s, 1);     // y = 变更来源(1 本客户端请求)
        U16(s, rectW);
        U16(s, rectH);
        S32(s, -228);  // ExtendedDesktopSize
        s.Add(1);      // number-of-screens
        s.Add(0); s.Add(0); s.Add(0); // padding
        U32(s, ScreenId); // screen id
        S16(s, 0);     // x-position
        S16(s, 0);     // y-position
        U16(s, rectW); // screen width
        U16(s, rectH); // screen height
        U32(s, 0);     // flags
        return s.ToArray();
    }

    private static (VncClient Client, CapturingStream Stream, List<RemoteFrame> Frames) Arrange(
        int fbW, int fbH, int rectW, int rectH)
    {
        var stream = new CapturingStream(Script(fbW, fbH, rectW, rectH));
        var client = new VncClient(stream, _ => { });
        var frames = new List<RemoteFrame>();
        client.Frame += frames.Add;
        client.Handshake(string.Empty);
        return (client, stream, frames);
    }

    /// <summary>取捕获流里 [from, 末尾) 这段新写出去的字节。</summary>
    private static byte[] Tail(CapturingStream stream, int from)
    {
        var all = stream.Sink.ToArray();
        var tail = new byte[all.Length - from];
        Array.Copy(all, from, tail, 0, tail.Length);
        return tail;
    }

    /// <summary>断言 sent 的开头是一条 SetDesktopSize(251),宽高和屏幕 id 对得上。</summary>
    private static void AssertSetDesktopSize(byte[] sent, int w, int h)
    {
        Assert.True(sent.Length >= 24, $"SetDesktopSize 应至少 24 字节,实际 {sent.Length}");
        Assert.Equal(251, sent[0]);
        Assert.Equal(0, sent[1]);          // padding
        Assert.Equal(w >> 8, sent[2]);
        Assert.Equal(w & 0xFF, sent[3]);
        Assert.Equal(h >> 8, sent[4]);
        Assert.Equal(h & 0xFF, sent[5]);
        Assert.Equal(1, sent[6]);          // number-of-screens
        Assert.Equal(0, sent[7]);          // padding
        Assert.Equal(ScreenId >> 24, sent[8]);
        Assert.Equal((ScreenId >> 16) & 0xFF, sent[9]);
        Assert.Equal((ScreenId >> 8) & 0xFF, sent[10]);
        Assert.Equal(ScreenId & 0xFF, sent[11]);
        // x/y position = 0
        Assert.Equal(0, sent[12]); Assert.Equal(0, sent[13]);
        Assert.Equal(0, sent[14]); Assert.Equal(0, sent[15]);
        // screen width/height = 请求的宽高
        Assert.Equal(w >> 8, sent[16]); Assert.Equal(w & 0xFF, sent[17]);
        Assert.Equal(h >> 8, sent[18]); Assert.Equal(h & 0xFF, sent[19]);
        // flags = 0
        Assert.Equal(0, sent[20]); Assert.Equal(0, sent[21]);
        Assert.Equal(0, sent[22]); Assert.Equal(0, sent[23]);
    }

    [Fact]
    public void InitialReportLearnsSupportWithoutResize()
    {
        // 初次上报当前尺寸(和握手一致):学到支持,但不算变、不推帧。
        var (client, _, frames) = Arrange(64, 48, 64, 48);
        client.ReadFramebufferUpdate();

        Assert.Equal(64, client.Width);
        Assert.Equal(48, client.Height);
        Assert.Empty(frames);
    }

    [Fact]
    public void ResizeSendsSetDesktopSizeAfterSupportLearned()
    {
        var (client, stream, _) = Arrange(64, 48, 64, 48);
        client.ReadFramebufferUpdate(); // 学到支持

        var before = (int)stream.Sink.Length;
        client.Resize(100, 80);
        AssertSetDesktopSize(Tail(stream, before), 100, 80);
    }

    [Fact]
    public void ResizeBeforeSupportIsNoOp()
    {
        var (client, stream, _) = Arrange(64, 48, 64, 48);

        // 首个 -228 还没读:Resize 只挂起,不该发任何东西。
        var before = (int)stream.Sink.Length;
        client.Resize(100, 80);
        Assert.Equal(before, (int)stream.Sink.Length);
    }

    [Fact]
    public void PendingResizeFlushedWhenSupportLearned()
    {
        var (client, stream, _) = Arrange(64, 48, 64, 48);

        var before = (int)stream.Sink.Length;
        client.Resize(100, 80);      // 挂起(支持未知)
        client.ReadFramebufferUpdate(); // 学到支持 → 补发挂起请求

        AssertSetDesktopSize(Tail(stream, before), 100, 80);
    }

    [Fact]
    public void ServerConfirmNewSizeAppliesAndPushesResizedFrame()
    {
        // 服务端用 -228 回了新尺寸(100x80 ≠ 当前 64x48):改帧缓冲 + 推一帧 resized。
        var (client, _, frames) = Arrange(64, 48, 100, 80);
        client.ReadFramebufferUpdate();

        Assert.Equal(100, client.Width);
        Assert.Equal(80, client.Height);
        var f = Assert.Single(frames);
        Assert.True(f.Resized);
        Assert.Equal(100, f.ScreenWidth);
        Assert.Equal(80, f.ScreenHeight);
    }

    [Fact]
    public void ResizeToSameSizeIsNoOp()
    {
        var (client, stream, _) = Arrange(64, 48, 64, 48);
        client.ReadFramebufferUpdate();

        // 请求的尺寸和当前一致:不发 SetDesktopSize(免得来回抖动)。
        var before = (int)stream.Sink.Length;
        client.Resize(64, 48);
        Assert.Equal(before, (int)stream.Sink.Length);
    }
}
