using TalosDesk.Platform;

namespace TalosDesk.Rdp;

/// <summary>
/// 常驻的 AVC444 / AVC444v2 解码会话。
///
/// 【★ 为什么必须有这个】
/// AVC444(MS-RDPEGFX 2.2.4.5/2.2.4.6)的码块和 AVC420 完全不同:
///
///  1) **码块是一条连续的码流,不是各自独立的。**
///     实测(192.0.2.10 抓的 38 块):
///       块 000 = AUD, SPS, PPS, SEI×2, IDR×4  → 一个访问单元
///       块 001 = AUD, P×4(无 SPS/PPS)          → 一个访问单元
///     frame_num 从 0 到 37 严格连续,证实它们是同一条码流里的连续帧。
///     P 帧要引用前一帧,参考帧存在解码器的 DPB 里 ——
///     每块新开一个解码器,DPB 就是空的,P 帧全解不出来。
///
///  2) **一帧 = 一个访问单元 = 多个 slice。**
///     每个画面都是 4 个 slice。按「遇到一个 VCL NAL 就切一刀」的方式切,
///     一帧会被拆成 4 个 AU 喂进去 —— 解码器每次只拿到 1/4 帧,
///     永远拼不完整,ProcessOutput 一直返回 MF_E_TRANSFORM_NEED_MORE_INPUT。
///     正确的切分依据是 **AUD(NAL type 9)**:AUD 到下一个 AUD 之间 = 一个 AU。
///
///  3) **Media Foundation 的 H.264 解码器是异步的。**
///     解码在后台线程做,ProcessOutput 只能拿到「已经解好」的帧。
///     实测:喂完 38 块立刻 DRAIN 只出 15 帧(后台没解完,DRAIN 把剩下的丢了);
///     喂的过程中每块之间停 2ms 再 DRAIN,38 帧**一帧不差**全部出齐。
///     → 所以必须「持续喂 + 持续取」的流水线,不能每块独立解码。
///
/// 【LC 与两个子流的配对】
/// AVC444 的 4 字节头里高 2 位是 LC:
///   0x0 = 流1 是主视图(YUV420),流2 是辅助视图(Chroma420)
///   0x1 = 只有主视图,色度留到后续帧
///   0x2 = 只有辅助视图,要和**之前**的主视图配对
///   0x3 = 非法
/// 实测服务端的 AVC444v2 发的全是 LC=1(只发主视图)，
/// 辅助视图(色度)在抓包窗口内没出现。
/// </summary>
internal sealed class RdpAvc444Session : IDisposable
{
    /// <summary>主视图解码器(YUV420,含 B1/B2/B3)。</summary>
    private readonly IH264Session? _luma;

    /// <summary>辅助视图解码器(色度,含 B4/B5/B6~B9)。</summary>
    private readonly IH264Session? _chroma;

    /// <summary>最近一次解码出来的 YUV444(缓存,给 LC=2 的纯色度帧配对用)。</summary>
    private byte[]? _y444;
    private byte[]? _u444;
    private byte[]? _v444;

    /// <summary>BGRA 输出缓冲(按尺寸复用,避免每帧几 MB 的大对象堆分配)。</summary>
    private byte[]? _bgra;

    /// <summary>
    /// 有没有收到过主视图(LC=1 或 LC=0 的第一路)。
    ///
    /// 【为什么需要这个标记】缓冲改成复用之后,<c>_y444</c> 就永远不为 null 了 ——
    /// 但「缓冲存在」和「已经有可配对的主视图」是两回事:
    /// LC=2 的纯色度帧必须跟**之前**的主视图配对,
    /// 如果第一帧就是纯色度(没有主视图),那就没有底色可配,只能报错。
    /// </summary>
    private bool _hasLuma;

    private int _width;
    private int _height;

    /// <summary>三张平面的实际尺寸(按 16 对齐后)。</summary>
    private int _planeWidth;
    private int _planeHeight;

    private readonly bool _v2Mode;
    private bool _disposed;

    /// <summary>与所属 RDP 客户端共用账本,解码包含后端等待和 NV12 提取。</summary>
    internal RenderPerformance? Performance { get; set; }

    /// <summary>最近一次失败的原因。</summary>
    public string LastStop { get; private set; } = "";

    /// <summary>
    /// 上一次 <see cref="TryDecode"/> 返回 false 是因为「解码器还在后台解、这一块暂时没吐帧」,
    /// 而不是码流坏了。
    ///
    /// 异步解码器在画面刚恢复/刚建会话时偶尔晚一拍出帧。这种情况不该计成解码失败
    /// (否则日志满是 H264 失败),也不该拿旧帧顶上,跳过这一块等下一块即可。
    /// </summary>
    public bool AwaitingOutput { get; private set; }

    /// <summary>最近一次解出来的画面宽(未对齐)。</summary>
    public int Width => _width;

    /// <summary>最近一次解出来的画面高(未对齐)。</summary>
    public int Height => _height;

    /// <summary>
    /// 解出来的 BGRA 的**行距**(每行多少像素)。
    ///
    /// 【★★ 贴图时必须用这个宽度,不能用 <see cref="Width"/>】
    /// BGRA 是按「按 16 对齐的画幅」生成的(比如 1460×850 → 1472×864),
    /// 它的行距就是 1472。而 <see cref="Width"/> 是 1460(真实画幅)。
    ///
    /// 贴图时若按 1460 当行距,每行就会少 12 像素,
    /// 逐行累积剪切 —— 画面被斜着切开,表现为**满屏噪点**。
    /// 而且解码统计会显示「零失败」,极难定位:
    /// 数据全是对的,只是贴的时候行距算错了。
    ///
    /// 规范 2.2.4.4:H.264 码流的宽高 MUST 按 16 对齐 ——
    /// 对齐出来的那部分画面本来就不该贴出去。
    /// </summary>
    public int Stride => _planeWidth;

    /// <summary>解出来的 BGRA 的高度(对齐后)。</summary>
    public int AlignedHeight => _planeHeight;

    /// <summary>
    /// 解码器**实际输出**的画幅(MF 报告的裁剪后尺寸)。
    ///
    /// 【★★ 平面尺寸必须跟着它走,不能自己算】
    /// MF 的 H.264 解码器输出的是**裁剪后**的尺寸 ——
    /// 1460×850 的画面被编码成 1472×864 的宏块画幅,
    /// 但 SPS 里带 frame_cropping_offset,解码后裁回 1460×850。
    ///
    /// 我们之前按「对齐尺寸」分配平面、按「对齐尺寸」取字节,
    /// 实际输出却只有 1460×850 —— 色度平面整体错位,
    /// 每行色度取自错误位置 → **横向条纹**。
    ///
    /// 所以:解码完拿到帧之后,要用 MF 报告的真实尺寸来铺 YUV444。
    /// </summary>
    public int DecodedWidth { get; private set; }

    /// <summary>解码器实际输出的画幅高。</summary>
    public int DecodedHeight { get; private set; }

    /// <summary>
    /// 开一个 AVC444 解码会话。
    /// </summary>
    /// <param name="v2Mode">true = AVC444v2。</param>
    /// <param name="note">开不出来的原因。</param>
    public static RdpAvc444Session? TryOpen(bool v2Mode, out string note)
    {
        var session = new RdpAvc444Session(v2Mode, out note);
        if (session.LastStop.Length > 0)
        {
            session.Dispose();
            return null;
        }

        return session;
    }

    /// <summary>
    /// 开一个 AVC444 / AVC444v2 解码会话。
    /// </summary>
    /// <param name="v2Mode">true = AVC444v2(辅助视图布局不同)。</param>
    /// <param name="note">开不出来的原因。</param>
    public RdpAvc444Session(bool v2Mode, out string note)
    {
        _v2Mode = v2Mode;

        var decoder = PlatformServices.H264;
        if (decoder is null)
        {
            note = "未注册 H.264 解码实现";
            LastStop = note;
            return;
        }

        var luma = decoder.TryOpenSession(out note);
        if (luma is null)
        {
            LastStop = note;
            return;
        }

        _luma = luma;

        // 辅助视图用独立的解码器 —— FreeRDP 也是主/辅各一个 H264_CONTEXT。
        // 规范说两个子流「由同一个解码器当作一条流来解」,但线格式上它们
        // 是两段独立的码流(各自带自己的 SPS/PPS),分成两个解码器更稳。
        _chroma = decoder.TryOpenSession(out _);
    }

    /// <summary>
    /// 解一块 AVC444 / AVC444v2。
    ///
    /// 【返回的像素】bgra 是每像素 4 字节的 B,G,R,A(A 固定 0xFF)。
    /// </summary>
    public bool TryDecode(
        ReadOnlySpan<byte> data, int destWidth, int destHeight,
        out byte[] bgra, out List<GfxRect> regions)
    {
        bgra = [];
        regions = [];
        LastStop = "";
        AwaitingOutput = false;

        if (destWidth <= 0 || destHeight <= 0)
        {
            LastStop = $"尺寸非法 {destWidth}x{destHeight}";
            return false;
        }

        if (data.Length < 4)
        {
            LastStop = "AVC444 头太短";
            return false;
        }

        // ---- 拆头:低 30 位是第一个子流长度,高 2 位是 LC ----
        var info = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data);
        var len1 = (int)(info & 0x3FFFFFFF);
        var lc = (int)((info >> 30) & 0x03);

        if (lc == 0x03)
        {
            LastStop = "LC=0x03 是非法状态(规范 2.2.4.5)";
            return false;
        }

        const int headerLen = 4;
        if (headerLen + len1 > data.Length)
        {
            LastStop = $"第一个子流长度不合理 {len1}";
            return false;
        }

        // LC 决定哪一路是主视图(Y)、哪一路是辅助视图(色度)。
        var firstIsLuma = lc != 0x02;

        var stream1 = data[headerLen..(headerLen + len1)];
        var hasSecond = lc != 0x01;

        try
        {
            // 规范 2.2.4.4:H.264 码流的宽高 MUST 按 16 对齐。
            var alignedW = (destWidth + 15) & ~15;
            var alignedH = (destHeight + 15) & ~15;

            byte[]? luma = null;
            byte[]? chroma = null;
            var lumaRegions = new List<GfxRect>();
            var chromaRegions = new List<GfxRect>();

            if (firstIsLuma)
            {
                if (!TryDecodeSubStream(
                        _luma, stream1, alignedW, alignedH,
                        out luma, out lumaRegions, out var lumaAwaiting))
                {
                    if (lumaAwaiting)
                    {
                        AwaitingOutput = true;
                        LastStop = $"主视图暂时没有新画面:{LastStop}";
                    }
                    else
                    {
                        LastStop = $"主视图解码失败:{LastStop}";
                    }
                    return false;
                }
            }

            if (hasSecond)
            {
                var second = firstIsLuma ? data[(headerLen + len1)..] : stream1;
                if (!TryDecodeSubStream(
                        _chroma, second, alignedW, alignedH,
                        out chroma, out chromaRegions, out var chromaAwaiting))
                {
                    if (chromaAwaiting)
                    {
                        AwaitingOutput = true;
                        LastStop = $"辅助视图暂时没有新画面:{LastStop}";
                    }
                    else
                    {
                        LastStop = $"辅助视图解码失败:{LastStop}";
                    }
                    return false;
                }
            }

            if (luma is null && chroma is null)
            {
                LastStop = "既没有主视图也没有辅助视图";
                return false;
            }

            // ---- 合成 YUV444 ----
            //
            // 【★★ 画幅必须用解码器**实际输出**的尺寸,不能用对齐尺寸】
            // MF 的 H.264 解码器输出的是**裁剪后**的尺寸:
            // 1460×850 的桌面被编码成 1472×864 的宏块画幅,
            // SPS 里的 frame_cropping_offset 让解码器裁回 1460×850。
            //
            // 我们如果按 1472×864 去取字节(以为输出是那个尺寸),
            // 色度平面就整体错位 → 每行色度取自错误位置 → **横向条纹**。
            //
            // 所以这里从解码器问出真实尺寸。
            var width = _luma?.DecodedWidth ?? 0;
            var height = _luma?.DecodedHeight ?? 0;
            if (width <= 0 || height <= 0)
            {
                width = alignedW;
                height = alignedH;
            }

            DecodedWidth = width;
            DecodedHeight = height;

            // 主视图和辅助视图合成到**同一张** YUV444 上:
            // 主视图给 B1/B2/B3,辅助视图给 B4/B5/B6(+/B7/B8/B9)。
            // 规范 3.3.8.3.2:色度子帧里的宏块要用「上一个色度子帧里
            // 对应矩形的 Y,U,V」配合当前色度子帧 —— 也就是色度是跨帧累积的。
            //
            // 【★ 缓冲复用】这三张平面各 2560×1440 = 3.5MB,每帧 new 三个就是
            // 每帧 10.5MB 的垃圾 —— 30fps 下是 315MB/s,GC 会一直 scavenge,
            // 停顿直接体现为「画面一顿一顿」。复用之后零分配。
            var planesStarted = Performance?.Start() ?? 0;
            EnsurePlanes(width, height);

            // 【★ 只转换这一帧真正更新到的区域】服务端大多数帧只给 1~4 个很小的
            // regionRects。以前不管多小都对整幅解码帧做 YUV444 合成再整幅转 BGRA ——
            // 2560×1440 一帧就要十几毫秒,而且跑在读包线程上,直接拖慢整个会话。
            // 现在:区域非空且覆盖率 < 75% 时只更新/转换这些矩形;区域为空或
            // 覆盖面接近整屏时仍走全帧路径。三张 YUV444 平面本身是跨帧累积的
            // (LC=2 的纯色度帧要和之前的主视图配对),只改新矩形不会破坏它。
            var outRegions = lumaRegions.Count > 0 ? lumaRegions : chromaRegions;
            var framePixels = (long)width * height;
            var lumaFull = NeedsFullFrame(lumaRegions, framePixels);
            var outFull = NeedsFullFrame(outRegions, framePixels);

            if (luma is not null)
            {
                if (lumaFull)
                {
                    RdpAvc444Decoder.LumaToYuv444(luma, _y444!, _u444!, _v444!, width, height);
                }
                else
                {
                    foreach (var region in lumaRegions)
                    {
                        RdpAvc444Decoder.LumaToYuv444Region(
                            luma, _y444!, _u444!, _v444!, width, height,
                            region.X, region.Y, region.Width, region.Height);
                    }
                }
                _hasLuma = true;
            }
            else if (!_hasLuma)
            {
                LastStop = "只有辅助视图,但还没有可配对的主视图";
                return false;
            }

            if (chroma is not null)
            {
                if (_v2Mode)
                    RdpAvc444Decoder.ChromaV2ToYuv444(chroma, _u444!, _v444!, width, height);
                else
                    RdpAvc444Decoder.ChromaV1ToYuv444(chroma, _u444!, _v444!, width, height);
            }

            Performance?.Finish(RenderStage.AvcPlanes, planesStarted);
            var colorStarted = Performance?.Start() ?? 0;

            // 【★ BGRA 也复用】全屏 BGRA 在 1710×930 约 6.4MB(2560×1440 约 14MB),
            // 每帧 new 一块会直接进大对象堆;整屏刷新 30fps 下几百 MB/s 的垃圾
            // 会触发 Gen2 GC 停顿,鼠标输入和上屏一起卡住。
            var needBgra = width * height * 4;
            var bgraBuf = _bgra;
            if (bgraBuf is null || bgraBuf.Length != needBgra)
            {
                bgraBuf = new byte[needBgra];
                _bgra = bgraBuf;
            }

            if (outFull)
            {
                RdpAvc444Decoder.Yuv444ToBgra(_y444!, _u444!, _v444!, width, height, bgraBuf);
            }
            else
            {
                foreach (var region in outRegions)
                {
                    RdpAvc444Decoder.Yuv444ToBgraRegion(
                        _y444!, _u444!, _v444!, width, height,
                        region.X, region.Y, region.Width, region.Height, bgraBuf);
                }
            }
            Performance?.Finish(RenderStage.AvcColor, colorStarted);
            bgra = bgraBuf;
            LastFrame = bgra;
            _width = destWidth;
            _height = destHeight;
            regions = outRegions;
            return true;
        }
        catch (Exception ex)
        {
            LastStop = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 把当前的三张 YUV444 平面交出去(诊断用)。
    ///
    /// 【为什么要有】屏幕上全是噪点时,光看最终画面分不清是哪一层带进来的:
    ///   · Y 平面就是花的  → MF 解码本身就错了;
    ///   · Y 正常、U/V 是花的 → YUV444 展开写错了;
    ///   · 三张都正常、只有 RGB 花 → YUV444→BGRA 转错了。
    /// 把三张平面分别落成 PNG,对着看就能一步定位。
    /// </summary>
    public (byte[] Y, byte[] U, byte[] V, int Width, int Height)? DumpPlanes()
    {
        if (_y444 is null || _u444 is null || _v444 is null)
            return null;

        return (_y444, _u444, _v444, _planeWidth, _planeHeight);
    }

    /// <summary>最近一次解出来的 BGRA(诊断用)。</summary>
    public byte[] LastFrame { get; private set; } = [];

    /// <summary>
    /// 直接把一段 Annex B 码流喂给主视图解码器(诊断用,不合成 YUV444)。
    /// </summary>
    public void Feed(byte[] annexB) => _luma?.Push(annexB);

    /// <summary>
    /// 确保三张 YUV444 平面缓冲存在且尺寸对得上。
    ///
    /// 【为什么复用而不是每帧 new】
    /// 2560×1440 一张平面 3.5MB,三张 10.5MB。30fps 下每帧新建就是
    /// 315MB/s 的垃圾 —— Gen0 GC 会被逼着不停 scavenge,停顿直接表现为
    /// 「画面一顿一顿」。复用之后这条路径零分配。
    ///
    /// 尺寸变了(改分辨率)就重新分配;尺寸没变就原地留着。
    /// </summary>
    private void EnsurePlanes(int width, int height)
    {
        var need = width * height;
        // 尺寸变了(改分辨率)要连同 _hasLuma 一起清掉 —— 新缓冲是空的,
        // 跟旧分辨率的主视图拼不成 YUV444;只改宽高而面积碰巧相等也要重分。
        if (_y444 is null || _planeWidth != width || _planeHeight != height ||
            _y444.Length != need)
        {
            _y444 = new byte[need];
            _u444 = new byte[need];
            _v444 = new byte[need];
            _hasLuma = false;
        }

        _planeWidth = width;
        _planeHeight = height;
    }

    /// <summary>
    /// 这一帧是否要对整幅做 YUV444 转换。
    ///
    /// 区域为空(服务端没给 regionRects)或者几块区域加起来盖住了大半帧时,
    /// 整幅做更简单也更划算;只有小面积更新才走区域限定路径。
    /// </summary>
    private static bool NeedsFullFrame(List<GfxRect> regions, long framePixels)
    {
        if (regions.Count == 0 || framePixels <= 0)
            return true;

        long covered = 0;
        foreach (var region in regions)
            covered += (long)Math.Max(0, region.Width) * Math.Max(0, region.Height);

        return covered * 4 >= framePixels * 3;   // 覆盖 ≥ 75%:整幅更划算
    }

    /// <summary>
    /// 解一个 RFX_AVC420_BITMAP_STREAM(元数据 + 码流),输出 NV12。
    ///
    /// 【regionRects 要原样带出去】规范 2.2.4.4:码流「MUST 被 regionRects
    /// 指定的区域掩码裁剪」,destRect 只是包围盒。包围盒内、regionRects 之外的
    /// 像素是解码参考帧里的陈旧内容,不能贴到桌面(否则半透明浮层底下会透出
    /// 旧画面,即「重影」)。矩形列表交回调用方,由贴图那一步逐块贴。
    /// AVC444v2 的辅助视图是按整个帧宽布局的,但色度已经合成为全分辨率的
    /// YUV444 平面,像素坐标与主视图一致,不影响逐块贴。
    /// </summary>
    private bool TryDecodeSubStream(
        IH264Session? session,
        ReadOnlySpan<byte> data, int alignedW, int alignedH,
        out byte[] nv12, out List<GfxRect> regions, out bool noOutput)
    {
        nv12 = [];
        regions = [];
        noOutput = false;

        if (session is null)
        {
            LastStop = "解码会话未就绪";
            return false;
        }

        if (data.Length < 4)
        {
            LastStop = "子流元数据太短";
            return false;
        }

        var numRegions = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data);
        var metaLen = 4L + (long)numRegions * 10;
        if (numRegions > 0x10000 || metaLen > data.Length)
        {
            LastStop = $"子流元数据长度不合理 numRegions={numRegions}";
            return false;
        }

        regions = RdpAvc444Decoder.ParseRegions(data, numRegions);

        var stream = data[(int)metaLen..];
        if (stream.Length == 0)
        {
            LastStop = "子流码流为空";
            return false;
        }

        // 真实尺寸以 SPS 为准(对齐前的画幅)。SPS 只在 IDR 帧里出现,
        // 之后的 P 帧沿用缓存的画幅。全程直接读调用方切片,不拷码流。
        if (H264Sps.TryParse(stream, out var realW, out var realH) && realW > 0 && realH > 0)
        {
            session.SetSize((realW + 15) & ~15, (realH + 15) & ~15);
        }

        var started = Performance?.Start() ?? 0;
        try
        {
            session.Push(stream);

            if (!session.TryTakeFrame(out nv12) || nv12.Length == 0)
            {
                LastStop = "解码器暂时没有可用的画面";
                noOutput = true;
                return false;
            }

            return true;
        }
        finally
        {
            Performance?.Finish(RenderStage.AvcDecode, started, stream.Length);
        }
    }
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _luma?.Dispose();
        _chroma?.Dispose();
    }
}
