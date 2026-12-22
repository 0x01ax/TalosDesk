namespace TalosDesk.Hosts;

/// <summary>
/// 转发断线后的重试节奏。
///
/// 1/2/4/8/16 秒逐次翻倍,之后固定 30 秒:太密会在服务端刚重启时反复撞,
/// 太疏又让人干等。抽成纯函数是为了能单测 —— 这里差一个数量级,表现就是
/// "断一下要等十分钟"或者"一秒一次把日志刷满"。
/// </summary>
public static class ForwardBackoff
{
    /// <summary>连续失败这么多次就停下来,把决定权交回给人。</summary>
    public const int MaxAttempts = 10;

    /// <summary>间隔上限。</summary>
    public static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(30);

    public const int DefaultCeilingSeconds = 30;
    public const int MinAttempts = 1;
    public const int MaxAttemptsLimit = 50;
    public const int MinCeilingSeconds = 5;
    public const int MaxCeilingSeconds = 300;

    /// <param name="attempt">第几次重试,从 1 开始。</param>
    public static TimeSpan Delay(int attempt) => Delay(attempt, Ceiling);

    /// <param name="attempt">第几次重试,从 1 开始。</param>
    /// <param name="ceiling">本次配置的间隔上限,低于 1 秒按 1 秒算。</param>
    public static TimeSpan Delay(int attempt, TimeSpan ceiling)
    {
        if (ceiling < TimeSpan.FromSeconds(1))
            ceiling = TimeSpan.FromSeconds(1);

        if (attempt <= 1)
            return TimeSpan.FromSeconds(1);

        // 第 6 次起就到默认上限了:1,2,4,8,16,30,30…;上限调小后更早封顶。
        var seconds = Math.Min(ceiling.TotalSeconds, Math.Pow(2, Math.Min(attempt - 1, 5)));
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>当前配置的重连次数(界面可改,越界归默认)。</summary>
    public static int ConfiguredMaxAttempts()
    {
        var value = AppPreferences.Instance.ForwardRetryAttempts;
        return value is >= MinAttempts and <= MaxAttemptsLimit ? value : MaxAttempts;
    }

    /// <summary>当前配置的退避上限(界面可改,越界归默认)。</summary>
    public static TimeSpan ConfiguredCeiling()
    {
        var value = AppPreferences.Instance.ForwardRetryCeilingSeconds;
        return TimeSpan.FromSeconds(value is >= MinCeilingSeconds and <= MaxCeilingSeconds
            ? value
            : DefaultCeilingSeconds);
    }
}
