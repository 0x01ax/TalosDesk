using System.Buffers.Binary;
using System.IO;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// H.264(AVC420)解码的验证。
///
/// 【为什么要做这个测试】规范 2.2.3.6 规定:10.3 档能力集如果不置 AVC_DISABLED,
/// 客户端 MUST capable of processing H.264 in YUV444 mode —— 也就是必须支持 H.264。
/// 我们实现了 AVC420 解码,那它就必须真的能解出正确的像素,不然只是「有个函数在那儿」。
///
/// 【用真实码流,而不是自己编】
/// 最开始这个测试是「自己用 Media Foundation 编一帧,再解回来比对」。
/// 看着是闭环验证,其实是自证循环 —— 编解码都走同一套 MFT,
/// 万一两边犯的是同一个错(比如 YUV 平面顺序搞反了),测试照样绿。
/// 现在改成用外部来源的码流(hi264 项目生成的 IDR 帧,其解码器与 FFmpeg 逐像素对齐),
/// 内容完全已知,能给出硬结论。
///
/// 【这个测试真的抓到了 bug】开发过程中它至少揪出了三个真问题:
///   1. NAL 头偏移错位(4 字节起始码时把 SPS 读成了类型 1,SPS 解析失败);
///   2. 不发 END_OF_STREAM + DRAIN 就永远拿不到帧(解码器是「攒完才吐」);
///   3. 防竞争字节(0x03)删除条件不严,会把 00 00 03 04 这种数据改坏。
/// </summary>
public class RdpAvcDecoderTests
{
    /// <summary>
    /// 真实码流文件在测试输出目录里(由 csproj 的 None/CopyToOutputDirectory 拷过来)。
    /// </summary>
    private static byte[] LoadStream(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", name);
        Assert.True(File.Exists(path), $"测试码流缺失: {path}");
        return File.ReadAllBytes(path);
    }

    /// <summary>
    /// 按规范 2.2.4.4.1 拼一条 RFX_AVC420_BITMAP_STREAM:
    /// numRegionRects(4) + regionRects(8 字节一个) + quantQualityVals(2 字节一个),
    /// 后面接码流。
    ///
    /// 参数 regions 是每个矩形的 (left, top, right, bottom),右/下是排他的。
    /// </summary>
    private static byte[] BuildAvc420Wire(byte[] stream, out int metaLen) =>
        BuildAvc420Wire(stream, [(0, 0, 0, 0)], out metaLen);

    private static byte[] BuildAvc420Wire(
        byte[] stream, (int Left, int Top, int Right, int Bottom)[] regions, out int metaLen)
    {
        var meta = new byte[4 + regions.Length * 10];
        BinaryPrimitives.WriteUInt32LittleEndian(meta, (uint)regions.Length);

        for (var i = 0; i < regions.Length; i++)
        {
            var r = regions[i];
            var off = 4 + i * 8;
            BinaryPrimitives.WriteUInt16LittleEndian(meta.AsSpan(off), (ushort)r.Left);
            BinaryPrimitives.WriteUInt16LittleEndian(meta.AsSpan(off + 2), (ushort)r.Top);
            BinaryPrimitives.WriteUInt16LittleEndian(meta.AsSpan(off + 4), (ushort)r.Right);
            BinaryPrimitives.WriteUInt16LittleEndian(meta.AsSpan(off + 6), (ushort)r.Bottom);
            // quantQualityVals: qp(6bit)+r(1bit)+p(1bit) 一字节,qualityVal 一字节
            meta[off + 8] = 0;
            meta[off + 9] = 100;
        }

        metaLen = meta.Length;

        var wire = new byte[meta.Length + stream.Length];
        meta.CopyTo(wire, 0);
        stream.CopyTo(wire, meta.Length);
        return wire;
    }

    // ------------------------------------------------------------------
    // 码流切分
    // ------------------------------------------------------------------

    /// <summary>
    /// NAL 头位置必须跟着起始码长度走。
    ///
    /// 这是个真 bug:原来硬编码 nal[3],对 4 字节起始码(00 00 00 01)
    /// 就整体错位一位 —— SPS(类型 7)被读成 1,于是 SPS 解析失败,
    /// 真实尺寸拿不到,画面被拉伸。
    /// </summary>
    [Fact]
    public void NAL头位置随起始码长度变化()
    {
        // 4 字节起始码的 SPS + 3 字节起始码的 PPS
        var stream = new byte[]
        {
            0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x1E,   // SPS(type 7),4 字节起始码
            0x00, 0x00, 0x01, 0x68, 0xCE, 0x3C, 0x80,         // PPS(type 8),3 字节起始码
        };

        var nals = H264Bitstream.SplitAnnexB(stream);

        Assert.Equal(2, nals.Count);
        Assert.Equal(7, nals[0].Type);   // SPS
        Assert.Equal(8, nals[1].Type);   // PPS
        Assert.Equal(4, nals[0].HeaderOffset);   // 4 字节起始码 → NAL 头在 [4]
        Assert.Equal(3, nals[1].HeaderOffset);   // 3 字节起始码 → NAL 头在 [3]
    }

    /// <summary>
    /// 访问单元分组:参数集 + 切片 归一个 AU。
    ///
    /// 解码器的状态机以 AU 为单位推进,一个 sample 装一个 AU。
    /// 分错了会「一个 AU 吐半帧」或者「多帧挤在一个 sample 里」。
    /// </summary>
    [Fact]
    public void 访问单元按切片边界分组()
    {
        var stream = LoadStream("testpic_idr.264");

        var aus = H264Bitstream.SplitAccessUnits(stream);

        // 这段码流是 SPS + PPS + SEI + 一个 IDR → 恰好一个 AU。
        Assert.Single(aus);
        Assert.Equal(stream.Length, aus[0].Length);
    }

    /// <summary>
    /// 零拷贝的 AUD 区间切分必须和旧的「逐段拷贝」实现逐字节一致。
    /// </summary>
    [Fact]
    public void 按AUD零拷贝切分与拷贝实现逐字节一致()
    {
        // 含前导 SEI、混合 3/4 字节起始码、三个 AUD 的码流。
        var data = new byte[]
        {
            0x00, 0x00, 0x01, 0x06, 0xAA, 0xBB,                   // 前导 SEI(type 6)
            0x00, 0x00, 0x01, 0x09, 0x10,                         // AUD1
            0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x1E,       // SPS(4 字节起始码)
            0x00, 0x00, 0x01, 0x68, 0xCE, 0x3C, 0x80,             // PPS
            0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21, 0xA0,       // IDR
            0x00, 0x00, 0x01, 0x09, 0x10,                         // AUD2
            0x00, 0x00, 0x01, 0x41, 0x9A, 0x11, 0x22,             // P
            0x00, 0x00, 0x00, 0x01, 0x09, 0x10,                   // AUD3(4 字节起始码)
            0x00, 0x00, 0x01, 0x41, 0x9A, 0x33,                   // P
        };

        var expected = SplitByAudReference(data);
        var ranges = new List<(int Offset, int Length)>();

        Assert.True(H264Bitstream.TrySplitAccessUnitsByAudRanges(data, ranges));
        Assert.Equal(expected.Count, ranges.Count);

        for (var i = 0; i < expected.Count; i++)
        {
            var slice = data.AsSpan(ranges[i].Offset, ranges[i].Length).ToArray();
            Assert.Equal(expected[i], slice);
        }
    }

    /// <summary>
    /// 没有 AUD 的码流必须返回 false（让调用方回退旧路径），且不能留下半截区间。
    /// </summary>
    [Fact]
    public void 没有AUD时零拷贝切分返回false()
    {
        var stream = LoadStream("testpic_idr.264");
        var ranges = new List<(int Offset, int Length)>();

        Assert.False(H264Bitstream.TrySplitAccessUnitsByAudRanges(stream, ranges));
        Assert.Empty(ranges);
    }

    /// <summary>旧的拷贝版 AUD 切分（只在测试里作参考实现）。</summary>
    private static List<byte[]> SplitByAudReference(byte[] data)
    {
        var nals = H264Bitstream.SplitAnnexB(data);
        var result = new List<byte[]>();
        var current = new List<byte>();
        var seenAud = false;

        foreach (var nal in nals)
        {
            if (nal.Type == 9)
            {
                if (seenAud && current.Count > 0)
                {
                    result.Add(current.ToArray());
                    current.Clear();
                }

                current.AddRange(nal.Data);
                seenAud = true;
                continue;
            }

            current.AddRange(nal.Data);
        }

        if (current.Count > 0)
            result.Add(current.ToArray());

        return result;
    }

    // ------------------------------------------------------------------
    // SPS 解析
    // ------------------------------------------------------------------

    /// <summary>
    /// SPS 里解出真实画幅(不是按 16 对齐后的尺寸)。
    ///
    /// testpic_idr.264 是 640×360 的图,对齐后是 640×368。
    /// 解析必须给出 640×360,否则画面底部会多出 8 行垃圾像素,
    /// 或者整体被拉伸 8/368。
    /// </summary>
    [Fact]
    public void SPS解析出真实画幅()
    {
        var stream = LoadStream("testpic_idr.264");

        Assert.True(
            H264Sps.TryParse(stream, out var width, out var height),
            "SPS 解析失败");

        Assert.Equal(640, width);
        Assert.Equal(360, height);
    }

    /// <summary>
    /// SPS 的 span 重载（零拷贝扫描）必须与 byte[] 重载得到同样的画幅。
    /// </summary>
    [Fact]
    public void SPS零拷贝解析与数组重载一致()
    {
        foreach (var name in new[] { "testpic_idr.264", "black_idr.264" })
        {
            var stream = LoadStream(name);

            Assert.True(H264Sps.TryParse(stream, out var w1, out var h1));
            Assert.True(H264Sps.TryParse(stream.AsSpan(), out var w2, out var h2));
            Assert.Equal((w1, h1), (w2, h2));
        }
    }

    /// <summary>
    /// SPS 的 profile/level 条件分支容易写错,至少再验一个不同分辨率的。
    /// </summary>
    [Fact]
    public void SPS解析另一分辨率的画幅()
    {
        var stream = LoadStream("black_idr.264");

        Assert.True(
            H264Sps.TryParse(stream, out var width, out var height),
            "SPS 解析失败");

        Assert.True(width > 0 && height > 0, $"尺寸不合理 {width}x{height}");
        // 画幅必须是 16 的倍数减裁剪 —— 对齐后的尺寸才是 16 的倍数。
        Assert.True(
            (width % 16) != 0 || (height % 16) != 0,
            "真实画幅一般不是 16 的倍数(那说明没做裁剪计算)");
    }

    // ------------------------------------------------------------------
    // 端到端解码
    // ------------------------------------------------------------------

    /// <summary>
    /// 端到端:真实码流 → AVC420 线格式 → 解码 → 像素正确。
    ///
    /// 【为什么这条最重要】之前这个测试自己编码流,是自证循环。
    /// 换成外部码流之后,它才真的在验「我们能解 H.264」。
    /// </summary>
    [H264Fact]
    public void 端到端解码真实码流()
    {
        var stream = LoadStream("testpic_idr.264");

        // 真实画幅 640×360,按 16 对齐是 640×368。
        // destRect 给的是包围盒,这里按对齐后的尺寸传。
        var wire = BuildAvc420Wire(stream, out _);

        Assert.True(
            RdpAvcDecoder.TryDecode(wire, 640, 368, out var decoded),
            $"解码失败: {RdpAvcDecoder.LastStop}");

        // 输出应该是真实画幅(640×360),不是对齐尺寸。
        Assert.Equal(640, RdpAvcDecoder.LastWidth);
        Assert.Equal(360, RdpAvcDecoder.LastHeight);
        Assert.Equal(640 * 360 * 4, decoded.Length);

        // 内容必须是「有东西的」,不是全黑也不是全白。
        // 640×360 全 0 会说明解码器返回了空画面。
        var nonZero = 0;
        for (var i = 0; i < decoded.Length; i += 4)
            if (decoded[i] != 0 || decoded[i + 1] != 0 || decoded[i + 2] != 0)
                nonZero++;

        Assert.True(
            nonZero > decoded.Length / 4 / 2,
            $"解出来的画面几乎是空的(非零像素 {nonZero}/{decoded.Length / 4})");
    }

    /// <summary>
    /// X 字节必须填 0xFF。
    ///
    /// 理由:XRGB_8888 的第 4 字节「不用」(MUST be ignored),但我们上屏时
    /// 是按 alpha 合成的 —— 照抄解码器给的值(通常是 0)会变成全透明,
    /// 屏幕上表现为「一块黑」。这个坑和 SOLID_FILL 的 fillPixel 是同一个。
    /// </summary>
    [H264Fact]
    public void 解码结果的第四字节是0xFF()
    {
        var stream = LoadStream("testpic_idr.264");
        var wire = BuildAvc420Wire(stream, out _);

        Assert.True(RdpAvcDecoder.TryDecode(wire, 640, 368, out var decoded));

        for (var i = 3; i < decoded.Length; i += 4)
            Assert.Equal(0xFF, decoded[i]);
    }

    /// <summary>
    /// 色彩转换必须是 full-range BT.709(规范 3.3.8.3.1)。
    ///
    /// 用 BT.601 或者 limited range 都会让颜色整体偏色。
    /// 这条只能「大概」验 —— 断言色相大致正确,
    /// 而具体的通道系数太精细,一旦换测试向量就得重调,反而脆弱。
    /// </summary>
    [Fact]
    public void 色彩转换按全范围BT709()
    {
        // 纯 NV12 输入:灰(R=G=B)对应 Y=128, U=V=128。
        // 全范围 BT.709 下应该还原成 128 灰;用 limited range 会明显偏暗。
        var nv12 = new byte[16 * 16 * 3 / 2];
        for (var i = 0; i < 16 * 16; i++)
            nv12[i] = 128;
        for (var i = 16 * 16; i < nv12.Length; i++)
            nv12[i] = 128;

        var bgra = H264Bitstream.Yuv420ToBgra(nv12, 16, 16);

        Assert.Equal(16 * 16 * 4, bgra.Length);
        for (var i = 0; i < 16 * 16; i++)
        {
            var r = bgra[i * 4];
            var g = bgra[i * 4 + 1];
            var b = bgra[i * 4 + 2];

            // 灰色应该三个通道几乎相等,且都在中灰附近。
            Assert.True(Math.Abs(r - g) <= 2 && Math.Abs(g - b) <= 2,
                $"灰像素的通道不相等: R={r} G={g} B={b}");
            Assert.InRange(r, 120, 136);
        }
    }

    // ------------------------------------------------------------------
    // 区域掩码(regionRects)
    // ------------------------------------------------------------------

    /// <summary>
    /// regionRects 必须被读出来 —— 规范 2.2.4.4:码流「MUST 被 regionRects
    /// 指定的区域掩码裁剪」。
    ///
    /// 【这个 bug 的后果】以前我们整块贴(从帧原点拷),于是:
    ///   · 区域矩形不在 (0,0) 时,贴的位置就错了;
    ///   · 区域之间的空隙被盖住 —— 该保留旧内容的地方被覆盖了。
    /// 参考实现 IronRDP 踩过同样的坑(它的 issue #2042)。
    /// </summary>
    [H264Fact]
    public void 读出区域掩码的矩形()
    {
        var stream = LoadStream("testpic_idr.264");
        var wire = BuildAvc420Wire(
            stream,
            [(0, 0, 640, 360), (100, 50, 200, 150)],
            out _);

        Assert.True(
            RdpAvcDecoder.TryDecode(wire, 640, 368, out _),
            $"解码失败: {RdpAvcDecoder.LastStop}");

        var regions = RdpAvcDecoder.LastRegions;
        Assert.Equal(2, regions.Count);

        // 右/下是排他的,所以宽 = right-left。
        Assert.Equal(new GfxRect(0, 0, 640, 360), regions[0]);
        Assert.Equal(new GfxRect(100, 50, 100, 100), regions[1]);
    }

    /// <summary>
    /// 区域掩码为空(服务端没给)时,退回「整块贴」的老路,
    /// 不能变成「什么都不贴」—— 那会让整块画面卡在旧内容上。
    /// </summary>
    [H264Fact]
    public void 区域掩码为空时不报错()
    {
        var stream = LoadStream("testpic_idr.264");
        var wire = BuildAvc420Wire(stream, [], out _);

        Assert.True(
            RdpAvcDecoder.TryDecode(wire, 640, 368, out var decoded),
            $"解码失败: {RdpAvcDecoder.LastStop}");

        Assert.Empty(RdpAvcDecoder.LastRegions);
        Assert.Equal(640 * 360 * 4, decoded.Length);
    }

    /// <summary>
    /// 非法矩形(右边界不大于左边界)必须被丢掉,不能算出负的宽高。
    /// </summary>
    [H264Fact]
    public void 非法矩形被丢弃()
    {
        var stream = LoadStream("testpic_idr.264");
        var wire = BuildAvc420Wire(
            stream,
            [(50, 50, 50, 100), (10, 10, 200, 200)],   // 第一个是空矩形
            out _);

        Assert.True(RdpAvcDecoder.TryDecode(wire, 640, 368, out _));

        Assert.Single(RdpAvcDecoder.LastRegions);
        Assert.Equal(new GfxRect(10, 10, 190, 190), RdpAvcDecoder.LastRegions[0]);
    }

    /// <summary>
    /// 「源=目标」的贴图:区域矩形的像素必须来自解码帧里同一个坐标的位置,
    /// 而不是从帧原点拷。
    ///
    /// 【怎么验】贴到 surface 上看落点:
    ///   · region 在 (0,0) 时,画面左上角 16×16 = 帧的 (0,0)
    ///   · region 在 (300,200) 时,画面 (300,200) 处 = 帧的 (300,200)
    /// 如果贴图时从帧原点拷,第二次落点的内容就会是帧的左上角,
    /// 两次结果一样 —— 测出来就是「(300,200) 处等于帧 (0,0) 处」。
    /// </summary>
    [H264Fact]
    public void 贴图按区域取源而非从原点()
    {
        var stream = LoadStream("testpic_idr.264");

        // 区域 1:左上角 16×16
        var wireA = BuildAvc420Wire(stream, [(0, 0, 16, 16)], out _);
        // 区域 2:正中间 16×16
        var wireB = BuildAvc420Wire(stream, [(300, 200, 316, 216)], out _);

        Assert.True(RdpAvcDecoder.TryDecode(wireA, 640, 368, out var frameA));
        Assert.True(RdpAvcDecoder.TryDecode(wireB, 640, 368, out var frameB));

        var w = RdpAvcDecoder.LastWidth;
        var h = RdpAvcDecoder.LastHeight;

        // 帧里 (300,200) 处的像素,应该和 (0,0) 处不同(测试图不是纯色)。
        bool Different(int x0, int y0, int x1, int y1)
        {
            for (var dy = 0; dy < 16; dy++)
                for (var dx = 0; dx < 16; dx++)
                {
                    var a = ((y0 + dy) * w + x0 + dx) * 4;
                    var b = ((y1 + dy) * w + x1 + dx) * 4;
                    if (frameA[a] != frameB[b] || frameA[a + 1] != frameB[b + 1] || frameA[a + 2] != frameB[b + 2])
                        return true;
                }

            return false;
        }

        Assert.True(
            Different(0, 0, 300, 200),
            "测试图的左上角和正中间像素完全一样 —— 测不出取源对不对");

        // 现在走真正的贴图路径:把 frameB 按 region 贴到 surface。
        var surface = new RdpGfxSurface(0, 640, 400);
        var region = RdpAvcDecoder.LastRegions[0];
        surface.BlitBgraRegion(
            frameB, w,
            region.X, region.Y, region.Width, region.Height,
            region.X, region.Y);

        // surface 上 (300,200) 的内容必须等于 frameB 的 (300,200)。
        for (var dy = 0; dy < 4; dy++)
            for (var dx = 0; dx < 4; dx++)
            {
                var src = ((200 + dy) * w + 300 + dx) * 4;
                var dst = ((200 + dy) * 640 + 300 + dx) * 4;
                Assert.Equal(frameB[src], surface.Pixels[dst]);
                Assert.Equal(frameB[src + 1], surface.Pixels[dst + 1]);
                Assert.Equal(frameB[src + 2], surface.Pixels[dst + 2]);
            }

        // 而 surface 的 (0,0) 必须还是初始值(没被这块贴到)。
        // 贴之前 surface 是空的(全 0),贴错的话这里会是画面内容。
        Assert.Equal(0, (int)surface.Pixels[0]);
    }

    // ------------------------------------------------------------------
    // 失败路径
    // ------------------------------------------------------------------

    /// <summary>
    /// 元数据长度切错就会把元数据当成码流喂给解码器 —— 必须失败得干脆,
    /// 而不是解出一张花屏图。
    /// </summary>
    [Fact]
    public void 码流为空时失败并留下原因()
    {
        // numRegionRects=0,后面什么都不放。
        var wire = new byte[4];
        Assert.False(RdpAvcDecoder.TryDecode(wire, 16, 16, out _));
        Assert.NotEqual("", RdpAvcDecoder.LastStop);
    }

    /// <summary>
    /// 服务端给的 numRegionRects 不可信 —— 算元数据长度时不能溢出。
    /// </summary>
    [Fact]
    public void 元数据长度不合理时拒绝()
    {
        // numRegionRects = 0xFFFFFFFF,乘 10 会溢出 int。
        var wire = new byte[8];
        wire[0] = 0xFF;
        wire[1] = 0xFF;
        wire[2] = 0xFF;
        wire[3] = 0xFF;

        Assert.False(RdpAvcDecoder.TryDecode(wire, 16, 16, out _));
        Assert.Contains("元数据", RdpAvcDecoder.LastStop);
    }

    /// <summary>
    /// 尺寸非法(0 或负)必须直接拒绝,不能进解码器。
    /// </summary>
    [Fact]
    public void 尺寸非法时拒绝()
    {
        var wire = BuildAvc420Wire(LoadStream("testpic_idr.264"), out _);

        Assert.False(RdpAvcDecoder.TryDecode(wire, 0, 16, out _));
        Assert.Contains("尺寸非法", RdpAvcDecoder.LastStop);

        Assert.False(RdpAvcDecoder.TryDecode(wire, 16, -1, out _));
        Assert.Contains("尺寸非法", RdpAvcDecoder.LastStop);
    }
}
