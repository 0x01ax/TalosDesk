using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using TalosDesk.Rdp;
using TalosDesk.Remote;

namespace RdpCheck;

/// <summary>
/// 量一量「上屏」这一侧的实际节奏 —— 也就是用户看到的画面是几块几块爬出来的。
///
/// 关键区别:
///   · 贴片数(收到的) —— 服务端发了几块,这是协议层的事;
///   · 上屏次数(呈现的) —— 窗格真正往屏幕上贴了几次,这才是用户看见的。
///
/// 修复前:每来一块贴片就上屏一次,首屏几百次上屏,画面一块块往上爬。
/// 修复后:贴片先并进后备缓冲,按固定节奏上屏,次数降到刷新率那么多。
///
/// 用法: rdpcheck --present <host> <port> <user> <password> [宽] [高] [秒]
/// </summary>
internal static class PresentProbe
{
    internal static int Run(string host, int port, string user, string password, int width, int height, int seconds)
    {
        // WPF 的 UI 元素必须在 STA 线程上创建,主线程不是 STA 就另起一个。
        int result = 0;
        var thread = new Thread(() => result = RunSta(host, port, user, password, width, height, seconds));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static int RunSta(string host, int port, string user, string password, int width, int height, int seconds)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        var gate = new object();
        var sw = Stopwatch.StartNew();
        var tiles = 0;
        var screenW = 0;
        var screenH = 0;
        var seen = new HashSet<(int X, int Y)>();
        var coverage = new List<(long Ms, double Pct, long Presents)>();

        RdpClient? client = null;

        var pane = new RemotePane("探针", $"{host}:{port}", (w, h) =>
        {
            Console.WriteLine($"[探针] 开始连接 {host}:{port} {w}x{h}");
            // Connect 是同步阻塞的,而 _open 是被 UI 线程调用的 ——
            // 直接连会把 Dispatcher 卡死(画面永远上不去,计时器也不跑)。
            // 所以连接放到后台线程,等连上再回到 UI 线程交结果。
            var ready = new ManualResetEventSlim();
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var c = RdpClient.Connect(host, port, user, password,
                        line => Console.WriteLine($"  {line}"), width: w, height: h);
                    c.TileReceived += r =>
                    {
                        lock (gate)
                        {
                            tiles++;
                            screenW = Math.Max(screenW, r.DestRight + 1);
                            screenH = Math.Max(screenH, r.DestBottom + 1);
                            for (var by = r.DestTop / 64; by <= r.DestBottom / 64; by++)
                                for (var bx = r.DestLeft / 64; bx <= r.DestRight / 64; bx++)
                                    seen.Add((bx, by));
                        }
                    };
                    client = c;
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    ready.Set();
                }
            });
            thread.IsBackground = true;
            thread.Start();

            // 等连接完成(这段期间 UI 线程是阻塞的,探针无所谓)。
            ready.Wait();
            if (error is not null)
                throw error;
            Console.WriteLine("[探针] 连接已建立");
            return client!;
        });

        // 采样:定期记一次覆盖率 + 累计上屏次数。
        var timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };

        // 首屏的判定:第一次上屏的时候画面已经覆盖了多少。
        // mstsc 是等首屏齐了才整块呈现,所以这里期望接近 100%。
        var firstPresentMs = -1L;
        var firstPresentCoverage = 0.0;

        timer.Tick += (_, _) =>
        {
            lock (gate)
            {
                var cols = screenW == 0 ? 0 : (screenW + 63) / 64;
                var rows = screenH == 0 ? 0 : (screenH + 63) / 64;
                var total = cols * rows;
                var pct = total == 0 ? 0 : (double)seen.Count / total;
                coverage.Add((sw.ElapsedMilliseconds, pct, pane.Presents));

                // 第一次上屏的瞬间,记下当时的覆盖率。
                if (firstPresentMs < 0 && pane.Presents > 0)
                {
                    firstPresentMs = sw.ElapsedMilliseconds;
                    firstPresentCoverage = pct;
                }
            }
        };

        var window = new Window
        {
            // Window 的宽高单位是 DIP,不是像素。96dpi 下 1 DIP = 1 像素,
            // 所以直接用 width/height —— 之前除以 96 会把 1444 变成 15 DIP,
            // 画面被缩得极小,截图和缩放路径都验不到真实情况。
            Width = width,
            Height = height,
            Content = pane,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            // 放到屏幕内但被遮住的位置:完全移出屏幕(Left=-5000)的话
            // WPF 可能不触发 Loaded,RemotePane 就不会去连。
            Left = 0,
            Top = 0,
            Opacity = 0.01,
        };

        app.Dispatcher.InvokeAsync(() =>
        {
            window.Show();
            timer.Start();
            Console.WriteLine("[探针] 窗口已显示");
        });

        // 这一行是关键:Dispatcher 必须持续泵消息,否则 WPF 的渲染和计时器都不跑,
        // 画面永远上不去。DispatcherFrame 一圈圈转,和 Dispatcher.Run 效果一样,
        // 但能在指定时刻停下来。
        var stop = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < stop)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        // 采集结束前抓一张图:确认画面确实是「整屏呈现」而不是拼贴的。
        // 抓的是窗格自己(不是窗体),走的是和用户看到的一样的渲染路径。
        var shotPath = Environment.GetEnvironmentVariable("RDPCHECK_SHOT");
        if (!string.IsNullOrEmpty(shotPath))
        {
            app.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var w = (int)Math.Max(1, pane.ActualWidth);
                    var h = (int)Math.Max(1, pane.ActualHeight);
                    var target = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    target.Render(pane);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(target));
                    using var fs = File.Create(shotPath);
                    encoder.Save(fs);
                    Console.WriteLine($"[探针] 截图已保存 {shotPath} ({w}x{h})");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[探针] 截图失败: {ex.Message}");
                }
            }, DispatcherPriority.Background);

            var shotDrain = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => shotDrain.Continue = false));
            Dispatcher.PushFrame(shotDrain);
        }

        app.Dispatcher.InvokeAsync(() =>
        {
            timer.Stop();
            window.Close();
        }, DispatcherPriority.Background);
        // 让关闭动作真正跑完。
        var drain = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => drain.Continue = false));
        Dispatcher.PushFrame(drain);

        lock (gate)
        {
            Console.WriteLine($"=== {host}:{port} {width}x{height} 采集 {seconds} 秒 ===");
            var presents = pane.Presents;
            Console.WriteLine($"贴片到达 {tiles} 次   上屏 {presents} 次   屏幕 {screenW}x{screenH}");
            Console.WriteLine($"上屏/贴片 = {(tiles > 0 ? presents / (double)tiles : 0):F3}" +
                              $"   (越小说明合并越好;1.0 就是每块都上屏一次)");

            // 首屏判定:第一次上屏时画面是不是已经齐了。
            // 齐了 → 整屏一次呈现,和 mstsc 一个样子;
            // 没齐 → 用户看到的是「黑屏上东一块西一块慢慢长满」。
            if (firstPresentMs >= 0)
            {
                Console.WriteLine($"首屏:第 {firstPresentMs} ms 第一次上屏,当时覆盖 {firstPresentCoverage * 100:F1}%" +
                                  $"   (越接近 100% 越像 mstsc 的整屏呈现)");
            }
            else
            {
                Console.WriteLine("首屏:整个采集期没有上屏过");
            }

            // 上屏节奏:相邻两次上屏的间隔。
            var presentsOverTime = coverage.Select(c => c.Presents).ToList();
            var rates = new List<double>();
            for (var i = 1; i < presentsOverTime.Count; i++)
            {
                var dt = coverage[i].Ms - coverage[i - 1].Ms;
                var dp = presentsOverTime[i] - presentsOverTime[i - 1];
                if (dt > 0)
                    rates.Add(dp * 1000.0 / dt);
            }
            if (rates.Count > 0)
            {
                rates.Sort();
                Console.WriteLine($"上屏频率 fps: 最小 {rates[0]:F1} 中位 {rates[rates.Count / 2]:F1} 最大 {rates[^1]:F1}");
            }

            Console.WriteLine();
            Console.WriteLine("覆盖率随时间(每 50ms):");
            double last = -1;
            long lastP = -1;
            foreach (var (ms, pct, p) in coverage)
            {
                if (Math.Abs(pct - last) < 0.005 && p == lastP)
                    continue;
                last = pct;
                lastP = p;
                Console.WriteLine($"  {ms,6} ms  覆盖 {pct * 100,6:F1}%  上屏 {p,4} 次  {new string('#', (int)(pct * 40))}");
            }
        }

        app.Shutdown();
        return 0;
    }
}
