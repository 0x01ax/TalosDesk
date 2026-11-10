using System.Diagnostics;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 钉死「首屏那 1.5 秒到底花在哪」的探针。
///
/// 之前那版 TileProbe 的结论互相矛盾:
///   帧间隔中位数 0ms(733 次落在 0~4ms),可覆盖率补齐却要 1596ms。
/// 两者不可能同时成立 —— 所以结论不可信。
///
/// 怀疑两点:
///   1. 采样线程被 lock 竞争饿死(收帧线程每来一块贴片就抢一次锁),
///      于是「覆盖率」的时间轴被拉长了;
///   2. 1.5 秒是我们自己的解码慢,而不是服务端慢。
///
/// 这版探针:
///   · 全部回调都在收帧线程上跑,不用任何锁(旧版用锁 = 采样线程被饿死的元凶);
///   · RawBitmapData 在**解码前**触发,TileReceived 在**解码后**触发,
///     两者一夹就是「这一块贴片的解码耗时」;
///   · 相邻 RawBitmapData 的间隔 = 服务端的发贴片节奏(扣除我们的解码时间后的净间隔)。
///
/// 用法: rdpcheck --burstprobe <host> <port> <user> <password> [宽] [高] [秒]
/// </summary>
internal static class BurstProbe
{
    internal static int Run(string host, int port, string user, string password, int width, int height, int seconds)
    {
        var sw = Stopwatch.StartNew();

        // 每条位图更新一条记录。都在收帧线程上写,不需要锁。
        var pduTimes = new List<long>();
        var decodeTimes = new List<double>();
        var rectCounts = new List<int>();

        // 每块贴片到达的时刻(毫秒)。
        var tileTimes = new List<long>();
        var tileLeft = new List<int>();
        var tileTop = new List<int>();
        var tileRight = new List<int>();
        var tileBottom = new List<int>();

        // 当前这条更新的解码起点(收帧线程上的局部状态,跨回调用字段带)。
        long decodeStart = -1;
        int pendingRects = 0;
        int pendingDone = 0;

        // 每条更新的包围盒 vs 里面贴片的实际面积。
        //
        // 这是「一块一块爬」的关键怀疑点:
        // RdpClient.Emit 交给窗格的是**整条更新的包围盒**,不是每块贴片。
        // 一条更新里如果带了散落的几十块贴片,包围盒就几乎等于整屏 ——
        // 窗格拿到的这一帧里,散落贴片之间全是「还没画的空洞」,
        // 而覆盖图却按包围盒一���记成「都画过了」,于是首屏被误判成已完成,
        // 呈现出来的就是一张七零八落的中间态。
        //
        // 这里量一下:包围盒面积 vs 贴片面积之和,倍数越大说明这个问题越严重。
        var bboxAreas = new List<long>();
        var tileAreas = new List<long>();
        var rectCounts2 = new List<int>();

        using var client = RdpClient.Connect(host, port, user, password, _ => { }, width: width, height: height);

        client.RawBitmapData += data =>
        {
            decodeStart = sw.ElapsedMilliseconds;

            var parsed = RdpBitmapUpdate.Parse(data);
            var count = parsed.Count;
            rectCounts.Add(count);

            // 包围盒 vs 实际面积
            if (parsed.Count > 0)
            {
                var minX = int.MaxValue;
                var minY = int.MaxValue;
                var maxX = -1;
                var maxY = -1;
                long area = 0;
                foreach (var r in parsed)
                {
                    minX = Math.Min(minX, r.DestLeft);
                    minY = Math.Min(minY, r.DestTop);
                    maxX = Math.Max(maxX, r.DestRight + 1);
                    maxY = Math.Max(maxY, r.DestBottom + 1);
                    area += (long)r.Width * r.Height;
                }

                bboxAreas.Add((long)(maxX - minX) * (maxY - minY));
                tileAreas.Add(area);
                rectCounts2.Add(count);
            }

            pendingRects = count;
            pendingDone = 0;
            pduTimes.Add(decodeStart);
        };

        client.TileReceived += r =>
        {
            var now = sw.ElapsedMilliseconds;
            tileTimes.Add(now);
            tileLeft.Add(r.DestLeft);
            tileTop.Add(r.DestTop);
            tileRight.Add(r.DestRight);
            tileBottom.Add(r.DestBottom);

            // 一条更新里的最后一块解完,就算这条的解码耗时。
            pendingDone++;
            if (decodeStart >= 0 && pendingDone >= pendingRects)
            {
                decodeTimes.Add(now - decodeStart);
                decodeStart = -1;
            }
        };

        Thread.Sleep(seconds * 1000);

        Console.WriteLine($"=== {host}:{port} 请求 {width}x{height} 采集 {seconds} 秒 ===");
        Console.WriteLine($"位图更新 {pduTimes.Count} 条   贴片 {tileTimes.Count} 块");

        if (pduTimes.Count == 0)
        {
            Console.WriteLine("没收到任何位图更新。");
            return 0;
        }

        // ---- 覆盖曲线:按贴片到达时刻现算,不用后台采样线程 ----
        var screenW = tileRight.Count > 0 ? tileRight.Max() + 1 : 0;
        var screenH = tileBottom.Count > 0 ? tileBottom.Max() + 1 : 0;
        Console.WriteLine($"屏幕 {screenW}x{screenH}");

        if (screenW > 0 && screenH > 0)
        {
            const int block = 64;
            var cols = (screenW + block - 1) / block;
            var rows = (screenH + block - 1) / block;
            var seen = new bool[cols * rows];

            var marks = new List<(long Ms, double Pct)>();
            for (var i = 0; i < tileTimes.Count; i++)
            {
                for (var by = tileTop[i] / block; by <= tileBottom[i] / block; by++)
                {
                    for (var bx = tileLeft[i] / block; bx <= tileRight[i] / block; bx++)
                        seen[by * cols + bx] = true;
                }

                var pct = (double)seen.Count(c => c) / seen.Length;
                if (marks.Count == 0 || pct - marks[^1].Pct >= 0.005)
                    marks.Add((tileTimes[i], pct));
            }

            // 首屏关键时刻:覆盖到 50% / 90% / 99% 分别是什么时候。
            Console.WriteLine();
            Console.WriteLine("覆盖里程碑:");
            foreach (var target in new[] { 0.5, 0.9, 0.99, 0.999 })
            {
                var hit = marks.FirstOrDefault(m => m.Pct >= target);
                Console.WriteLine(hit.Pct >= target
                    ? $"  {target * 100,6:F1}% : {hit.Ms,6} ms"
                    : $"  {target * 100,6:F1}% : 采集期内没到");
            }
            Console.WriteLine($"  最后一块贴片到达: {(tileTimes.Count > 0 ? tileTimes[^1] : -1)} ms");

            // 覆盖网格:哪些格子始终没人画。这张图直接对上用户看到的「半张画面」。
            Console.WriteLine();
            Console.WriteLine($"覆盖网格({cols}x{rows} 个 {block}x{block} 格子,·=画过,空=没画):");
            for (var r = 0; r < rows; r++)
            {
                var line = new char[cols];
                for (var c = 0; c < cols; c++)
                    line[c] = seen[r * cols + c] ? '·' : ' ';
                Console.WriteLine($"  y{r * block,5}-{r * block + block - 1,5} |{new string(line)}|");
            }

            // 每行的覆盖密度 —— 找出「整行没画」的地方。
            Console.WriteLine();
            Console.WriteLine("每行格子的覆盖密度(0=整行没画):");
            for (var r = 0; r < rows; r++)
            {
                var cnt = 0;
                for (var c = 0; c < cols; c++)
                    if (seen[r * cols + c])
                        cnt++;
                Console.WriteLine($"  y{r * block,5}: {cnt,3}/{cols}  {new string('#', cnt * 40 / cols)}");
            }
        }

        // ---- 解码耗时 ----
        if (decodeTimes.Count > 0)
        {
            decodeTimes.Sort();
            var sum = decodeTimes.Sum();
            Console.WriteLine();
            Console.WriteLine("每条更新的解码耗时 ms:");
            Console.WriteLine($"  最小 {decodeTimes[0]:F2}  中位 {decodeTimes[decodeTimes.Count / 2]:F2}  " +
                              $"最大 {decodeTimes[^1]:F2}  平均 {sum / decodeTimes.Count:F2}");
            Console.WriteLine($"  解码总耗时 {sum} ms  (占首屏 {pduTimes[^1] - pduTimes[0]} ms 的 " +
                              $"{(sum * 100.0 / Math.Max(1, pduTimes[^1] - pduTimes[0])):F0}%)");
        }

        // ---- 服务端发贴片的节奏 ----
        Console.WriteLine();
        Console.WriteLine("相邻两条更新的间隔 ms(服务端节奏):");
        var gaps = new List<long>();
        for (var i = 1; i < pduTimes.Count; i++)
            gaps.Add(pduTimes[i] - pduTimes[i - 1]);
        gaps.Sort();
        if (gaps.Count > 0)
            Console.WriteLine($"  最小 {gaps[0]}  中位 {gaps[gaps.Count / 2]}  最大 {gaps[^1]}  平均 {gaps.Average():F1}");

        var buckets = new SortedDictionary<int, int>();
        foreach (var g in gaps)
        {
            var b = (int)(g / 5) * 5;
            buckets[b] = buckets.GetValueOrDefault(b) + 1;
        }
        Console.WriteLine("间隔直方图(5ms 一档):");
        foreach (var (b, c) in buckets)
            Console.WriteLine($"  {b,5}-{b + 4,5} ms : {c,5} 次");

        // ---- 每条更新带几块 ----
        Console.WriteLine();
        Console.WriteLine("每条位图更新的贴片数分布:");
        foreach (var g in rectCounts.GroupBy(n => n).OrderBy(g => g.Key))
            Console.WriteLine($"  {g.Key,4} 块 : {g.Count(),5} 条");

        // ---- 包围盒 vs 实际面积:散落度 ----
        if (bboxAreas.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("包围盒面积 / 贴片面积之和 的倍数(散落度):");
            var ratios = new List<double>();
            for (var i = 0; i < bboxAreas.Count; i++)
            {
                if (tileAreas[i] <= 0)
                    continue;
                var ratio = bboxAreas[i] / (double)tileAreas[i];
                ratios.Add(ratio);
            }

            ratios.Sort();
            Console.WriteLine($"  最小 {ratios[0]:F2}  中位 {ratios[ratios.Count / 2]:F2}  " +
                              $"最大 {ratios[^1]:F2}  平均 {ratios.Average():F2}");

            // 多块更新里,包围盒会把没画的空洞一起标成「画过了」。
            var multi = new List<double>();
            for (var i = 0; i < bboxAreas.Count; i++)
            {
                if (rectCounts2[i] >= 2 && tileAreas[i] > 0)
                    multi.Add(bboxAreas[i] / (double)tileAreas[i]);
            }
            if (multi.Count > 0)
            {
                multi.Sort();
                Console.WriteLine($"  只看多块更新({multi.Count} 条): 中位 {multi[multi.Count / 2]:F2}  " +
                                  $"最大 {multi[^1]:F2}");
                Console.WriteLine("  (倍数 = 1 表示贴片铺满了包围盒,没空洞;越大空洞越多)");
            }
        }

        return 0;
    }
}
