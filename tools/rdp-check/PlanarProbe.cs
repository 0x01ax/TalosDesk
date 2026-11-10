using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 验证纯色贴片的真凶:RDP 6.0 平面编码的**平面顺序**。
///
/// 纯色贴片的码流是 10 F2 11 F2 11 F2 ... —— 全是 0x10(FormatHeader)和 0xF2(一个 run)。
/// 0x10 = CLL=0(ARGB) / CS=0 / RLE=1 / NA=0 → **有 alpha 平面**。
/// 于是平面顺序是 Alpha, Red, Green, Blue —— 四个平面,每面 64×64=4096 像素。
///
/// 现在的问题:这四个平面解出来**都一样**,所以像素是纯色。
/// 纯色说明我们把**同一个平面**读了四遍,或者四个平面被同一个码流重复解码。
///
/// 真正的关键疑点:0xF2 是控制字节,后面跟 cRawBytes=15 个原始值。
/// 但**第一条扫描线是绝对值**,后续扫描线是「相对上一条的增量」。
/// 如果增量语义错了(比如该用绝对值却用了增量),整幅图会解成一片纯色。
///
/// 这一版探针:
///   · 解一个真实的纯色贴片,把四个平面分别 dump 出来;
///   · 用「4 个平面各自独立解码」的假设,和「只有一个平面、重复 4 次」对照;
///   · 打印每条扫描线的第一个像素,看是不是有正常的渐变。
///
/// 用法: rdpcheck --planarprobe <host> <port> <user> <password> [宽] [高]
/// </summary>
internal static class PlanarProbe
{
    internal static int Run(string host, int port, string user, string password, int width, int height)
    {
        var done = false;

        using var client = RdpClient.Connect(host, port, user, password, _ => { }, width: width, height: height);

        client.RawBitmapData += data =>
        {
            if (done)
                return;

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
                if (r.Width != 64 || r.Height != 64 || r.Data.Length < 16)
                    continue;

                done = true;
                Analyze(r);
                return;
            }
        };

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!done && DateTime.UtcNow < deadline)
            Thread.Sleep(20);

        if (!done)
            Console.WriteLine("没抓到 64x64 的贴片。");

        return 0;
    }

    private static void Analyze(RdpBitmapRect r)
    {
        Console.WriteLine($"=== 贴片 {r.Width}x{r.Height} flags=0x{r.Flags:X4} 码流 {r.Data.Length} 字节 ===");

        // 前 16 字节
        Console.WriteLine($"前 16 字节: {Convert.ToHexString(r.Data.AsSpan(0, 16))}");

        var header = r.Data[0];
        var cll = header & 0x07;
        var cs = (header & 0x08) != 0;
        var rle = (header & 0x10) != 0;
        var na = (header & 0x20) != 0;
        Console.WriteLine($"FormatHeader 0x{header:X2}: CLL={cll} CS={cs} RLE={rle} NA={na} " +
                          $"(NA=0 表示**有** alpha 平面)");

        // 逐字节统计:整条码流里 0xF2 出现多少次。
        var f2 = 0;
        var other = new List<(int Pos, byte Val)>();
        for (var i = 1; i < r.Data.Length; i++)
        {
            if (r.Data[i] == 0xF2)
                f2++;
            else if (other.Count < 20)
                other.Add((i, r.Data[i]));
        }
        Console.WriteLine($"码流里 0xF2 出现 {f2} 次,其它字节 {r.Data.Length - 1 - f2} 个");
        if (other.Count > 0)
            Console.WriteLine($"其它字节示例: {string.Join(" ", other.Take(10).Select(o => $"@{o.Pos}=0x{o.Val:X2}"))}");

        // 用现成的解码器解一遍。
        if (!RdpPlanarDecoder.TryDecompress(r.Data, r.Width, r.Height, out var px))
        {
            Console.WriteLine($"解码失败: {RdpPlanarDecoder.LastStop}");
            return;
        }

        Console.WriteLine($"解码成功,消费 {RdpPlanarDecoder.LastBytesConsumed}/{r.Data.Length} 字节");

        // 四个平面分别看。
        var planes = RdpPlanarDecoder.LastPlanes;
        Console.WriteLine($"解出 {planes.Length} 个平面");
        for (var p = 0; p < planes.Length; p++)
        {
            var pl = planes[p];
            if (pl.Length == 0)
            {
                Console.WriteLine($"  平面{p}: 空");
                continue;
            }

            var uniform = true;
            for (var i = 1; i < pl.Length; i++)
            {
                if (pl[i] != pl[0])
                {
                    uniform = false;
                    break;
                }
            }

            // 每条扫描线的首像素:正常画面应该有变化。
            Console.WriteLine($"  平面{p}: {pl.Length} 字节  纯色={uniform}  首值={pl[0]}  " +
                              $"扫描线首像素: {string.Join(",", Enumerable.Range(0, (int)Math.Min((int)8, (int)r.Height)).Select(y => pl[y * r.Width]))}");
        }

        // 直接看解出来的像素。
        Console.WriteLine();
        Console.WriteLine("解出的像素(每行前 8 个,BGRA):");
        for (var y = 0; y < (int)Math.Min((int)8, (int)r.Height); y++)
        {
            var cells = new List<string>();
            for (var x = 0; x < (int)Math.Min((int)8, (int)r.Width); x++)
            {
                var o = (y * r.Width + x) * 4;
                cells.Add($"({px[o]},{px[o + 1]},{px[o + 2]},{px[o + 3]})");
            }
            Console.WriteLine($"  y{y}: {string.Join(" ", cells)}");
        }

        // 手工按「四个平面依次解码」走一遍,验证平面边界的对错。
        Console.WriteLine();
        Console.WriteLine("手工分平面解码(验证边界):");
        var pos = 1;
        for (var p = 0; p < 4; p++)
        {
            var plane = new byte[r.Width * r.Height];
            var pp = pos;
            var okPlane = true;
            for (var y = 0; y < r.Height && okPlane; y++)
            {
                var x = 0;
                short pixel = 0;
                while (x < r.Width)
                {
                    if (pp >= r.Data.Length)
                    {
                        okPlane = false;
                        break;
                    }

                    var control = r.Data[pp++];
                    if (control == 0)
                    {
                        okPlane = false;
                        break;
                    }

                    var nRunLength = control & 0x0F;
                    var cRawBytes = (control >> 4) & 0x0F;
                    if (nRunLength == 1)
                    {
                        nRunLength = cRawBytes + 16;
                        cRawBytes = 0;
                    }
                    else if (nRunLength == 2)
                    {
                        nRunLength = cRawBytes + 32;
                        cRawBytes = 0;
                    }

                    if (y == 0)
                    {
                        while (cRawBytes-- > 0)
                        {
                            pixel = r.Data[pp++];
                            plane[y * r.Width + x++] = (byte)pixel;
                        }
                        while (nRunLength-- > 0)
                            plane[y * r.Width + x++] = (byte)pixel;
                    }
                    else
                    {
                        var prevBase = (y - 1) * r.Width;
                        while (cRawBytes-- > 0)
                        {
                            var raw = r.Data[pp++];
                            pixel = (short)((raw & 1) != 0 ? -((raw >> 1) + 1) : (raw >> 1));
                            plane[y * r.Width + x] = (byte)(plane[prevBase + x] + pixel);
                            x++;
                        }
                        while (nRunLength-- > 0)
                        {
                            plane[y * r.Width + x] = (byte)(plane[prevBase + x] + pixel);
                            x++;
                        }
                    }
                }
            }

            var uniform = true;
            for (var i = 1; i < plane.Length; i++)
            {
                if (plane[i] != plane[0])
                {
                    uniform = false;
                    break;
                }
            }

            Console.WriteLine($"  平面{p}: 起始偏移 {pos}  消费 {pp - pos} 字节  纯色={uniform}  " +
                              $"首值={plane[0]}  扫描线首像素 {string.Join(",", Enumerable.Range(0, (int)Math.Min((int)6, (int)r.Height)).Select(y => plane[y * r.Width]))}");
            pos = pp;
        }

        Console.WriteLine($"总消费 {pos} / {r.Data.Length} 字节");
    }
}
