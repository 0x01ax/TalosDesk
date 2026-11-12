using System.Runtime.InteropServices;
using Windows.Win32.Media.MediaFoundation;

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
    private readonly MediaFoundationH264Session? _luma;

    /// <summary>辅助视图解码器(色度,含 B4/B5/B6~B9)。</summary>
    private readonly MediaFoundationH264Session? _chroma;

    /// <summary>最近一次解码出来的 YUV444(缓存,给 LC=2 的纯色度帧配对用)。</summary>
    private byte[]? _y444;
    private byte[]? _u444;
    private byte[]? _v444;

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

    private readonly bool _v2Mode;
    private bool _disposed;

    /// <summary>最近一次失败的原因。</summary>
    public string LastStop { get; private set; } = "";

    /// <summary>最近一次解出来的画面宽(未对齐)。</summary>
    public int Width => _width;

    /// <summary>最近一次解出来的画面高(未对齐)。</summary>
    public int Height => _height;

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

        var luma = MediaFoundationH264Session.TryOpen(out note);
        if (luma is null)
        {
            LastStop = note;
            return;
        }

        _luma = luma;

        // 辅助视图用独立的解码器 —— FreeRDP 也是主/辅各一个 H264_CONTEXT。
        // 规范说两个子流「由同一个解码器当作一条流来解」,但线格式上它们
        // 是两段独立的码流(各自带自己的 SPS/PPS),分成两个解码器更稳。
        _chroma = MediaFoundationH264Session.TryOpen(out _);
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
                if (!TryDecodeSubStream(_luma, stream1, alignedW, alignedH, out luma, out lumaRegions))
                {
                    LastStop = $"主视图解码失败:{LastStop}";
                    return false;
                }
            }

            if (hasSecond)
            {
                var second = firstIsLuma ? data[(headerLen + len1)..] : stream1;
                if (!TryDecodeSubStream(_chroma, second, alignedW, alignedH, out chroma, out chromaRegions))
                {
                    LastStop = $"辅助视图解码失败:{LastStop}";
                    return false;
                }
            }

            if (luma is null && chroma is null)
            {
                LastStop = "既没有主视图也没有辅助视图";
                return false;
            }

            // ---- 合成 YUV444 ----
            var width = alignedW;
            var height = alignedH;

            // 主视图和辅助视图合成到**同一张** YUV444 上:
            // 主视图给 B1/B2/B3,辅助视图给 B4/B5/B6(+/B7/B8/B9)。
            // 规范 3.3.8.3.2:色度子帧里的宏块要用「上一个色度子帧里
            // 对应矩形的 Y,U,V」配合当前色度子帧 —— 也就是色度是跨帧累积的。
            //
            // 【★ 缓冲复用】这三张平面各 2560×1440 = 3.5MB,每帧 new 三个就是
            // 每帧 10.5MB 的垃圾 —— 30fps 下是 315MB/s,GC 会一直 scavenge,
            // 停顿直接体现为「画面一顿一顿」。复用之后零分配。
            EnsurePlanes(width, height);

            if (luma is not null)
            {
                RdpAvc444Decoder.LumaToYuv444(luma, _y444!, _u444!, _v444!, width, height);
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

            bgra = RdpAvc444Decoder.Yuv444ToBgra(_y444!, _u444!, _v444!, width, height);
            _width = destWidth;
            _height = destHeight;
            regions = lumaRegions.Count > 0 ? lumaRegions : chromaRegions;
            return true;
        }
        catch (Exception ex)
        {
            LastStop = ex.Message;
            return false;
        }
    }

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
        if (_y444 is null || _y444.Length != need)
        {
            _y444 = new byte[need];
            _u444 = new byte[need];
            _v444 = new byte[need];
        }
    }

    /// <summary>
    /// 解一个 RFX_AVC420_BITMAP_STREAM(元数据 + 码流),输出 NV12。
    ///
    /// 【注意:元数据里的 regionRects 只是「哪些区域变了」的提示,
    /// 不是要贴的矩形。】AVC444v2 的辅助视图布局是按**整个帧宽**算的
    /// (FreeRDP 的 detect_changes 注释写得很清楚:
    /// "in AVC444v2 the auxiliary view is laid out by the frame width, not by screen position"),
    /// 所以只贴 regionRects 会漏掉画面。
    /// 因此这里只取元数据做诊断,实际贴图时用整块。
    /// </summary>
    private bool TryDecodeSubStream(
        MediaFoundationH264Session? session,
        ReadOnlySpan<byte> data, int alignedW, int alignedH,
        out byte[] nv12, out List<GfxRect> regions)
    {
        nv12 = [];
        regions = [];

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

        var annexB = stream.ToArray();

        // 真实尺寸以 SPS 为准(对齐前的画幅)。SPS 只在 IDR 帧里出现,
        // 之后的 P 帧沿用缓存的画幅。
        if (H264Sps.TryParse(annexB, out var realW, out var realH) && realW > 0 && realH > 0)
        {
            session.SetSize((realW + 15) & ~15, (realH + 15) & ~15);
        }

        session.Push(annexB);

        if (!session.TryTakeFrame(out nv12) || nv12.Length == 0)
        {
            LastStop = "解码器暂时没有可用的画面";
            return false;
        }

        return true;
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
