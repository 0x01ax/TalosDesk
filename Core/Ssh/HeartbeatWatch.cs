namespace TalosDesk.Ssh;

/// <summary>
/// 探活的判定规则。抽出来是为了能单测:阈值差一秒,表现就是"明明活着却重连"或"死了等好几分钟"。
/// </summary>
public static class HeartbeatWatch
{
    /// <summary>超过三倍探活间隔还没有任何回包,就当链路已死。</summary>
    public static TimeSpan Limit(TimeSpan interval) => interval * 3;

    /// <summary>空闲满一个周期就发一次探活。</summary>
    public static bool ShouldProbe(TimeSpan idle, TimeSpan interval) => idle >= interval;

    /// <summary>
    /// 判定死亡。注意是严格大于:正好等于上限这一刻还在"可能只是慢",再等一轮才有资格判死。
    /// </summary>
    public static bool ShouldDrop(TimeSpan idle, TimeSpan limit) => idle > limit;
}
