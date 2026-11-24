using System.Buffers.Binary;
using System.IO;
using TalosDesk.Ssh;
using TalosDesk.Vnc;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// ZRLE 解码的几条协议规矩,用脚本流钉死:
///   0. 矩形 = U32 压缩长度 + zlib 数据,整条连接一条流跨矩形持久;
///   1. 解压后按行主序铺 64×64 tile,边缘 tile 按矩形尺寸截短;
///   2. subencoding:0 裸 CPIXEL、1 纯色、2~16 打包调色板、128 纯 RLE、
///      130~255 调色板 RLE;
///   3. 打包调色板 ≤2 色 1 位、≤4 色 2 位、≤16 色 4 位,高位在前、每行补齐到字节;
///   4. RLE 游程可跨行但不跨 tile,长度字节 255 续标;
///   5. CPIXEL 在我们协商的 32bpp/24 深度小端格式下就是 B,G,R 三字节。
/// 压缩侧用 SshDeflater 造数据 —— 和真实服务端一样是连续流 + SYNC_FLUSH。
/// </summary>
public class VncZrleDecodeTests
{
    private static VncReader Reader(byte[] script) => new(new MemoryStream(script));

    /// <summary>把一个矩形的 tile 数据压进脚本:U32 长度 + 连续流的一段。</summary>
    private static void Rect(List<byte> sink, SshDeflater deflater, byte[] tileData)
    {
        var compressed = deflater.Compress(tileData);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, compressed.Length);
        sink.AddRange(len.ToArray());
        sink.AddRange(compressed);
    }

    /// <summary>造一幅 CPIXEL(B,G,R 顺序)图,channel(x,y,c) 给通道值。</summary>
    private static byte[] Bgr(int w, int h, Func<int, int, int, byte> channel)
    {
        var data = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                for (var c = 0; c < 3; c++)
                    data[(y * w + x) * 3 + c] = channel(x, y, c);
        return data;
    }

    private static void AssertImage(byte[] bgra, byte[] bgr)
    {
        Assert.Equal(bgr.Length / 3 * 4, bgra.Length);
        for (var p = 0; p < bgr.Length / 3; p++)
        {
            Assert.Equal(bgr[p * 3], bgra[p * 4]);
            Assert.Equal(bgr[p * 3 + 1], bgra[p * 4 + 1]);
            Assert.Equal(bgr[p * 3 + 2], bgra[p * 4 + 2]);
            Assert.Equal(0xFF, bgra[p * 4 + 3]);
        }
    }

    [Fact]
    public void RawTileRoundTrips()
    {
        var bgr = Bgr(5, 3, (x, y, c) => (byte)(x * 20 + y * 7 + c * 60));
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, new byte[] { 0 }.Concat(bgr).ToArray());
        using var zrle = new VncZrleDecoder();
        AssertImage(zrle.Read(Reader(script.ToArray()), 5, 3), bgr);
    }

    [Fact]
    public void SolidTilePaintsWholeRect()
    {
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, new byte[] { 1, 0x56, 0x34, 0x12 }); // B=0x56,G=0x34,R=0x12
        using var zrle = new VncZrleDecoder();
        AssertImage(zrle.Read(Reader(script.ToArray()), 64, 33),
            Bgr(64, 33, (_, _, c) => c switch { 0 => 0x56, 1 => 0x34, _ => 0x12 }));
    }

    [Fact]
    public void PackedPaletteTwoColorsPacksBitsWithRowPadding()
    {
        // 9x2、两色:每行 ceil(9/8)=2 字节。行 0 = 101010101,行 1 = 010101010。
        var tiles = new List<byte>
        {
            2,             // 两色
            0, 0, 0,       // 色 0:黑
            255, 255, 255, // 色 1:白
            0xAA, 0x80,    // 行 0(末字节低位是补齐,不算像素)
            0x55, 0x00,    // 行 1
        };
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, tiles.ToArray());
        using var zrle = new VncZrleDecoder();
        AssertImage(zrle.Read(Reader(script.ToArray()), 9, 2),
            Bgr(9, 2, (x, y, _) => (byte)(((x + y) % 2 == 0 ? 1 : 0) * 255)));
    }

    [Fact]
    public void PackedPaletteFourColorsUsesTwoBits()
    {
        // 5x2、四色:每像素 2 位,每行 ceil(10/8)=2 字节。
        // 行 0 索引 0,1,2,3,0 → 00 01 10 11 00 = 0x1B,0x00;行 1 全 3 → 0xFF,0xC0。
        var palette = new byte[] { 10, 20, 30, 200, 100, 50, 7, 8, 9, 1, 2, 3 };
        var tiles = new List<byte> { 4 };
        tiles.AddRange(palette);
        tiles.AddRange(new byte[] { 0x1B, 0x00, 0xFF, 0xC0 });
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, tiles.ToArray());
        using var zrle = new VncZrleDecoder();
        AssertImage(zrle.Read(Reader(script.ToArray()), 5, 2),
            Bgr(5, 2, (x, y, c) => palette[(y == 0 ? x % 4 : 3) * 3 + c]));
    }

    [Fact]
    public void PackedPaletteSixteenColorsUsesFourBits()
    {
        // 3x2、十六色:每像素 4 位,每行 ceil(12/8)=2 字节。
        var palette = new byte[16 * 3];
        for (var i = 0; i < 16; i++)
        {
            palette[i * 3] = (byte)(i * 16);
            palette[i * 3 + 1] = (byte)(255 - i * 16);
            palette[i * 3 + 2] = (byte)(i * 8);
        }
        var tiles = new List<byte> { 16 };
        tiles.AddRange(palette);
        // 行 0 索引 0,15,3 → 0x0F,0x30;行 1 索引 8,9,10 → 0x89,0xA0。
        tiles.AddRange(new byte[] { 0x0F, 0x30, 0x89, 0xA0 });
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, tiles.ToArray());
        using var zrle = new VncZrleDecoder();
        var indices = new[] { 0, 15, 3, 8, 9, 10 };
        AssertImage(zrle.Read(Reader(script.ToArray()), 3, 2),
            Bgr(3, 2, (x, y, c) => palette[indices[y * 3 + x] * 3 + c]));
    }

    [Fact]
    public void PlainRleRunsCrossRowsButNotTiles()
    {
        // 64x2 tile:游程 70 跨行(黑),再 58(白)—— 恰好铺满 128 像素。
        // 纯 RLE 的游程长度无条件跟随像素,没有标志字节。
        var tiles = new List<byte> { 128 };
        tiles.AddRange(new byte[] { 0, 0, 0, 69 });       // 黑 ×(1+69)=70
        tiles.AddRange(new byte[] { 255, 255, 255, 57 }); // 白 ×(1+57)=58
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, tiles.ToArray());
        using var zrle = new VncZrleDecoder();
        AssertImage(zrle.Read(Reader(script.ToArray()), 64, 2),
            Bgr(64, 2, (x, y, _) => (byte)(y * 64 + x < 70 ? 0 : 255)));
    }

    [Fact]
    public void PlainRleLongRunUses255Continuation()
    {
        // 64x64 整 tile 一色:游程 4096 = 1 + 255×16 + 15。
        var tiles = new List<byte> { 128, 9, 8, 7 };
        for (var i = 0; i < 16; i++)
            tiles.Add(255);
        tiles.Add(15);
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, tiles.ToArray());
        using var zrle = new VncZrleDecoder();
        AssertImage(zrle.Read(Reader(script.ToArray()), 64, 64),
            Bgr(64, 64, (_, _, c) => c switch { 0 => 9, 1 => 8, _ => 7 }));
    }

    [Fact]
    public void PaletteRleRunsUseIndexHighBit()
    {
        // 三色、4x2:索引最高位置位表示带游程。色 0 ×5、色 2 ×1、色 1 ×2。
        var tiles = new List<byte> { 131, 10, 20, 30, 200, 100, 50, 7, 8, 9 };
        tiles.AddRange(new byte[] { 0x80, 4, 2, 0x81, 1 });
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, tiles.ToArray());
        using var zrle = new VncZrleDecoder();
        var indices = new[] { 0, 0, 0, 0, 0, 2, 1, 1 };
        AssertImage(zrle.Read(Reader(script.ToArray()), 4, 2),
            Bgr(4, 2, (x, y, c) => tiles[1 + indices[y * 4 + x] * 3 + c]));
    }

    [Fact]
    public void MultiTileRectTruncatesEdgeTiles()
    {
        // 70x70 → 四个 tile:64x64 纯色、6x64 裸、64x6 两色打包、6x6 RLE。
        var bgr = Bgr(6, 64, (x, y, c) => (byte)(x * 30 + y + c * 50));
        var tiles = new List<byte> { 1, 40, 80, 120 }; // tile(0,0) 纯色
        tiles.Add(0);                                   // tile(1,0) 裸 6x64
        tiles.AddRange(bgr);
        tiles.AddRange(new byte[] { 2, 0, 0, 0, 255, 255, 255 }); // tile(0,1) 两色 64x6
        for (var y = 0; y < 6; y++)
        {
            // 棋盘:行偶 101010...,行奇 010101...;64 像素 = 8 字节整。
            tiles.AddRange(Enumerable.Repeat(y % 2 == 0 ? (byte)0xAA : (byte)0x55, 8));
        }
        tiles.AddRange(new byte[] { 128, 1, 2, 3, 35 }); // tile(1,1) 6x6 一色 ×(1+35)=36

        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, tiles.ToArray());
        using var zrle = new VncZrleDecoder();
        var block = zrle.Read(Reader(script.ToArray()), 70, 70);

        // 分块核对:每个 tile 区域独立比对。
        void Check(int ox, int oy, int w, int h, Func<int, int, int, byte> channel)
        {
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var p = ((oy + y) * 70 + ox + x) * 4;
                    Assert.Equal(channel(x, y, 0), block[p]);
                    Assert.Equal(channel(x, y, 1), block[p + 1]);
                    Assert.Equal(channel(x, y, 2), block[p + 2]);
                    Assert.Equal(0xFF, block[p + 3]);
                }
        }
        Check(0, 0, 64, 64, (_, _, c) => c switch { 0 => 40, 1 => 80, _ => 120 });
        Check(64, 0, 6, 64, (x, y, c) => bgr[(y * 6 + x) * 3 + c]);
        Check(0, 64, 64, 6, (x, y, _) => (byte)(((x + y) % 2 == 0 ? 1 : 0) * 255));
        Check(64, 64, 6, 6, (_, _, c) => c switch { 0 => 1, 1 => 2, _ => 3 });
    }

    [Fact]
    public void ZlibStreamPersistsAcrossRects()
    {
        // 同一条 deflate 流压两个矩形:第二段依赖第一段的窗口,
        // 解码器要是每矩形重建流,第二段就解不开。
        var first = new byte[] { 1, 10, 20, 30 };
        var second = new byte[] { 1, 11, 21, 31 };
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
        {
            Rect(script, deflater, first);
            Rect(script, deflater, second);
        }
        using var zrle = new VncZrleDecoder();
        var reader = Reader(script.ToArray());
        AssertImage(zrle.Read(reader, 4, 4), Bgr(4, 4, (_, _, c) => c switch { 0 => 10, 1 => 20, _ => 30 }));
        AssertImage(zrle.Read(reader, 4, 4), Bgr(4, 4, (_, _, c) => c switch { 0 => 11, 1 => 21, _ => 31 }));
    }

    [Theory]
    [InlineData(17)]
    [InlineData(129)]
    public void UnknownSubencodingThrows(int sub)
    {
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, new byte[] { (byte)sub });
        using var zrle = new VncZrleDecoder();
        Assert.Throws<VncException>(() => zrle.Read(Reader(script.ToArray()), 4, 4));
    }

    [Fact]
    public void PaletteIndexOutOfRangeThrows()
    {
        // 两色打包,行 0 最后一个索引位是 1 没问题;造一个 4 色里索引越界:
        // 直接用调色板 RLE,索引 3 超出 2 色。
        var tiles = new List<byte> { 130, 0, 0, 0, 255, 255, 255, 3 };
        var script = new List<byte>();
        using (var deflater = new SshDeflater())
            Rect(script, deflater, tiles.ToArray());
        using var zrle = new VncZrleDecoder();
        Assert.Throws<VncException>(() => zrle.Read(Reader(script.ToArray()), 4, 4));
    }

    // ---- 走 VncClient 全链路:协商顺序 + Blit 上屏 ----

    /// <summary>读走脚本、写进捕获;Written 给断言看发出去的字节。</summary>
    private sealed class SplitStream : Stream
    {
        private readonly MemoryStream _script;
        private readonly MemoryStream _sink = new();

        public SplitStream(byte[] script) => _script = new MemoryStream(script);

        public byte[] Written => _sink.ToArray();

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
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Fact]
    public void ZrleIsSecondPreferenceAndRectFlowsThroughClient()
    {
        var s = new List<byte>();
        s.AddRange(System.Text.Encoding.ASCII.GetBytes("RFB 003.008\n"));
        s.Add(1); // 一种安全类型
        s.Add(1); // None
        s.AddRange(new byte[] { 0, 0, 0, 0 }); // SecurityResult OK
        s.AddRange(new byte[] { 0, 32, 0, 16 }); // 32x16
        s.AddRange(new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
        s.AddRange(new byte[] { 0, 0, 0, 0 }); // 名字长度 0

        // 一条更新:整幅 ZRLE 纯色 tile(B=0xC0,G=0x80,R=0x00)。
        s.Add(0); // padding
        s.AddRange(new byte[] { 0, 1 }); // 一个矩形
        s.AddRange(new byte[] { 0, 0, 0, 0, 0, 32, 0, 16 });
        s.AddRange(new byte[] { 0, 0, 0, 16 }); // ZRLE
        using (var deflater = new SshDeflater())
            Rect(s, deflater, new byte[] { 1, 0xC0, 0x80, 0x00 });

        var link = new SplitStream(s.ToArray());
        var client = new VncClient(link, _ => { });
        var frames = new List<TalosDesk.Remote.RemoteFrame>();
        client.Frame += frames.Add;
        client.Handshake(string.Empty);

        // SetEncodings:2,0,count=8,Tight(7) 首选、ZRLE(16) 次选。
        var written = link.Written;
        var tail = written.AsSpan(written.Length - 36);
        Assert.Equal(2, tail[0]);
        Assert.Equal(8, BinaryPrimitives.ReadUInt16BigEndian(tail[2..]));
        Assert.Equal(7, BinaryPrimitives.ReadInt32BigEndian(tail[4..]));
        Assert.Equal(16, BinaryPrimitives.ReadInt32BigEndian(tail[8..]));

        client.ReadFramebufferUpdate();
        var f = frames[0];
        Assert.Equal(32, f.Width);
        Assert.Equal(16, f.Height);
        AssertImage(f.Block, Bgr(32, 16, (_, _, c) => c switch { 0 => 0xC0, 1 => 0x80, _ => 0x00 }));
        client.Dispose();
    }
}