using System.Diagnostics;
using System.Globalization;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 逐贴片时间线:量「服务端什么时候把整屏画完」。
///
/// 背景(已由 TileAudit / FrameSnap 钉死):
///   · 服务端先把整屏铺成纯色块(黑、系统 accent 蓝),再把真内容一块块盖回来;
///   · 我们按**几何**记覆盖,纯色块一到就报 100%,于是首屏被误判成「已完成」;
///   · 结果用户看到纯色底 + 内容一块块往上爬。
///
/// 所以「首屏何时可以呈现」不能看几何覆盖,得看**贴片流什么时候安静下来**。
/// 这一版把每块贴片的到达时刻 + 是否纯色全记下来,用来定静默期参数。
///
/// 用法: rdpcheck --tiletimeline <host> <port> <user> <password> [宽] [高] [秒] [csv]
/// </summary>
internal static class TileTimeline
{
    internal static int Run(string host, int port, string user, string password,
        int width, int height, int seconds, string csvPath)
    {
        var sw = Stopwatch.StartNew();
        var rows = new List<string>();
        rows.Add("ms,type,color,x,y,w,h,uniform");

        using var client = RdpClient.Connect(host, port, user, password, _ => { }, width: width, height: height);

        client.RawBitmapData += data =>
        {
            List<RdpBitmapRect> rects;
            try
            {
                rects = RdpBitmapUpdate.Parse(data);
            }
            catch
            {
                return;
            }

            foreach (var r in rects)
            {
                var ok = RdpPlanarDecoder.TryDecompress(r.Data, r.Width, r.Height, out var px);
                var uniform = false;
                uint color = 0;
                if (ok && px.Length >= 4)
                {
                    color = (uint)(px[0] | (px[1] << 8) | (px[2] << 16));
                    uniform = true;
                    for (var i = 4; i < px.Length; i += 4)
                    {
                        if ((uint)(px[i] | (px[i + 1] << 8) | (px[i + 2] << 16)) != color)
                        {
                            uniform = false;
                            break;
                        }
                    }
                }

                var hex = $"#{((color & 0xFF)):X2}{((color >> 8) & 0xFF):X2}{((color >> 16) & 0xFF):X2}";
                rows.Add(string.Join(",",
                    sw.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture),
                    uniform ? "solid" : "content",
                    hex,
                    r.DestLeft, r.DestTop, r.Width, r.Height,
                    uniform ? 1 : 0));
            }
        };

        Thread.Sleep(seconds * 1000);

        File.WriteAllLines(csvPath, rows);
        Console.WriteLine($"已写出 {rows.Count - 1} 条贴片记录 → {csvPath}");
        return 0;
    }
}
