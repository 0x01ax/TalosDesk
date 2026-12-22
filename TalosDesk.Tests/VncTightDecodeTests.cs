using System.Buffers.Binary;
using System.IO;
using SkiaSharp;
using TalosDesk.Ssh;
using TalosDesk.Vnc;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Tight 解码的几条协议规矩,用脚本流钉死:
///   0. control 低半字节是流复位标志,bit5-4 选流,bit6 是 filter 标志,
///      bit7=1 时高半字节 0x8=Fill、0x9=JPEG;
///   1. Basic 数据不足 12 字节时不压缩、也没有长度前缀 —— 裸读;
///   2. 四条 zlib 流跨矩形持久,只有复位标志才重建;
///   3. Palette ≤2 色按位打包且每行补齐到字节;
///   4. Gradient 存的是与「左+上-左上」预测值的差,要逐像素逆变换;
///   5. compact length 是 1~3 字节的 7 位续标编码。
/// 压缩侧用 SshDeflater 造数据 —— 它和真实服务端一样是连续流 + SYNC_FLUSH,
/// 正好顺带验证「解码器的常驻流能吃下另一条常驻流的分段输出」。
/// </summary>
public class VncTightDecodeTests
{
    private static VncReader Reader(byte[] script) => new(new MemoryStream(script));

    /// <summary>compact length:低 7 位有效,最高位续标,第三字节全 8 位。</summary>
    private static void CompactLength(List<byte> sink, int length)
    {
        sink.Add((byte)((length & 0x7F) | (length >= 0x80 ? 0x80 : 0)));
        if (length >= 0x80)
        {
            sink.Add((byte)(((length >> 7) & 0x7F) | (length >= 0x4000 ? 0x80 : 0)));
            if (length >= 0x4000)
                sink.Add((byte)(length >> 14));
        }
    }

    private static void Compressed(List<byte> sink, SshDeflater deflater, byte[] plain)
    {
        var compressed = deflater.Compress(plain);
        CompactLength(sink, compressed.Length);
        sink.AddRange(compressed);
    }

    /// <summary>造一幅 TPIXEL(R,G,B 顺序)图,channel(x,y,c) 给通道值。</summary>
    private static byte[] Rgb(int w, int h, Func<int, int, int, byte> channel)
    {
        var data = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                for (var c = 0; c < 3; c++)
                    data[(y * w + x) * 3 + c] = channel(x, y, c);
        return data;
    }

    private static void AssertImage(byte[] bgra, byte[] rgb)
    {
        Assert.Equal(rgb.Length / 3 * 4, bgra.Length);
        for (var p = 0; p < rgb.Length / 3; p++)
        {
            Assert.Equal(rgb[p * 3 + 2], bgra[p * 4]);
            Assert.Equal(rgb[p * 3 + 1], bgra[p * 4 + 1]);
            Assert.Equal(rgb[p * 3], bgra[p * 4 + 2]);
            Assert.Equal(0xFF, bgra[p * 4 + 3]);
        }
    }

    [Fact]
    public void FillPaintsWholeRect()
    {
        // ctl 0x80 + 一个 TPIXEL(R=0x12,G=0x34,B=0x56)。
        var script = new List<byte> { 0x80, 0x12, 0x34, 0x56 };
        using var tight = new VncTightDecoder();
        var block = tight.Read(Reader(script.ToArray()), 3, 2);
        AssertImage(block, Rgb(3, 2, (_, _, c) => c switch { 0 => 0x12, 1 => 0x34, _ => 0x56 }));
    }

    [Fact]
    public void TightVncFillRectsStayAlignedAcrossWholeFirstUpdate()
    {
        // 192.0.2.10 的 VNC 服务端首个更新是 13×15=195 个 128×64 Fill。
        // 每个矩形恰好 16 字节;0x80 若被误当成 Basic,第二块起就会错位。
        var script = new List<byte> { 0, 0, 0, 195 };
        for (var row = 0; row < 15; row++)
        {
            for (var col = 0; col < 13; col++)
            {
                var x = col * 128;
                var y = row * 64;
                script.AddRange(new byte[]
                {
                    (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y,
                    0, 128, 0, 64, 0, 0, 0, 7,
                    0x80, 0, 0, 0,
                });
            }
        }

        var expected = new byte[128 * 64 * 4];
        for (var i = 3; i < expected.Length; i += 4)
            expected[i] = 0xFF;

        using var tight = new VncTightDecoder();
        var stream = new MemoryStream(script.ToArray());
        var reader = new VncReader(stream);
        Assert.Equal(0, reader.U8()); // message type
        Assert.Equal(0, reader.U8()); // padding
        Assert.Equal(195, reader.U16());
        for (var row = 0; row < 15; row++)
        {
            for (var col = 0; col < 13; col++)
            {
                Assert.Equal(col * 128, reader.U16());
                Assert.Equal(row * 64, reader.U16());
                Assert.Equal(128, reader.U16());
                Assert.Equal(64, reader.U16());
                Assert.Equal(7, reader.S32());
                Assert.Equal(expected, tight.Read(reader, 128, 64));
            }
        }
        Assert.Equal(script.Count, (int)stream.Position);
    }

    [Fact]
    public void CopyUnder12BytesIsRawWithoutLengthPrefix()
    {
        // 2x1 = 6 字节 < 12:没有 compact length,直接裸像素。
        var rgb = new byte[] { 10, 20, 30, 200, 100, 50 };
        var script = new List<byte> { 0x00 };
        script.AddRange(rgb);
        using var tight = new VncTightDecoder();
        AssertImage(tight.Read(Reader(script.ToArray()), 2, 1), rgb);
    }

    [Fact]
    public void CopyCompressedRoundTrips()
    {
        var rgb = Rgb(8, 4, (x, y, c) => (byte)(x * 20 + y * 7 + c * 60));
        var script = new List<byte> { 0x00 }; // stream 0,无 filter
        using (var deflater = new SshDeflater())
            Compressed(script, deflater, rgb);
        using var tight = new VncTightDecoder();
        AssertImage(tight.Read(Reader(script.ToArray()), 8, 4), rgb);
    }

    [Fact]
    public void ZlibStreamPersistsAcrossRects()
    {
        // 同一条 deflate 流压两个矩形:第二段依赖第一段的窗口,
        // 解码器要是每矩形重建流,第二段就解不开。
        var first = Rgb(8, 4, (x, y, c) => (byte)(x * 20 + y * 7 + c * 60));
        var second = Rgb(8, 4, (x, y, c) => (byte)(x * 20 + y * 7 + c * 60 + 1));
        var script = new List<byte> { 0x00 };
        using (var deflater = new SshDeflater())
        {
            Compressed(script, deflater, first);
            script.Add(0x00); // 第二个矩形,仍走 stream 0,不复位
            Compressed(script, deflater, second);
        }

        using var tight = new VncTightDecoder();
        var reader = Reader(script.ToArray());
        AssertImage(tight.Read(reader, 8, 4), first);
        AssertImage(tight.Read(reader, 8, 4), second);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ResetFlagRebuildsStream(int streamId)
    {
        var first = Rgb(8, 4, (x, _, c) => (byte)(x * 25 + c * 80));
        var second = Rgb(8, 4, (x, y, c) => (byte)(y * 30 + x + c * 40));
        var script = new List<byte> { (byte)(streamId << 4) };
        using (var a = new SshDeflater())
            Compressed(script, a, first);
        // 低半字节的第 streamId 位复位对应流,高半字节仍选流。
        script.Add((byte)((streamId << 4) | (1 << streamId)));
        using (var b = new SshDeflater())
            Compressed(script, b, second);

        using var tight = new VncTightDecoder();
        var reader = Reader(script.ToArray());
        AssertImage(tight.Read(reader, 8, 4), first);
        AssertImage(tight.Read(reader, 8, 4), second);
    }

    [Fact]
    public void PaletteTwoColorsPacksBitsWithRowPadding()
    {
        // 9x2、两色:每行 ceil(9/8)=2 字节,数据共 4 字节 < 12 → 裸读。
        // 行 0 = 101010101,行 1 = 010101010。
        var script = new List<byte>
        {
            0x40,       // filter 标志,stream 0
            1,          // filter id = Palette
            1,          // numColors-1 = 1 → 两色
            0, 0, 0,    // 色 0:黑
            255, 255, 255, // 色 1:白
            0xAA, 0x80, // 行 0(末字节低位是补齐,不算像素)
            0x55, 0x00, // 行 1
        };
        using var tight = new VncTightDecoder();
        var block = tight.Read(Reader(script.ToArray()), 9, 2);
        AssertImage(block, Rgb(9, 2, (x, y, _) => (byte)(((x + y) % 2 == 0 ? 1 : 0) * 255)));
    }

    [Fact]
    public void PaletteIndexedCompressedRoundTrips()
    {
        // 3 色 → 一像素一字节;4x4=16 字节 ≥ 12 → 压缩。走 stream 1 验证流号选择。
        var palette = new byte[] { 10, 20, 30, 200, 100, 50, 7, 8, 9 };
        var indices = new byte[16];
        for (var y = 0; y < 4; y++)
            for (var x = 0; x < 4; x++)
                indices[y * 4 + x] = (byte)((x + y) % 3);

        var script = new List<byte> { 0x50, 1, 2 }; // stream 1 + filter 标志,Palette,3 色
        script.AddRange(palette);
        using (var deflater = new SshDeflater())
            Compressed(script, deflater, indices);

        using var tight = new VncTightDecoder();
        var block = tight.Read(Reader(script.ToArray()), 4, 4);
        AssertImage(block, Rgb(4, 4, (x, y, c) => palette[((x + y) % 3) * 3 + c]));
    }

    [Fact]
    public void PaletteIndexOutOfRangeThrows()
    {
        var indices = new byte[16]; // 全 0,只有最后一个 = 3,越界(只有 3 色)
        indices[15] = 3;
        var script = new List<byte> { 0x40, 1, 2, 0, 0, 0, 1, 1, 1, 2, 2, 2 };
        using (var deflater = new SshDeflater())
            Compressed(script, deflater, indices);
        using var tight = new VncTightDecoder();
        Assert.Throws<VncException>(() => tight.Read(Reader(script.ToArray()), 4, 4));
    }

    [Fact]
    public void GradientUndoMatchesOriginal()
    {
        // 陡峭变化的图,逼出预测值的 0/255 钳位与差值的模 256 回绕。
        var rgb = Rgb(5, 4, (x, y, c) => c switch
        {
            0 => (byte)(x * 53 + y * 97),
            1 => (byte)(255 - x * 40),
            _ => (byte)(y * 61),
        });
        var deltas = GradientDeltas(rgb, 5, 4);
        var script = new List<byte> { 0x60, 2 }; // stream 2 + filter 标志,Gradient
        using (var deflater = new SshDeflater())
            Compressed(script, deflater, deltas);
        using var tight = new VncTightDecoder();
        AssertImage(tight.Read(Reader(script.ToArray()), 5, 4), rgb);
    }

    /// <summary>编码侧的正变换:差 = (真值 - clamp(左+上-左上)) mod 256。</summary>
    private static byte[] GradientDeltas(byte[] rgb, int w, int h)
    {
        var deltas = new byte[rgb.Length];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 3;
                for (var c = 0; c < 3; c++)
                {
                    var left = x > 0 ? rgb[i - 3 + c] : 0;
                    var up = y > 0 ? rgb[i - w * 3 + c] : 0;
                    var upLeft = x > 0 && y > 0 ? rgb[i - w * 3 - 3 + c] : 0;
                    var predicted = Math.Clamp(left + up - upLeft, 0, 255);
                    deltas[i + c] = (byte)((rgb[i + c] - predicted) & 0xFF);
                }
            }
        }
        return deltas;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(127)]   // 一字节上限
    [InlineData(128)]   // 两字节起点
    [InlineData(16383)] // 两字节上限
    [InlineData(16384)] // 三字节起点
    [InlineData(1000000)]
    public void CompactLengthBoundaries(int length)
    {
        var script = new List<byte>();
        CompactLength(script, length);
        var stream = new MemoryStream(script.ToArray());
        Assert.Equal(length, VncTightDecoder.ReadCompactLength(new VncReader(stream)));
        Assert.Equal(script.Count, (int)stream.Position); // 不许多吃字节
    }

    [Fact]
    public void JpegSolidColorDecodesWithinTolerance()
    {
        // 用 Skia 的 JPEG 编码器造真码流(纯色块对压缩损失最不敏感,±3 足够)。
        const int w = 16, h = 16;
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 50;      // B
            bgra[i + 1] = 100; // G
            bgra[i + 2] = 200; // R
            bgra[i + 3] = 255;
        }
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        System.Runtime.InteropServices.Marshal.Copy(bgra, 0, bitmap.GetPixels(), bgra.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 100);
        var jpeg = encoded.ToArray();

        var script = new List<byte> { 0x90 };
        CompactLength(script, jpeg.Length);
        script.AddRange(jpeg);

        using var tight = new VncTightDecoder();
        var block = tight.Read(Reader(script.ToArray()), w, h);
        Assert.Equal(bgra.Length, block.Length);
        for (var i = 0; i < block.Length; i += 4)
        {
            Assert.True(Math.Abs(block[i] - 50) <= 3, $"B 偏差过大: {block[i]}");
            Assert.True(Math.Abs(block[i + 1] - 100) <= 3, $"G 偏差过大: {block[i + 1]}");
            Assert.True(Math.Abs(block[i + 2] - 200) <= 3, $"R 偏差过大: {block[i + 2]}");
            Assert.Equal(0xFF, block[i + 3]);
        }
    }

    [Fact]
    public void UnknownCompressionTypeThrows()
    {
        using var tight = new VncTightDecoder();
        Assert.Throws<VncException>(() => tight.Read(Reader(new byte[] { 0xA0 }), 4, 4));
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
    public void TightIsPreferredAndRectFlowsThroughClient()
    {
        var s = new List<byte>();
        s.AddRange(System.Text.Encoding.ASCII.GetBytes("RFB 003.008\n"));
        s.Add(1); // 一种安全类型
        s.Add(1); // None
        s.AddRange(new byte[] { 0, 0, 0, 0 }); // SecurityResult OK
        s.AddRange(new byte[] { 0, 32, 0, 16 }); // 32x16
        s.AddRange(new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
        s.AddRange(new byte[] { 0, 0, 0, 0 }); // 名字长度 0

        // 一条更新:整幅 Tight Fill(青色 R=0,G=0x80,B=0xC0)。
        s.Add(0); // padding
        s.AddRange(new byte[] { 0, 1 }); // 一个矩形
        s.AddRange(new byte[] { 0, 0, 0, 0, 0, 32, 0, 16 });
        s.AddRange(new byte[] { 0, 0, 0, 7 }); // Tight
        s.AddRange(new byte[] { 0x80, 0x00, 0x80, 0xC0 });

        var link = new SplitStream(s.ToArray());
        var client = new VncClient(link, _ => { });
        var frames = new List<TalosDesk.Remote.RemoteFrame>();
        client.Frame += frames.Add;
        client.Handshake(string.Empty);

        // SetEncodings 是握手的最后一条消息:2,0,count=8,首选 Tight(7)、次选 ZRLE(16)。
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
        AssertImage(f.Block, Rgb(32, 16, (_, _, c) => c switch { 0 => 0x00, 1 => 0x80, _ => 0xC0 }));
        client.Dispose();
    }
}
