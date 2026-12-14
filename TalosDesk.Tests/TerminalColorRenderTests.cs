using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 颜色链路端到端:SGR 解析出来的颜色,<see cref="TerminalControl"/> 要真的画成对应像素。
///
/// 【为什么不只断言 Cell】
/// 「格子里的颜色对不对」和「屏幕上有没有颜色」是两件事 ——
/// 调色板没注入、画刷被主题覆盖、行缓存没失效,都能让前者对、后者错,
/// 而用户看到的只有后者。所以这里渲染一帧位图,直接数像素。
/// </summary>
public class TerminalColorRenderTests
{
    private const int Width = 480;
    private const int Height = 160;

    [Fact]
    public void PaletteIndexColorPaintsExactRgb()
    {
        // \x1b[31m 存的是调色板下标 1;深色默认调色板里它是 #E06C75。
        var bmp = Paint("\u001b[31m██████\u001b[0m");

        Assert.True(Count(bmp, 0xE0, 0x6C, 0x75) > 30, "SGR 31 的调色板红没画出来");
    }

    [Fact]
    public void BoldBrightensBasePaletteColor()
    {
        // 传统约定:粗体把 8 基础色提亮一档,31 + 粗体应当画成亮红 #FF7B86。
        var bmp = Paint("\u001b[1;31m██████\u001b[0m");

        Assert.True(Count(bmp, 0xFF, 0x7B, 0x86) > 30, "粗体提亮没生效");
    }

    [Fact]
    public void TrueColorForegroundPaintsExactRgb()
    {
        // 真彩绕过调色板,像素值必须原样落地。
        var bmp = Paint("\u001b[38;2;0;128;255m██████\u001b[0m");

        Assert.True(Count(bmp, 0x00, 0x80, 0xFF) > 30, "38;2;r;g;b 前景真彩没画出来");
    }

    [Fact]
    public void TrueColorBackgroundFillsCells()
    {
        // 背景色块:整格铺满,像素数远多于笔画,这里卡得严一点。
        var bmp = Paint("\u001b[48;2;0;200;0m      \u001b[0m");

        Assert.True(Count(bmp, 0x00, 0xC8, 0x00) > 1000, "48;2;r;g;b 背景真彩没铺满格子");
    }

    [Fact]
    public void InverseSwapsForegroundAndBackground()
    {
        // 反显 = 前景/背景互换:普通空格本来不画任何东西,反显后整格都被默认前景色铺满。
        var bmp = Paint("\u001b[7m      \u001b[0m");

        Assert.True(Count(bmp, 0xDC, 0xDF, 0xE6) > 1000, "SGR 7 反显没把默认前景色刷成背景");
    }

    /// <summary>喂一段带 SGR 的文本,画一帧,返回位图。</summary>
    private static BitmapSource Paint(string text)
    {
        BitmapSource? result = null;

        Sta.Run(() =>
        {
            var term = new TerminalControl();

            // 【顺序不能反】Apply 走 DynamicResource,测试里没有资源字典会把底色落成黑;
            // 主题相关的画刷要在 Apply 之后写死,字号同理(Apply 会用偏好覆盖)。
            TerminalAppearance.Apply(term, new AppPreferences());
            term.Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x12));
            term.Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xDF, 0xE6));
            term.TerminalFontSize = 18;

            term.Measure(new Size(Width, Height));
            term.Arrange(new Rect(0, 0, Width, Height));
            term.UpdateLayout();

            term.Feed(Encoding.UTF8.GetBytes(text));

            // 正常运行时由 25fps 节拍调用,这里直接手工画一帧,免得等定时器。
            typeof(TerminalControl)
                .GetMethod("RenderFrame", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(term, null);

            var bmp = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(term);
            bmp.Freeze();
            result = bmp;
        });

        return result!;
    }

    /// <summary>数一数位图里恰好等于给定 RGB 的像素。</summary>
    private static int Count(BitmapSource bmp, byte r, byte g, byte b)
    {
        var stride = bmp.PixelWidth * 4;
        var buffer = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(buffer, stride, 0);

        var hits = 0;
        for (var i = 0; i < buffer.Length; i += 4)
        {
            // Pbgra32 的字节序是 B,G,R,A。
            if (buffer[i] == b && buffer[i + 1] == g && buffer[i + 2] == r)
                hits++;
        }

        return hits;
    }
}
