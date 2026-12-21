using System;
using System.Collections.Generic;
using System.IO;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// ClearCodec / NSCodec 解码链的回归测试。
///
/// 分两层:
/// 1) 合成用例 —— 自己拼最小流,把三层(残差 / 条带 / 子编码)和缓存语义逐个钉住。
/// 2) 真机用例 —— 吃 artifacts/gfxprobe/cc1/gfxdump 里抓下来的 CLEARCODEC 块。
///    那份抓包不进仓库(artifacts/ 被忽略),不在时直接跳过;要重抓就:
///    rdpcheck 198.51.100.59 3389 administrator - 1024 768 cc1.png 15 gfxdump
///
/// 真机数据里的关键事实(这些数字来自对报文的逐字段核对,写在这里当口径依据):
///   WIRE_TO_SURFACE_1 的 destRect 是 left,top,right,bottom(64,256,128,320 = 64×64);
///   CLEARCODEC 块几乎全是 subcodecId=1(NSCodec),文本条是 residual+bands,
///   字号图标那种小块是纯 bands 且带 GLYPH_INDEX。
/// </summary>
public class RdpClearCodecTests
{
    private const ushort CmdWireToSurface1 = 0x0001;

    [Fact]
    public void ResidualRunsFillWholeRect()
    {
        // 2×2,两条游程各两个像素。
        var blob = Build(0x00, 0, null,
            residual: [1, 2, 3, 2, 4, 5, 6, 2],
            bands: [],
            subcodec: []);

        Assert.True(new RdpClearCodec().TryDecompress(blob, 2, 2, out var bgra, out var note), note);
        Assert.Equal(new byte[] { 1, 2, 3 }, Pixel(bgra, 0));
        Assert.Equal(new byte[] { 1, 2, 3 }, Pixel(bgra, 1));
        Assert.Equal(new byte[] { 4, 5, 6 }, Pixel(bgra, 2));
        Assert.Equal(new byte[] { 4, 5, 6 }, Pixel(bgra, 3));
        Assert.Equal(0xFF, bgra[3]);
    }

    [Fact]
    public void ResidualRunEscapesToSixteenBit()
    {
        // 3×1,游程字段 0xFF → 真长度在下一个 16 位里。
        var blob = Build(0x00, 0, null,
            residual: [9, 8, 7, 0xFF, 3, 0], bands: [], subcodec: []);

        Assert.True(new RdpClearCodec().TryDecompress(blob, 3, 1, out var bgra, out var note), note);
        for (var i = 0; i < 3; i++)
            Assert.Equal(new byte[] { 9, 8, 7 }, Pixel(bgra, i));
    }

    [Fact]
    public void ResidualShortOfPixelsFails()
    {
        var blob = Build(0x00, 0, null, residual: [1, 2, 3, 2], bands: [], subcodec: []);

        Assert.False(new RdpClearCodec().TryDecompress(blob, 2, 2, out _, out var note));
        Assert.Contains("残差只铺了 2/4", note);
    }

    [Fact]
    public void ShortVBarCacheMissThenHitPaintsBothColumns()
    {
        // 2 列 × 3 行:第一列短条缺失(3 个像素),第二列短条命中同一条。
        var pixelColors = new byte[] { 10, 20, 30, 40, 50, 60, 70, 80, 90 };
        var bands = new List<byte>();
        AddUInt16(bands, 0);            // xStart
        AddUInt16(bands, 1);            // xEnd
        AddUInt16(bands, 0);            // yStart
        AddUInt16(bands, 2);            // yEnd
        bands.AddRange([0, 0, 0]);      // 背景色 b,g,r
        AddUInt16(bands, 0x0300);       // 短条缺失:yOn=0,yOff=3
        bands.AddRange(pixelColors);
        AddUInt16(bands, 0x4000);       // 短条命中:index=0
        bands.Add(0);                   // yOn

        var blob = Build(0x00, 0, null, residual: [], bands: bands.ToArray(), subcodec: []);

        Assert.True(new RdpClearCodec().TryDecompress(blob, 2, 3, out var bgra, out var note), note);
        for (var row = 0; row < 3; row++)
        {
            var left = Pixel(bgra, row * 2);
            var right = Pixel(bgra, row * 2 + 1);
            Assert.Equal(left, right);
            Assert.Equal(new[] { pixelColors[row * 3], pixelColors[row * 3 + 1], pixelColors[row * 3 + 2] }, left);
        }
    }

    [Fact]
    public void RawSubcodecBlitsBgr()
    {
        var subcodec = new List<byte>();
        AddUInt16(subcodec, 1);         // xStart
        AddUInt16(subcodec, 0);         // yStart
        AddUInt16(subcodec, 2);         // width
        AddUInt16(subcodec, 1);         // height
        AddUInt32(subcodec, 6);         // bitmapDataByteCount
        subcodec.Add(0x00);             // 裸 BGR
        subcodec.AddRange([0x11, 0x22, 0x33, 0x44, 0x55, 0x66]);

        var blob = Build(0x00, 0, null, residual: [], bands: [], subcodec: subcodec.ToArray());

        Assert.True(new RdpClearCodec().TryDecompress(blob, 3, 1, out var bgra, out var note), note);
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33 }, Pixel(bgra, 1));
        Assert.Equal(new byte[] { 0x44, 0x55, 0x66 }, Pixel(bgra, 2));
    }

    [Fact]
    public void RlexSubcodecRepeatsThenRunsSuite()
    {
        // 2×2,3 色调色板:1 个像素游程 + 3 个像素渐变 = 4 个像素。
        var subcodec = new List<byte>();
        AddUInt16(subcodec, 0);
        AddUInt16(subcodec, 0);
        AddUInt16(subcodec, 2);
        AddUInt16(subcodec, 2);

        var body = new List<byte> { 3 };                          // paletteCount
        body.AddRange([0, 0, 0]);                                 // 黑
        body.AddRange([0xFF, 0xFF, 0xFF]);                        // 白
        body.AddRange([0x00, 0x00, 0xFF]);                        // 红
        body.AddRange([(2 << 2) | 2, 1]);                         // suiteDepth=2 stopIndex=2,游程 1
        AddUInt32(subcodec, (uint)body.Count);
        subcodec.Add(0x02);                                       // RLEX
        subcodec.AddRange(body);

        var blob = Build(0x00, 0, null, residual: [], bands: [], subcodec: subcodec.ToArray());

        Assert.True(new RdpClearCodec().TryDecompress(blob, 2, 2, out var bgra, out var note), note);
        Assert.Equal(new byte[] { 0, 0, 0 }, Pixel(bgra, 0));
        Assert.Equal(new byte[] { 0, 0, 0 }, Pixel(bgra, 1));
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF }, Pixel(bgra, 2));
        Assert.Equal(new byte[] { 0x00, 0x00, 0xFF }, Pixel(bgra, 3));
    }

    [Fact]
    public void GlyphIndexStoresBitmapAndHitReusesIt()
    {
        var codec = new RdpClearCodec();

        var stored = Build(0x01, 0, 7, residual: [11, 22, 33, 2], bands: [], subcodec: []);
        Assert.True(codec.TryDecompress(stored, 2, 1, out var first, out var note), note);

        // 命中块只有 flags/seq/glyphIndex,没有组合负载。
        var hit = Build(0x03, 1, 7, residual: [], bands: [], subcodec: []);
        Assert.True(codec.TryDecompress(hit, 2, 1, out var second, out note), note);

        Assert.Equal(1, codec.GlyphHits);
        Assert.Equal(Pixel(first, 0), Pixel(second, 0));
        Assert.Equal(new byte[] { 11, 22, 33 }, Pixel(second, 0));
    }

    /// <summary>
    /// 命中块的目标矩形比字形块小时也要命中(FreeRDP 判据:nWidth*nHeight &lt;= count)。
    /// 真机日志里 2x1 / 1x10 / 1x20 的命中块就是这种形状:flags=0x03 后面直接没有字节,
    /// 旧判据要求 glyph.Width == width,于是掉去解组合负载头,报「组合负载头被截断(还剩 0 字节)」把块丢掉。
    /// </summary>
    [Fact]
    public void GlyphHitAllowsSmallerTargetRect()
    {
        var codec = new RdpClearCodec();

        // 4×2 字形,8 个像素颜色依次递增,各占一个游程。
        var residual = new List<byte>();
        for (var i = 0; i < 8; i++)
            residual.AddRange([(byte)(i * 3 + 1), (byte)(i * 3 + 2), (byte)(i * 3 + 3), 1]);

        var stored = Build(0x01, 0, 9, residual.ToArray(), bands: [], subcodec: []);
        Assert.True(codec.TryDecompress(stored, 4, 2, out _, out var note), note);

        // 真实命中块:flags(0x03) + seq + glyphIndex,后面一个字节都没有。
        var hit = new byte[] { 0x03, 1, 9, 0 };
        Assert.True(codec.TryDecompress(hit, 2, 1, out var bgra, out note), note);

        Assert.Equal(1, codec.GlyphHits);
        Assert.Equal(8, bgra.Length);
        Assert.Equal(new byte[] { 1, 2, 3 }, Pixel(bgra, 0));
        Assert.Equal(new byte[] { 4, 5, 6 }, Pixel(bgra, 1));
    }

    [Fact]
    public void CacheResetOnlyRewindsVBars()
    {
        var codec = new RdpClearCodec();

        // 先让一个短条进环(游标从 0 走到 1)。
        var miss = new List<byte>();
        AddUInt16(miss, 0);
        AddUInt16(miss, 0);
        AddUInt16(miss, 0);
        AddUInt16(miss, 0);
        miss.AddRange([1, 2, 3]);
        AddUInt16(miss, 0x0100);        // yOn=0,yOff=1
        miss.AddRange([0xAA, 0xBB, 0xCC]);

        Assert.True(codec.TryDecompress(
            Build(0x00, 0, null, residual: [], bands: miss.ToArray(), subcodec: []), 1, 1, out _, out var note), note);

        // RESET 之后仍按 index 0 取,像素还在(规范只归零游标)。
        var hit = new List<byte>();
        AddUInt16(hit, 0);
        AddUInt16(hit, 0);
        AddUInt16(hit, 0);
        AddUInt16(hit, 0);
        hit.AddRange([1, 2, 3]);
        AddUInt16(hit, 0x8000);         // 完整条带命中 index 0

        Assert.True(codec.TryDecompress(
            Build(0x04, 1, null, residual: [], bands: hit.ToArray(), subcodec: []), 1, 1, out var bgra, out note), note);
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC }, Pixel(bgra, 0));
    }

    /// <summary>
    /// 真机 1×1 字形块(msg-0040):flags=0x01 glyphIndex=2,只有 16 字节点带,
    /// 短条缺失 1 个像素 (b=0x22,g=0xB6,r=0xF7)。
    /// </summary>
    [Fact]
    public void RealGlyphBlockOnePixel()
    {
        var blob = Convert.FromHexString(
            "010802000000000010000000000000000000000000000000000000000122B6F7");

        Assert.True(new RdpClearCodec().TryDecompress(blob, 1, 1, out var bgra, out var note), note);
        Assert.Equal(new byte[] { 0x22, 0xB6, 0xF7 }, Pixel(bgra, 0));
    }

    /// <summary>真机截图msg-0010:14×10 的字形块,80/459 字节点带,GLYPH_INDEX。</summary>
    [Fact]
    public void RealGlyphBlockStoresUnderIndex()
    {
        var dump = FindDumpDirectory();
        if (dump is null)
            return;

        var codec = new RdpClearCodec();
        var file = Path.Combine(dump, "msg-0010.bin");
        if (!File.Exists(file))
            return;

        var blobs = ClearBlobs(File.ReadAllBytes(file));
        Assert.Single(blobs);
        Assert.True(codec.TryDecompress(blobs[0], 14, 10, out var bgra, out var note), note);
        Assert.Equal(140 * 4, bgra.Length);
    }

    [Fact]
    public void EveryDumpedClearBlockDecodes()
    {
        var dump = FindDumpDirectory();
        if (dump is null)
            return;

        var codec = new RdpClearCodec();
        var blocks = 0;
        var failures = new List<string>();

        foreach (var file in Directory.GetFiles(dump, "msg-*.bin"))
        {
            var plain = File.ReadAllBytes(file);
            var offset = 0;

            while (offset + RdpGfxWire.HeaderSize <= plain.Length)
            {
                var cmd = (ushort)(plain[offset] | (plain[offset + 1] << 8));
                var length = (int)BitConverter.ToUInt32(plain, offset + 4);
                if (length < RdpGfxWire.HeaderSize || offset + length > plain.Length)
                    break;

                if (cmd == CmdWireToSurface1 && length >= 25 &&
                    (ushort)(plain[offset + 10] | (plain[offset + 11] << 8)) == RdpGfxWire.CodecClearCodec)
                {
                    var left = BitConverter.ToUInt16(plain, offset + 13);
                    var top = BitConverter.ToUInt16(plain, offset + 15);
                    var right = BitConverter.ToUInt16(plain, offset + 17);
                    var bottom = BitConverter.ToUInt16(plain, offset + 19);
                    var dataLength = (int)BitConverter.ToUInt32(plain, offset + 21);

                    blocks++;
                    var blob = plain.AsSpan(offset + 25, dataLength);
                    if (!codec.TryDecompress(
                            blob, right - left, bottom - top, out _, out var note))
                        failures.Add($"{Path.GetFileName(file)} {right - left}x{bottom - top}@{left},{top}: {note}");
                }

                offset += length;
            }
        }

        if (blocks == 0)
            return;

        Assert.True(failures.Count == 0, string.Join("; ", failures));
        Assert.True(blocks >= 5, $"只找到 {blocks} 块,抓包可能不完整");
        Assert.Equal(0, codec.SequenceGaps);
    }

    [Fact]
    public void NscRawPlanesComposeYCoCg()
    {
        // 1×1 四平面原样(planeByteCount 不小于原尺寸即走原样分支)。
        var nsc = new List<byte>();
        AddUInt32(nsc, 1);
        AddUInt32(nsc, 1);
        AddUInt32(nsc, 1);
        AddUInt32(nsc, 1);
        nsc.Add(1);                     // colorLossLevel
        nsc.Add(0);                     // 不抽样
        nsc.AddRange([0, 0]);           // reserved
        nsc.AddRange([100, 10, 5, 0xFF]);// Y, Co, Cg, A

        var bgra = new byte[4];
        Assert.True(new RdpNscCodec().TryDecompress(nsc.ToArray(), 1, 1, bgra, out var note), note);
        Assert.Equal(new byte[] { 85, 105, 105, 0xFF }, bgra);
    }

    [Fact]
    public void NscRlePlaneDecodesRunsAndEmptyPlanes()
    {
        // 4×2:Y 用一条 RLE 游程铺满 8 个 0x40;Co/Cg 一个字节都没有(整平面 0xFF → -1);A 原样。
        var nsc = new List<byte>();
        AddUInt32(nsc, 3);              // Y: 3 字节 RLE
        AddUInt32(nsc, 0);              // Co: 空 = 全 0xFF
        AddUInt32(nsc, 0);              // Cg: 空
        AddUInt32(nsc, 8);              // A: 原样
        nsc.Add(1);
        nsc.Add(0);
        nsc.AddRange([0, 0]);
        nsc.AddRange([0x40, 0x40, 0x06]);
        nsc.AddRange([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);

        var bgra = new byte[4 * 2 * 4];
        Assert.True(new RdpNscCodec().TryDecompress(nsc.ToArray(), 4, 2, bgra, out var note), note);

        // r = 64 + (-1) - (-1) = 64、g = 64 - 1 = 63、b = 64 + 1 + 1 = 66
        Assert.Equal(new byte[] { 66, 63, 64, 0xFF }, bgra[..4]);
        Assert.Equal(new byte[] { 66, 63, 64, 0xFF }, bgra[^4..]);
    }

    [Fact]
    public void SurfaceDecodeKeepsUncoveredPixels()
    {
        // 4×4 表面预先铺成哨兵色;ClearCodec 只覆盖 (1,1) 起 2×2 里的一个 1×1 子块。
        var surface = new byte[4 * 4 * 4];
        for (var i = 0; i < surface.Length; i += 4)
        {
            surface[i] = 7;
            surface[i + 1] = 7;
            surface[i + 2] = 7;
            surface[i + 3] = 0xFF;
        }

        var subcodec = new List<byte>();
        AddUInt16(subcodec, 0);          // xStart(相对 ClearCodec 矩形)
        AddUInt16(subcodec, 0);
        AddUInt16(subcodec, 1);
        AddUInt16(subcodec, 1);
        AddUInt32(subcodec, 3);
        subcodec.Add(0x00);
        subcodec.AddRange([1, 2, 3]);

        var blob = Build(0x00, 0, null, residual: [], bands: [], subcodec: subcodec.ToArray());

        Assert.True(new RdpClearCodec().TryDecompress(
            blob, surface, 4, 4, 1, 1, 2, 2, out var note), note);

        Assert.Equal(new byte[] { 1, 2, 3 }, PixelAt(surface, 4, 1, 1));
        Assert.Equal(new byte[] { 7, 7, 7 }, PixelAt(surface, 4, 2, 2)); // 块内未覆盖:保持原样
        Assert.Equal(new byte[] { 7, 7, 7 }, PixelAt(surface, 4, 3, 3)); // 矩形外:保持原样
    }

    [Fact]
    public void GlyphStoresWholeTargetRectFromSurface()
    {
        // 表面先铺哨兵 9;2×2 字形块只解一个 1×1 子块,回存进字形槽的应是整个 2×2
        // (覆盖到的位置是 {1,2,3},没覆盖的位置是表面原样 {9,9,9})。
        var surface = new byte[8 * 8 * 4];
        for (var i = 0; i < surface.Length; i += 4)
        {
            surface[i] = 9;
            surface[i + 1] = 9;
            surface[i + 2] = 9;
            surface[i + 3] = 0xFF;
        }

        var subcodec = new List<byte>();
        AddUInt16(subcodec, 0);
        AddUInt16(subcodec, 0);
        AddUInt16(subcodec, 1);
        AddUInt16(subcodec, 1);
        AddUInt32(subcodec, 3);
        subcodec.Add(0x00);
        subcodec.AddRange([1, 2, 3]);

        var codec = new RdpClearCodec();
        var stored = Build(0x01, 0, 5, residual: [], bands: [], subcodec: subcodec.ToArray());
        Assert.True(codec.TryDecompress(stored, surface, 8, 8, 2, 2, 2, 2, out var note), note);

        // 命中块:把字形贴到 (5,5),目标 2×2。第一个像素是解出来的 {1,2,3},第二个是保存时的 {9,9,9}。
        var hit = Build(0x03, 1, 5, residual: [], bands: [], subcodec: []);
        Assert.True(codec.TryDecompress(hit, surface, 8, 8, 5, 5, 2, 2, out note), note);

        Assert.Equal(1, codec.GlyphHits);
        Assert.Equal(new byte[] { 1, 2, 3 }, PixelAt(surface, 8, 5, 5));
        Assert.Equal(new byte[] { 9, 9, 9 }, PixelAt(surface, 8, 6, 5));
        Assert.Equal(new byte[] { 9, 9, 9 }, PixelAt(surface, 8, 5, 6));
    }

    [Fact]
    public void GlyphHitWithoutIndexFails()
    {
        // flags=0x02(HIT 不带 INDEX)按 FreeRDP 判非法字形标志,不能当普通负载去解。
        var blob = Build(0x02, 0, null, residual: [1, 2, 3, 1], bands: [], subcodec: []);

        Assert.False(new RdpClearCodec().TryDecompress(blob, 1, 1, out _, out var note));
        Assert.Contains("非法字形标志", note);
    }

    [Fact]
    public void GlyphIndexOutOfRangeFails()
    {
        var blob = Build(0x01, 0, 4000, residual: [1, 2, 3, 1], bands: [], subcodec: []);

        Assert.False(new RdpClearCodec().TryDecompress(blob, 1, 1, out _, out var note));
        Assert.Contains("glyphIndex 4000", note);
    }

    [Fact]
    public void SequenceGapFailsBlockWithoutAdvancing()
    {
        var codec = new RdpClearCodec();
        Assert.True(codec.TryDecompress(
            Build(0x00, 0, null, residual: [1, 2, 3, 1], bands: [], subcodec: []),
            1, 1, out _, out var note), note);

        // 预期 seq=1,来了 5 → 整块失败,且预期值不前进。
        Assert.False(codec.TryDecompress(
            Build(0x00, 5, null, residual: [1, 2, 3, 1], bands: [], subcodec: []),
            1, 1, out _, out note));
        Assert.Contains("seq 不连续", note);
        Assert.Equal(1, codec.SequenceGaps);

        // 下一块回到 1 → 正常解出。
        Assert.True(codec.TryDecompress(
            Build(0x00, 1, null, residual: [4, 5, 6, 1], bands: [], subcodec: []),
            1, 1, out var bgra, out note), note);
        Assert.Equal(new byte[] { 4, 5, 6 }, Pixel(bgra, 0));
    }

    private static byte[] PixelAt(byte[] bgra, int stride, int x, int y)
    {
        var at = (y * stride + x) * 4;
        return [bgra[at], bgra[at + 1], bgra[at + 2]];
    }

    private static byte[] Build(
        byte flags, byte sequence, ushort? glyph, byte[] residual, byte[] bands, byte[] subcodec)
    {
        var blob = new List<byte> { flags, sequence };
        if (glyph is { } index)
        {
            blob.Add((byte)index);
            blob.Add((byte)(index >> 8));
        }

        AddUInt32(blob, (uint)residual.Length);
        AddUInt32(blob, (uint)bands.Length);
        AddUInt32(blob, (uint)subcodec.Length);
        blob.AddRange(residual);
        blob.AddRange(bands);
        blob.AddRange(subcodec);
        return blob.ToArray();
    }

    /// <summary>从一个报文里按命令长度走一遍,取出所有 CLEARCODEC 块(只认 PDU_1)。</summary>
    private static List<byte[]> ClearBlobs(byte[] plain)
    {
        var result = new List<byte[]>();
        var offset = 0;

        while (offset + RdpGfxWire.HeaderSize <= plain.Length)
        {
            var cmd = (ushort)(plain[offset] | (plain[offset + 1] << 8));
            var length = (int)BitConverter.ToUInt32(plain, offset + 4);
            if (length < RdpGfxWire.HeaderSize || offset + length > plain.Length)
                break;

            if (cmd == CmdWireToSurface1 && length >= 25 &&
                (ushort)(plain[offset + 10] | (plain[offset + 11] << 8)) == RdpGfxWire.CodecClearCodec)
            {
                var dataLength = (int)BitConverter.ToUInt32(plain, offset + 21);
                result.Add(plain.AsSpan(offset + 25, dataLength).ToArray());
            }

            offset += length;
        }

        return result;
    }

    private static byte[] Pixel(byte[] bgra, int index) =>
        [bgra[index * 4], bgra[index * 4 + 1], bgra[index * 4 + 2]];

    private static void AddUInt16(List<byte> target, int value)
    {
        target.Add((byte)value);
        target.Add((byte)(value >> 8));
    }

    private static void AddUInt32(List<byte> target, uint value)
    {
        target.Add((byte)value);
        target.Add((byte)(value >> 8));
        target.Add((byte)(value >> 16));
        target.Add((byte)(value >> 24));
    }

    private static string? FindDumpDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TalosDesk.csproj")))
            {
                var dump = Path.Combine(dir.FullName, "artifacts", "gfxprobe", "cc1", "gfxdump");
                return Directory.Exists(dump) ? dump : null;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
