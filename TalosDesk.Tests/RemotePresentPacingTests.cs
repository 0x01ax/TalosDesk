using System.Reflection;
using TalosDesk.Rdp;
using Avalonia.Threading;
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 上屏节流的等待判断。
///
/// Avalonia 的 DispatcherTimer 用 (long)interval.TotalMilliseconds 截断算到期时刻:
/// 间隔落在 (0,1)ms 会截成 0,DueTime = Now 永远到期,FireTick 后 Restart 又立刻
/// AddTimer —— 在 ExecuteJobsCore→PromoteTimers→Present 里原地自激,把 UI 线程
/// 打满卡死。所以不足 1ms 的等待必须直接上屏,不能交给计时器。
/// </summary>
public class RemotePresentPacingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PresentTimerStopsAfterTickAndCanBeRearmed(bool hasFrame)
    {
        AvaloniaUi.Run(() =>
        {
            using var pane = new RemotePane("上屏测试", "", (_, _) => throw new InvalidOperationException("不应建立连接"));
            // 不进视觉树、不建连接,只运行真实窗格的上屏计时器和位图提交。
            SetField(pane, "_started", true);
            SetField(pane, "_sawFrame", true);
            if (hasFrame)
            {
                SetField(pane, "_back", new byte[4 * 4 * 4]);
                SetField(pane, "_backW", 4);
                SetField(pane, "_backH", 4);
            }
            var timer = (DispatcherTimer)Field("_presentTimer").GetValue(pane)!;
            timer.Interval = TimeSpan.FromHours(1);
            var ticks = 0;
            timer.Tick += (_, _) => ticks++;
            timer.Start();
            RunTimerTick(timer);

            Assert.Equal(1, ticks);
            Assert.False(timer.IsEnabled);
            Assert.Equal(hasFrame ? 1L : 0L, pane.Presents);
            Assert.False((bool)Field("_drainScheduled").GetValue(pane)!);

            if (hasFrame)
            {
                var dirty = (List<(int L, int T, int R, int B)>)Field("_dirty").GetValue(pane)!;
                dirty.Add((0, 0, 0, 0));
                ((byte[])Field("_back").GetValue(pane)!)[0] = 0xFF;
            }
            timer.Start();
            RunTimerTick(timer);

            Assert.Equal(2, ticks);
            Assert.False(timer.IsEnabled);
            Assert.Equal(hasFrame ? 2L : 0L, pane.Presents);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RenderPerformanceMeasuresActualCopiesAndDrainsEachBatch(bool paddedSource, bool truncated)
    {
        AvaloniaUi.Run(() =>
        {
            using var pane = new RemotePane("统计测试", "", (_, _) => throw new InvalidOperationException("不应建立连接"));
            var session = new PerformanceSession();
            var performance = new RenderPerformance("上屏测试", enabled: true);
            SetField(pane, "_started", true);
            SetField(pane, "_sawFrame", true);
            SetField(pane, "_session", session);
            SetField(pane, "_renderPerformance", performance);
            SetField(pane, "_drainScheduled", true);
            var initial = new RemoteFrame
            {
                Width = 4, Height = 4, ScreenWidth = 4, ScreenHeight = 4,
                Source = paddedSource ? new byte[80] : null, SourceStride = paddedSource ? 20 : 0,
                Block = paddedSource ? [] : new byte[64],
            };
            Call(pane, "OnFrame", session, initial);
            Assert.Equal(64, performance.Snapshot(RenderStage.BackCopy).Bytes);
            Call(pane, "PresentCore");
            Assert.Equal(64, performance.Snapshot(RenderStage.BitmapCopy).Bytes);
            Assert.Equal(1, performance.Snapshot(RenderStage.BatchOldest).Count);
            Assert.Equal(0L, Field("_batchOldestTicks").GetValue(pane));

            SetField(pane, "_drainScheduled", true);
            var block = Enumerable.Repeat((byte)0xFF, truncated ? 8 : 16).ToArray();
            Call(pane, "OnFrame", session, new RemoteFrame
            {
                X = 1, Y = 1, Width = 2, Height = 2, ScreenWidth = 4, ScreenHeight = 4, Block = block,
            });
            Array.Clear(block); // 回调返回后源会复用,后备缓冲必须已经同步复制。
            Assert.Equal(0xFF, ((byte[])Field("_back").GetValue(pane)!)[20]);
            Call(pane, "PresentCore");
            Assert.Equal(truncated ? 72 : 80, performance.Snapshot(RenderStage.BackCopy).Bytes);
            Assert.Equal(80, performance.Snapshot(RenderStage.BitmapCopy).Bytes);
            Assert.Equal(2, performance.Snapshot(RenderStage.ReceiveLock).Count);
            Assert.Equal(2, performance.Snapshot(RenderStage.BitmapLock).Count);
            var oldest = performance.Snapshot(RenderStage.BatchOldest);
            var latest = performance.Snapshot(RenderStage.BatchLatest);
            Assert.Equal(2, oldest.Count);
            Assert.True(oldest.TotalTicks >= latest.TotalTicks);
            Call(pane, "PresentCore"); // 无脏区不得虚增复制/批次。
            Assert.Equal(2, performance.Snapshot(RenderStage.BitmapCopy).Count);
            Call(pane, "CloseRenderPerformance", session);
            Assert.Null(Field("_renderPerformance").GetValue(pane));
            Assert.Equal(0L, Field("_batchLatestTicks").GetValue(pane));
        });
    }

    [Fact]
    public void RenderPerformanceTracksMergedFramesAndFirstScreenBlockedCopies()
    {
        AvaloniaUi.Run(() =>
        {
            using var pane = new RemotePane("合帧统计", "", (_, _) => throw new InvalidOperationException("不应建立连接"));
            var session = new PerformanceSession();
            var performance = new RenderPerformance("合帧测试", enabled: true);
            SetField(pane, "_started", true);
            SetField(pane, "_session", session);
            SetField(pane, "_renderPerformance", performance);
            SetField(pane, "_drainScheduled", true);
            var frame = new RemoteFrame { Width = 4, Height = 4, ScreenWidth = 4, ScreenHeight = 4, Block = new byte[64] };
            Call(pane, "OnFrame", session, frame);
            Assert.Equal(1, pane.FramesBlocked);
            Assert.Equal(64, performance.Snapshot(RenderStage.BackCopy).Bytes);
            var first = (long)Field("_batchOldestTicks").GetValue(pane)!;
            SetField(pane, "_sawFrame", true);
            Call(pane, "OnFrame", session, frame);
            Assert.Equal(first, Field("_batchOldestTicks").GetValue(pane));
            Assert.True((long)Field("_batchLatestTicks").GetValue(pane)! >= first);
            Call(pane, "PresentCore");
            Assert.Equal(2, performance.Snapshot(RenderStage.BackCopy).Count);
            Assert.Equal(1, performance.Snapshot(RenderStage.BatchOldest).Count);
            Assert.True(performance.Snapshot(RenderStage.BatchOldest).TotalTicks >=
                performance.Snapshot(RenderStage.BatchLatest).TotalTicks);
            var ignored = new PerformanceSession();
            Call(pane, "OnFrame", ignored, frame);
            Assert.Equal(2, performance.Snapshot(RenderStage.BackCopy).Count);
        });
    }

    private static void Call(RemotePane pane, string name, params object[] args) =>
        typeof(RemotePane).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pane, args);

    private sealed class PerformanceSession : IRemoteSession
    {
        public event Action<RemoteFrame>? Frame { add { } remove { } }
        public event Action<string>? Status { add { } remove { } }
        public event Action<int>? Closed { add { } remove { } }
        public bool IsAlive => true;
        public int Width => 4;
        public int Height => 4;
        public void Dispose() { }
        public void RequestFullUpdate() { }
        public void Resize(int width, int height) { }
        public void SendKey(bool down, int keysym) { }
        public void SendPointer(int x, int y, int buttons) { }
        public void SendWheel(int x, int y, int buttons, int delta) { }
    }

    private static void RunTimerTick(DispatcherTimer timer)
    {
        // 主动提升队列中的真实 Tick,跳过 headless 平台计时等待,仍经过 FireTick 的自动重启逻辑。
        typeof(DispatcherTimer).GetMethod("Promote", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(timer, null);
        Dispatcher.UIThread.RunJobs(null);
    }

    private static FieldInfo Field(string name) =>
        typeof(RemotePane).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void SetField(RemotePane pane, string name, object value) => Field(name).SetValue(pane, value);

    // Windows 上 Stopwatch.Frequency = 10MHz;用别的值也按比例算。
    private const long Freq10M = 10_000_000;

    [Fact]
    public void Elapsed_delay_presents_immediately()
    {
        Assert.True(RemotePane.PresentImmediately(0, Freq10M));
        Assert.True(RemotePane.PresentImmediately(-500, Freq10M));
    }

    [Fact]
    public void Sub_millisecond_delay_presents_immediately()
    {
        // 0.7704ms:1.1.69 卡死现场 _presentTimer.Interval 的实测值。
        Assert.True(RemotePane.PresentImmediately(7704, Freq10M));
        Assert.True(RemotePane.PresentImmediately(1, Freq10M));
        Assert.True(RemotePane.PresentImmediately(9999, Freq10M));
    }

    [Fact]
    public void One_millisecond_or_more_uses_timer()
    {
        Assert.False(RemotePane.PresentImmediately(10_000, Freq10M));
        Assert.False(RemotePane.PresentImmediately(160_000, Freq10M));
    }
}
