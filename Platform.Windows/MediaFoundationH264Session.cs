using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using TalosDesk.Platform;
using Windows.Win32.Media.MediaFoundation;

namespace TalosDesk.Rdp;

/// <summary>
/// 常驻的 H.264 解码会话 —— 一个 IMFTransform 连续解码**一条**码流。
///
/// 【为什么不能每块开一个新解码器】
/// AVC444 的码块是一条**连续的**码流(实测 frame_num 从 0 到 37 严格连续),
/// H.264 的 P 帧(非 IDR)要引用前一帧做参考,这个参考帧放在解码器的
/// DPB(Decoded Picture Buffer)里。每块新开一个解码器 → DPB 是空的 → P 帧解不出来。
///
/// 【★ 访问单元(AU)必须按 AUD 切,不能按 VCL NAL 切】
/// 一帧可能被编码成**多个 slice**(实测每个画面都是 4 个 slice)。
/// H.264 里「一帧」= 一组 slice,而解码器要收齐这一组才吐一帧。
/// 如果按「遇到一个 VCL NAL(type 1/5)就切一刀」的方式切,
/// 一帧就被拆成 4 个 AU 喂进去 —— 解码器每次只拿到 1/4 帧,
/// 永远拼不完整 → ProcessOutput 一直返回 MF_E_TRANSFORM_NEED_MORE_INPUT。
///
/// 正确的切分依据是 **AUD(NAL type 9,访问单元分隔符)**:
/// AUD 到下一个 AUD 之间,就是完整的一帧(一个 AU)。
///
/// 【★ Media Foundation 的 H.264 解码器是异步的】
/// 解码在**后台线程**做,ProcessOutput 只能拿到「已经解好」的帧。
/// 实测(38 块真实码流):
///   · 喂完 38 块立刻 DRAIN → 只出 15 帧(后台没解完,DRAIN 把剩下的丢了)
///   · 喂的过程中每块之间停 2ms → 38 帧**一帧不差**全部出齐
/// → 所以必须「持续喂 + 持续取」的流水线。
///   实测边喂边取:第 22 块起每块稳定出一帧,此后就一直跟得上。
///
/// 【为什么 AVC420 还是老样子】
/// MS-RDPEGFX 2.2.4.4 规定 AVC420 的每个码块 MUST 自包含(自带 SPS/PPS),
/// 所以 AVC420 仍然走「一块一次 DecodeCore」的老路(见 MediaFoundationH264)。
/// </summary>
internal sealed class MediaFoundationH264Session : IH264Session
{
    private IMFTransform? _transform;
    private int _width;
    private int _height;
    private long _time;
    private bool _disposed;

    /// <summary>最近一帧的画面。</summary>
    private byte[] _lastFrame = [];

    /// <summary>
    /// 复用的输出样本/缓冲 —— 以前每次取输出(包括还没出帧的空转)都新建 ~3.2MB 缓冲,
    /// 稳态每帧几次大对象堆分配,GC 停顿把读线程卡住就表现为画面一顿一顿。
    /// </summary>
    private readonly MfOutputSlot _outputSlot = new();

    /// <summary>本会话是否拉高了系统定时器粒度(Dispose 时要还回去)。</summary>
    private readonly bool _timerRaised;

    /// <summary>
    /// 自上次 <see cref="TryTakeFrame"/> 之后有没有解出**新**的一帧。
    ///
    /// 【为什么必须有这个标记】MF 解码器在后台线程干活,喂完一段码流时
    /// 输出可能还没就绪。以前 <see cref="TryTakeFrame"/> 不管有没有新帧都把
    /// <c>_lastFrame</c> 交出去 —— 旧画面被当成新帧反复上屏,还白做一遍
    /// 整帧的 YUV444→BGRA 转换。
    /// </summary>
    private bool _frameProduced;

    /// <summary>
    /// 开一个会话。
    /// </summary>
    /// <param name="note">开不出来的原因。</param>
    public static MediaFoundationH264Session? TryOpen(out string note)
    {
        var transform = MediaFoundationH264.TryCreateSession(out note);
        if (transform is null)
            return null;

        return new MediaFoundationH264Session(transform);
    }

    private MediaFoundationH264Session(IMFTransform transform)
    {
        _transform = transform;

        // 【为啥要提定时器粒度】进程默认时钟粒度 ~15.6ms:Thread.Sleep(1) 实际会睡 15.6ms,
        // Push 末尾等异步解码器出帧的轮询最坏能卡读线程 ~60ms。拉到 1ms 后 Sleep(1)
        // 真的一两毫秒就醒,解码流水线跟得上就不拖画面。
        _timerRaised = TimeBeginPeriod(1) == 0;
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);

    /// <summary>
    /// 喂一段 Annex B 码流。会按 AUD 切成访问单元,逐个喂给解码器,
    /// 每喂一个就把解码器吐出的帧取走(流控)。
    ///
    /// 解出来的帧通过 <see cref="TryTakeFrame"/> 取走。
    /// </summary>
    public void Push(ReadOnlySpan<byte> annexB)
    {
        var transform = _transform;
        if (transform is null || _disposed || annexB.Length == 0)
            return;

        var fedAny = false;
        var produced = false;

        if (H264Bitstream.TrySplitAccessUnitsByAudRanges(annexB, _auRanges))
        {
            foreach (var (offset, length) in _auRanges)
            {
                if (!FeedOne(transform, annexB.Slice(offset, length)))
                    break;

                fedAny = true;

                // 流控:把这一帧解出来的画面取走,别让解码器的输入队列堆满。
                // (队列满了 ProcessInput 会返回 MF_E_NOTACCEPTING,画面就断了。)
                produced |= DrainOutput();
            }
        }
        else
        {
            // 没有 AUD 的码流(old server 的 AVC420 等)退回按 VCL 切分的旧路径。
            foreach (var au in H264Bitstream.SplitAccessUnits(annexB.ToArray()))
            {
                if (!FeedOne(transform, au))
                    break;

                fedAny = true;
                produced |= DrainOutput();
            }
        }

        if (!fedAny || produced)
            return;

        // 【异步解码器的瞬时延迟】MF 在后台线程解,刚喂完马上取可能还没出帧。
        // 短暂等几拍再取,把这一帧拿回来;仍取不到就留空(不再拿上一帧顶替),
        // 由上层按「解码器暂时没出画面」跳过这一块。
        //
        // 【为什么有 Stopwatch 上限】以前固定 4 次 Thread.Sleep(1);进程没拉高定时器粒度时
        // 一次就是一个 15.6ms 时钟拍,最坏卡读线程 ~60ms(双流翻倍)。现在定时器已拉到 1ms,
        // 同时用 Stopwatch 把总等待封在 10ms 内,不再按固定次数睡。
        var waited = Stopwatch.StartNew();
        while (!produced && waited.Elapsed.TotalMilliseconds < 10.0)
        {
            Thread.Sleep(1);
            produced = DrainOutput();
        }
    }

    /// <summary>
    /// 喂一个访问单元;遇到输入队列满(MF_E_NOTACCEPTING)先取空输出再重试一次。
    /// 以前直接 break,这一块剩下的访问单元全丢,后面的 P 帧缺了参考就是花屏/卡死。
    /// </summary>
    private bool FeedOne(IMFTransform transform, ReadOnlySpan<byte> au)
    {
        if (MediaFoundationH264.Feed(transform, au, _time, FrameDuration, out _))
        {
            _time += FrameDuration;
            return true;
        }

        if (MediaFoundationH264.LastInputHResult != MediaFoundationH264.HResultNotAccepting)
            return false;

        DrainOutput();
        if (!MediaFoundationH264.Feed(transform, au, _time, FrameDuration, out _))
            return false;

        _time += FrameDuration;
        return true;
    }

    /// <summary>按 AUD 切出来的 AU 区间(字段复用,避免每块分配)。</summary>
    private readonly List<(int Offset, int Length)> _auRanges = new();

    /// <summary>把解码器攒着的输出全部取走,只留最后一帧。返回这次有没有取到新的输出。</summary>
    private bool DrainOutput()
    {
        var transform = _transform;
        if (transform is null)
            return false;

        var got = false;
        for (var i = 0; i < 8; i++)
        {
            // 把上一帧的缓冲传进去复用:尺寸不变时原地写入,稳态零分配。
            if (!MediaFoundationH264.TryTakeOutput(
                transform, _width, _height, _lastFrame, _outputSlot, out var frame, out _))
                break;

            _lastFrame = frame;
            _frameProduced = true;
            got = true;

            // 【★ 记下这一帧的真实输出尺寸】
            // MF 的解码器输出的是**裁剪后**的尺寸(SPS 的 frame_cropping_offset),
            // 不是「按 16 对齐」的尺寸 —— 两者可能差 12~14 像素。
            // 后面拼 YUV444 必须按这个真实尺寸来,否则色度平面整体错位。
            var w = MediaFoundationH264.LastOutputWidth;
            var h = MediaFoundationH264.LastOutputHeight;
            if (w > 0 && h > 0)
            {
                _decodedWidth = w;
                _decodedHeight = h;
            }
        }

        return got;
    }

    /// <summary>
    /// 取最近一次 <see cref="Push"/> 解出的新帧。
    ///
    /// 返回 false 表示还没有新帧(后台线程还在解) —— 这时 nv12 是空数组,
    /// 不会把上一帧当新帧再交一遍。
    /// </summary>
    public bool TryTakeFrame(out byte[] nv12)
    {
        if (!_frameProduced || _lastFrame.Length == 0)
        {
            nv12 = [];
            return false;
        }

        _frameProduced = false;
        nv12 = _lastFrame;
        return true;
    }

    /// <summary>记录画幅 —— SPS 只在 IDR 帧里出现,后面的 P 帧要用缓存的画幅。</summary>
    public void SetSize(int width, int height)
    {
        if (width > 0 && width != _width)
        {
            _width = width;
            _frameProduced = false;
        }
        if (height > 0 && height != _height)
        {
            _height = height;
            _frameProduced = false;
        }
    }

    /// <summary>解码输出的画幅宽(按 16 对齐)。</summary>
    public int Width => _width;

    /// <summary>解码输出的画幅高(按 16 对齐)。</summary>
    public int Height => _height;

    /// <summary>
    /// 解码器**实际输出**的画幅宽 —— MF 报告的裁剪后尺寸。
    ///
    /// 【★★ 必须用它,不能用自己算的对齐尺寸】
    /// H.264 的 SPS 里带裁剪参数(frame_cropping_offset):
    /// 编码器可以把 1460×850 的画面编码成 1472×864 的宏块画幅,
    /// 解码器读完 SPS 后按裁剪参数裁回 1460×850 才输出。
    ///
    /// 我们按对齐尺寸去取字节 → 色度平面整体错位 →
    /// 每行色度取自错误位置 → **满屏横向条纹**。
    /// </summary>
    public int DecodedWidth => _decodedWidth;

    /// <summary>解码器实际输出的画幅高(MF 报告的裁剪后尺寸)。</summary>
    public int DecodedHeight => _decodedHeight;

    /// <summary>本会话最近一帧的真实输出宽。</summary>
    private int _decodedWidth;

    /// <summary>本会话最近一帧的真实输出高。</summary>
    private int _decodedHeight;

    /// <summary>一帧的时长(100ns 单位),按 30fps 算。</summary>
    private const long FrameDuration = 10000000L / 30;

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        _outputSlot.Dispose();

        if (_transform is not null)
        {
            _ = Marshal.ReleaseComObject(_transform);
            _transform = null;
        }

        if (_timerRaised)
            _ = TimeEndPeriod(1);
    }
}
