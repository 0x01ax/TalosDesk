namespace TalosDesk.Rdp;

/// <summary>
/// 「画面静止后补一次重绘」的判定器。
///
/// 【为什么需要它】Windows 的 GFX 服务端在窗口最小化/关闭/切换动画收尾时,偶尔只发动画帧、
/// 不发最后那张「窗口已经消失」的重绘 —— 半透明窗口轮廓/标题栏/横条就冻在远端画面上
/// (陈旧像素),之后除了每分钟的时钟不再有任何帧去盖它。服务端自己不会补发,但客户端
/// 能在一段更新突然静止后发一条 Refresh Rect,让它按真实桌面合成重画这一块,陈旧像素就被
/// 干净画面盖掉。1.1.81 真机 A/B 已证实:补发 Refresh Rect 稳定消除水印,去掉即复现。
///
/// 【1.1.90 为什么又漏了】那一版把判据收紧成「相邻帧 ≤40ms、12~45 帧的密集波」,
/// 理由是旧实现每次读到的 RDP 报文(含输入确认/通道数据)都算一帧,全屏刷新太频繁。
/// 但收紧后把真正的残影场景也挡在门外:
///   · 最小化动画实测能连续上千帧,超过 45 帧上限直接判「不是动画」;
///   · 首屏/短动画往往只有 1~2 次上屏,凑不够 12 帧;
///   · 动画帧间隔经常 40~120ms,连一波都凑不成。
/// 结果就是 1.1.90 连接后水印永久留存。
///
/// 【现在的判据:看更新面积,不看帧数节奏】
/// 节拍已经移到 <see cref="RdpClient"/> 的 Emit(只有真的要推像素上屏才算一帧),不再被
/// 输入确认/通道报文污染,所以可以按「这次画面改动大不大」来判断,而不是数帧数:
///   · 一波活动 = 一段静默(<see cref="IdleDelayMs"/>)之间的所有上屏帧;
///   · 单帧脏区面积达到 <see cref="MinChangedArea"/> 才算「可能带残影的画面改动」——
///     光标闪烁、打字、时钟、悬停提示都是小块,不会触发;
///   · 触发时只补这一波实际改过的并集矩形(局部 Refresh Rect),不再一律全屏:
///     窗口动画只重画窗口那一块,代价小、不卡顿;
///   · 刷新回来的帧在 <see cref="EchoWindowMs"/> 内且与刷新区域相交,视为「回包」,
///     不开启新一波 —— 否则刷新回包会立刻又触发刷新,形成循环(1.1.81 的周期性卡顿根因);
///   · 冷却 <see cref="MinIntervalMs"/> 只延迟、不丢弃:冷却期内又出现的新动画会等到
///     冷却结束立刻补发,不会像 1.1.90 那样被永久跳过。
/// </summary>
public sealed class RdpIdleHealPolicy
{
    /// <summary>最后一帧之后至少静这么久才补刷新(读超时 500ms 打一拍,所以实际要安静一到两拍)。</summary>
    public const int IdleDelayMs = 650;

    /// <summary>
    /// 单帧脏区至少这么大(128×128)才算「可能留下残影的大改动」。
    /// 光标/字符/时钟/悬停提示的脏区远小于它;窗口/动画帧通常整窗甚至整屏。
    /// </summary>
    public const int MinChangedArea = 128 * 128;

    /// <summary>两次补刷新之间的最小间隔;只延后不丢波。</summary>
    public const int MinIntervalMs = 3_000;

    /// <summary>
    /// 补发刷新后,这段时间内与刷新区域相交的帧算「刷新回包」,不计入新一波。
    /// 真机实测服务端 11~21ms 就回全屏帧,连同紧随其后的增量 300ms 足够覆盖。
    /// 窗口不能放大到秒级:补发后一两秒内用户真的关窗/最小化,那些动画帧不能
    /// 被当成回包整批吞掉,否则这波动画就再也等不到自愈。
    /// </summary>
    public const int EchoWindowMs = 300;

    /// <summary>最后一帧「大改动」的时刻;光标/打字这类小块不推迟静止判定。</summary>
    private long _lastFrameMs = -1;
    private long _lastHealMs = -1;

    private long _echoUntilMs = -1;
    private bool _hasEcho;
    private int _echoLeft, _echoTop, _echoRight, _echoBottom;

    private int _waveFrames;
    private int _waveLeft, _waveTop, _waveRight, _waveBottom;
    private long _waveMaxArea;

    /// <summary>当前这一波累计的上屏帧数(诊断用)。</summary>
    public int WaveFrames => _waveFrames;

    /// <summary>
    /// 收到一次真正推像素上屏的帧时调用。
    /// 矩形是这一帧的脏区(已经裁到屏幕内),时钟是单调毫秒。
    /// </summary>
    public void OnFrame(long nowMs, int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
            return;

        var right = x + width - 1;
        var bottom = y + height - 1;

        // 刷新回包:与我们刚请求的区域有交集,且在回包窗口内 —— 不算新活动。
        if (_hasEcho && nowMs <= _echoUntilMs &&
            x <= _echoRight && right >= _echoLeft && y <= _echoBottom && bottom >= _echoTop)
            return;

        if (_hasEcho && nowMs > _echoUntilMs)
            _hasEcho = false;

        if (_waveFrames == 0)
        {
            _waveLeft = x;
            _waveTop = y;
            _waveRight = right;
            _waveBottom = bottom;
        }
        else
        {
            if (x < _waveLeft) _waveLeft = x;
            if (y < _waveTop) _waveTop = y;
            if (right > _waveRight) _waveRight = right;
            if (bottom > _waveBottom) _waveBottom = bottom;
        }

        _waveFrames++;
        var area = (long)width * height;
        if (area > _waveMaxArea)
            _waveMaxArea = area;

        // 【静止节拍只看大改动】记事本/编辑器的光标每 ~530ms 闪一次,每次都发一个
        // 十几像素的脏区;若小块也刷新 _lastFrameMs,IdleDelayMs=650 永远等不到,
        // 开着文本窗时自愈就彻底失效。小块照旧并进这一波的并集,但不推迟判定。
        if (area >= MinChangedArea)
            _lastFrameMs = nowMs;
    }

    /// <summary>
    /// 静止检查(读循环超时时调)。返回 true 表示应当对 <paramref name="rect"/> 发一条
    /// Refresh Rect;同一波只返回一次 true。
    /// </summary>
    public bool TryTakeIdleRefresh(long nowMs, out int frames, out GfxRect rect)
    {
        frames = 0;
        rect = default;

        if (_waveFrames == 0)
            return false;
        if (nowMs - _lastFrameMs < IdleDelayMs)
            return false;

        // 画面已经静下来,给这一波定性。小改动(光标/打字/时钟)直接结束这一波,
        // 不能让它攒到下一波里凑出大面积。
        if (_waveMaxArea < MinChangedArea)
        {
            ResetWave();
            return false;
        }

        // 冷却中:保留这一波不丢。等冷却过了,画面若仍是静的,下一次超时就会补发。
        if (_lastHealMs >= 0 && nowMs - _lastHealMs < MinIntervalMs)
            return false;

        frames = _waveFrames;
        rect = new GfxRect(
            _waveLeft, _waveTop,
            _waveRight - _waveLeft + 1, _waveBottom - _waveTop + 1);

        _lastHealMs = nowMs;
        _hasEcho = true;
        _echoUntilMs = nowMs + EchoWindowMs;
        _echoLeft = rect.X;
        _echoTop = rect.Y;
        _echoRight = rect.X + rect.Width - 1;
        _echoBottom = rect.Y + rect.Height - 1;

        ResetWave();
        return true;
    }

    private void ResetWave()
    {
        _waveFrames = 0;
        _waveMaxArea = 0;
    }
}
