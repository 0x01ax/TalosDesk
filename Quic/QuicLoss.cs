namespace TalosDesk.Quic;

/// <summary>
/// 发送侧的丢失检测与在途窗口(RFC 9002 里最必要的两块的简化版)。
///
/// 【为什么不再用固定 400ms】固定超时在两种链路上同时出错:往返 20ms 时,
/// 丢一个包要白等二十倍 RTT 才重传;往返 300ms 时,400ms 又比真实 PTO 还短,
/// 重传包和迟到的 ACK 在半路互相超车,同一个包被发三遍。改成「按平滑 RTT
/// 估 PTO、每重传一次翻倍退避」,两头才对得上。
///
/// 【为什么需要窗口】隧道透传时对端给 1MB 流控额度,意味着上千个 900B 数据包
/// 可以一次性涌进 UDP。没有在途上限,服务器 socket 缓冲先满,丢包率随吞吐一起涨,
/// 表现成「越传越慢、偶尔断」。
/// </summary>
internal sealed class QuicLossDetector
{
    public const int InitialWindow = 10;
    public const int MaxWindow = 64;
    public const int MinWindow = 2;

    private static readonly TimeSpan InitialRto = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan MinRto = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaxRto = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxBackoffRto = TimeSpan.FromSeconds(4);

    private bool _sampled;
    private double _srttMs;
    private double _rttVarMs;

    /// <summary>允许同时在外面的可靠包数量(按包计,不按字节)。</summary>
    public int Window { get; private set; } = InitialWindow;

    /// <summary>基础 PTO:还没采样时沿用 400ms,采样后是 srtt + 4×rttvar。</summary>
    public TimeSpan BaseRto
    {
        get
        {
            if (!_sampled)
                return InitialRto;

            var ms = _srttMs + 4 * _rttVarMs;
            return TimeSpan.FromMilliseconds(Math.Clamp(ms, MinRto.TotalMilliseconds, MaxRto.TotalMilliseconds));
        }
    }

    /// <summary>第 attempts 次重传用的超时:指数退避,封顶 4 秒。</summary>
    public TimeSpan RtoFor(int attempts)
    {
        var shifts = Math.Clamp(attempts, 0, 6);
        var ms = BaseRto.TotalMilliseconds * Math.Pow(2, shifts);
        return TimeSpan.FromMilliseconds(Math.Min(ms, MaxBackoffRto.TotalMilliseconds));
    }

    /// <summary>用一次「没重传过的包的往返时间」更新估计(RFC 9002 §5.3)。</summary>
    public void OnAckSample(TimeSpan latestRtt)
    {
        var ms = Math.Max(0, latestRtt.TotalMilliseconds);
        if (!_sampled)
        {
            _srttMs = ms;
            _rttVarMs = ms / 2;
            _sampled = true;
        }
        else
        {
            _rttVarMs = 0.75 * _rttVarMs + 0.25 * Math.Abs(_srttMs - ms);
            _srttMs = 0.875 * _srttMs + 0.125 * ms;
        }

        if (Window < MaxWindow)
            Window++;
    }

    /// <summary>有包超时未确认:窗口减半。</summary>
    public void OnTimeout() => Shrink();

    /// <summary>快速重传触发(后面已有 3 个包被确认):只减窗。</summary>
    public void OnPacketLoss() => Shrink();

    private void Shrink() => Window = Math.Max(MinWindow, Window / 2);
}
