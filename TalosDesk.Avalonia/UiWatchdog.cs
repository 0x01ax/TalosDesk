using System.Diagnostics;
using Avalonia.Threading;

namespace TalosDesk;

/// <summary>
/// UI 线程看门狗:后台每秒检查一次 UI 心跳有没有停,卡顿超阈值就落一条日志。
///
/// 卡死时进程既没有异常也没有退出(Windows 只弹「未响应」),事后翻日志
/// 什么线索都没有。心跳由 UI 线程自己写,停了就说明消息泵转不动了;
/// 日志带上当前在做的活动(等待模型/某个工具),下次能直接知道卡在哪。
/// </summary>
internal static class UiWatchdog
{
    private const int HeartbeatMs = 250;
    private const int CheckMs = 1000;
    private const int StallMs = 3000;
    private const int RepeatMs = 30_000;

    private static long _lastBeat;
    private static int _stallReportedMs;
    private static volatile string _activity = "界面空闲";
    private static DispatcherTimer? _timer;
    private static System.Threading.Timer? _probe;

    public static void Start()
    {
        Volatile.Write(ref _lastBeat, Stopwatch.GetTimestamp());

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HeartbeatMs) };
        _timer.Tick += (_, _) => Volatile.Write(ref _lastBeat, Stopwatch.GetTimestamp());
        _timer.Start();

        _probe = new System.Threading.Timer(_ => Probe(), null, CheckMs, CheckMs);
    }

    /// <summary>标记 UI 线程正在做什么,卡顿日志里带上。</summary>
    public static void SetActivity(string activity) => _activity = activity;

    private static void Probe()
    {
        var ms = (int)Stopwatch.GetElapsedTime(Volatile.Read(ref _lastBeat)).TotalMilliseconds;
        if (ms < StallMs)
        {
            if (Interlocked.Exchange(ref _stallReportedMs, 0) > 0)
                AppLog.Write($"UI 线程恢复,当前延迟 {ms}ms");
            return;
        }

        var reported = Volatile.Read(ref _stallReportedMs);
        if (reported == 0 || ms - reported >= RepeatMs)
        {
            if (Interlocked.Exchange(ref _stallReportedMs, ms) == reported)
                AppLog.Write($"UI 线程卡顿 {ms}ms,当前活动: {_activity}");
        }
    }
}
