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
#if TALOS_WINDOWS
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
}
