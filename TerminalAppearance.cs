using System.Windows.Media;
using TalosDesk.Terminal;

namespace TalosDesk;

/// <summary>
/// 终端的外观设置:字体、字号、配色方案。
///
/// 【为什么单独一个类】<see cref="TerminalControl"/> 只管「怎么画」,
/// 不该知道偏好存在哪、主题有几套。把「偏好 → 控件」这段映射收在这里,
/// 新开一个终端窗格、或者设置改了要热更新,都走同一条路。
/// </summary>
public static class TerminalAppearance
{
    /// <summary>可选的等宽字体。挑的是 Windows 10/11 上基本都有的,免得用户选了没装的字体。</summary>
    public static IReadOnlyList<string> FontFamilies { get; } = new[]
    {
        "Cascadia Mono, Consolas, Courier New",
        "Consolas, Courier New",
        "Cascadia Code, Consolas",
        "Courier New",
        "Lucida Console",
        "NSimSun, SimSun",
        "Microsoft YaHei Mono",
    };

    /// <summary>可选的字号。</summary>
    public static IReadOnlyList<double> FontSizes { get; } = new double[]
    {
        10, 11, 12, 13, 14, 15, 16, 18, 20, 22, 24,
    };

    /// <summary>
    /// 把偏好应用到一块终端。
    ///
    /// 幂等:重复调不会出问题,设置页每改一次就调一次。
    ///
    /// 【★ 跟随主题与固定配色走两条路】
    /// 「跟随主题」时用 <c>DynamicResource</c>:换主题时窗口一重解析,颜色自己就变了。
    /// 选了具体方案时才写死画刷 —— 那套配色自带底色,本来就不该再跟着主题跑。
    /// 两条路都要重新设一遍:之前写死的本地值只有换成资源引用才解得开。
    /// </summary>
    public static void Apply(TerminalControl terminal, AppPreferences? prefs = null)
    {
        prefs ??= AppPreferences.Instance;

        // 字体:用户指定了就用它,没指定就用主题里的 MonoFont。
        if (!string.IsNullOrWhiteSpace(prefs.TerminalFontFamily))
            terminal.MonoFont = new FontFamily(prefs.TerminalFontFamily);
        else
            terminal.SetResourceReference(TerminalControl.MonoFontProperty, "MonoFont");

        terminal.TerminalFontSize = prefs.TerminalFontSize;

        if (TerminalColorScheme.IsCustom(prefs.TerminalScheme))
        {
            var fg = TerminalColorScheme.TryParseHex(prefs.TerminalForeground, out var f) ? f : 0xD3D3D3;
            var bg = TerminalColorScheme.TryParseHex(prefs.TerminalBackground, out var b) ? b : 0x000000;
            terminal.Background = BrushOf(bg);
            terminal.Foreground = BrushOf(fg);
            terminal.CursorBrush = BrushOf(fg);
            terminal.SelectionBrush = BrushOf(fg, 0x48);
            terminal.SetAnsiPalette(IsLight(bg)
                ? TerminalControl.BuildLightAnsiPalette()
                : TerminalControl.BuildDefaultAnsiPalette());
            return;
        }

        var scheme = TerminalColorScheme.ById(prefs.TerminalScheme);
        if (scheme.FollowsTheme)
        {
            terminal.SetResourceReference(TerminalControl.BackgroundProperty, "TermBgBrush");
            terminal.SetResourceReference(TerminalControl.ForegroundProperty, "TextBrush");
            terminal.SetResourceReference(TerminalControl.CursorBrushProperty, "TermCursorBrush");
            terminal.SetResourceReference(TerminalControl.SelectionBrushProperty, "TermSelectionBrush");
            terminal.SetAnsiPalette(AnsiPaletteFor(ThemeController.Current));
            return;
        }

        terminal.Background = BrushOf(scheme.Background);
        terminal.Foreground = BrushOf(scheme.Foreground);
        terminal.CursorBrush = BrushOf(scheme.Cursor);
        // 选区与主题里的那支一样带透明度:底下的字要透得出来。
        terminal.SelectionBrush = BrushOf(scheme.Selection, 0x48);
        terminal.SetAnsiPalette(scheme.Ansi);
    }

    /// <summary>按当前主题挑一套 ANSI 调色板(只在「跟随主题」时用)。</summary>
    public static uint[] AnsiPaletteFor(ThemePalette palette) => palette.Id switch
    {
        "light" => TerminalControl.BuildLightAnsiPalette(),
        "contrast" => TerminalControl.BuildContrastAnsiPalette(),
        _ => TerminalControl.BuildDefaultAnsiPalette(),
    };

    private static SolidColorBrush BrushOf(uint rgb, byte alpha = 0xFF)
    {
        var brush = new SolidColorBrush(Color.FromArgb(
            alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private static bool IsLight(uint rgb)
    {
        var r = (rgb >> 16) & 0xFF;
        var g = (rgb >> 8) & 0xFF;
        var b = rgb & 0xFF;
        return 0.299 * r + 0.587 * g + 0.114 * b > 140;
    }
}
