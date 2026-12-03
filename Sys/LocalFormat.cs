namespace TalosDesk.Sys;

/// <summary>
/// 本机监控的数字口径。
///
/// 采集(<see cref="LocalProbe"/>)要碰系统 API,这里只做纯换算:字节、速率、时长、百分比。
/// 拆开是为了能单测 —— 采集结果随机器变,这四则运算不该跟着一起不可测。
/// </summary>
public static class LocalFormat
{
    /// <summary>字节说成人话。取不到的数一律交给调用方写成「—」,这里不编 0。</summary>
    public static string Bytes(long bytes)
    {
        if (bytes < 0)
            return "—";

        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
            < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
        };
    }

    /// <summary>每秒速率。</summary>
    public static string Rate(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
            return "0 B/s";
        return Bytes((long)bytesPerSecond) + "/s";
    }

    /// <summary>把开机时长说成「3 天 4 小时」。不足一分钟的按秒给。</summary>
    public static string Span(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
            return "—";
        if (span < TimeSpan.FromMinutes(1))
            return $"{Math.Max(0, (int)span.TotalSeconds)} 秒";
        if (span < TimeSpan.FromHours(1))
            return $"{(int)span.TotalMinutes} 分钟";
        if (span < TimeSpan.FromDays(1))
            return $"{(int)span.TotalHours} 小时 {(int)span.Minutes} 分";
        return $"{(int)span.TotalDays} 天 {span.Hours} 小时";
    }

    /// <summary>占用百分比。总量为 0 时返回 0 —— 除零会变成 NaN,写进条形宽度就是布局异常。</summary>
    public static double Percent(long part, long total)
    {
        if (total <= 0)
            return 0;
        return Math.Clamp(part * 100.0 / total, 0, 100);
    }
}
