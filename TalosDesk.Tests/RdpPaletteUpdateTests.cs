using System.Buffers.Binary;
using System.Collections.Generic;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 调色板更新(TS_UPDATE_PALETTE / FastPath Palette)与 8bpp 索引位图贴图的逐字节校验:
/// 载荷布局、RGB→BGRA 映射、异常载荷,以及 8bpp 未压缩/交错 RLE 按调色板查色。
/// 和位图解码测试同属一个集合:交错 RLE 的诊断字段是进程级的。
/// </summary>
[Collection("RdpPlanarDecoder 诊断字段")]
public class RdpPaletteUpdateTests
{
    // ---------- 载荷构造 ----------

    private static byte[] BuildPalettePdu(
        (byte R, byte G, byte B)[] entries,
        uint? declaredCount = null,
        ushort updateType = RdpPaletteUpdate.UpdateTypePalette,
        ushort pad = 0)
    {
        var buffer = new byte[8 + entries.Length * 3];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, updateType);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2, 2), pad);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), declaredCount ?? (uint)entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            var at = 8 + i * 3;
            buffer[at] = entries[i].R;
            buffer[at + 1] = entries[i].G;
            buffer[at + 2] = entries[i].B;
        }

        return buffer;
    }

    private static byte[] BuildBitmapPdu(ushort bpp, ushort w, ushort h, ushort flags, byte[] payload)
    {
        var buffer = new byte[4 + 18 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, RdpBitmapUpdate.UpdateTypeBitmap);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2, 2), 1);
        var at = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at, 2), 0);          // left
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at + 2, 2), 0);      // top
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at + 4, 2), (ushort)(w - 1));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at + 6, 2), (ushort)(h - 1));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at + 8, 2), w);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at + 10, 2), h);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at + 12, 2), bpp);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at + 14, 2), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at + 16, 2), (ushort)payload.Length);
        payload.CopyTo(buffer, 22);
        return buffer;
    }

    private static RdpBitmapRect ParseOne(ushort bpp, ushort w, ushort h, ushort flags, byte[] payload) =>
        RdpBitmapUpdate.Parse(BuildBitmapPdu(bpp, w, h, flags, payload))[0];

    private static byte[] WithCdHeader(byte[] body)
    {
        var buffer = new byte[8 + body.Length];
        body.CopyTo(buffer, 8);
        return buffer;
    }

    private static byte[] TwoColorPalette() =>
        RdpPaletteUpdate.Parse(BuildPalettePdu([(0x11, 0x22, 0x33), (0xAA, 0xBB, 0xCC), (0x01, 0x02, 0x03)]));

    // ---------- 调色板更新解析 ----------

    [Fact]
    public void ParseMapsRgbToBgraAndFillsRestOpaqueBlack()
    {
        var palette = RdpPaletteUpdate.Parse(BuildPalettePdu(
            [(0x11, 0x22, 0x33), (0xAA, 0xBB, 0xCC)], pad: 0xABCD));

        Assert.Equal(RdpPaletteUpdate.MaxColors * RdpPaletteUpdate.BytesPerEntry, palette.Length);
        Assert.Equal(new byte[] { 0x33, 0x22, 0x11, 0xFF }, palette[..4]);
        Assert.Equal(new byte[] { 0xCC, 0xBB, 0xAA, 0xFF }, palette[4..8]);

        // 没声明的项是不透明黑。
        Assert.Equal(new byte[] { 0, 0, 0, 0xFF }, palette[8..12]);
        Assert.Equal(new byte[] { 0, 0, 0, 0xFF }, palette[^(4)..]);
    }

    [Fact]
    public void ParseRejectsShortPayload()
    {
        var ex = Assert.Throws<RdpException>(() => RdpPaletteUpdate.Parse([0x02, 0x00, 0x00, 0x00, 0x00]));
        Assert.Contains("至少 8 字节", ex.Message);
    }

    [Fact]
    public void ParseRejectsWrongUpdateType()
    {
        var ex = Assert.Throws<RdpException>(() =>
            RdpPaletteUpdate.Parse(BuildPalettePdu([(1, 2, 3)], updateType: RdpBitmapUpdate.UpdateTypeBitmap)));

        Assert.Contains("UPDATETYPE_PALETTE", ex.Message);
    }

    [Fact]
    public void ParseRejectsTruncatedEntries()
    {
        var pdu = BuildPalettePdu([(1, 2, 3), (4, 5, 6)], declaredCount: 256);

        var ex = Assert.Throws<RdpException>(() => RdpPaletteUpdate.Parse(pdu));
        Assert.Contains("256", ex.Message);
    }

    [Fact]
    public void ParseClampsDeclaredCountTo256()
    {
        var entries = new (byte, byte, byte)[300];
        entries[0] = (0x10, 0x20, 0x30);
        entries[255] = (0x40, 0x50, 0x60);

        var palette = RdpPaletteUpdate.Parse(BuildPalettePdu(entries, declaredCount: 300));

        Assert.Equal(1024, palette.Length);
        Assert.Equal(new byte[] { 0x30, 0x20, 0x10, 0xFF }, palette[..4]);
        Assert.Equal(new byte[] { 0x60, 0x50, 0x40, 0xFF }, palette[(255 * 4)..(255 * 4 + 4)]);
    }

    // ---------- 8bpp 索引位图贴图 ----------

    [Fact]
    public void EightBppUncompressedUsesPaletteByIndex()
    {
        var palette = TwoColorPalette();

        // 4x2 未压缩:每行 4 字节,流里第一行是最底行。
        var rect = ParseOne(8, 4, 2, 0,
        [
            0x00, 0x01, 0x02, 0x00,   // 底行
            0x02, 0x02, 0x01, 0x01,   // 顶行
        ]);

        var frame = new RdpFramebuffer(4, 2);
        frame.Apply(rect, palette);

        Assert.Equal(
        [
            0x03, 0x02, 0x01, 0xFF, 0x03, 0x02, 0x01, 0xFF, 0xCC, 0xBB, 0xAA, 0xFF, 0xCC, 0xBB, 0xAA, 0xFF,
            0x33, 0x22, 0x11, 0xFF, 0xCC, 0xBB, 0xAA, 0xFF, 0x03, 0x02, 0x01, 0xFF, 0x33, 0x22, 0x11, 0xFF,
        ], frame.Pixels);
        Assert.Equal(1, frame.RectCount);
    }

    [Fact]
    public void EightBppRowPaddingIsIgnored()
    {
        var palette = TwoColorPalette();

        // 3x2 未压缩:每行补齐到 4 字节,第 4 字节是填充不算像素。
        var rect = ParseOne(8, 3, 2, 0,
        [
            0x01, 0x01, 0x01, 0xEE,   // 底行 + 填充
            0x00, 0x00, 0x00, 0xEF,   // 顶行 + 填充
        ]);

        var frame = new RdpFramebuffer(3, 2);
        frame.Apply(rect, palette);

        Assert.Equal(
        [
            0x33, 0x22, 0x11, 0xFF, 0x33, 0x22, 0x11, 0xFF, 0x33, 0x22, 0x11, 0xFF,
            0xCC, 0xBB, 0xAA, 0xFF, 0xCC, 0xBB, 0xAA, 0xFF, 0xCC, 0xBB, 0xAA, 0xFF,
        ], frame.Pixels);
    }

    [Fact]
    public void EightBppWithoutPaletteThrows()
    {
        var rect = ParseOne(8, 2, 1, 0, [0x00, 0x00]);

        var frame = new RdpFramebuffer(2, 1);
        var ex = Assert.Throws<RdpException>(() => frame.Apply(rect));
        Assert.Contains("调色板", ex.Message);
    }

    [Fact]
    public void EightBppCompressedRleUsesPalette()
    {
        var palette = TwoColorPalette();

        // 2x1、8bpp 交错 RLE。码 0x3(REGULAR_COLOR_RUN):0x62 → run=2,后面一个索引像素。
        // 非 32bpp 的压缩矩形带 8 字节 TS_CD_HEADER。
        var rect = ParseOne(8, 2, 1, RdpBitmapRect.BitmapCompression,
            WithCdHeader([0x62, 0x01]));

        var frame = new RdpFramebuffer(2, 1);
        frame.Apply(rect, palette);

        Assert.Equal([0xCC, 0xBB, 0xAA, 0xFF, 0xCC, 0xBB, 0xAA, 0xFF], frame.Pixels);
    }

    [Fact]
    public void UnsupportedBppStillThrows()
    {
        var rect = ParseOne(4, 1, 1, 0, new byte[4]);

        var frame = new RdpFramebuffer(1, 1);
        var ex = Assert.Throws<RdpException>(() => frame.Apply(rect));
        Assert.Contains("不支持的位深:4", ex.Message);
    }
}
