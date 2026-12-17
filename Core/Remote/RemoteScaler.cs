using System.Threading.Tasks;

namespace TalosDesk.Remote;

/// <summary>
/// 自有 Lanczos-3 可分离重采样:把远端原始尺寸的 BGRA 帧预缩放到「设备像素」
/// 尺寸,再 1:1 上屏。
///
/// 【为什么不让 GPU 缩】WPF 的缩放滤镜只有 Fant/Linear/Nearest 三档:放大时
/// Fant 是宽核低通(糊)、Linear 是双线性(比原生 GDI HALFTONE 仍软一口气)。
/// 自己缩一遍之后位图就是最终设备分辨率,上屏走 NearestNeighbor 不再二次采样,
/// 锐度由我们自己的核决定 —— Lanczos-3 带轻微振铃,观感比 HALFTONE 还利落。
///
/// 【为什么是区域增量】VNC 一帧往往只脏几个矩形;整幅重缩 1630x922→2243x1269
/// 要十几毫秒,脏区重缩只要不到一毫秒。滤波有 3 像素 tap,所以源脏盒要外扩
/// 3 像素再映射到目的矩形(见 <see cref="DestRectFor"/>)。
/// </summary>
internal sealed class LanczosScaler
{
    private const int Tap = 3;

    private readonly Axis _x;
    private readonly Axis _y;

    public int SrcWidth { get; }
    public int SrcHeight { get; }
    public int DstWidth { get; }
    public int DstHeight { get; }
    public double Scale => ScaleX;
    public double ScaleX { get; }
    public double ScaleY { get; }

    public LanczosScaler(int srcWidth, int srcHeight, double scale)
        : this(srcWidth, srcHeight, scale, scale)
    {
    }

    /// <summary>横纵轴分别缩放,供固定分辨率 VNC 整窗适配使用。</summary>
    public LanczosScaler(int srcWidth, int srcHeight, double scaleX, double scaleY)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || scaleX <= 0 || scaleY <= 0)
            throw new ArgumentOutOfRangeException(nameof(scaleX));

        SrcWidth = srcWidth;
        SrcHeight = srcHeight;
        ScaleX = scaleX;
        ScaleY = scaleY;
        DstWidth = (int)Math.Round(srcWidth * scaleX);
        DstHeight = (int)Math.Round(srcHeight * scaleY);
        _x = new Axis(srcWidth, DstWidth, scaleX);
        _y = new Axis(srcHeight, DstHeight, scaleY);
    }

    /// <summary>
    /// 源脏盒(闭区间)外扩滤波 tap 后映射到目的矩形(闭区间,已夹到画幅)。
    /// 上屏循环拿它决定这一轮重缩哪些目的行/列。
    /// </summary>
    public (int X0, int Y0, int X1, int Y1) DestRectFor(int sx0, int sy0, int sx1, int sy1)
    {
        sx0 = Math.Max(0, sx0 - Tap);
        sy0 = Math.Max(0, sy0 - Tap);
        sx1 = Math.Min(SrcWidth - 1, sx1 + Tap);
        sy1 = Math.Min(SrcHeight - 1, sy1 + Tap);

        // 目的像素 d 采样源 [start, start+taps):受影响的 d 满足
        // start(d) <= sx1 且 start(d)+taps > sx0 —— 用反查夹出范围。
        var dx0 = ClampX(FirstDestAffected(sx0, _x, DstWidth));
        var dx1 = ClampX(LastDestAffected(sx1, _x, DstWidth));
        var dy0 = ClampY(FirstDestAffected(sy0, _y, DstHeight));
        var dy1 = ClampY(LastDestAffected(sy1, _y, DstHeight));
        return (dx0, dy0, dx1, dy1);

        int ClampX(int v) => Math.Clamp(v, 0, DstWidth - 1);
        int ClampY(int v) => Math.Clamp(v, 0, DstHeight - 1);
    }

    private static int FirstDestAffected(int srcLo, Axis axis, int dstLen)
    {
        // 最小的 d 使 start(d) + taps - 1 >= srcLo
        var lo = 0;
        var hi = dstLen - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (axis.Start[mid] + axis.Taps - 1 >= srcLo)
                hi = mid;
            else
                lo = mid + 1;
        }
        return lo;
    }

    private static int LastDestAffected(int srcHi, Axis axis, int dstLen)
    {
        // 最大的 d 使 start(d) <= srcHi
        var lo = 0;
        var hi = dstLen - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (axis.Start[mid] <= srcHi)
                lo = mid;
            else
                hi = mid - 1;
        }
        return lo;
    }

    /// <summary>
    /// 把源帧的 [dx0..dx1]x[dy0..dy1] 目的区域重缩进目的缓冲。
    /// 目的缓冲是「区域紧密布局」:第 (dy-dy0) 行落在 (dy-dy0)*dstStride,
    /// 行内从 0 起 —— 宿主拿到直接 WritePixels 回位图。
    /// 源缓冲整幅都在(只脏了一部分),所以按目的行反查源行直接读。
    ///
    /// 【大区域并行】整幅重缩(1630x922 级别)单线程要一两百毫秒,拖窗口时
    /// 这就是卡顿本身。目的行之间互不依赖,大区域按行分给多核;小脏区串行
    /// 就够,省掉并行调度开销。串行路径的临时缓冲常驻复用,不再每块脏区
    /// 新分配一大块 float[](高频小更新时 GC 也是卡顿的一部分)。
    /// </summary>
    public void RescaleRegion(byte[] src, int srcStride,
        byte[] dst, int dstStride, int dx0, int dy0, int dx1, int dy1)
    {
        var rangeW = dx1 - dx0 + 1;
        var rangeH = dy1 - dy0 + 1;
        if (rangeW <= 0 || rangeH <= 0)
            return;

        if ((long)rangeW * rangeH >= ParallelThreshold && rangeH >= 8)
        {
            var taps = _y.Taps;
            Parallel.For(dy0, dy1 + 1,
                () => new float[taps * rangeW * 4],
                (dy, _, tmp) =>
                {
                    RescaleRow(dy, src, srcStride, dst, dstStride, dx0, dy0, rangeW, tmp);
                    return tmp;
                },
                _ => { });
            return;
        }

        var need = _y.Taps * rangeW * 4;
        if (_tmp is null || _tmp.Length < need)
            _tmp = new float[need];
        for (var dy = dy0; dy <= dy1; dy++)
            RescaleRow(dy, src, srcStride, dst, dstStride, dx0, dy0, rangeW, _tmp);
    }

    /// <summary>串行路径复用的横缩临时缓冲(只在调用线程内使用,不跨线程共享)。</summary>
    private float[]? _tmp;

    /// <summary>目的像素数到这个量级才值得并行(整幅/大脏区),小脏区走串行。</summary>
    private const int ParallelThreshold = 65536;

    /// <summary>一条目的行 = taps 条源行各自横缩后的加权和。横缩结果先落 tmp。</summary>
    private void RescaleRow(int dy, byte[] src, int srcStride,
        byte[] dst, int dstStride, int dx0, int dy0, int rangeW, float[] tmp)
    {
        var yStart = _y.Start[dy];
        var yW = _y.Weights[dy];

        for (var k = 0; k < _y.Taps; k++)
        {
            var sy = Math.Clamp(yStart + k, 0, SrcHeight - 1);
            var w = yW[k];
            var rowOut = k * rangeW * 4;
            if (w == 0f)
            {
                Array.Clear(tmp, rowOut, rangeW * 4);
                continue;
            }

            var srcRow = sy * srcStride;
            for (var i = 0; i < rangeW; i++)
            {
                var dx = dx0 + i;
                var xStart = _x.Start[dx];
                var xW = _x.Weights[dx];
                float b = 0, g = 0, r = 0, a = 0;
                for (var t = 0; t < _x.Taps; t++)
                {
                    var sx = Math.Clamp(xStart + t, 0, SrcWidth - 1);
                    var p = srcRow + sx * 4;
                    var wt = xW[t];
                    b += src[p] * wt;
                    g += src[p + 1] * wt;
                    r += src[p + 2] * wt;
                    a += src[p + 3] * wt;
                }
                tmp[rowOut + i * 4] = b;
                tmp[rowOut + i * 4 + 1] = g;
                tmp[rowOut + i * 4 + 2] = r;
                tmp[rowOut + i * 4 + 3] = a;
            }
        }

        var dstRowBase = (dy - dy0) * dstStride;
        for (var i = 0; i < rangeW; i++)
        {
            float b = 0, g = 0, r = 0, a = 0;
            for (var k = 0; k < _y.Taps; k++)
            {
                var w = yW[k];
                if (w == 0f)
                    continue;
                var o = k * rangeW * 4 + i * 4;
                b += tmp[o] * w;
                g += tmp[o + 1] * w;
                r += tmp[o + 2] * w;
                a += tmp[o + 3] * w;
            }

            var p = dstRowBase + i * 4;
            dst[p] = ClampByte(b);
            dst[p + 1] = ClampByte(g);
            dst[p + 2] = ClampByte(r);
            dst[p + 3] = ClampByte(a);
        }
    }

    private static byte ClampByte(float v) =>
        (byte)Math.Clamp((int)MathF.Round(v), 0, 255);

    /// <summary>一个轴的权重表:每个目的坐标一段起点的源下标 + Taps 个归一化权重。</summary>
    private sealed class Axis
    {
        public int[] Start { get; }
        public float[][] Weights { get; }
        public int Taps { get; }

        public Axis(int srcLen, int dstLen, double scale)
        {
            // 缩小核要按 1/scale 展宽(抗混叠);放大时核宽就是 Tap。
            var spread = Math.Max(1.0, 1.0 / scale);
            Taps = (int)Math.Ceiling(Tap * spread) * 2 + 1;
            Start = new int[dstLen];
            Weights = new float[dstLen][];

            for (var d = 0; d < dstLen; d++)
            {
                var center = (d + 0.5) / scale - 0.5;
                var start = (int)Math.Floor(center) - (Taps / 2);
                Start[d] = start;

                var w = new float[Taps];
                var sum = 0f;
                for (var t = 0; t < Taps; t++)
                {
                    var dist = (start + t - center) / spread;
                    w[t] = Lanczos(dist);
                    sum += w[t];
                }

                // 归一化保亮度:纯色区域缩完还是那个纯色。
                if (sum != 0f)
                    for (var t = 0; t < Taps; t++)
                        w[t] /= sum;

                Weights[d] = w;
            }
        }

        private static float Lanczos(double x)
        {
            if (x == 0)
                return 1f;
            if (x <= -Tap || x >= Tap)
                return 0f;
            var px = Math.PI * x;
            return (float)(Tap * Math.Sin(px) * Math.Sin(px / Tap) / (px * px));
        }
    }
}
