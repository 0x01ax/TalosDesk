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
///     每个回包帧把窗口再续一拍(滑动),硬上限 <see cref="EchoHardCapMs"/> ——
///     Linux progressive 的重绘回包是「q50 首遍(低清,像素必变)+ UPGRADE 精化」
///     多遍跨秒陆续到达,首遍像素与画布(已精化)逐字节不同 → changed=true,
///     1.1.92 给慢 H.264 加的 unchanged 抑制对它无效;固定 300ms 窗口兜不住,
///     尾帧开新波 → 同区域退避 8s 一到又补发 → 区域每 8 秒被低清重画一次,
///     视觉上就是周期性「残影」(1.1.92 Linux 真机日志钉死:832x256@0,448 每 8s 一次);
///   · 冷却 <see cref="MinIntervalMs"/> 只延迟、不丢弃:冷却期内又出现的新动画会等到
///     冷却结束立刻补发,不会像 1.1.90 那样被永久跳过;
///   · 同一区域(新波并集 ≥75% 落在上次刷新区域内)走更长的 <see cref="SameRegionBackoffMs"/>:
///     1.1.91 真机日志里,慢 H.264 下刷新回包要 1~3 秒才陆续到齐,300ms 回包窗口兜不住,
///     回包尾帧被当成新一波 → 冷却一到又对同一区域补刷新 → 服务端反复全屏重编码,
///     打开文件夹时每 3 秒一次、持续卡顿。同一区域退避把这条自激链拉长/打断;
///   · <see cref="OnFrame"/> 的 <c>changed=false</c> 表示这一帧像素与画布完全一致
///     (刷新回包把同样的画面重发一遍),这种帧不开启、不延续任何一波 ——
///     它没有改变屏幕,也就不可能留下新的残影。
/// </summary>
public sealed class RdpIdleHealPolicy
{
    /// <summary>最后一帧之后至少静这么久才补刷新(读超时 500ms 打一拍,所以实际要安静一到两拍)。</summary>
    public const int IdleDelayMs = 650;

    /// <summary>
    /// 单帧脏区至少这么大(256×256)才算「可能留下残影的大改动」。
    /// 光标/字符/时钟/悬停提示的脏区远小于它;窗口/动画帧通常整窗甚至整屏。
    /// 【为什么从 128×128 提上来】真机空闲日志里托盘区 240×96(23040 ≥ 16384)反复触发,
    /// 每 ~8 秒补一次刷新;256×256=65536 把这类系统托盘小更新挡在门外。
    /// </summary>
    public const int MinChangedArea = 256 * 256;

    /// <summary>两次补刷新之间的最小间隔;只延后不丢波。</summary>
    public const int MinIntervalMs = 4_000;

    /// <summary>
    /// 「同一区域」的刷新退避:新一波的并集 ≥75% 落在上次补刷新区域内时,
    /// 冷却拉长到这么久。防止刷新回包(慢 H.264 下分多帧、跨秒到达)被当成新活动,
    /// 冷却一到又对同一块补刷新,形成「刷新→回包→再刷新」的自激循环。
    /// 仍然只延后不丢波:退避期过后画面若还是静的,这一波照样补发。
    /// </summary>
    public const int SameRegionBackoffMs = 8_000;

    /// <summary>
    /// 补发刷新后,这段时间内与刷新区域相交的帧算「刷新回包」,不计入新一波。
    /// 真机实测服务端 11~21ms 就回全屏帧,连同紧随其后的增量 300ms 足够覆盖。
    /// 窗口不能放大到秒级:补发后一两秒内用户真的关窗/最小化,那些动画帧不能
    /// 被当成回包整批吞掉,否则这波动画就再也等不到自愈。
    /// 【滑动续命】每收到一个回包帧,窗口从该帧起再续这么多毫秒(封顶
    /// <see cref="EchoHardCapMs"/>):密集到达的多遍回包(progressive 跨秒陆续到齐)
    /// 全程被认作回包;而真正的用户动画要么在回包停止 300ms 之后才来(窗口已关),
    /// 要么落在刷新区域之外,都不会被误吞。
    /// </summary>
    public const int EchoWindowMs = 300;

    /// <summary>
    /// 滑动回包窗口的硬上限:补发之后超过这么久,相交帧一律按新活动算。
    /// 真机 progressive 回包波实测 1~3 秒到齐(慢 H.264 同量级),5 秒足够覆盖;
    /// 再长就会把「补发后用户马上在同一区域关窗/最小化」的动画整批吞掉。
    /// </summary>
    public const int EchoHardCapMs = 5_000;

    /// <summary>最后一帧「大改动」的时刻;光标/打字这类小块不推迟静止判定。</summary>
    private long _lastFrameMs = -1;
    private long _lastHealMs = -1;

    private long _echoUntilMs = -1;
    private long _echoHardLimitMs = -1;
    private bool _hasEcho;
    private int _echoLeft, _echoTop, _echoRight, _echoBottom;

    /// <summary>上一次补刷新的矩形(判断新一波是不是同一区域的回包)。</summary>
    private int _healLeft, _healTop, _healRight, _healBottom;

    private int _waveFrames;
    private int _waveLeft, _waveTop, _waveRight, _waveBottom;
    private long _waveMaxArea;

    /// <summary>当前这一波累计的上屏帧数(诊断用)。</summary>
    public int WaveFrames => _waveFrames;

    /// <summary>
    /// 收到一次真正推像素上屏的帧时调用。
    /// 矩形是这一帧的脏区(已经裁到屏幕内),时钟是单调毫秒。
    /// <param name="changed">这一帧是否真的改动了画布像素;false 表示重发了一模一样的画面。</param>
    /// </summary>
    public void OnFrame(long nowMs, int x, int y, int width, int height, bool changed = true)
    {
        if (width <= 0 || height <= 0 || !changed)
            return;

        var right = x + width - 1;
        var bottom = y + height - 1;

        // 刷新回包:与我们刚请求的区域有交集,且在回包窗口内 —— 不算新活动。
        // 每个回包帧把窗口再续一拍(滑动,封顶硬上限):progressive 的重绘回包
        // 是低清首遍+精化多遍跨秒到达,首遍像素必与画布不同(changed=true),
        // 固定 300ms 窗口会让尾帧开新波,同区域退避一到又补刷,每 8 秒自激一次。
        if (_hasEcho && nowMs <= _echoUntilMs &&
            x <= _echoRight && right >= _echoLeft && y <= _echoBottom && bottom >= _echoTop)
        {
            var extended = nowMs + EchoWindowMs;
            _echoUntilMs = extended < _echoHardLimitMs ? extended : _echoHardLimitMs;
            return;
        }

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
        // 同一区域的波冷却更长(见 SameRegionBackoffMs),避免刷新回包自激。
        if (_lastHealMs >= 0)
        {
            var cooldown = MinIntervalMs;
            if (nowMs - _lastHealMs < SameRegionBackoffMs &&
                MostlyInsideLastHeal(_waveLeft, _waveTop, _waveRight, _waveBottom))
                cooldown = SameRegionBackoffMs;

            if (nowMs - _lastHealMs < cooldown)
                return false;
        }

        frames = _waveFrames;
        rect = new GfxRect(
            _waveLeft, _waveTop,
            _waveRight - _waveLeft + 1, _waveBottom - _waveTop + 1);

        _lastHealMs = nowMs;
        _healLeft = rect.X;
        _healTop = rect.Y;
        _healRight = rect.X + rect.Width - 1;
        _healBottom = rect.Y + rect.Height - 1;
        _hasEcho = true;
        _echoUntilMs = nowMs + EchoWindowMs;
        _echoHardLimitMs = nowMs + EchoHardCapMs;
        _echoLeft = _healLeft;
        _echoTop = _healTop;
        _echoRight = _healRight;
        _echoBottom = _healBottom;

        ResetWave();
        return true;
    }

    /// <summary>这一波的并集是否有 ≥75% 的面积落在上次补刷新的矩形内。</summary>
    private bool MostlyInsideLastHeal(int left, int top, int right, int bottom)
    {
        var ix1 = Math.Max(left, _healLeft);
        var iy1 = Math.Max(top, _healTop);
        var ix2 = Math.Min(right, _healRight);
        var iy2 = Math.Min(bottom, _healBottom);
        if (ix2 < ix1 || iy2 < iy1)
            return false;

        var waveArea = (long)(right - left + 1) * (bottom - top + 1);
        var overlap = (long)(ix2 - ix1 + 1) * (iy2 - iy1 + 1);
        return overlap * 4 >= waveArea * 3;
    }

    private void ResetWave()
    {
        _waveFrames = 0;
        _waveMaxArea = 0;
    }
}
