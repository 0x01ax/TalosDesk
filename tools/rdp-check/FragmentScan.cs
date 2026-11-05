using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 检查 FastPath 更新有没有被分片。
///
/// 假设:桌面越大 → 服务端发的位图更新越大 → 触发 FastPath 分片
/// (fragment = First/Next/Last)。我们现在的解析器把**每一片**都当成一条完整的
/// TS_BITMAP_DATA 来解析,于是每片都解析错位 → 解出噪点。
///
/// 判据:统计收到的 update 里有多少是分片(fragment != 0)。
/// </summary>
internal static class FragmentScan
{
    public static int Run(string host, int port, string user, string password,
        int width, int height)
    {
        var single = 0;
        var first = 0;
        var next = 0;
        var last = 0;
        var bitmapUpdates = 0;
        var frames = 0;
        var maxUpdateSize = 0;

        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.FastPathUpdates = updates =>
        {
            frames++;
            foreach (var u in updates)
            {
                if (u.UpdateCode != RdpFastPath.UpdateTypeBitmap)
                    continue;

                bitmapUpdates++;
                maxUpdateSize = Math.Max(maxUpdateSize, u.Data.Length);

                switch (u.Fragment)
                {
                    case RdpFastPath.FragmentSingle: single++; break;
                    case RdpFastPath.FragmentFirst: first++; break;
                    case RdpFastPath.FragmentNext: next++; break;
                    case RdpFastPath.FragmentLast: last++; break;
                }
            }
        };

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && bitmapUpdates < 300)
            Thread.Sleep(200);

        Console.WriteLine();
        Console.WriteLine($"分辨率 {width}x{height}");
        Console.WriteLine($"  FastPath 帧 {frames},位图 update {bitmapUpdates},最大 update {maxUpdateSize} 字节");
        Console.WriteLine($"  分片情况: 单片 {single} / 首片 {first} / 中间片 {next} / 末片 {last}");

        var fragmented = first + next + last;
        Console.WriteLine(fragmented == 0
            ? "  → 没有分片"
            : $"  → 有分片!({fragmented}/{bitmapUpdates} = {100.0 * fragmented / bitmapUpdates:P1}%)");

        return 0;
    }
}
