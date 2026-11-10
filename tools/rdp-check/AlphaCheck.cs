using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RdpCheck;

/// <summary>
/// 验证一个怀疑:WPF 的 WriteableBitmap 在**像素 alpha=0** 的区域,
/// 渲染出来是不是那种「一片纯色」——
/// 用户截图里 74% 的像素是同一个 (0,91,158),而真实远端桌面里 0 个。
///
/// (0,91,158) = #005B9E,是 Windows 默认 accent 蓝。
/// 如果 WPF 把透明像素按系统 accent 补上,那就是根因:
/// RDP 平面解码器丢弃 alpha 平面(填 0xFF 是对的),
/// 但如果某条路径让 alpha 变成 0,画面就会变成一整片系统蓝。
///
/// 用法: rdpcheck --alphacheck
/// </summary>
internal static class AlphaCheck
{
    internal static int Run()
    {
        var result = 0;
        var thread = new Thread(() => result = RunSta());
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return 0;
    }

    private static int RunSta()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        // 1) 一张全透明的 64x64 图。
        //    WritePixels 写 BGRA,alpha 全 0。
        var bmp = new WriteableBitmap(64, 64, 96, 96, PixelFormats.Bgra32, null);
        var clear = new byte[64 * 64 * 4];
        bmp.WritePixels(new Int32Rect(0, 0, 64, 64), clear, 64 * 4, 0);

        // 2) 渲染到 RTB,再看渲出来的像素是什么颜色。
        var rtb = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 64, 64));
            dc.DrawImage(bmp, new Rect(0, 0, 64, 64));
        }
        rtb.Render(visual);

        var px = new byte[64 * 64 * 4];
        rtb.CopyPixels(px, 64 * 4, 0);

        Console.WriteLine("=== 全透明 WriteableBitmap 渲染后的像素 ===");
        for (var i = 0; i < 4; i++)
        {
            var o = i * 4;
            Console.WriteLine($"  pixel{i}: B={px[o]} G={px[o + 1]} R={px[o + 2]} A={px[o + 3]}");
        }

        var transparent = px[3] == 0;
        Console.WriteLine(transparent
            ? "-> rendered fully transparent (background shows through), not a solid color."
            : "-> rendered an OPAQUE color (background got filled with something)!");

        // 3) 再测一次:铺在一个具体底色上,看透明区是不是露出底色。
        var rtb2 = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        var visual2 = new DrawingVisual();
        using (var dc = visual2.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0, 91, 158)), null, new Rect(0, 0, 64, 64));
            dc.DrawImage(bmp, new Rect(0, 0, 64, 64));
        }
        rtb2.Render(visual2);
        var px2 = new byte[64 * 64 * 4];
        rtb2.CopyPixels(px2, 64 * 4, 0);
        Console.WriteLine($"over (0,91,158) background, pixel0 = B={px2[0]} G={px2[1]} R={px2[2]} A={px2[3]}");

        app.Shutdown();
        return 0;
    }
}
