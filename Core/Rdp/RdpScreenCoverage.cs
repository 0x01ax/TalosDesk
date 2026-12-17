using System.Diagnostics;

namespace TalosDesk.Rdp;

/// <summary>
/// 记画面「哪些块已经被画过了」,以及**每块最后一次被画是什么时候**。
///
/// 用途:服务端把整屏拆成 64x64 的小块一块块发过来,客户端如果收到一块就上屏一次,
/// 用户看到的就是「一块一块往上爬」的黑屏加碎片 —— 和系统自带远程桌面连上直接出全屏不一样。
///
/// 有了覆盖图就知道「首屏还差多少」,可以攒够了再一次性上屏。
///
/// 【为什么只记几何覆盖是不够的 —— 这是踩过的坑】
///
/// 实测 198.51.100.59:服务端会**先把整屏铺成纯色块**(黑色、Windows accent 蓝),
/// 再把真实内容一块块盖回来。这两批贴片都是合法贴片,几何上完全覆盖整屏 ——
/// 所以「几何覆盖到 100%」这个判据会在第一批纯色块到齐时就成立,
/// 首屏被误判成「已完成」,用户看到的就是一整片纯色底 + 内容往上爬。
///
/// 纯色块用任何几何办法都区分不出来(它就是个矩形),但**时间**能区分:
/// 真实内容是后到的,盖完之后画面就静止了。所以这里给每格记最后更新时刻,
/// 判据改成「所有格子都已经 N 毫秒没被碰过了」—— 画面静止了,才是真的画完了。
///
/// 覆盖按 64x64 的格子记,和服务端实际的分块粒度对齐。
/// </summary>
public sealed class RdpScreenCoverage
{
    /// <summary>格子边长(像素)。和服务端发的 64x64 贴片对齐。</summary>
    public const int BlockSize = 64;

    private bool[] _covered;
    private long[] _lastTouched;
    private int[] _drawCounts;
    private int _cols;
    private int _rows;
    private int _coveredCount;

    /// <summary>最近一次更新的时刻。缓存着,免得每次 Mark 都去扫一遍全表。</summary>
    private long _newestTouchTicks;

    public RdpScreenCoverage(int width, int height)
    {
        _cols = Math.Max(1, (width + BlockSize - 1) / BlockSize);
        _rows = Math.Max(1, (height + BlockSize - 1) / BlockSize);
        _covered = new bool[_cols * _rows];
        _lastTouched = new long[_cols * _rows];
        _drawCounts = new int[_cols * _rows];
        Width = width;
        Height = height;
    }

    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>已画过的格子数。</summary>
    public int CoveredBlocks => _coveredCount;

    /// <summary>总格子数。</summary>
    public int TotalBlocks => _cols * _rows;

    /// <summary>画面被画满的比例(0~1)。</summary>
    public double Ratio => TotalBlocks == 0 ? 0 : (double)_coveredCount / TotalBlocks;

    /// <summary>画面是不是已经画满了(几何意义)。</summary>
    public bool Complete => _coveredCount >= TotalBlocks;

    /// <summary>
    /// 有多少格子**至少被画过两遍**。
    ///
    /// 【为什么这是比时间更可靠的「内容已就位」信号】
    ///
    /// 服务端铺首屏是分两轮的:先铺一遍纯色占位块,再把真内容盖回来。
    /// 于是每一格都至少被画过两遍 —— 第二遍才是真内容。
    ///
    /// 而时间判据(「所有格子 N 毫秒没动过」)有个硬伤:
    /// 用户一动鼠标,服务端就持续重画,时间判据永远不满足,
    /// 首屏只能干等到超时兜底(实测 9 秒才出画面)。
    /// 画遍数不看时间,只看你画过几遍,不受后续重画影响。
    ///
    /// 实测 .59:覆盖 322/322 时,画过两遍以上的格子占绝大多数。
    /// </summary>
    public int RedrawnBlocks
    {
        get
        {
            var n = 0;
            for (var i = 0; i < _drawCounts.Length; i++)
            {
                if (_drawCounts[i] >= 2)
                    n++;
            }

            return n;
        }
    }

    /// <summary>
    /// 把一个矩形记成「已画过」。矩形跨到的格子都算画过 ——
    /// 只要服务端往那块写过像素,那块就不是黑的了。
    ///
    /// <paramref name="tick"/> 是这次更新的时刻(Stopwatch.GetTimestamp())。
    /// 它是「画面静止了吗」这个判据的依据 —— 纯色占位块和真实内容在这里没有区别,
    /// 区别只在于**谁先谁后**:真实内容后到,盖完之后画面就静止了。
    /// </summary>
    public void Mark(int left, int top, int right, int bottom, long tick)
    {
        if (right < left || bottom < top)
            return;

        // 记全局到达间隔:两次**贴片到达**之间隔了多久。
        //
        // 这量的是「批次空档」—— 服务端把整屏拆成几批发,批与批之间要喘口气。
        // 实测 .59 这个空档有 170ms、178ms、280ms 等多种长度,是首屏判据的**主要陷阱**:
        // 纯色占位批和真内容批之间的空档一过,画面看着就「静止」了,
        // 而实际上真内容才刚开始往回盖。
        //
        // 头一次到达不记 —— 那段是「连上到服务端开始画」的网络等待,不是绘制节奏。
        var newestOverall = NewestTouchTicks;
        if (newestOverall > 0)
        {
            var gap = tick - newestOverall;
            if (gap > 0 && gap > MaxArrivalGapTicks)
                MaxArrivalGapTicks = gap;
        }

        var c0 = Math.Clamp(left / BlockSize, 0, _cols - 1);
        var c1 = Math.Clamp(right / BlockSize, 0, _cols - 1);
        var r0 = Math.Clamp(top / BlockSize, 0, _rows - 1);
        var r1 = Math.Clamp(bottom / BlockSize, 0, _rows - 1);

        for (var r = r0; r <= r1; r++)
        {
            for (var c = c0; c <= c1; c++)
            {
                var idx = r * _cols + c;

                if (!_covered[idx])
                {
                    _covered[idx] = true;
                    _coveredCount++;
                }
                else
                {
                    // 同一格又被画了一次 —— 记下这次的间隔。
                    //
                    // 这里量的是「**这一格**多久没被碰过」,不是「全局多久没收到贴片」。
                    // 两者不一样,而且差得很远:
                    //   · 服务端重画整屏是滚动的(这批格子先、那批格子后),
                    //     所以全局看着一直有贴片在来,但**单格**可能几百毫秒没动。
                    //   · 而「这一格会不会再被改」正是我们真正要回答的问题。
                    // 实测 .59:全局最大空档只有 270ms,但单格的两轮之间能隔 795ms。
                    // 按全局空档设静默期会在半路误判成「画完了」。
                    var gap = tick - _lastTouched[idx];
                    if (gap > MaxCellGapTicks)
                        MaxCellGapTicks = gap;
                }

                // 【这一格被画过几遍】用来判「内容是不是已经就位」。
                _drawCounts[idx]++;

                // 最后更新时刻取最大值:同一格可能被多批贴片盖,要以最后一次为准。
                if (tick > _lastTouched[idx])
                    _lastTouched[idx] = tick;
            }
        }

        if (tick > _newestTouchTicks)
            _newestTouchTicks = tick;
    }

    /// <summary>
    /// 有多少格子在 <paramref name="cutoffTick"/> 之后还被更新过。
    ///
    /// 返回 0 就表示「从 cutoffTick 到现在,画面一格都没变过」——
    /// 也就是画面已经静止、真的画完了。这时候呈现出来的是完整画面,
    /// 而不是「纯色底 + 内容往上爬」的中间态。
    /// </summary>
    public int CountTouchedSince(long cutoffTick)
    {
        var n = 0;
        for (var i = 0; i < _lastTouched.Length; i++)
        {
            if (_covered[i] && _lastTouched[i] > cutoffTick)
                n++;
        }

        return n;
    }

    /// <summary>画面是不是已经静止:<paramref name="quietTicks"/> 之内没有任何格子被更新过。</summary>
    public bool IsQuiet(long nowTick, long quietTicks)
    {
        if (_coveredCount == 0)
            return false;

        return CountTouchedSince(nowTick - quietTicks) == 0;
    }

    /// <summary>
    /// 观测到的**同一格两次更新之间的最大间隔**(Stopwatch 刻度),首屏期间持续更新。
    ///
    /// 用来把静默期撑到足够长。服务端画整屏不是一口气倒完的,而且是**滚动的**:
    /// 实测 .59 的贴片流里,全局最大空档只有 270ms,但同一格的两轮绘制之间
    /// 能隔 795ms(全局看着一直有贴片在来,单格却半天没动)。
    ///
    /// 固定一个静默期总会有赌输的时候:赌输了就把中间态放给用户看了。
    /// 所以这里把单格间隔记下来,让静默期跟着实际节奏走:
    /// 观察到的间隔越长,要求的静止期就越长,直到盖得住为止。
    /// </summary>
    public long MaxCellGapTicks { get; private set; }

    /// <summary>
    /// 观测到的**两次贴片到达之间的最大间隔**(Stopwatch 刻度),首屏期间持续更新。
    ///
    /// 这量的是「批次空档」:服务端把整屏拆成几批发,批与批之间要喘口气。
    /// 实测 .59 这个空档有 170ms、178ms、280ms 等多种长度,是首屏判据的主要陷阱 ——
    /// 纯色占位批和真内容批之间的空档一过,画面看着就「静止」了,
    /// 而实际上真内容才刚开始往回盖。
    /// </summary>
    public long MaxArrivalGapTicks { get; private set; }

    /// <summary>
    /// 自适应静默期:基础值,以及「观测到的最大间隔」的较大者。
    ///
    /// 两个间隔都要看,缺一不可:
    ///   · <see cref="MaxArrivalGapTicks"/> —— 批次之间的空档。纯色占位批和真内容批
    ///     之间就靠它兜住,不然会在空档刚过时误判成「画完了」。
    ///   · <see cref="MaxCellGapTicks"/> —— 同一格两次更新之间的间隔。
    ///     服务端重画整屏是滚动的(这批格子先、那批格子后),
    ///     全局看着一直有贴片在来,单格却可能几百毫秒没动。
    ///
    /// 乘 1.5 是留余量 —— 间隔的实际长度会抖(网络抖动、服务端调度),
    /// 正好卡在边界上等下一轮,不如多留一点。
    ///
    /// 【上限为什么从 1200ms 降到 500ms】这是首屏卡 9 秒的元凶。
    ///
    /// 自适应静默期是**单调递增、永不衰减**的:它记的是「整场会话里
    /// 观测到的最大间隔」。而用户一动鼠标,服务端就会持续重画整屏 ——
    /// 同一格两次重画之间隔个七八百毫秒很正常。于是:
    ///   静默期被顶到 1200ms 上限 → 要求 1200ms 内一格都不许动
    ///   → 服务端一直在重画 → 永远不满足 → 只能等 8 秒超时兜底
    /// 实测日志(覆盖 322/322、主色占比 0.2%、静默期 1200ms、超时=False)
    /// 正是这个状态:画面其实早就画完了,闸门却不放。
    ///
    /// 500ms 是实测批次空档最大值(280ms)的余量,足够覆盖真正的绘制节奏,
    /// 又不会被后续的持续重画顶到天上。
    /// </summary>
    public long AdaptiveQuietTicks(long baseQuietTicks)
    {
        // 上限 500ms:盖得住实测最大空档(280ms),又不会被持续重画顶飞。
        var maxQuietTicks = (long)(0.5 * Stopwatch.Frequency);
        var worst = Math.Max(MaxCellGapTicks, MaxArrivalGapTicks);
        var needed = worst + (worst / 2);
        if (needed > maxQuietTicks)
            needed = maxQuietTicks;
        return Math.Max(baseQuietTicks, needed);
    }

    /// <summary>最近一次更新发生在什么时刻(Stopwatch 刻度)。</summary>
    public long NewestTouchTicks => _newestTouchTicks;

    /// <summary>画面尺寸变了,覆盖图要重建(旧坐标不再作数)。</summary>
    public void Reset(int width, int height)
    {
        _cols = Math.Max(1, (width + BlockSize - 1) / BlockSize);
        _rows = Math.Max(1, (height + BlockSize - 1) / BlockSize);
        if (_covered.Length != _cols * _rows)
            Array.Resize(ref _covered, _cols * _rows);
        else
            Array.Clear(_covered);
        if (_lastTouched.Length != _cols * _rows)
            Array.Resize(ref _lastTouched, _cols * _rows);
        else
            Array.Clear(_lastTouched);
        if (_drawCounts.Length != _cols * _rows)
            Array.Resize(ref _drawCounts, _cols * _rows);
        else
            Array.Clear(_drawCounts);
        _coveredCount = 0;
        Width = width;
        Height = height;
        MaxCellGapTicks = 0;
        MaxArrivalGapTicks = 0;
        _newestTouchTicks = 0;
    }
}
