using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 在整条 TS_BITMAP_DATA 里扫每个偏移,找能把某块贴片**恰好解满 width*height 个像素、
/// 且把码流正好消费完**的那个偏移。
///
/// 用法: rdpcheck --offsets &lt;TS_BITMAP_DATA 文件&gt; [width] [height]
///
/// 这能直接回答「剥掉 8 字节 TS_CD_HEADER 到底剥对没有」——
/// 如果真正的起点不是我们以为的那个位置,一眼就能看出来。
/// </summary>
internal static class OffsetScan
{
    public static int Run(string path, int width, int height)
    {
        var raw = File.ReadAllBytes(path);
        Console.WriteLine($"文件 {raw.Length} 字节: {Convert.ToHexString(raw.AsSpan(0, Math.Min(48, raw.Length)))}");

        // TS_BITMAP_DATA: updateType(2) + count(2),然后每块 20 字节头。
        // 第一块的数据从 4 + 20 = 24 开始。
        var entryHeader = 24;
        var payloadStart = entryHeader + 20;

        Console.WriteLine($"按布局推算,第一块码流起点 = {payloadStart}");

        for (var skip = 0; skip < Math.Min(48, raw.Length); skip++)
        {
            var slice = raw[skip..];
            _ = RdpRleDecoder.Decompress(slice, 4, width, height);
            var written = RdpRleDecoder.LastPixelsWritten;
            var consumed = RdpRleDecoder.LastBytesConsumed;
            var exact = written == width * height && consumed == slice.Length;

            Console.WriteLine(
                $"偏移 {skip,3}: 像素 {written,6}/{width * height,6} " +
                $"消费 {consumed,6}/{slice.Length,6} 停止={RdpRleDecoder.LastStop,-22}" +
                (exact ? "   <== 完全解出" : ""));
        }

        return 0;
    }
}
