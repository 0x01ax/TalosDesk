using System.Diagnostics;
using TalosDesk.Rdp;
using TalosDesk.Remote;

namespace RdpCheck;

/// <summary>
/// 量一量首屏到底是怎么「一块一块」来的。
///
/// 关注四件事:
///   1. 一条位图更新里带几个矩形(服务端是整屏一次给,还是切碎给);
///   2. 每个矩形的尺寸和位置 —— 服务端用的是什么分块粒度;
///   3. **画面覆盖率随时间怎么涨** —— 首屏多久才补齐,能不能一次性呈现;
///   4. 帧与帧之间的间隔 —— 「顿」是不是因为渲染管线和网络在互相等。
///
/// 用法: rdpcheck --tileprobe <host> <port> <user> <password> [宽] [高] [秒]
/// </summary>
internal static class TileProbe
{
    private const int Block = 64;   // 服务端的分块粒度,用来算覆盖率

    internal static int Run(string host, int port, string user, string password, int width, int height, int seconds)
    {
        var gate = new object();
        var sw = Stopwatch.StartNew();

        var frameTimes = new List<long>();
        var tilesPerPdu = new List<int>();
        var pduTimes = new List<long>();

        // 覆盖率用的格子:每格 Block x Block
        var covered = new HashSet<(int X, int Y)>();
        var screenW = 0;
        var screenH = 0;

        // 覆盖率随时间的快照
        var timeline = new List<(long Ms, double Pct, int Tiles)>();

        using var client = RdpClient.Connect(host, port, user, password, _ => { });

        client.TileReceived += r =>
        {
            lock (gate)
            {
                screenW = Math.Max(screenW, r.DestRight + 1);
                screenH = Math.Max(screenH, r.DestBottom + 1);
                for (var by = r.DestTop / Block; by <= r.DestBottom / Block; by++)
                    for (var bx = r.DestLeft / Block; bx <= r.DestRight / Block; bx++)
                        covered.Add((bx, by));
            }
        };

        client.RawBitmapData += data =>
        {
            try
            {
                var rects = RdpBitmapUpdate.Parse(data);
                lock (gate)
                {
                    tilesPerPdu.Add(rects.Count);
                    pduTimes.Add(sw.ElapsedMilliseconds);
                }
            }
            catch
            {
                // 解析不了就不统计,不影响别的指标。
            }
        };

        client.Frame += _ =>
        {
            lock (gate)
                frameTimes.Add(sw.ElapsedMilliseconds);
        };

        // 采样线程:定期记一次覆盖率,看清首屏是怎么一点点补齐的。
        var sampler = new Thread(() =>
        {
            var next = 0L;
            while (sw.ElapsedMilliseconds < seconds * 1000)
            {
                var now = sw.ElapsedMilliseconds;
                if (now >= next)
                {
                    lock (gate)
                    {
                        var pct = Coverage(covered, screenW, screenH);
                        timeline.Add((now, pct, covered.Count));
                    }
                    next = now + 50;
                }
                Thread.Sleep(10);
            }
        }) { IsBackground = true };
        sampler.Start();

        Thread.Sleep(seconds * 1000);

        lock (gate)
        {
            Console.WriteLine($"=== {host}:{port} 请求 {width}x{height} 采集 {seconds} 秒 ===");
            Console.WriteLine($"帧数 {frameTimes.Count}  位图更新 {tilesPerPdu.Count} 条  " +
                              $"贴片合计 {tilesPerPdu.Sum()}  实际屏幕 {screenW}x{screenH}");

            // ---- 覆盖率曲线 ----
            Console.WriteLine();
            Console.WriteLine("覆盖率随时间(每 50ms 采一次):");
            double last = -1;
            foreach (var (ms, pct, tiles) in timeline)
            {
                // 只在覆盖���真的动了才打,免得刷屏。
                if (Math.Abs(pct - last) < 0.005 && ms + 50 < seconds * 1000)
                    continue;
                last = pct;
                var bar = new string('#', (int)(pct * 40));
                Console.WriteLine($"  {ms,6} ms  {pct * 100,6:F1}%  格子 {tiles,5}  {bar}");
            }

            var full = timeline.FirstOrDefault(t => t.Pct >= 0.999);
            Console.WriteLine();
            if (full.Pct >= 0.999)
                Console.WriteLine($"★ 画面补齐耗时 {full.Ms} ms");
            else
                Console.WriteLine($"画面在 {seconds * 1000} ms 内没补齐,最终覆盖 {timeline.LastOrDefault().Pct * 100:F1}%");

            // ---- 每条位图更新带几块 ----
            if (tilesPerPdu.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("每条位图更新的贴片数分布:");
                foreach (var g in tilesPerPdu.GroupBy(n => n).OrderBy(g => g.Key))
                    Console.WriteLine($"  {g.Key,4} 块 : {g.Count(),5} 条");
            }

            // ---- 帧间隔 ----
            if (frameTimes.Count > 1)
            {
                var gaps = new List<long>();
                for (var i = 1; i < frameTimes.Count; i++)
                    gaps.Add(frameTimes[i] - frameTimes[i - 1]);
                gaps.Sort();
                Console.WriteLine();
                Console.WriteLine($"帧间隔 ms: 最小 {gaps[0]} 中位 {gaps[gaps.Count / 2]} " +
                                  $"最大 {gaps[^1]} 平均 {gaps.Average():F1}");

                var buckets = new SortedDictionary<int, int>();
                foreach (var g in gaps)
                {
                    var b = (int)(g / 5) * 5;
                    buckets[b] = buckets.GetValueOrDefault(b) + 1;
                }
                Console.WriteLine("间隔直方图(5ms 一档):");
                foreach (var (b, c) in buckets)
                    Console.WriteLine($"  {b,5}-{b + 4,5} ms : {c,5} 次");
            }

            // ---- 冗余 ----
            if (screenW > 0)
            {
                var tiles = tilesPerPdu.Sum();
                Console.WriteLine();
                Console.WriteLine($"贴片总数 {tiles}  覆盖格子 {covered.Count}");
            }
        }

        return 0;
    }

    private static double Coverage(HashSet<(int X, int Y)> covered, int w, int h)
    {
        if (w <= 0 || h <= 0)
            return 0;
        var total = ((w + Block - 1) / Block) * ((h + Block - 1) / Block);
        return total == 0 ? 0 : (double)covered.Count / total;
    }
}
