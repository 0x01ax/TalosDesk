namespace TalosDesk.Remote;

/// <summary>
/// 画面的颜色统计。纯色也可能是真实桌面，不能单凭颜色证明是占位屏。
/// RDP 使用精确覆盖和主动重绘复核；旧协议的占比启发式单独保留。
/// </summary>
internal static class PlaceholderDetector
{
    /// <summary>
    /// 占位屏的判定阈值:画面里最多的那个颜色占比达到这个比例,就算占位屏。
    ///
    /// 这是旧协议路径的启发式阈值，不适用于确认真实纯色桌面。
    /// </summary>
    internal const double PlaceholderRatio = 0.98;

    /// <summary>检查是否近纯色；结果不代表画面无效。忽略 alpha，容忍两级量化误差。</summary>
    internal static bool IsUniformColor(byte[] pixels, int width, int height)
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
