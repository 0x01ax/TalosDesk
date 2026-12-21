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
/// </summary>
public sealed class RdpIdleHealPolicy
{
    /// <summary>相邻两帧间隔不超过它,算同一波连续帧。</summary>
    public const int BurstGapMs = 120;

    /// <summary>最后一帧之后至少静这么久才补刷新(读超时 500ms 打一拍,所以实际至少一拍)。</summary>
    public const int IdleDelayMs = 350;

    /// <summary>一波连续帧至少这么多帧,才认为「可能是动画」。</summary>
    public const int MinBurstFrames = 10;

    /// <summary>两次补刷新之间的最小间隔,防止频繁动画反复触发全屏重绘。</summary>
    public const int MinIntervalMs = 2000;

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
        if (nowMs - _lastFrameMs < IdleDelayMs || _burstFrames < MinBurstFrames)
            return false;

        _handled = true;
        if (_lastHealMs >= 0 && nowMs - _lastHealMs < MinIntervalMs)
            return false;

        _lastHealMs = nowMs;
        return true;
    }
}
