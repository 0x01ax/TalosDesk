using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 逐字节分析一块贴片的 RDP 6.0 RLE 结构:打印每个 order 段的
/// (偏移、控制字节、run、raw 个数、raw 内容、以及这一段填了多少像素)。
///
/// 目的:确认扫描线是怎么被拼起来的 —— 前面几个假设(平面顺序、alpha 处理、
/// 扫描线是否允许跨段)都只能靠肉眼比对,这个工具直接给出事实。
/// </summary>
internal static class SegmentWalk
{
    public static int Run(string path, int wantIndex, int maxSegments)
    {
        var raw = File.ReadAllBytes(path);
        var pos = 0;
        var index = 0;

        while (pos + 4 <= raw.Length)
        {
            var len = raw[pos] | (raw[pos + 1] << 8) | (raw[pos + 2] << 16) | (raw[pos + 3] << 24);
            pos += 4;
            if (len <= 0 || pos + len > raw.Length)
                break;

            var msg = raw[pos..(pos + len)];
            pos += len;

            if (msg.Length < 4)
                continue;

            foreach (var rect in RdpBitmapUpdate.Parse(msg))
            {
                index++;
                if (index != wantIndex)
                    continue;

                var data = rect.Data;
                Console.WriteLine($"贴片{index} ({rect.DestLeft},{rect.DestTop}) {rect.Width}x{rect.Height} " +
                    $"len={data.Length} 头=0x{data[0]:X2}");

                var header = data[0];
                var cll = header & 0x07;
                var cs = (header & 0x08) != 0;
                var rle = (header & 0x10) != 0;
                var hasAlpha = (header & 0x20) == 0;
                Console.WriteLine($"FormatHeader=0x{header:X2} CLL={cll} CS={cs} RLE={rle} 有Alpha={hasAlpha}");

                // 假设平面等长:先按「每个平面字节数相同」切开,看看能不能对得上。
                var planeBytes = (data.Length - 1) / 4;
                Console.WriteLine($"4 等分每平面 {planeBytes} 字节,余 {(data.Length - 1) % 4}");

                if (!rle)
                {
                    Console.WriteLine("非 RLE,跳过");
                    return 0;
                }

                // 逐平面按「解码 4096 像素」来切,看每平面实际消费多少字节。
                var p = 1;
                for (var plane = 0; plane < 4; plane++)
                {
                    var used = WalkPlane(data, p, rect.Width, rect.Height, plane, maxSegments);
                    if (used < 0)
                        break;

                    p += used;
                }

                Console.WriteLine($"总消费 {p}/{data.Length} 字节");
                return 0;
            }
        }

        return 1;
    }

    /// <summary>解码一个平面,返回消费的字节数(失败返回 -1)。</summary>
    private static int WalkPlane(byte[] src, int start, int width, int height, int planeIndex, int maxSegments)
    {
        var pos = start;
        var segments = 0;
        var dst = new byte[width * height];

        for (var y = 0; y < height; y++)
        {
            var x = 0;
            var rowBase = y * width;

            while (x < width)
            {
                if (pos >= src.Length)
                {
                    Console.WriteLine($"  平面{planeIndex}: 数据不足 y={y} x={x}");
                    return -1;
                }

                var segStart = pos;
                var control = src[pos++];
                if (control == 0)
                {
                    Console.WriteLine($"  平面{planeIndex}: 控制字节为 0 y={y} x={x}");
                    return -1;
                }

                var nRunLength = control & 0x0F;
                var cRawBytes = (control >> 4) & 0x0F;
                var extRun = 0;

                if (nRunLength == 1)
                {
                    extRun = 1;
                    nRunLength = cRawBytes + 16;
                    cRawBytes = 0;
                }
                else if (nRunLength == 2)
                {
                    extRun = 2;
                    nRunLength = cRawBytes + 32;
                    cRawBytes = 0;
                }

                var overflow = x + cRawBytes + nRunLength - width;

                if (segments < maxSegments)
                {
                    var rawHex = cRawBytes > 0
                        ? Convert.ToHexString(src.AsSpan(pos, Math.Min(cRawBytes, 16)))
                        : "-";
                    Console.WriteLine($"  平面{planeIndex} y={y,3} x={x,3} 偏移={segStart,6} " +
                        $"控制=0x{control:X2} run={nRunLength}{(extRun > 0 ? $"(扩展{extRun})" : "")} " +
                        $"raw={cRawBytes} raw值={rawHex} 填={cRawBytes + nRunLength} " +
                        $"溢出={overflow}");
                }

                segments++;

                for (var i = 0; i < cRawBytes && pos < src.Length; i++)
                {
                    var v = src[pos++];
                    if (x < width)
                        dst[rowBase + x] = v;
                    x++;
                }

                for (var i = 0; i < nRunLength; i++)
                {
                    if (x < width)
                        dst[rowBase + x] = dst[rowBase + x];
                    x++;
                }

                if (overflow > 0)
                {
                    Console.WriteLine($"  平面{planeIndex}: 扫描线溢出 {overflow} 像素(y={y})");
                    return -1;
                }
            }
        }

        Console.WriteLine($"  平面{planeIndex}: 消费 {pos - start} 字节,共 {segments} 段");
        return pos - start;
    }
}
