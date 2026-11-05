using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WritePixelsProbe;

/// <summary>
/// 搞清楚 WriteableBitmap.WritePixels(Int32Rect, Array, int, int) 到底是什么语义:
/// sourceRect 是「源数组里的区域」还是「位图里的目标区域」?
///
/// 做法:造一张 100x50 的位图,先全量填成红色,再用 WritePixels 写一个
/// 20x10 的蓝色块,sourceRect 分别取 (0,0) 和 (50,20)。
/// 看红色块的最终位置,就知道 rect 到底被当成目标位置还是源位置。
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main()
    {
        const int w = 100, h = 50;
        var bmp = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);

        // 全量填红
        var red = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            red[i * 4] = 0;        // B
            red[i * 4 + 1] = 0;    // G
            red[i * 4 + 2] = 255;  // R
            red[i * 4 + 3] = 255;  // A
        }
        bmp.WritePixels(new Int32Rect(0, 0, w, h), red, w * 4, 0);

        // 20x10 的蓝块
        const int bw = 20, bh = 10;
        var blue = new byte[bw * bh * 4];
        for (var i = 0; i < bw * bh; i++)
        {
            blue[i * 4] = 255;      // B
            blue[i * 4 + 1] = 0;
            blue[i * 4 + 2] = 0;
            blue[i * 4 + 3] = 255;
        }

        // 情况一:sourceRect = (0,0,20,10)
        bmp.WritePixels(new Int32Rect(0, 0, bw, bh), blue, bw * 4, 0);
        Report(bmp, "写 rect(0,0) 之后", 0, 0);

        // 重置成全红
        bmp.WritePixels(new Int32Rect(0, 0, w, h), red, w * 4, 0);

        // 情况二:sourceRect = (50,20,20,10)
        bmp.WritePixels(new Int32Rect(50, 20, bw, bh), blue, bw * 4, 0);
        Report(bmp, "写 rect(50,20) 之后", 50, 20);
        Report(bmp, "写 rect(50,20) 之后(原点)", 0, 0);

        // 情况三:非零 offset,sourceRect 仍为 (0,0)
        bmp.WritePixels(new Int32Rect(0, 0, w, h), red, w * 4, 0);
        var blue2 = new byte[bw * bh * 4];
        Array.Copy(blue, blue2, blue.Length);
        bmp.WritePixels(new Int32Rect(0, 0, bw, bh), blue2, bw * 4, 0);
        Report(bmp, "再写 rect(0,0)", 0, 0);

        // 情况四(决定性):源数组 70x30 足够大,rect 取 (50,20,20,10)。
        //  - 若 rect 是「源数组里的区域」→ 蓝块出现在位图 (0,0)。
        //  - 若 rect 是「位图里的目标区域」→ 蓝块出现在位图 (50,20)。
        bmp.WritePixels(new Int32Rect(0, 0, w, h), red, w * 4, 0);
        const int aw = 70, ah = 30;
        var big = new byte[aw * ah * 4];
        for (var i = 0; i < aw * ah; i++)
        {
            big[i * 4] = 255;      // B
            big[i * 4 + 1] = 0;
            big[i * 4 + 2] = 0;
            big[i * 4 + 3] = 255;
        }
        bmp.WritePixels(new Int32Rect(50, 20, bw, bh), big, aw * 4, 0);
        Report(bmp, "情况四 rect(50,20) 源数组70x30 → 查(0,0)", 0, 0);
        Report(bmp, "情况四 rect(50,20) 源数组70x30 → 查(50,20)", 50, 20);

        return 0;
    }

    private static void Report(WriteableBitmap bmp, string label, int x, int y)
    {
        var stride = bmp.PixelWidth * 4;
        var px = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(px, stride, 0);
        var o = (y * bmp.PixelWidth + x) * 4;
        int B = px[o], G = px[o + 1], R = px[o + 2];
        Console.WriteLine($"{label}: ({x},{y}) = R{R} G{G} B{B} " +
            $"(红=255,0,0;蓝=0,0,255)");
    }
}
