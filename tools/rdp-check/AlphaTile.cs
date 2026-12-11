using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 验证 alpha 平面能不能区分「占位块」和「真内容」。
///
/// 背景:服务端把整屏拆成两批发 —— 先铺一批纯色占位块,再把真内容盖回来。
/// 纯色占位块解出来是纯黑(整屏 74% 的像素是同一个颜色),覆盖图按几何记 100%,
/// 于是首屏被误判成「画完了」,用户看到一整片纯色底 + 内容往上爬。
///
/// 关键怀疑:占位块和真内容的 **alpha 平面不一样**。
///   · RDP 6.0 平面编码里 NA=0 表示带 alpha 平面,第一个平面就是 Alpha。
///   · 我们现在把 alpha 一律当不透明(result[i*4+3] = 0xFF),等于把服务端的
///     「这块还没画」这个信号扔掉了。
///   · 系统自带远程桌面 / FreeRDP 尊重这个信号,所以它们直接出全屏。
///
/// 这一版探针把两种贴片的 alpha 平面分开打印,直接对比。
///
/// 用法: rdpcheck --alphatile <host> <port> <user> <password> [宽] [高] [秒]
/// </summary>
internal static class AlphaTile
{
    internal static int Run(string host, int port, string user, string password, int width, int height, int seconds)
    {
        var solid = new List<(int W, int H, byte A, byte[] AlphaPlane, uint Rgb, int AlphaMin, int AlphaMax, byte[] R, byte[] G, byte[] B)>();
        var content = new List<(int W, int H, byte A, byte[] AlphaPlane, uint Rgb, int AlphaMin, int AlphaMax, byte[] R, byte[] G, byte[] B)>();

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
                if (!RdpPlanarDecoder.TryDecompress(r.Data, r.Width, r.Height, out var px))
                    continue;

                var planes = RdpPlanarDecoder.LastPlanes;
                if (planes.Length < 4 || planes[0].Length == 0 || planes[3].Length == 0)
                    continue;

                var rgb = (uint)(px[0] | (px[1] << 8) | (px[2] << 16));
                var uniformRgb = true;
                for (var i = 4; i < px.Length; i += 4)
                {
                    if ((uint)(px[i] | (px[i + 1] << 8) | (px[i + 2] << 16)) != rgb)
                    {
                        uniformRgb = false;
                        break;
                    }
                }

                var aMin = 255;
                var aMax = 0;
                foreach (var a in planes[3])
                {
                    if (a < aMin) aMin = a;
                    if (a > aMax) aMax = a;
                }

                var item = (r.Width, r.Height, planes[3][0], planes[3], rgb, aMin, aMax, planes[0], planes[1], planes[2]);
                if (uniformRgb)
                {
                    if (solid.Count < 400) solid.Add(item);
                }
                else
                {
                    if (content.Count < 400) content.Add(item);
                }
            }
        };

        Thread.Sleep(seconds * 1000);

        Console.WriteLine($"=== alpha 平面:占位块 vs 真内容 ===");
        Console.WriteLine($"纯色(占位) {solid.Count} 个,非纯色(内容) {content.Count} 个");
        Console.WriteLine();

        void Dump(string label, List<(int W, int H, byte A, byte[] AlphaPlane, uint Rgb, int AlphaMin, int AlphaMax, byte[] R, byte[] G, byte[] B)> list)
        {
            Console.WriteLine($"--- {label} ---");
            if (list.Count == 0)
            {
                Console.WriteLine("  (无)");
                return;
            }

            var aGroups = list.GroupBy(x => x.A)
                .OrderByDescending(g => g.Count())
                .Select(g => $"{g.Key}({g.Count()})");
            Console.WriteLine($"  alpha 首字节取值: {string.Join(", ", aGroups)}");

            var minGroups = list.GroupBy(x => x.AlphaMin)
                .OrderByDescending(g => g.Count())
                .Select(g => $"{g.Key}({g.Count()})");
            Console.WriteLine($"  alpha 最小值取值: {string.Join(", ", minGroups)}");

            var maxGroups = list.GroupBy(x => x.AlphaMax)
                .OrderByDescending(g => g.Count())
                .Select(g => $"{g.Key}({g.Count()})");
            Console.WriteLine($"  alpha 最大值取值: {string.Join(", ", maxGroups)}");

            // 关键:能不能用 alpha 把两类分开?
            var solidAllZero = list.All(x => x.AlphaMax == 0);
            var solidAllFull = list.All(x => x.AlphaMin == 255);
            Console.WriteLine($"  全部 alpha=0: {solidAllZero}    全部 alpha=255: {solidAllFull}");

            // RGB 平面是否全 0(纯黑)?
            var rgbAllZero = list.All(x => x.R.All(b => b == 0) && x.G.All(b => b == 0) && x.B.All(b => b == 0));
            Console.WriteLine($"  RGB 三平面全 0(纯黑): {rgbAllZero}");

            var ex = list.Take(3);
            foreach (var e in ex)
            {
                Console.WriteLine($"  例: {e.W}x{e.H} alpha[{e.AlphaMin}..{e.AlphaMax}] rgb=#{(e.Rgb & 0xFF):X2}{(e.Rgb >> 8) & 0xFF:X2}{(e.Rgb >> 16) & 0xFF:X2} " +
                                  $"R前8={string.Join(",", e.R.Take(8))} G前8={string.Join(",", e.G.Take(8))} B前8={string.Join(",", e.B.Take(8))}");
            }

            Console.WriteLine();
        }

        Dump("占位块(纯色)", solid);
        Dump("真内容(非纯色)", content);

        // 结论:如果占位块 alpha 全 0、内容 alpha 全 255,就能用 alpha 精确区分。
        if (solid.Count > 0 && content.Count > 0)
        {
            var solidZero = solid.All(x => x.AlphaMax == 0);
            var contentFull = content.All(x => x.AlphaMin == 255);
            Console.WriteLine("=== 结论 ===");
            Console.WriteLine($"占位块 alpha 全为 0: {solidZero}");
            Console.WriteLine($"内容块 alpha 全为 255: {contentFull}");
            if (solidZero && contentFull)
                Console.WriteLine("=> alpha 平面能精确区分占位块和真内容!"
                    + " 客户端应当尊重 alpha:alpha=0 的像素不算「已画」,也不该被当成黑色画上去。");
            else
                Console.WriteLine("=> alpha 区分不了,只能靠时间/静默判据。");
        }

        return 0;
    }
}
