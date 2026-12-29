namespace TalosDesk.Remote;

/// <summary>
/// 判断一块画面是不是「服务端还没画完的占位屏」。
///
/// 【为什么需要它】
///
/// 实测 198.51.100.59:服务端连上之后会先把整屏铺成**纯色块**(纯黑、Windows accent 蓝),
/// 然后才把真实内容一块块盖回来。
///
/// 光靠「画面静止了多久」来判首屏完成,是**赌**:
///   · 纯色块铺完到真实内容开始盖,中间的空档实测有 170ms、280ms、476ms、568ms 各种长度,
///     还随服务端当时的调度变;
///   · 固定一个静默期,赌输了就会在空档刚过时误判成「画完了」,
///     把一整片纯色底放给用户 —— 也就是「画面一块一块往上爬」的那个观感。
///
/// 而「画面是不是一整片纯色」跟时间无关:
///   · 占位屏永远是纯色(100% 同一个颜色);
///   · 真实画面永远不是(有壁纸渐变、窗口、图标、文字)。
///
/// 所以这条判据不赌,是结构性的。
/// </summary>
internal static class PlaceholderDetector
{
    /// <summary>
    /// 占位屏的判定阈值:画面里最多的那个颜色占比达到这个比例,就算占位屏。
    ///
    /// 阈值定 98% 是实测出来的:
    ///   · 占位屏是 100%;
    ///   · 真实桌面最大的同色块只有 1~2%(大面积纯白窗口也才 40% 左右)。
    /// 两者中间空得很远,阈值怎么取都对。
    /// </summary>
    internal const double PlaceholderRatio = 0.98;

    /// <summary>已确认完整的 RDP 画面只过滤近纯色占位；少量文字的白底窗口也应立即显示。</summary>
    internal static bool IsUniformPlaceholder(byte[] pixels, int width, int height)
    {
        var length = (long)width * height * 4;
        if (width <= 0 || height <= 0 || length > pixels.Length) return true;
        var b = pixels[0]; var g = pixels[1]; var r = pixels[2];
        for (var i = 4; i < length; i += 4)
            if (Math.Abs(pixels[i] - b) > 2 || Math.Abs(pixels[i + 1] - g) > 2 || Math.Abs(pixels[i + 2] - r) > 2)
                return false;
        return true;
    }

    /// <summary>
    /// 画面里「最多的那个颜色」占的比例。1.0 表示整屏一个颜色。
    ///
    /// 抽样而不是全扫:每隔若干行取一行,最多取 64x64 个点。
    /// 首屏几十毫秒就能算完,不用拖慢收帧热路径。
    /// </summary>
    internal static double DominantColorRatio(byte[] pixels, int width, int height)
    {
        if (pixels is null || width <= 0 || height <= 0)
            return 1.0;

        var stepX = Math.Max(1, width / 64);
        var stepY = Math.Max(1, height / 64);

        var counts = new Dictionary<int, int>();
        var sampled = 0;

        for (var y = 0; y < height; y += stepY)
        {
            var rowBase = y * width * 4;
            for (var x = 0; x < width; x += stepX)
            {
                var o = rowBase + x * 4;
                if (o + 2 >= pixels.Length)
                    continue;

                var key = (pixels[o] << 16) | (pixels[o + 1] << 8) | pixels[o + 2];
                counts.TryGetValue(key, out var n);
                counts[key] = n + 1;
                sampled++;
            }
        }

        if (sampled == 0)
            return 1.0;

        var best = 0;
        foreach (var kv in counts)
        {
            if (kv.Value > best)
                best = kv.Value;
        }

        return (double)best / sampled;
    }

    /// <summary>画面是不是服务端还没画完的占位屏。</summary>
    internal static bool IsPlaceholder(byte[] pixels, int width, int height) =>
        DominantColorRatio(pixels, width, height) >= PlaceholderRatio;
}
