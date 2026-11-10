using System.Diagnostics;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 逐贴片审计:为什么有些贴片解出来是一整片纯色。
///
/// 帧快照钉死的现象(见 FrameSnap):
///   frame-000 整屏纯黑 #000000
///   frame-001 整屏纯蓝 #005B9E     ← 一次写屏就把整屏涂成同一个颜色
///   frame-002 顶部 64px 是真内容,下面全蓝
///   之后蓝色占比 95% → 71% → 40% → 1%,边界永远是 64 的倍数
///
/// 覆盖图(RdpScreenCoverage)按**矩形几何**记「已画」,所以它报 100%,
/// 但像素其实是错的 —— 覆盖和实际内容脱节了。
///
/// 这一版探针对每一条位图更新里的每个矩形做:
///   · 几何(位置/尺寸)、flags、码流长度;
///   · 平面解码成不成功;
///   · 解出来的像素是不是**一整片同色**(uniform),以及那个颜色是什么。
/// 一片纯色的贴片就是罪魁 —— 画面被它铺满,后面的真内容再一块块盖回来,
/// 用户看到的就是「一块一块往上爬」。
///
/// 用法: rdpcheck --tileaudit <host> <port> <user> <password> [宽] [高] [秒]
/// </summary>
internal static class TileAudit
{
    internal static int Run(string host, int port, string user, string password, int width, int height, int seconds)
    {
        var sw = Stopwatch.StartNew();

        // 每条更新:里面的每个矩形一行记录。
        var records = new List<(string Tag, int W, int H, int Flags, int Len, bool Ok, bool Uniform, uint Color, int Px)>();
        var updateShapes = new List<int>();

        // 原始负载的前 8 字节:TS_CD_HEADER 的字段是
        //   bitmapFlags(2) bitmapWidth(2) bitmapHeight(2) bytesPerPixel(2)。
        // 如果服务端真的发了这个头,宽高会等于矩形的宽高、bpp 会等于 32。
        // 对着矩形尺寸一比就知道「头到底在不在」—— 这决定了平面解码从哪字节起解。
        var rawHeads = new List<(int W, int H, byte[] Head, int Len, bool Uniform)>();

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

            updateShapes.Add(rects.Count);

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
                        var c = (uint)(px[i] | (px[i + 1] << 8) | (px[i + 2] << 16));
                        if (c != color)
                        {
                            uniform = false;
                            break;
                        }
                    }
                }

                records.Add((
                    "tile",
                    r.Width, r.Height, r.Flags, r.Data.Length,
                    ok, uniform, color, r.Width * r.Height));

                if (r.RawPayload.Length >= 8)
                {
                    var head = r.RawPayload[..8];
                    rawHeads.Add((r.Width, r.Height, head, r.RawPayload.Length, uniform));
                }
            }
        };

        Thread.Sleep(seconds * 1000);

        Console.WriteLine($"=== {host}:{port} {width}x{height} 采集 {seconds} 秒 ===");
        Console.WriteLine($"位图更新 {updateShapes.Count} 条   矩形 {records.Count} 个");

        // ---- 纯色贴片:罪魁 ----
        var uniforms = records.Where(r => r.Ok && r.Uniform).ToList();
        Console.WriteLine();
        Console.WriteLine($"解出来是**一整片同色**的矩形: {uniforms.Count} 个 / {records.Count}");

        if (uniforms.Count > 0)
        {
            Console.WriteLine("按颜色分组:");
            foreach (var g in uniforms.GroupBy(r => r.Color).OrderByDescending(g => g.Count()))
            {
                var b = (g.Key >> 16) & 0xFF;
                var gg = (g.Key >> 8) & 0xFF;
                var rr = g.Key & 0xFF;
                Console.WriteLine($"  #{rr:X2}{gg:X2}{b:X2}  {g.Count(),5} 个  " +
                                  $"尺寸 {string.Join(",", g.Select(r => $"{r.W}x{r.H}").Distinct().Take(6))}");
            }

            Console.WriteLine();
            Console.WriteLine("前 20 个纯色矩形(时间序):");
            foreach (var r in uniforms.Take(20))
                Console.WriteLine($"  {r.W,4}x{r.H,-4} flags=0x{r.Flags:X4} 码流 {r.Len,6} 字节  " +
                                  $"色 #{(r.Color & 0xFF):X2}{(r.Color >> 8) & 0xFF:X2}{(r.Color >> 16) & 0xFF:X2}");

            var uniformPixels = uniforms.Sum(r => (long)r.Px);
            var totalPixels = records.Where(r => r.Ok).Sum(r => (long)r.Px);
            Console.WriteLine();
            Console.WriteLine($"纯色矩形占的像素: {uniformPixels} / {totalPixels} = " +
                              $"{(totalPixels > 0 ? uniformPixels * 100.0 / totalPixels : 0):F1}%");
        }

        // ---- 解码失败 ----
        var failed = records.Where(r => !r.Ok).ToList();
        Console.WriteLine();
        Console.WriteLine($"解码失败: {failed.Count} 个");

        // ---- 尺寸分布 ----
        Console.WriteLine();
        Console.WriteLine("矩形尺寸分布(宽x高):");
        foreach (var g in records.GroupBy(r => $"{r.W}x{r.H}").OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Key,12} : {g.Count(),5} 个   其中纯色 {g.Count(r => r.Ok && r.Uniform),5}");

        // ---- flags 分布 ----
        Console.WriteLine();
        Console.WriteLine("flags 分布:");
        foreach (var g in records.GroupBy(r => r.Flags).OrderBy(g => g.Key))
            Console.WriteLine($"  0x{g.Key:X4} : {g.Count(),5} 个   其中纯色 {g.Count(r => r.Ok && r.Uniform),5}");

        // ---- TS_CD_HEADER 在不在 ----
        //
        // 这是「服务端占位」和「我们解错位」的分水岭:
        //   · 服务端真发了 TS_CD_HEADER(8 字节)→ 头里的宽高/像素深度必须和矩形对得上;
        //     对不上就是**我们没剥头**,平面码流整体错位 8 字节,
        //     解出来会是一片纯色(正好是观测到的现象)。
        //   · 服务端没发头 → 我们不剥是对的,纯色就是服务端自己发的占位块。
        Console.WriteLine();
        Console.WriteLine("TS_CD_HEADER 判定(原始负载前 8 字节):");
        var headMatch = 0;
        var headMismatch = 0;
        foreach (var h in rawHeads)
        {
            var hw = h.Head[2] | (h.Head[3] << 8);
            var hh = h.Head[4] | (h.Head[5] << 8);
            var hbpp = h.Head[6] | (h.Head[7] << 8);
            if (hw == h.W && hh == h.H && hbpp == 32)
                headMatch++;
            else
                headMismatch++;
        }
        Console.WriteLine($"  头里的宽高/bpp 与矩形对得上: {headMatch} 个");
        Console.WriteLine($"  对不上:                     {headMismatch} 个");

        if (rawHeads.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("前 8 个原始负载的头(hex) + 矩形尺寸 + 是否纯色:");
            foreach (var h in rawHeads.Take(8))
            {
                var hw = h.Head[2] | (h.Head[3] << 8);
                var hh = h.Head[4] | (h.Head[5] << 8);
                var hbpp = h.Head[6] | (h.Head[7] << 8);
                Console.WriteLine($"  {Convert.ToHexString(h.Head)}  矩形 {h.W}x{h.H}  " +
                                  $"头说 {hw}x{hh}@{hbpp}bpp  纯色={h.Uniform}");
            }
        }

        // ---- 纯色贴片码流本身长什么样 ----
        Console.WriteLine();
        Console.WriteLine("纯色贴片的码流前 12 字节(看是不是只有 FormatHeader + 几个 run):");
        var shown = 0;
        using (var client2 = RdpClient.Connect(host, port, user, password, _ => { }, width: width, height: height))
        {
            client2.RawBitmapData += data =>
            {
                if (shown >= 6)
                    return;
                try
                {
                    foreach (var r in RdpBitmapUpdate.Parse(data))
                    {
                        if (shown >= 6)
                            return;
                        if (!RdpPlanarDecoder.TryDecompress(r.Data, r.Width, r.Height, out var px))
                            continue;
                        var uniform = true;
                        uint color = (uint)(px[0] | (px[1] << 8) | (px[2] << 16));
                        for (var i = 4; i < px.Length; i += 4)
                        {
                            if ((uint)(px[i] | (px[i + 1] << 8) | (px[i + 2] << 16)) != color)
                            {
                                uniform = false;
                                break;
                            }
                        }
                        if (!uniform)
                            continue;

                        var head = Convert.ToHexString(r.Data[..Math.Min(12, r.Data.Length)]);
                        Console.WriteLine($"  {r.Width}x{r.Height} flags=0x{r.Flags:X4} 码流 {r.Data.Length} 字节  " +
                                          $"前12字节 {head}  消费 {RdpPlanarDecoder.LastBytesConsumed}  " +
                                          $"止于 {RdpPlanarDecoder.LastStop}  " +
                                          $"色 #{(color & 0xFF):X2}{(color >> 8) & 0xFF:X2}{(color >> 16) & 0xFF:X2}");
                        shown++;
                    }
                }
                catch { }
            };
            Thread.Sleep(Math.Min(4000, seconds * 1000));
        }

        return 0;
    }
}
