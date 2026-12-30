using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 位图解码的 golden 测试:RDP 位图更新的解析(TS_BITMAP_DATA)、未压缩像素的行序与位扩展、
/// 交错 RLE、RDP 6.0 平面编码。
///
/// 这三层以前零单测,而它们正是「画面糊/上下颠倒/一条彩色条纹」这类问题的发生地 ——
/// 每个用例的期望值都是手工从码流推出来的,不是照抄当前实现的输出。
///
/// 【和 RdpGfxPlanarTests 同属一个集合】<see cref="RdpPlanarDecoder"/> 的诊断字段是进程级的,
/// 两个类并行跑会互相覆盖,于是断言拿到别人的数字 —— 见那边的说明。
/// </summary>
[Collection("RdpPlanarDecoder 诊断字段")]
public class RdpBitmapDecodeTests
{
    [Fact]
    public void DestinationCropDoesNotOverwriteOrInitializePixelsOutsideItsBounds()
    {
        var frame = new RdpFramebuffer(4, 3);
        var pixels = Enumerable.Repeat((byte)0x88, 4 * 3 * 4).ToArray();
        frame.Apply(new RdpBitmapRect
        {
            DestRight = 1, DestBottom = 1, Width = 4, Height = 3, BitsPerPixel = 32, Data = pixels
        });
        Assert.Equal(0x88, frame.Pixels[0]);
        Assert.Equal(0, frame.Pixels[2 * 4]); // 源行 padding 不能越过目标右边界。
        Assert.Equal(0, frame.Pixels[2 * 4 * 4]); // 源高度也不能越过目标下边界。
        Assert.False(frame.CompleteImage);
    }

    [Fact]
    public void OversizedFramebufferAndBitmapAreRejectedBeforeAllocation()
    {
        Assert.Throws<RdpException>(() => new RdpFramebuffer(65535, 65535));
        var frame = new RdpFramebuffer(4, 4);
        Assert.Throws<RdpException>(() => frame.Apply(new RdpBitmapRect
        { Width = 65535, Height = 65535, DestRight = 65534, DestBottom = 65534, BitsPerPixel = 32, Data = [] }));
        Assert.False(frame.CompleteImage);
    }

    [Fact]
    public void DemandActiveCapabilityCountDoesNotReadSessionIdAndTruncationFailsClosed()
    {
        byte[] Demand(ushort length, ushort count, byte[] payload) => new RdpWriter()
            .UInt16(18 + payload.Length).UInt16(0x11).UInt16(1003).UInt32(2)
            .UInt16(0).UInt16(length).UInt16(count).UInt16(0).Raw(payload).ToArray();
        var info = RdpCapabilities.ParseDemandActive(Demand(4, 0, [2, 0, 255, 127]));
        Assert.Empty(info.CapabilityTypes);
        Assert.Throws<RdpException>(() => RdpCapabilities.ParseDemandActive(Demand(8, 1, [2, 0, 28, 0])));
    }

    // ---------- PDU 构造 ----------

    private readonly record struct Rect(
        ushort Left, ushort Top, ushort Right, ushort Bottom,
        ushort Width, ushort Height, ushort Bpp, ushort Flags, byte[] Payload);

    private static byte[] BuildPdu(params Rect[] rects)
    {
        var body = new List<byte>();
        U16(body, RdpBitmapUpdate.UpdateTypeBitmap);
        U16(body, (ushort)rects.Length);
        foreach (var r in rects)
        {
            U16(body, r.Left);
            U16(body, r.Top);
            U16(body, r.Right);
            U16(body, r.Bottom);
            U16(body, r.Width);
            U16(body, r.Height);
            U16(body, r.Bpp);
            U16(body, r.Flags);
            U16(body, (ushort)r.Payload.Length);
            body.AddRange(r.Payload);
        }

        return [.. body];
    }

    private static void U16(List<byte> sink, ushort value)
    {
        sink.Add((byte)value);
        sink.Add((byte)(value >> 8));
    }

    private static RdpBitmapRect ParseOne(ushort bpp, ushort w, ushort h, ushort flags, byte[] payload) =>
        RdpBitmapUpdate
            .Parse(BuildPdu(new Rect(0, 0, (ushort)(w - 1), (ushort)(h - 1), w, h, bpp, flags, payload)))[0];

    /// <summary>16bpp 压缩矩形的 TS_CD_HEADER(内容不参与解码,Parse 只负责跳过它)。</summary>
    private static byte[] WithCdHeader(byte[] body)
    {
        var buffer = new byte[8 + body.Length];
        body.CopyTo(buffer, 8);
        return buffer;
    }

    private static RdpFramebuffer Blit(RdpBitmapRect rect, int width = 0, int height = 0)
    {
        var frame = new RdpFramebuffer(width == 0 ? rect.Width : width, height == 0 ? rect.Height : height);
        frame.Apply(rect);
        return frame;
    }

    // ---------- TS_BITMAP_DATA 解析 ----------

    [Fact]
    public void ParseKeepsRectFieldsInOrder()
    {
        var pdu = BuildPdu(
            new Rect(1, 2, 3, 4, 3, 3, 24, 0, [0xAA, 0xBB]),
            new Rect(5, 6, 7, 8, 4, 4, 32, RdpBitmapRect.BitmapCompression, [0xCC]));

        var rects = RdpBitmapUpdate.Parse(pdu);

        Assert.Equal(2, rects.Count);

        Assert.Equal(1, rects[0].DestLeft);
        Assert.Equal(2, rects[0].DestTop);
        Assert.Equal(3, rects[0].DestRight);
        Assert.Equal(4, rects[0].DestBottom);
        Assert.Equal(3, rects[0].Width);
        Assert.Equal(3, rects[0].Height);
        Assert.Equal(24, rects[0].BitsPerPixel);
        Assert.Equal(0, rects[0].Flags);
        Assert.False(rects[0].IsCompressed);
        Assert.Equal([0xAA, 0xBB], rects[0].Data);

        Assert.Equal(5, rects[1].DestLeft);
        Assert.Equal(32, rects[1].BitsPerPixel);
        Assert.True(rects[1].IsCompressed);
        Assert.True(rects[1].IsPlanarCompressed);
    }

    [Fact]
    public void ParseRejectsNonBitmapUpdateType()
    {
        var pdu = BuildPdu(new Rect(0, 0, 0, 0, 1, 1, 24, 0, [0]));
        pdu[0] = 0x09;   // updateType 改成别的

        var ex = Assert.Throws<RdpException>(() => RdpBitmapUpdate.Parse(pdu));
        Assert.Contains("UPDATETYPE_BITMAP", ex.Message);
    }

    [Fact]
    public void CdHeaderIsStrippedFromCompressedNonPlanarRect()
    {
        // 16bpp + BITMAP_COMPRESSION 且没写 NO_BITMAP_COMPRESSION_HDR:前 8 字节是 TS_CD_HEADER。
        var payload = new byte[8 + 3];
        payload[8] = 0x11;
        payload[9] = 0x22;
        payload[10] = 0x33;

        var rect = ParseOne(16, 1, 1, RdpBitmapRect.BitmapCompression, payload);

        Assert.Equal(3, rect.Data.Length);
        Assert.Equal([0x11, 0x22, 0x33], rect.Data);
        Assert.Equal(11, rect.RawPayload.Length);   // 原始 payload 留着,排查错位时要用
    }

    [Fact]
    public void CdHeaderIsKeptWhenFlagSaysNoHeader()
    {
        // 0x0001 | 0x0400:服务端明说没带头,一个字节都不能剥。
        var rect = ParseOne(16, 1, 1,
            RdpBitmapRect.BitmapCompression | RdpBitmapRect.NoBitmapCompressionHdr,
            [0x11, 0x22, 0x33]);

        Assert.Equal([0x11, 0x22, 0x33], rect.Data);
    }

    [Fact]
    public void PlanarRectNeverHasCdHeaderStripped()
    {
        // 32bpp 的压缩位图走 RDP 6.0 平面编码,码流第一个字节就是 FormatHeader。
        // 实测服务器会置 BITMAP_COMPRESSION 却不发那 8 字节头 —— 硬剥会整体错位。
        var rect = ParseOne(32, 1, 1, RdpBitmapRect.BitmapCompression, [0x20, 0xAB, 0xCD, 0xEF, 0x00]);

        Assert.Equal([0x20, 0xAB, 0xCD, 0xEF, 0x00], rect.Data);
        Assert.Equal(5, rect.RawPayload.Length);
    }

    [Fact]
    public void CompressedRectWithShortCdHeaderIsRejectedAsRdpException()
    {
        // 声明了带头却只有 3 字节:以前这里切片越界抛 ArgumentOutOfRangeException,
        // 上层的 catch (RdpException) 接不住,一条坏矩形就能把整条收帧线程打断。
        var ex = Assert.Throws<RdpException>(() =>
            ParseOne(16, 1, 1, RdpBitmapRect.BitmapCompression, [0x62, 0x34, 0x12]));

        Assert.Contains("TS_CD_HEADER", ex.Message);
    }

    // ---------- 未压缩位图:行序与位扩展 ----------

    [Fact]
    public void Uncompressed24IsStoredBottomUp()
    {
        // 2x2、24bpp:每行补齐到 4 字节 → stride 8。源第一行是屏幕的**最底行**。
        var payload = new byte[16]
        {
            0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x00, 0x00,   // 源行 0(B=01,G=02,R=03 / B=04,G=05,R=06)
            0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x00, 0x00,   // 源行 1
        };

        var frame = Blit(ParseOne(24, 2, 2, 0, payload));

        // 屏幕第 0 行来自源行 1,屏幕第 1 行来自源行 0。
        Assert.Equal([0x07, 0x08, 0x09, 0xFF, 0x0A, 0x0B, 0x0C, 0xFF], frame.Pixels[..8]);
        Assert.Equal([0x01, 0x02, 0x03, 0xFF, 0x04, 0x05, 0x06, 0xFF], frame.Pixels[8..16]);
        Assert.Equal(1, frame.RectCount);
    }

    [Fact]
    public void Uncompressed16ExpandsFiveSixFive()
    {
        // 0xF800 = R31 G0 B0 → 纯红;0x07E0 = R0 G63 B0 → 纯绿。
        var payload = new byte[] { 0x00, 0xF8, 0xE0, 0x07 };

        var frame = Blit(ParseOne(16, 2, 1, 0, payload));

        Assert.Equal([0x00, 0x00, 0xFF, 0xFF], frame.Pixels[..4]);
        Assert.Equal([0x00, 0xFF, 0x00, 0xFF], frame.Pixels[4..8]);
    }

    [Fact]
    public void Uncompressed15ExpandsFiveFiveFive()
    {
        // 同一个位模式 0xFDDF 在 15bpp(5/5/5)下绿色是 14/31 → 115,
        // 在 16bpp(5/6/5)下绿色是 46/63 → 186。分不清这两档就会出现整体偏色。
        var payload = new byte[] { 0xDF, 0xFD, 0x00, 0x00 };   // 15bpp 每行也补齐到 4 字节

        var frame15 = Blit(ParseOne(15, 1, 1, 0, payload));
        Assert.Equal([0xFF, 0x73, 0xFF, 0xFF], frame15.Pixels[..4]);

        var frame16 = Blit(ParseOne(16, 1, 1, 0, payload));
        Assert.Equal([0xFF, 0xBA, 0xFF, 0xFF], frame16.Pixels[..4]);
    }

    [Fact]
    public void UncompressedRectIsClippedAtScreenEdge()
    {
        // 贴到屏幕外的列直接丢掉,不能越界写。
        var payload = new byte[4 * 2 * 2];   // 4x2、16bpp:stride 8
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i + 1);

        var rect = ParseOne(16, 4, 2, 0, payload);
        var frame = new RdpFramebuffer(2, 2);
        frame.Apply(new RdpBitmapRect
        {
            DestLeft = 1,
            DestTop = 0,
            DestRight = 4,
            DestBottom = 1,
            Width = rect.Width,
            Height = rect.Height,
            BitsPerPixel = rect.BitsPerPixel,
            Flags = rect.Flags,
            Data = rect.Data,
        });

        // 只有 x=1 那一列落进屏幕,另三列被裁掉;该列取的是源行 1 的第二个像素。
        Assert.Equal(1, frame.RectCount);
        Assert.Equal(2, frame.PixelBytes);   // 4x2 只写进了 2 行 x 1 列
    }

    // ---------- RDP 6.0 平面编码 ----------

    [Fact]
    public void PlanarArgbWithoutRleCombinesPlanesToBgra()
    {
        // FormatHeader: CLL=0(ARGB)、CS=0、RLE=0、NA=1(无 alpha 平面)
        // 平面顺序 R,G,B,末尾 1 字节 Pad。
        byte[] src = [0x20, 0x11, 0x22, 0x33, 0x00];

        Assert.True(RdpPlanarDecoder.TryDecompress(src, 1, 1, out var pixels));
        // 解码输出缓冲是复用的,长度可能大于本块所需 —— 只比有效区段。
        Assert.Equal([0x33, 0x22, 0x11, 0xFF], pixels[..4]);
        Assert.Equal(5, RdpPlanarDecoder.LastBytesConsumed);
    }

    [Fact]
    public void PlanarAlphaPlaneIsDiscarded()
    {
        // NA=0:平面顺序 Alpha,R,G,B。alpha 平面一律丢掉 —— 服务端给的全是 0,
        // 照搬会把整屏画成全透明(看起来就是一片白)。
        byte[] src =
        [
            0x00,
            0x01, 0x02,             // Alpha
            0x10, 0x20,             // Red
            0x30, 0x40,             // Green
            0x50, 0x60,             // Blue
            0x00,                   // Pad
        ];

        Assert.True(RdpPlanarDecoder.TryDecompress(src, 1, 2, out var pixels));
        Assert.Equal([0x50, 0x30, 0x10, 0xFF, 0x60, 0x40, 0x20, 0xFF], pixels[..8]);
    }

    [Fact]
    public void PlanarAyCoCgIsConvertedBackToRgb()
    {
        // CLL=1(AYCoCg)、NA=1。
        // Y=0x80 Co=0x10 Cg=0x08 → R = Y+Co-Cg、G = Y+Cg、B = Y-Co-Cg。
        byte[] src = [0x21, 0x80, 0x10, 0x08, 0x00];

        Assert.True(RdpPlanarDecoder.TryDecompress(src, 1, 1, out var pixels));
        Assert.Equal([0x68, 0x88, 0x88, 0xFF], pixels[..4]);
    }

    [Fact]
    public void PlanarRejectsChromaSubsamplingUnderArgb()
    {
        Assert.False(RdpPlanarDecoder.TryDecompress([0x08], 1, 1, out _));
        Assert.Equal("ARGB 下不允许色度二次采样", RdpPlanarDecoder.LastStop);
    }

    [Fact]
    public void PlanarChromaSubsamplingRawExpandsChroma2x2()
    {
        // CLL=1(AYCoCg)、CS=1、RLE=0、NA=1。2x2 的 Y 平面 4 字节,
        // Co/Cg 是半尺寸平面(1x1)各 1 字节,末尾 1 字节 Pad。
        byte[] src = [0x29, 0x80, 0x80, 0x80, 0x80, 0x10, 0x08, 0x00];

        Assert.True(RdpPlanarDecoder.TryDecompress(src, 2, 2, out var pixels));
        Assert.Equal(8, RdpPlanarDecoder.LastBytesConsumed);
        // 四个像素共用同一个色度格:R = Y+Co-Cg = 0x88,G = 0x88,B = 0x68。
        Assert.Equal(
            [0x68, 0x88, 0x88, 0xFF, 0x68, 0x88, 0x88, 0xFF,
             0x68, 0x88, 0x88, 0xFF, 0x68, 0x88, 0x88, 0xFF],
            pixels[..16]);
    }

    [Fact]
    public void PlanarChromaSubsamplingOddSizeUsesCeilChroma()
    {
        // 3x3、CS=1:色度平面是 ceil(3/2)=2 宽、2 高,共 4 字节。
        // 右下角像素只有 1x1 的源范围,但照最近邻取 (1,1) 那一格即可。
        byte[] src =
        [
            0x29,
            0x80, 0x80, 0x80,             // Y 行 0
            0x80, 0x80, 0x80,             // Y 行 1
            0x80, 0x80, 0x80,             // Y 行 2
            0x10, 0x20,                   // Co 子平面行 0(x=0/1 取 0x10,x=2 取 0x20)
            0x30, 0x40,                   // Co 子平面行 1
            0x00, 0x00, 0x00, 0x00,       // Cg 子平面全 0
            0x00,                         // Pad
        ];

        Assert.True(RdpPlanarDecoder.TryDecompress(src, 3, 3, out var pixels));
        Assert.Equal(19, RdpPlanarDecoder.LastBytesConsumed);
        // Cg=0 时 R = Y+Co、G = Y、B = Y-Co。
        Assert.Equal(
            [
                0x70, 0x80, 0x90, 0xFF, 0x70, 0x80, 0x90, 0xFF, 0x60, 0x80, 0xA0, 0xFF,
                0x70, 0x80, 0x90, 0xFF, 0x70, 0x80, 0x90, 0xFF, 0x60, 0x80, 0xA0, 0xFF,
                0x50, 0x80, 0xB0, 0xFF, 0x50, 0x80, 0xB0, 0xFF, 0x40, 0x80, 0xC0, 0xFF,
            ],
            pixels[..36]);
    }

    [Fact]
    public void PlanarChromaSubsamplingRleDecodesSubsizedChromaPlanes()
    {
        // 4x4、CLL=1、CS=1、RLE=1、NA=1。
        // Y 平面 4x4:每行「1 原始值 + 3 游程」共 2 字节;首行绝对值 0x80,后续行增量 0。
        // Co/Cg 平面 2x2:行宽只有 2,control 的 nRunLength=1/2 是扩展游程的特殊码,
        // 所以每行直接给 2 个原始值(control=0x20),首行绝对值,后续行增量 0。
        byte[] src =
        [
            0x39,
            0x13, 0x80, 0x13, 0x00, 0x13, 0x00, 0x13, 0x00,   // Y 4 行
            0x20, 0x20, 0x20, 0x20, 0x00, 0x00,               // Co 2 行
            0x20, 0x10, 0x10, 0x20, 0x00, 0x00,               // Cg 2 行
        ];

        Assert.True(RdpPlanarDecoder.TryDecompress(src, 4, 4, out var pixels));
        Assert.Equal(21, RdpPlanarDecoder.LastBytesConsumed);
        // Y=0x80 Co=0x20 Cg=0x10 → R=0x90,G=0x90,B=0x50,16 个像素一致。
        for (var i = 0; i < 16 * 4; i += 4)
        {
            Assert.Equal(0x50, pixels[i]);
            Assert.Equal(0x90, pixels[i + 1]);
            Assert.Equal(0x90, pixels[i + 2]);
            Assert.Equal(0xFF, pixels[i + 3]);
        }
    }

    [Fact]
    public void PlanarAyCoCgColorLossShiftsChromaBeforeSignExtend()
    {
        // CLL=2:编码端把色度右移了 1 位,解码要先左移回来再按有符号字节取。
        // Co=0x06<<1=0x0C=12,Cg=0x02<<1=0x04=4,Y=0x80。
        byte[] positive = [0x22, 0x80, 0x06, 0x02, 0x00];

        Assert.True(RdpPlanarDecoder.TryDecompress(positive, 1, 1, out var pixels));
        // R=128+12-4=0x88,G=128+4=0x84,B=128-12-4=0x70。
        Assert.Equal([0x70, 0x84, 0x88, 0xFF], pixels[..4]);

        // Co=0xFE<<1=0xFC → 有符号 -4;若当无符号 252 算会整体偏色。
        byte[] negative = [0x22, 0x80, 0xFE, 0x00, 0x00];

        Assert.True(RdpPlanarDecoder.TryDecompress(negative, 1, 1, out pixels));
        // R=128-4=0x7C,G=128,B=128+4=0x84。
        Assert.Equal([0x84, 0x80, 0x7C, 0xFF], pixels[..4]);
    }

    [Fact]
    public void PlanarRejectsEmptyStream()
    {
        Assert.False(RdpPlanarDecoder.TryDecompress([], 1, 1, out _));
        Assert.Equal("空数据", RdpPlanarDecoder.LastStop);
    }

    [Fact]
    public void PlanarRlePlaneAppliesSignedDeltas()
    {
        // 1x2、无 alpha、RLE。每个平面两条扫描线:第一条绝对值,第二条是相对上一行的有符号增量
        // (奇数表示负数 -(v>>1)-1)。
        //   R: 0x10 → 0x10    delta 0x04 = +2  → 0x12
        //   G: 0x20 → 0x20    delta 0x02 = +1  → 0x21
        //   B: 0x30 → 0x30    delta 0x07 = -4  → 0x2C(mod 256 回绕,不是饱和截断)
        byte[] src =
        [
            0x30,
            0x10, 0x10, 0x10, 0x04,
            0x10, 0x20, 0x10, 0x02,
            0x10, 0x30, 0x10, 0x07,
        ];

        Assert.True(RdpPlanarDecoder.TryDecompress(src, 1, 2, out var pixels));
        Assert.Equal([0x30, 0x20, 0x10, 0xFF, 0x2C, 0x21, 0x12, 0xFF], pixels[..8]);
    }

    [Fact]
    public void PlanarRleRejectsZeroControlByte()
    {
        byte[] src = [0x30, 0x00];

        Assert.False(RdpPlanarDecoder.TryDecompress(src, 1, 1, out _));
        Assert.Contains("控制字节为 0", RdpPlanarDecoder.LastStop);
    }

    [Fact]
    public void PlanarRleRejectsScanlineOverflow()
    {
        // control=0x20: nRunLength=0、cRawBytes=2,比宽 1 多出像素。
        byte[] src = [0x30, 0x20, 0x01, 0x02];

        Assert.False(RdpPlanarDecoder.TryDecompress(src, 1, 1, out _));
        Assert.Contains("扫描线溢出", RdpPlanarDecoder.LastStop);
    }

    [Fact]
    public void PlanarRectIsFlippedWhenBlitted()
    {
        // 平面编码的码流按屏幕坐标自下而上走,贴图时必须再翻一次 ——
        // 不翻的表现是任务栏跑到屏幕顶部。
        byte[] twoRows =
        [
            0x20,
            0x01, 0x02,             // Red   行 0 / 行 1
            0x03, 0x04,             // Green
            0x05, 0x06,             // Blue
            0x00,
        ];

        var frame = Blit(ParseOne(32, 1, 2, RdpBitmapRect.BitmapCompression, twoRows));

        // 屏幕第 0 行拿码流的第 2 行。
        Assert.Equal([0x06, 0x04, 0x02, 0xFF, 0x05, 0x03, 0x01, 0xFF], frame.Pixels[..8]);
        Assert.Equal(0, frame.DecodeAnomalies);
    }

    // ---------- 交错 RLE ----------

    [Fact]
    public void RleColorRunWritesGoldenPixels()
    {
        // 2x1、16bpp。码 0x3(REGULAR_COLOR_RUN):头字节 0x60|run,
        // 后面紧跟一个像素值。0x62 → run=2,像素 0x1234。
        // 带 BITMAP_COMPRESSION 的 16bpp 矩形要带 8 字节 TS_CD_HEADER。
        var frame = Blit(ParseOne(16, 2, 1, RdpBitmapRect.BitmapCompression,
            WithCdHeader([0x62, 0x34, 0x12])));

        Assert.Equal([0xA5, 0x45, 0x10, 0xFF, 0xA5, 0x45, 0x10, 0xFF], frame.Pixels[..8]);
        Assert.Equal(1, frame.RectCount);
        Assert.Equal(0, frame.DecodeAnomalies);
        Assert.Equal("end", RdpRleDecoder.LastStop);
        Assert.Equal(2, RdpRleDecoder.LastPixelsWritten);
        Assert.Equal(3, RdpRleDecoder.LastBytesConsumed);
    }

    [Fact]
    public void RleShortStreamStillBlitsWhatItDecoded()
    {
        // 2x2 只给了 2 个像素的码流:已解出的部分照贴,只记一次异常,不打断会话。
        // 解出来的 4 字节是源行 0(屏幕最底行),所以它在 Pixels 的后半段。
        var frame = Blit(ParseOne(16, 2, 2, RdpBitmapRect.BitmapCompression,
            WithCdHeader([0x62, 0x34, 0x12])));

        Assert.Equal(1, frame.RectCount);
        Assert.Equal(1, frame.DecodeAnomalies);
        // 只解出扫描行 0(屏幕最底行),它在帧缓冲的最后一行。未写的上半部分保持透明黑。
        Assert.Equal([0xA5, 0x45, 0x10, 0xFF, 0xA5, 0x45, 0x10, 0xFF], frame.Pixels[8..16]);
    }

    [Fact]
    public void RleTrailingGarbageCountsAsAnomaly()
    {
        // 像素够了但码流没消费完:说明后面的字节是坏流,同样要记异常。
        var frame = Blit(ParseOne(16, 2, 1, RdpBitmapRect.BitmapCompression,
            WithCdHeader([0x62, 0x34, 0x12, 0xFF])));

        Assert.Equal(1, frame.DecodeAnomalies);
        Assert.Contains("未知码", RdpRleDecoder.LastStop);
    }

    [Fact]
    public void RleBgRunOnSecondLineRepeatsTheLineAbove()
    {
        // 2x2、16bpp。先用两条 color run(0x3) 把本扫描行的两个像素分别写成 0x3333 / 0x4444,
        // 再用一条背景 run(0x0) 铺下一扫描行 —— 背景 run 的像素取自**上一扫描行的同列**,
        // 首行才取黑。
        //   0x61 0x33 0x33  → run=1,像素 0x3333
        //   0x61 0x44 0x44  → run=1,像素 0x4444
        //   0x02            → 背景 run=2,复制上一行
        var frame = Blit(ParseOne(16, 2, 2, RdpBitmapRect.BitmapCompression,
            WithCdHeader([0x61, 0x33, 0x33, 0x61, 0x44, 0x44, 0x02])));

        // 两行都是 0x3333 / 0x4444(背景 run 复制上一行),展开成 RGB565。
        Assert.Equal(
            [0x9C, 0x65, 0x31, 0xFF, 0x21, 0x8A, 0x42, 0xFF,
             0x9C, 0x65, 0x31, 0xFF, 0x21, 0x8A, 0x42, 0xFF],
            frame.Pixels[..16]);
        Assert.Equal(0, frame.DecodeAnomalies);
    }

    // ---------- 交错 RLE，24bpp（走块拷/填满的快路径） ----------
    //
    // 岔道口先分清楚:32bpp 的压缩位图是 RDP 6.0 平面编码(RdpBitmapRect.IsPlanarCompressed),
    // 交错 RLE 只承载 15/16/24bpp。24bpp 的像素是 3 字节,而且它是唯一会跑到
    // 「背景 run 整段块拷」和「图像 run 整段块拷」这两条快路径上的像素尺寸 ——
    // 快路径算错一位，屏幕上就是一片偏色或者整行跑位。期望值同样是从码流手推的。

    [Fact]
    public void Rle24ColorRunFillsTheWholeRun()
    {
        // 3x1、24bpp。码 0x3(REGULAR_COLOR_RUN):头 0x60|run = 0x63 → run=3,
        // 后面一个 3 字节像素 B,G,R = 0x11 0x22 0x33。
        var frame = Blit(ParseOne(24, 3, 1, RdpBitmapRect.BitmapCompression,
            WithCdHeader([0x63, 0x11, 0x22, 0x33])));

        // 贴图时统一把 alpha 补成 FF（Bgra32 不看流里没有的那个字节）。
        Assert.Equal(
            [0x11, 0x22, 0x33, 0xFF, 0x11, 0x22, 0x33, 0xFF, 0x11, 0x22, 0x33, 0xFF],
            frame.Pixels[..12]);
        Assert.Equal(0, frame.DecodeAnomalies);
        Assert.Equal(3, RdpRleDecoder.LastPixelsWritten);
    }

    [Fact]
    public void Rle24FgRunXorsTheLineAbove()
    {
        // 2x2、24bpp。先用 color run 0x62 把首扫描行写成 0x10 0x20 0x30,
        // 再来一条前景 run 0x22(run=2):前景色默认是白(0xFFFFFF),
        // 每个像素 = 上一扫描行同列 XOR 前景色 —— 也就是逐字节取反。
        var frame = Blit(ParseOne(24, 2, 2, RdpBitmapRect.BitmapCompression,
            WithCdHeader([0x62, 0x10, 0x20, 0x30, 0x22])));

        // 扫描行 0 是最底行:贴图时整体翻转,所以取反那一行在上。
        Assert.Equal(
            [0xEF, 0xDF, 0xCF, 0xFF, 0xEF, 0xDF, 0xCF, 0xFF,
             0x10, 0x20, 0x30, 0xFF, 0x10, 0x20, 0x30, 0xFF],
            frame.Pixels[..16]);
        Assert.Equal(0, frame.DecodeAnomalies);
    }

    [Fact]
    public void Rle24BgRunCopiesTheLineAbove()
    {
        // 2x3、24bpp。三条 run 各占一扫描行:
        //   0x62 P → 扫描行 0 = P,P
        //   0x02   → 背景 run 2,复制扫描行 0(块拷快路径)
        //   0x62 Q → 扫描行 2 = Q,Q
        var frame = Blit(ParseOne(24, 2, 3, RdpBitmapRect.BitmapCompression,
            WithCdHeader([
                0x62, 0x01, 0x02, 0x03,
                0x02,
                0x62, 0x0A, 0x0B, 0x0C,
            ])));

        Assert.Equal(
            [0x0A, 0x0B, 0x0C, 0xFF, 0x0A, 0x0B, 0x0C, 0xFF,   // 顶行 = 扫描行 2
             0x01, 0x02, 0x03, 0xFF, 0x01, 0x02, 0x03, 0xFF,   // 中行 = 扫描行 1(拷自 0)
             0x01, 0x02, 0x03, 0xFF, 0x01, 0x02, 0x03, 0xFF],  // 底行 = 扫描行 0
            frame.Pixels[..24]);
        Assert.Equal(0, frame.DecodeAnomalies);
    }

    [Fact]
    public void Rle24ImageRunCopiesRawBytes()
    {
        // 2x1、24bpp。码 0x4(REGULAR_COLOR_IMAGE):头 0x80|run = 0x82 → run=2 像素,
        // 后面直接跟 6 字节原始像素(每像素 3 字节)。
        var frame = Blit(ParseOne(24, 2, 1, RdpBitmapRect.BitmapCompression,
            WithCdHeader([0x82, 0xAA, 0xBB, 0xCC, 0x11, 0x22, 0x33])));

        Assert.Equal([0xAA, 0xBB, 0xCC, 0xFF, 0x11, 0x22, 0x33, 0xFF], frame.Pixels[..8]);
        Assert.Equal(0, frame.DecodeAnomalies);
        Assert.Equal(2, RdpRleDecoder.LastPixelsWritten);
    }
}
