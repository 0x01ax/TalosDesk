using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TalosDesk.Vnc;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Tight(安全类型 16)的握手用脚本流钉死:靶机(RealVNC 系)失败握手会拉黑,
/// 活体测试不可重复,所以这里拿内存流当服务端,把协议字节逐段摆好。
/// 关键点:空能力表不发选择、非空表发 U32 选择、VncA 走 challenge/DES。
/// </summary>
public class VncTightHandshakeTests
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

        public byte[] Sent => _sink.ToArray();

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

    private static void U32(List<byte> sink, int value)
    {
        sink.Add((byte)(value >> 24));
        sink.Add((byte)(value >> 16));
        sink.Add((byte)(value >> 8));
        sink.Add((byte)value);
    }

    /// <summary>一行 16 字节的 Tight 能力:code U32 + vendor 4 + name 8。</summary>
    private static void Cap(List<byte> sink, int code, string vendor, string name)
    {
        U32(sink, code);
        sink.AddRange(Encoding.ASCII.GetBytes(vendor.PadRight(4, '\0')[..4]));
        sink.AddRange(Encoding.ASCII.GetBytes(name.PadRight(8, '\0')[..8]));
    }

    /// <summary>
    /// 摆一个 3.8 的 Tight 服务端:类型表只有 16,隧道表按参数给(空表/带 code 0),
    /// 子认证表按 authCodes 给;含 VncA(2) 时补 challenge;最后是成功 SecurityResult + ServerInit。
    /// </summary>
    private static byte[] ScriptTightServer(bool withTunnelList, int[] authCodes)
    {
        var s = new List<byte>();
        s.AddRange(Encoding.ASCII.GetBytes("RFB 003.008\n"));
        s.Add(1);   // 安全类型数量
        s.Add(16);  // Tight

        U32(s, withTunnelList ? 1 : 0);
        if (withTunnelList)
            Cap(s, 0, "STDV", "NOTUNNEL");

        U32(s, authCodes.Length);
        foreach (var code in authCodes)
            Cap(s, code, "STDV", code switch { 1 => "NOAUTH__", 2 => "VNCAUTH_", _ => "SRP6DUAL" });

        if (authCodes.Contains(2))
            for (var i = 0; i < 16; i++)
                s.Add(0x5A); // VncA challenge

        U32(s, 0); // SecurityResult: OK

        // ServerInit: 8x8 + 16 字节像素格式 + 名字
        s.Add(0); s.Add(8);
        s.Add(0); s.Add(8);
        s.AddRange(new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
        var name = Encoding.UTF8.GetBytes("tight-box");
        U32(s, name.Length);
        s.AddRange(name);
        return s.ToArray();
    }

    private static int SentU32(byte[] sent, int offset) =>
        (sent[offset] << 24) | (sent[offset + 1] << 16) | (sent[offset + 2] << 8) | sent[offset + 3];

    [Fact]
    public void TightWithVncAuthCompletesHandshake()
    {
        var stream = new SplitStream(ScriptTightServer(withTunnelList: true, authCodes: [1, 2]));
        var client = new VncClient(stream, _ => { });

        client.Handshake("secret");

        var sent = stream.Sent;
        Assert.Equal(16, sent[12]);                    // 安全类型选 Tight
        Assert.Equal(0, SentU32(sent, 13));            // 隧道选无隧道(code 0)
        Assert.Equal(2, SentU32(sent, 17));            // 子认证选 VNC 密码
        var challenge = new byte[16];
        Array.Fill(challenge, (byte)0x5A);
        Assert.Equal(VncAuth.Respond("secret", challenge), sent[21..37]); // 16 字节 DES 应答
        Assert.Equal(8, client.Width);
        Assert.Equal(8, client.Height);
        Assert.Equal("tight-box", client.ServerName);
    }

    [Fact]
    public void NoTunnelListNeedsNoSelection()
    {
        // 空隧道表:协议规定不发选择 —— 客户端写的第一段 U32 必须直接是子认证。
        var stream = new SplitStream(ScriptTightServer(withTunnelList: false, authCodes: [2]));
        var client = new VncClient(stream, _ => { });

        client.Handshake("secret");

        var sent = stream.Sent;
        Assert.Equal(16, sent[12]);
        Assert.Equal(2, SentU32(sent, 13));            // 紧跟安全类型,没有隧道选择
        Assert.Equal("tight-box", client.ServerName);
    }

    [Fact]
    public void TightNoneAuthNeedsNoSecret()
    {
        var stream = new SplitStream(ScriptTightServer(withTunnelList: false, authCodes: [1]));
        var client = new VncClient(stream, _ => { });

        client.Handshake(string.Empty);

        var sent = stream.Sent;
        Assert.Equal(1, SentU32(sent, 13));            // 子认证选无认证
        Assert.Equal(1, sent[17]);                     // 选择后紧跟 ClientInit,没有应答字节
        Assert.Equal(0, sent[18]);                     // 再往后才是 SetPixelFormat(消息类型 0)
        Assert.Equal("tight-box", client.ServerName);
    }

    [Fact]
    public void SrpOnlyServerGetsNamedError()
    {
        // 1133/TGHT/SRP6DUAL 是 RealVNC 私有 SRP,没有公开规范 —— 只能点名报错并给指引。
        var script = new List<byte>();
        script.AddRange(Encoding.ASCII.GetBytes("RFB 003.008\n"));
        script.Add(1);
        script.Add(16);
        U32(script, 0);
        U32(script, 1);
        Cap(script, 1133, "TGHT", "SRP6DUAL");
        var stream = new SplitStream(script.ToArray());
        var client = new VncClient(stream, _ => { });

        var ex = Assert.Throws<VncException>(() => client.Handshake("12345678"));
        Assert.Contains("SRP", ex.Message);
        Assert.Contains("VNC 密码", ex.Message);
    }
}
