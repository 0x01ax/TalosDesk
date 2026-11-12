using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace RdpCheck;

/// <summary>
/// 把 YUV444→BGRA 这一步拆开测:分配 vs 算术 vs 存储带宽。
///
/// 【为什么要拆】整条 TryDecode 26.4ms/块,而 YUV444→BGRA 单步就 22.2ms(84%)。
/// 但这一步里至少混着三样东西:
///   1. 每帧 new byte[w*h*4](1460×850 → 1472×864 对齐后 = 5.0MB,必落 LOH);
///   2. LOH 分配触发的 GC 停顿;
///   3. 真正的像素算术(1.27M 像素 × 3 次查表 + 3 次夹取 + 4 次写)。
/// 不拆开就没法知道该优化哪一样 —— 优化错了等于白干。
///
/// 用法:rdpcheck --convbench [宽] [高]
/// </summary>
internal static class AvcConvBench
{
    internal static int Run(int width, int height)
    {
        BuildInfo.Warn();

        var count = width * height;
        var bgraBytes = count * 4;
        Console.WriteLine($"画幅 {width}x{height} = {count} 像素,BGRA {bgraBytes / 1024.0 / 1024.0:F2}MB " +
                          $"(LOH 阈值 85KB,{(bgraBytes > 85000 ? "落 LOH" : "落 SOH")})");

        var y = new byte[count];
        var u = new byte[count];
        var v = new byte[count];
        // 填点有变化的数据,免得 JIT/分支预测给出过于乐观的结果。
        for (var i = 0; i < count; i++)
        {
            y[i] = (byte)(i * 7);
            u[i] = (byte)(i * 13);
            v[i] = (byte)(i * 29);
        }

        // ---- A) 纯分配:每帧 new 一块 5MB,什么也不写 ----
        var clock = Stopwatch.StartNew();
        const int allocIters = 20;
        for (var i = 0; i < allocIters; i++)
        {
            var buf = new byte[bgraBytes];
            GC.KeepAlive(buf);
        }
        clock.Stop();
        Report("A 纯分配(new + 零填充)", clock.Elapsed.TotalMilliseconds / allocIters);

        // ---- B) 复用缓冲 + 同样的算术 ----
        var dst = new byte[bgraBytes];
        clock.Restart();
        for (var i = 0; i < allocIters; i++)
            Convert(y, u, v, dst, count);
        clock.Stop();
        Report("B 复用缓冲 + 标量算术", clock.Elapsed.TotalMilliseconds / allocIters);

        // ---- C) 每帧新分配 + 同样的算术(现状) ----
        clock.Restart();
        for (var i = 0; i < allocIters; i++)
        {
            var outBuf = new byte[bgraBytes];
            Convert(y, u, v, outBuf, count);
            GC.KeepAlive(outBuf);
        }
        clock.Stop();
        Report("C 每帧新分配 + 标量算术(现状)", clock.Elapsed.TotalMilliseconds / allocIters);

        // ---- D) 只清零缓冲(测一遍内存带宽) ----
        clock.Restart();
        for (var i = 0; i < allocIters; i++)
            Array.Clear(dst);
        clock.Stop();
        Report("D 只清零缓冲(内存带宽基线)", clock.Elapsed.TotalMilliseconds / allocIters);

        Console.WriteLine();
        Console.WriteLine($"GC 统计: Gen0={GC.CollectionCount(0)} Gen1={GC.CollectionCount(1)} Gen2={GC.CollectionCount(2)}");
        return 0;
    }

    /// <summary>
    /// 现状算法的等价复制 —— 故意和 RdpAvc444Decoder.Yuv444ToBgra 保持一致,
    /// 这样测出来的数字才能代表线上的那一步。
    /// </summary>
    private static void Convert(byte[] y, byte[] u, byte[] v, byte[] bgra, int count)
    {
        const int rV = 103213;
        const int gU = -12275;
        const int gV = -30677;
        const int bU = 121624;

        var rTable = new int[256];
        var gTableU = new int[256];
        var gTableV = new int[256];
        var bTable = new int[256];
        for (var i = 0; i < 256; i++)
        {
            var uu = i - 128;
            var vv = i - 128;
            rTable[i] = (rV * vv) >> 16;
            gTableU[i] = (gU * uu) >> 16;
            gTableV[i] = (gV * vv) >> 16;
            bTable[i] = (bU * uu) >> 16;
        }

        var dst = bgra.AsSpan();
        var src = y.AsSpan(0, count);
        var srcU = u.AsSpan(0, count);
        var srcV = v.AsSpan(0, count);

        for (var i = 0; i < count; i++)
        {
            var yy = src[i];
            var uu = srcU[i];
            var vv = srcV[i];

            var o = i * 4;
            dst[o] = ClampByte(yy + bTable[uu]);
            dst[o + 1] = ClampByte(yy + gTableU[uu] + gTableV[vv]);
            dst[o + 2] = ClampByte(yy + rTable[vv]);
            dst[o + 3] = 0xFF;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int value) => value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;

    private static void Report(string label, double ms)
    {
        Console.WriteLine($"{label,-34}: {ms,7:F2}ms");
    }
}
