using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TalosDesk.Rdp;
using TalosDesk.Remote;

namespace RdpCheck;

/// <summary>
/// 抓 GUI 渲染路径的**每一帧**快照 —— 一锤定音「用户看到的中间态长什么样」。
///
/// 为什么要这个:
///   · 协议层的探针(BurstProbe)说覆盖能到 99.9%,服务端 7ms 就发完了;
///   · PresentProbe 说首屏 100% 一次呈现;
///   · 可用户实际截图里 74% 的像素是一整片纯色 #005B9E,真实远端桌面里 0 个。
/// 三者对不上,说明问题出在**渲染/呈现这一侧**,而协议层的数据是全的。
///
/// 这版探针:
///   · 真的建一个 RemotePane(和应用里同一个类,同一套渲染路径);
///   · 每次 Presents 变化就 RenderTargetBitmap 抓一张;
///   · 每张图都统计「有多少像素是同一个颜色」—— 一大片纯色就是「贴片中间态」;
///   · 同时统计贴片覆盖率,和渲染结果对照。
///
/// 用法: rdpcheck --framesnap <host> <port> <user> <password> [宽] [高] [秒] [输出目录]
/// </summary>
internal static class FrameSnap
{
    internal static int Run(string host, int port, string user, string password,
        int width, int height, int seconds, string outDir)
    {
        var result = 0;
        var thread = new Thread(() => result = RunSta(host, port, user, password, width, height, seconds, outDir));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static int RunSta(string host, int port, string user, string password,
        int width, int height, int seconds, string outDir)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Directory.CreateDirectory(outDir);

        var sw = Stopwatch.StartNew();
        var gate = new object();
        var tiles = 0;
        var seen = new HashSet<(int X, int Y)>();
        var screenW = 0;
        var screenH = 0;
        RdpClient? client = null;

        // 关键测量:上一块贴片是什么时候到的。
        // 上屏时刻离上一块贴片越久,说明画面当时越「安静」——
        // 也就越可能是「服务端铺完纯色块、还没开始盖真内容」的那个空档。
        var lastTileMs = -1L;
        var tileCount = 0;

        var pane = new RemotePane("snap", $"{host}:{port}", (w, h) =>
        {
            var ready = new ManualResetEventSlim();
            Exception? error = null;
            var t = new Thread(() =>
            {
                try
                {
                    var c = RdpClient.Connect(host, port, user, password, _ => { }, width: w, height: h);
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
                        lastTileMs = sw.ElapsedMilliseconds;
                        tileCount++;
                    };
                    client = c;
                }
                catch (Exception ex) { error = ex; }
                finally { ready.Set(); }
            });
            t.IsBackground = true;
            t.Start();
            ready.Wait();
            if (error is not null) throw error;
            return client!;
        });

        // 每次上屏都抓一张。渲染目标就是窗格本身 —— 和用户看到的同一个合成结果。
        var lastPresents = 0L;
        var shotIndex = 0;
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };

        timer.Tick += (_, _) =>
        {
            if (pane.Presents == lastPresents)
                return;
            lastPresents = pane.Presents;

            try
            {
                var w = (int)Math.Max(1, pane.ActualWidth);
                var h = (int)Math.Max(1, pane.ActualHeight);
                var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(pane);

                var px = new byte[w * h * 4];
                rtb.CopyPixels(px, w * 4, 0);

                // 统计「最大同色块的像素占比」—— 一大片纯色 = 中间态。
                var counts = new Dictionary<int, int>();
                for (var i = 0; i < px.Length; i += 4)
                {
                    var key = (px[i] << 16) | (px[i + 1] << 8) | px[i + 2];
                    counts.TryGetValue(key, out var n);
                    counts[key] = n + 1;
                }

                var top = counts.OrderByDescending(kv => kv.Value).First();
                var ratio = top.Value * 100.0 / (w * h);

                double cov = 0;
                lock (gate)
                {
                    var cols = screenW == 0 ? 0 : (screenW + 63) / 64;
                    var rows = screenH == 0 ? 0 : (screenH + 63) / 64;
                    var total = cols * rows;
                    cov = total == 0 ? 0 : (double)seen.Count / total;
                }

                var idx = shotIndex++;
                var path = Path.Combine(outDir, $"frame-{idx:D3}-{sw.ElapsedMilliseconds}ms.png");
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using (var fs = File.Create(path))
                    enc.Save(fs);

                var since = lastTileMs < 0 ? -1 : sw.ElapsedMilliseconds - lastTileMs;
                Console.WriteLine(
                    $"  上屏#{idx,3} {sw.ElapsedMilliseconds,6} ms  覆盖 {cov * 100,6:F1}%  " +
                    $"最大同色块 {ratio,6:F1}%  色 #{top.Key >> 16:X2}{(top.Key >> 8) & 0xFF:X2}{top.Key & 0xFF:X2}  " +
                    $"闸门 拦{pane.FramesBlocked}/过{pane.FramesPassed}  " +
                    $"来源 {pane.LastPresentSource,-8}  " +
                    $"距上块 {since,5} ms  贴片 {tileCount,5}  " +
                    $"-> {Path.GetFileName(path)}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  截图失败: {ex.Message}");
            }
        };

        var window = new Window
        {
            Width = width,
            Height = height,
            Content = pane,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            Left = 0,
            Top = 0,
            Opacity = 0.01,
        };

        app.Dispatcher.InvokeAsync(() =>
        {
            window.Show();
            timer.Start();
        });

        var stop = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < stop)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        app.Dispatcher.InvokeAsync(() =>
        {
            timer.Stop();
            window.Close();
        }, DispatcherPriority.Background);
        var drain = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
            new Action(() => drain.Continue = false));
        Dispatcher.PushFrame(drain);

        Console.WriteLine($"共抓到 {shotIndex} 帧,输出在 {outDir}");
        app.Shutdown();
        return 0;
    }
}
