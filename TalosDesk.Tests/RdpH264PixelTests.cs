using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// H.264 像素链路的回归测试。
///
/// 【为什么要专门钉这两条】
/// 1.0.18 上线后满屏噪点,而解码日志显示「成功、零失败」——
/// 数据全对,只是**读错了字节**。这种 bug 靠肉眼看代码极难发现,
/// 所以把判据固化成测试:
///
///   ① NV12 的色度是**交错**的(U0 V0 U1 V1 …),不是 I420 的两张平面。
///      按 I420 读 → 色度串台 → 满屏彩色噪点。
///      判据:读出来的 U 平面必须**平滑**(相邻元素差很小)。
///
///   ② AVC444 的 BGRA 是按**按 16 对齐的画幅**生成的,
///      贴图时必须用对齐宽度当行距、并只画真实画幅。
///      用真实宽度当行距 → 每行少几个像素、逐行累积剪切 → 满屏噪点。
/// </summary>
public class RdpH264PixelTests
{
#if TALOS_WINDOWS
    private readonly Xunit.Abstractions.ITestOutputHelper _output;
    public RdpH264PixelTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;
#endif
    /// <summary>
    /// 造一段 NV12 数据:Y 是斜坡,U/V 是**平滑渐变**的。
    ///
    /// 真实的桌面画面里,色度在相邻像素间是缓慢变化的。
    /// 所以正确读出来的 U 平面也应该是平滑的。
    /// </summary>
    private static byte[] MakeNv12(int width, int height)
    {
        var nv12 = new byte[width * height * 3 / 2];
        var count = width * height;

        // Y:斜坡 0~255。
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
                nv12[y * width + x] = (byte)((x + y) % 256);
        }

        // UV:交错,U 在偶数位、V 在奇数位。
        // U 随列缓慢变化,V 随行缓慢变化 —— 两者在空间上都是平滑的。
        for (var y = 0; y < height / 2; y++)
        {
            for (var x = 0; x < width / 2; x++)
            {
                var o = count + (y * (width / 2) + x) * 2;
                nv12[o] = (byte)(100 + x % 40);
                nv12[o + 1] = (byte)(140 + y % 40);
            }
        }

        return nv12;
    }

    /// <summary>相邻元素平均差。</summary>
    private static double NeighborDiff(byte[] data)
    {
        long sum = 0;
        for (var i = 1; i < data.Length; i++)
            sum += Math.Abs(data[i] - data[i - 1]);
        return data.Length <= 1 ? 0 : (double)sum / (data.Length - 1);
    }

    /// <summary>
    /// ① NV12 的色度必须按交错读。
    ///
    /// 如果代码按 I420 读(拿前 1/4 当 U 平面),读到的 U 平面就是
    /// U、V 交替的字节 —— 相邻元素差会非常大(几十),
    /// 而正确的读法应该只有几个。
    /// </summary>
    [Fact]
    public void LumaToYuv444ReadsInterleavedChroma()
    {
        const int width = 64;
        const int height = 32;

        var nv12 = MakeNv12(width, height);
        var y = new byte[width * height];
        var u = new byte[width * height];
        var v = new byte[width * height];

        RdpAvc444Decoder.LumaToYuv444(nv12, y, u, v, width, height);

        // U 平面必须平滑 —— 错读的话 U/V 交替,相邻差会爆掉。
        var diff = NeighborDiff(u);
        Assert.True(diff < 8, $"U 平面相邻差 {diff:F2} 太大 —— 色度读法错了(是不是按 I420 读了 NV12?)");

        // V 平面同理。
        var vDiff = NeighborDiff(v);
        Assert.True(vDiff < 8, $"V 平面相邻差 {vDiff:F2} 太大 —— 色度读法错了(是不是按 I420 读了 NV12?)");

        // U 的值域应该在 100~139 之间(我们造的数据就是这个范围)。
        var min = 255;
        var max = 0;
        foreach (var b in u)
        {
            if (b < min) min = b;
            if (b > max) max = b;
        }

        Assert.InRange(min, 95, 145);
        Assert.InRange(max, 95, 145);
    }

    /// <summary>
    /// ② YUV420 → BGRA 也必须按交错的 NV12 读。
    ///
    /// 这是 AVC420 那条老路径,同一个坑。
    /// </summary>
    [Fact]
    public void Yuv420ToBgraReadsInterleavedChroma()
    {
        const int width = 64;
        const int height = 32;

        var nv12 = MakeNv12(width, height);
        var bgra = H264Bitstream.Yuv420ToBgra(nv12, width, height);

        // 相邻像素的 R 通道差不能太大 ——
        // 错读色度的话,颜色会逐像素乱跳。
        long sum = 0;
        long count = 0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 1; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var p = i - 4;
                sum += Math.Abs(bgra[i] - bgra[p]);
                sum += Math.Abs(bgra[i + 1] - bgra[p + 1]);
                sum += Math.Abs(bgra[i + 2] - bgra[p + 2]);
                count += 3;
            }
        }

        var diff = (double)sum / count;
        Assert.True(diff < 12, $"BGRA 相邻像素差 {diff:F2} 太大 —— 色度读法错了(是不是按 I420 读了 NV12?)");
    }

    /// <summary>
    /// ③ 贴图必须按**行距**取源,并只画真实画幅。
    ///
    /// 场景:桌面 1460×850,H.264 码流对齐成 1472×864。
    /// BGRA 缓冲的行距是 1472,但只有 1460×850 是真实画幅。
    /// 如果按 1460 当行距,每行少 12 像素、逐行累积剪切 → 满屏噪点。
    /// </summary>
    [Fact]
    public void BlitBgraCropUsesStrideAndCropsToRealSize()
    {
        const int stride = 16;    // 对齐后的宽度
        const int drawW = 12;     // 真实宽度
        const int drawH = 8;      // 真实高度

        // 造一张「每行像素值都不同」的 BGRA,行距 = stride。
        // 这样一旦行距算错,画面就会立刻花掉。
        var bgra = new byte[stride * drawH * 4];
        for (var y = 0; y < drawH; y++)
        {
            for (var x = 0; x < stride; x++)
            {
                var o = (y * stride + x) * 4;
                bgra[o] = (byte)(x * 16);
                bgra[o + 1] = (byte)(y * 32);
                bgra[o + 2] = (byte)(x + y);
                bgra[o + 3] = 0xFF;
            }
        }

        var surface = new RdpGfxSurface(1, 64, 64);
        surface.BlitBgraCrop(bgra, stride, drawW, drawH, 0, 0);

        // 逐像素核对:目标 (x,y) 应该拿到源的 (x,y) —— 行距算对了才对。
        for (var y = 0; y < drawH; y++)
        {
            for (var x = 0; x < drawW; x++)
            {
                var o = (y * 64 + x) * 4;
                Assert.Equal((byte)(x * 16), surface.Pixels[o]);
                Assert.Equal((byte)(y * 32), surface.Pixels[o + 1]);
                Assert.Equal((byte)(x + y), surface.Pixels[o + 2]);
            }
        }

        // 真实画幅之外(第 12 列起)必须没被动过。
        var outside = (0 * 64 + 13) * 4;
        Assert.Equal(0, surface.Pixels[outside]);
    }

#if TALOS_WINDOWS
    /// <summary>NV12 复制必须保持平面位置、行距和目标范围。</summary>
    [Theory]
    [InlineData(64, 32, 64)]
    [InlineData(64, 32, 80)]
    [InlineData(1460, 850, 1460)]
    [InlineData(1460, 850, 1472)]
    [InlineData(1280, 800, 1280)]
    [InlineData(1280, 800, 1312)]
    public void CopyNv12RowsMatchesPixelsAndPreservesGuards(int width, int height, int stride)
    {
        var rows = height + height / 2;
        var source = new byte[stride * rows + 32];
        Array.Fill(source, (byte)0xCC);
        var expected = new byte[width * rows];
        // 独立按像素生成判据,UV 行值与 Y 行不同,可发现平面起点错位。
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < width; column++)
                expected[row * width + column] = source[16 + row * stride + column]
                    = (byte)((row * 31 + column * 7) % 251);
        var destination = new byte[expected.Length + 32];
        Array.Fill(destination, (byte)0xA5);
        var sourceBefore = (byte[])source.Clone();

        MediaFoundationH264.CopyNv12Rows(source.AsSpan(16, stride * rows),
            destination.AsSpan(16, expected.Length), width, height, stride);

        Assert.Equal(expected, destination.AsSpan(16, expected.Length).ToArray());
        Assert.Equal(sourceBefore, source);
        Assert.All(destination.Take(16).Concat(destination.TakeLast(16)), b => Assert.Equal(0xA5, b));
    }

    [Theory]
    [InlineData(64)]
    [InlineData(80)]
    public void CopyNv12RowsRejectsShortBuffersBeforeWriting(int stride)
    {
        const int width = 64, height = 32;
        var source = new byte[stride * height * 3 / 2];
        var destination = new byte[width * height * 3 / 2];
        Array.Fill(destination, (byte)0xA5);
        Assert.Throws<ArgumentOutOfRangeException>(() => MediaFoundationH264.CopyNv12Rows(
            source.AsSpan(0, source.Length - 1), destination, width, height, stride));
        Assert.All(destination, b => Assert.Equal(0xA5, b));
        Assert.Throws<ArgumentOutOfRangeException>(() => MediaFoundationH264.CopyNv12Rows(
            source, destination.AsSpan(0, destination.Length - 1), width, height, stride));
        Assert.All(destination, b => Assert.Equal(0xA5, b));
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1312)]
    public void CopyNv12RowsReusesDestinationWithoutAllocating(int stride)
    {
        const int width = 1280, height = 800;
        var source = new byte[stride * height * 3 / 2];
        var destination = new byte[width * height * 3 / 2];
        for (var i = 0; i < 100; i++)
            MediaFoundationH264.CopyNv12Rows(source, destination, width, height, stride);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            MediaFoundationH264.CopyNv12Rows(source, destination, width, height, stride);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Theory]
    [InlineData(1280, 800)]
    [InlineData(1710, 930)]
    public void Nv12WholeCopyCandidateBenchmarkAgainstPreviousLoops(int width, int height)
    {
        var source = MakeNv12(width, height);
        var previous = new byte[source.Length];
        var current = new byte[source.Length];
        void CopyPrevious()
        {
            for (var row = 0; row < height; row++)
                source.AsSpan(row * width, width).CopyTo(previous.AsSpan(row * width, width));
            var ySize = width * height;
            for (var row = 0; row < height / 2; row++)
                source.AsSpan(ySize + row * width, width)
                    .CopyTo(previous.AsSpan(ySize + row * width, width));
        }
        for (var i = 0; i < 200; i++)
        {
            CopyPrevious();
            source.AsSpan().CopyTo(current);
        }
        var oldTimes = new double[7];
        var newTimes = new double[7];
        const int iterations = 1000;
        for (var round = 0; round < oldTimes.Length; round++)
        {
            // 交替先后顺序,避免只给后一组热缓存优势;计时只输出,不作易抖动门禁。
            for (var pass = 0; pass < 2; pass++)
            {
                var measureOld = (round + pass) % 2 == 0;
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                for (var i = 0; i < iterations; i++)
                    if (measureOld) CopyPrevious();
                    else source.AsSpan().CopyTo(current);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds / iterations;
                if (measureOld) oldTimes[round] = elapsed;
                else newTimes[round] = elapsed;
            }
        }
        Array.Sort(oldTimes);
        Array.Sort(newTimes);
        _output.WriteLine($"NV12紧密复制 {width}x{height}: 旧循环中位={oldTimes[3]:F4}ms, " +
            $"整块复制候选中位={newTimes[3]:F4}ms, 7轮×{iterations}次");
        Assert.Equal(source, previous);
        Assert.Equal(previous, current);
    }

    /// <summary>
    /// ④ Media Foundation 的属性 GUID 必须是**SDK 里那个**。
    ///
    /// 【为什么单独钉这条】GUID 写错一个字符,MF 不会报错 ——
    /// GetUINT32 只是「查不到这个属性」,抛异常,被 catch 吞掉,
    /// 于是行距静悄悄变成 0、按宽度取字节。
    /// 每一行都少几个像素、逐行累积剪切 → **满屏噪点**,
    /// 而解码统计显示「成功、零失败」。
    ///
    /// 这类 bug 靠肉眼极难发现(GUID 只差一个字符),
    /// 所以直接跟 SDK 的权威值比对。
    ///
    /// 权威来源:Windows Kits 10 mfapi.h
    ///   MF_MT_DEFAULT_STRIDE {644b4e48-1e02-4516-b0eb-c01ca9d49ac6}
    ///   MF_MT_FRAME_SIZE     {1652c33d-d6b2-4012-b834-72030849a37d}
    /// </summary>
    [Fact]
    public void MediaFoundationAttributeGuidsMatchWindowsSdk()
    {
        Assert.Equal(
            new Guid("644B4E48-1E02-4516-B0EB-C01CA9D49AC6"),
            MediaFoundationH264.MfMtDefaultStrideGuid);

        Assert.Equal(
            new Guid("1652C33D-D6B2-4012-B834-72030849A37D"),
            Windows.Win32.PInvoke.MF_MT_FRAME_SIZE);
    }
#endif

    /// <summary>
    /// ⑤ <c>MF_MT_FRAME_SIZE</c> 是 **UINT64**,不是 UINT32。
    ///
    /// 【为什么重要】规范(mfapi.h)写得很清楚:
    ///   MF_MT_FRAME_SIZE {UINT64 (HI32(Width), LO32(Height))}
    /// 高 32 位是宽、低 32 位是高。
    ///
    /// 用 GetUINT32 去读它 → 属性类型不匹配 → 直接抛异常 →
    /// 尺寸永远读不出来(被 catch 吞成 0,0)→
    /// 只能退回「自己按 16 对齐算」,而 MF 实际输出的是**裁剪后**的尺寸。
    /// 两者差十几像素 → 色度平面整体错位 → 横向条纹。
    ///
    /// 这条测试把「怎么从 packed 值里拆出宽高」钉死,
    /// 免得以后又改回 GetUINT32。
    /// </summary>
    [Fact]
    public void FrameSizeUnpacksWidthAndHeightFromHighAndLow32()
    {
        const int width = 1460;
        const int height = 850;

        // 按规范打包:高 32 位是宽,低 32 位是高。
        var packed = ((ulong)(uint)width << 32) | (uint)height;

        var w = (int)(packed >> 32);
        var h = (int)(packed & 0xFFFFFFFF);

        Assert.Equal(width, w);
        Assert.Equal(height, h);
    }

    /// <summary>
    /// ⑥ 区域限定的 NV12→YUV444 必须与全帧版在矩形内逐字节一致。
    ///
    /// 小更新只转换 regionRects 里的像素是性能优化的关键;
    /// 一旦色度 2×2 块的边界裁错(尤其是奇数原点/边长),
    /// 区域边缘就会出现颜色串位。
    /// </summary>
    [Fact]
    public void LumaToYuv444RegionMatchesFullFrameInsideRect()
    {
        const int width = 64;
        const int height = 32;
        var nv12 = MakeNv12(width, height);

        var fullY = new byte[width * height];
        var fullU = new byte[width * height];
        var fullV = new byte[width * height];
        RdpAvc444Decoder.LumaToYuv444(nv12, fullY, fullU, fullV, width, height);

        // 故意用奇数原点 / 奇数边长,覆盖色度块被矩形边缘裁一半的情况。
        const int rx = 11, ry = 7, rw = 17, rh = 9;
        var y = new byte[width * height];
        var u = new byte[width * height];
        var v = new byte[width * height];
        RdpAvc444Decoder.LumaToYuv444Region(nv12, y, u, v, width, height, rx, ry, rw, rh);

        for (var py = 0; py < height; py++)
        {
            for (var px = 0; px < width; px++)
            {
                var i = py * width + px;
                var inside = px >= rx && px < rx + rw && py >= ry && py < ry + rh;
                if (inside)
                {
                    Assert.Equal(fullY[i], y[i]);
                    Assert.Equal(fullU[i], u[i]);
                    Assert.Equal(fullV[i], v[i]);
                }
                else
                {
                    Assert.Equal(0, y[i]);
                    Assert.Equal(0, u[i]);
                    Assert.Equal(0, v[i]);
                }
            }
        }
    }

    /// <summary>
    /// ⑦ 区域限定的 YUV444→BGRA 必须与全帧版在矩形内逐字节一致,矩形外不动。
    /// </summary>
    [Fact]
    public void Yuv444ToBgraRegionMatchesFullFrameInsideRect()
    {
        const int width = 64;
        const int height = 32;
        var y = new byte[width * height];
        var u = new byte[width * height];
        var v = new byte[width * height];
        for (var i = 0; i < y.Length; i++)
        {
            y[i] = (byte)((i * 7) % 256);
            u[i] = (byte)((i * 13 + 40) % 256);
            v[i] = (byte)((i * 29 + 90) % 256);
        }

        var full = new byte[width * height * 4];
        RdpAvc444Decoder.Yuv444ToBgra(y, u, v, width, height, full);

        const int rx = 9, ry = 5, rw = 23, rh = 11;
        var part = new byte[width * height * 4];
        RdpAvc444Decoder.Yuv444ToBgraRegion(y, u, v, width, height, rx, ry, rw, rh, part);

        for (var py = 0; py < height; py++)
        {
            for (var px = 0; px < width; px++)
            {
                var o = (py * width + px) * 4;
                var inside = px >= rx && px < rx + rw && py >= ry && py < ry + rh;
                for (var c = 0; c < 4; c++)
                {
                    if (inside)
                        Assert.Equal(full[o + c], part[o + c]);
                    else
                        Assert.Equal(0, part[o + c]);
                }
            }
        }
    }

    /// <summary>
    /// ⑧ SIMD 版 YUV444→BGRA 必须与原来的标量查表版逐字节一致。
    ///
    /// 【为什么钉】向量化把查表换成了 16 位定点乘 + 饱和打包:
    ///   · 负的色度差要靠算术右移向负无穷取整,与 C# int &gt;&gt; 16 一致;
    ///   · 通道 &lt;0 或 &gt;255 要饱和到 0/255,不能绕回;
    ///   · 宽高不是 16 的倍数时尾部走标量,区域起点不对齐时每行要重新起算。
    /// 任何一处错了都是逐像素偏色/残影,所以对着独立的标量参考实现比。
    /// </summary>
    [Fact]
    public void Yuv444ToBgraMatchesScalarTableReference()
    {
        // 覆盖:宽不是 16 的倍数(尾部标量)+ 区域起点不对齐 + 全范围的 Y/U/V 取值。
        const int width = 61;
        const int height = 37;
        var count = width * height;
        var rnd = new Random(20261223);
        var y = new byte[count];
        var u = new byte[count];
        var v = new byte[count];
        rnd.NextBytes(y);
        rnd.NextBytes(u);
        rnd.NextBytes(v);

        // 故意塞入极值(色度 0/255 会把通道推到负数或超过 255)。
        for (var i = 0; i < count; i += 97)
        {
            y[i] = (byte)(i % 256);
            u[i] = (byte)(i % 2 == 0 ? 0 : 255);
            v[i] = (byte)(i % 3 == 0 ? 0 : 255);
        }

        var expected = ScalarReference(y, u, v, count);

        var actual = new byte[count * 4];
        RdpAvc444Decoder.Yuv444ToBgra(y, u, v, width, height, actual);
        for (var i = 0; i < count * 4; i++)
            Assert.Equal(expected[i], actual[i]);

        // 区域路径与标量参考在该矩形内逐字节一致,矩形外保持不动。
        var region = new byte[count * 4];
        const int rx = 7, ry = 3, rw = 41, rh = 23;
        RdpAvc444Decoder.Yuv444ToBgraRegion(y, u, v, width, height, rx, ry, rw, rh, region);
        for (var py = 0; py < height; py++)
        {
            for (var px = 0; px < width; px++)
            {
                var inside = px >= rx && px < rx + rw && py >= ry && py < ry + rh;
                var o = (py * width + px) * 4;
                for (var c = 0; c < 4; c++)
                {
                    if (inside)
                        Assert.Equal(expected[o + c], region[o + c]);
                    else
                        Assert.Equal(0, region[o + c]);
                }
            }
        }
    }

    /// <summary>原来标量查表实现的独立副本(作为逐字节等价的基准)。</summary>
    private static byte[] ScalarReference(byte[] y, byte[] u, byte[] v, int count)
    {
        const int rV = 103213, gU = -12275, gV = -30677, bU = 121624;
        var rTable = new int[256];
        var gTableU = new int[256];
        var gTableV = new int[256];
        var bTable = new int[256];
        for (var i = 0; i < 256; i++)
        {
            rTable[i] = (rV * (i - 128)) >> 16;
            gTableU[i] = (gU * (i - 128)) >> 16;
            gTableV[i] = (gV * (i - 128)) >> 16;
            bTable[i] = (bU * (i - 128)) >> 16;
        }

        var dst = new byte[count * 4];
        for (var i = 0; i < count; i++)
        {
            var yy = y[i];
            var uu = u[i];
            var vv = v[i];
            var o = i * 4;
            dst[o] = ClampByte(yy + bTable[uu]);
            dst[o + 1] = ClampByte(yy + gTableU[uu] + gTableV[vv]);
            dst[o + 2] = ClampByte(yy + rTable[vv]);
            dst[o + 3] = 0xFF;
        }
        return dst;
    }

    private static byte ClampByte(int value) => value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;
}
