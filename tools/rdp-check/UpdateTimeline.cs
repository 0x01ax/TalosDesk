using System.Diagnostics;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 查「有没有确定性的『这屏画完了』信号」。
///
/// 背景:服务端把整屏拆成四批发过来(实测 .59):
///   t=2319ms  598 块纯黑占位铺满全屏
///   t=2365ms  第二轮纯黑占位
///   t=2399ms  第一轮真内容(粗略版)
///   t=3179ms  第二轮真内容(精细版,才是最终画面)
///
/// 客户端要判断「什么时候可以整屏呈现」,靠猜是不行的。
/// 这一版把服务端发来的**所有**更新类型按时间记下来,看有没有:
///   · SurfaceCommands(帧开始/帧结束)—— MS-RDPEGFX 的明确边界;
///   · Synchronize 更新 —— 明确的「我这边到此为止」;
///   · 或者某种固定节奏,能推出「后面还会来」还是「来完了」。
///
/// 用法: rdpcheck --updates <host> <port> <user> <password> [宽] [高] [秒]
/// </summary>
internal static class UpdateTimeline
{
    internal static int Run(string host, int port, string user, string password,
        int width, int height, int seconds)
    {
        var sw = Stopwatch.StartNew();
        var log = new List<string>();

        using var client = RdpClient.Connect(host, port, user, password, _ => { }, width: width, height: height);

        // FastPath 更新的原始记录。
        client.FastPathUpdates += updates =>
        {
            foreach (var u in updates)
            {
                log.Add($"{sw.ElapsedMilliseconds}\tFASTPATH\t{u.UpdateCode}\t{u.Data.Length}\t{RdpFastPath.DescribeType(u.UpdateCode)}");
            }
        };

        // 慢路径的 PDU 类型(走 Status 事件)。
        client.Status += line =>
        {
            if (line.Contains("RDP", StringComparison.OrdinalIgnoreCase))
                log.Add($"{sw.ElapsedMilliseconds}\tLOG\t\t\t{line}");
        };

        Thread.Sleep(seconds * 1000);

        Console.WriteLine($"=== {host} 更新类型时间线({seconds} 秒) ===");
        Console.WriteLine($"共 {log.Count} 条");
        Console.WriteLine();

        // 按类型统计。
        var byType = log
            .Where(l => l.Contains("FASTPATH"))
            .Select(l => l.Split(new[] { '\t' }, StringSplitOptions.None))
            .GroupBy(p => p[2])
            .OrderByDescending(g => g.Count());

        Console.WriteLine("更新类型统计:");
        foreach (var g in byType)
        {
            var name = g.First()[4];
            Console.WriteLine($"  code {g.Key,-4} {name,-20} {g.Count(),6} 次");
        }
        Console.WriteLine();
        Console.WriteLine("前 40 条(按时间):");
        foreach (var l in log.Take(40))
            Console.WriteLine("  " + l.Replace("\t", "  ", StringComparison.Ordinal));

        Console.WriteLine();
        Console.WriteLine("时间线上所有非 Bitmap 的更新(可能有边界信号):");
        foreach (var l in log)
        {
            var p = l.Split(new[] { '\t' }, StringSplitOptions.None);
            if (p.Length > 4 && p[1] == "FASTPATH" && p[2] != "1")
                Console.WriteLine("  " + l.Replace("\t", "  ", StringComparison.Ordinal));
        }

        return 0;
    }
}
