namespace TalosDesk.Rdp;

/// <summary>
/// 「画面静止后补一次全屏刷新」的判定器。
///
/// 【为什么需要它】Windows 的 GFX 服务端在窗口最小化/最大化动画收尾时,偶尔只发动画帧、
/// 不发最后那张「窗口已经消失」的重绘 —— 半透明窗口轮廓就冻在远端画面上(陈旧像素),
/// 之后除了每分钟的时钟不再有任何帧去盖它。服务端自己不会补发,但客户端能在一段密集帧
/// 突然静止后发一条 Refresh Rect(慢路径全屏重绘请求),让它按真实桌面合成重画一遍,
/// 陈旧像素就被干净画面盖掉。
///
/// 【为什么只在「一波密集帧之后」】每次静止都发全屏重绘,带宽和编码开销都白花;
/// 而动画(最小化/最大化/窗口关闭)必然是短时间内一长串帧,然后突然安静 ——
/// 这正好是出残影的形态,也把补刷新限制在这类场景。每轮「活动→静止」只补一次,
/// 不会循环(刷新回来的那一帧是孤帧,成不了新的一波)。
///
/// 【判据必须收紧:误触发的代价是全屏重编 + 卡顿】
/// 第一版阈值(帧间隔 120ms、10 帧、冷却 2 秒)太宽:打字、鼠标划选、拖动窗口、
/// 播放视频都会被当成「动画」,静止半秒就补一次全屏重绘 —— 每次服务端都要
/// 重编一整屏 H.264,画面周期性卡顿、端到端延迟被拖高。
/// 真实使用日志(本机 desktop.log)里,三分钟内补了 15 次(约每 3~4 秒一次),
/// 用户体感就是「延迟高、卡顿明显」。所以按「宁可放过一次残影,也不要乱刷全屏」
/// 收紧:
///   · 帧间隔收到 40ms:只有 25fps 以上的连续更新才算同一波(窗口最小化/
///     最大化动画是 60fps、帧间隔 16ms;点按、悬停、打字远慢于它);
///   · 至少 12 帧(约半秒动画),至多 45 帧(约 0.75 秒动画):再长是拖拽/
///     滚动/视频,不是收尾漏一帧的动画;
///   · 静止要等到 650ms 之后才认(读循环 500ms 一拍,实际要彻底安静一两拍);
///   · 冷却拉到 60 秒:正常操作里反复出现的中等长度连续帧,最多一分钟补一次,
///     避免周期性整屏刷新把交互拖卡。
/// </summary>
public sealed class RdpIdleHealPolicy
{
    /// <summary>相邻两帧间隔不超过它,算同一波连续帧(动画帧间隔 16~33ms,25fps 以上)。</summary>
    public const int BurstGapMs = 40;

    /// <summary>最后一帧之后至少静这么久才补刷新(读超时 500ms 打一拍,所以实际要安静一到两拍)。</summary>
    public const int IdleDelayMs = 650;

    /// <summary>一波连续帧至少这么多帧(约半秒动画),才认为「可能是动画收尾」。</summary>
    public const int MinBurstFrames = 12;

    /// <summary>
    /// 一波连续帧的上限(约 0.75 秒动画)。超过它说明画面在持续更新(视频、拖拽/滚动),
    /// 不是动画收尾漏发最终重绘的场景,不该再补全屏重绘。
    /// </summary>
    public const int MaxBurstFrames = 45;

    /// <summary>
    /// 两次补刷新之间的最小间隔。真实使用里连续帧成波很常见(拖动、滚动),
    /// 没有这个长冷却就会每隔几秒整屏重编一次,周期性卡顿。
    /// </summary>
    public const int MinIntervalMs = 60_000;

    private long _lastFrameMs = -1;
    private long _lastHealMs = -1;
    private int _burstFrames;
    private bool _handled;

    /// <summary>这一波连续帧的当前计数(诊断/日志用)。</summary>
    public int BurstFrames => _burstFrames;

    /// <summary>收到一帧(任意快慢路径报文)时调用,参数是单调毫秒时钟。</summary>
    public void OnFrame(long nowMs)
    {
        _burstFrames = _lastFrameMs >= 0 && nowMs - _lastFrameMs <= BurstGapMs
            ? _burstFrames + 1
            : 1;
        _lastFrameMs = nowMs;
        _handled = false;
    }

    /// <summary>
    /// 静止检查(读循环超时时调)。返回 true 表示这一轮应当发一次全屏重绘请求;
    /// 同一轮只返回一次 true。
    /// </summary>
    public bool TryTakeIdleRefresh(long nowMs, out int frames)
    {
        frames = _burstFrames;
        if (_handled || _lastFrameMs < 0)
            return false;
        if (nowMs - _lastFrameMs < IdleDelayMs)
            return false;

        // 太短不是动画;太长是持续更新(视频/长拖拽),都不是「动画收尾漏发」的形态。
        if (_burstFrames < MinBurstFrames || _burstFrames > MaxBurstFrames)
        {
            _handled = true;
            return false;
        }

        _handled = true;
        if (_lastHealMs >= 0 && nowMs - _lastHealMs < MinIntervalMs)
            return false;

        _lastHealMs = nowMs;
        return true;
    }
}
