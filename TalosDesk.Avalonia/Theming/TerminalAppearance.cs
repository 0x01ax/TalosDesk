using Avalonia.Media;
using TalosDesk.Terminal;
using TalosDesk.Theming;

namespace TalosDesk;

/// <summary>
/// 终端的外观设置:可选等宽字体与「跟随主题」时的 ANSI 调色板。
/// 与 WPF 壳的 TerminalAppearance 同源,色值与字体清单保持一致。
/// </summary>
public static class TerminalAppearance
{
    /// <summary>Linux 上不一定有 Cascadia/Consolas:默认字体串末尾带回退,中文终端也能出字形。</summary>
    private const string LinuxMonoFallback = "DejaVu Sans Mono, Noto Sans Mono CJK SC";

    /// <summary>可选的等宽字体。</summary>
    public static IReadOnlyList<string> FontFamilies { get; } = new[]
    {
        $"Cascadia Mono, Consolas, Courier New, {LinuxMonoFallback}",
        $"Consolas, Courier New, {LinuxMonoFallback}",
        $"Cascadia Code, Consolas, {LinuxMonoFallback}",
        $"Courier New, {LinuxMonoFallback}",
        $"Lucida Console, {LinuxMonoFallback}",
        $"NSimSun, SimSun, {LinuxMonoFallback}",
        $"Microsoft YaHei Mono, {LinuxMonoFallback}",
    };

    /// <summary>可选的字号。</summary>
    public static IReadOnlyList<double> FontSizes { get; } = new double[]
    {
        10, 11, 12, 13, 14, 15, 16, 18, 20, 22, 24,
    };

    /// <summary>
    /// 把偏好应用到一块终端。幂等:重复调不会出问题,设置页每改一次就调一次。
    /// 「跟随主题」时取当前主题快照的颜色,换主题由宿主再调一次刷新。
    /// </summary>
    public static void Apply(TerminalView terminal, AppPreferences? prefs = null)
    {
        prefs ??= AppPreferences.Instance;

        var family = string.IsNullOrWhiteSpace(prefs.TerminalFontFamily)
            ? $"Cascadia Mono, Consolas, Courier New, {LinuxMonoFallback}"
            : prefs.TerminalFontFamily;
        terminal.MonoFont = new FontFamily(family);
        terminal.TerminalFontSize = prefs.TerminalFontSize;

        if (TerminalColorScheme.IsCustom(prefs.TerminalScheme))
        {
            var fg = TerminalColorScheme.TryParseHex(prefs.TerminalForeground, out var f) ? f : 0xD3D3D3;
            var bg = TerminalColorScheme.TryParseHex(prefs.TerminalBackground, out var b) ? b : 0x000000;
            terminal.Background = BrushOf(bg);
            terminal.Foreground = BrushOf(fg);
            terminal.CursorBrush = BrushOf(fg);
            // 选区用前景色带透明度:深底浅字 / 浅底深字下都看得见。
            terminal.SelectionBrush = BrushOf(fg, 0x48);
            terminal.SetAnsiPalette(IsLight(bg)
                ? TerminalView.BuildLightAnsiPalette()
                : TerminalView.BuildDefaultAnsiPalette());
            return;
        }

        var scheme = TerminalColorScheme.ById(prefs.TerminalScheme);
        if (scheme.FollowsTheme)
        {
            var palette = ThemeController.Current;
            terminal.Background = ThemeBrush(palette, "TermBgBrush", 0x000000);
            terminal.Foreground = ThemeBrush(palette, "TextBrush", 0xF5F5F5);
            terminal.CursorBrush = ThemeBrush(palette, "TermCursorBrush", 0x1E90FF);
            terminal.SelectionBrush = ThemeBrush(palette, "TermSelectionBrush", 0x5B8CFF, 0x40);
            terminal.SetAnsiPalette(AnsiPaletteFor(palette ?? ThemePalette.ById(ThemeCatalog.Default)));
            return;
        }

        terminal.Background = BrushOf(scheme.Background);
        terminal.Foreground = BrushOf(scheme.Foreground);
        terminal.CursorBrush = BrushOf(scheme.Cursor);
        // 选区与主题里的那支一样带透明度:底下的字要透得出来。
        terminal.SelectionBrush = BrushOf(scheme.Selection, 0x48);
        terminal.SetAnsiPalette(scheme.Ansi);
    }

    private static IBrush ThemeBrush(ThemePalette? palette, string key, uint fallback, byte alpha = 0xFF)
    {
        if (palette?.ColorOf(key) is { } color)
        {
            // 主题快照的色值自带透明度就用它,没有就按调用方给的缺省透明度。
            if (alpha != 0xFF && color.A == 0xFF)
                color = Color.FromArgb(alpha, color.R, color.G, color.B);
            return new SolidColorBrush(color);
        }

        return BrushOf(fallback, alpha);
    }

    private static SolidColorBrush BrushOf(uint rgb, byte alpha = 0xFF) =>
        new(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    /// <summary>背景是不是浅色:自定义终端据此挑浅色/深色 ANSI 调色板。</summary>
    private static bool IsLight(uint rgb)
    {
        var r = (rgb >> 16) & 0xFF;
        var g = (rgb >> 8) & 0xFF;
        var b = rgb & 0xFF;
        return 0.299 * r + 0.587 * g + 0.114 * b > 140;
    }

    /// <summary>按当前主题挑一套 ANSI 调色板(只在「跟随主题」时用)。</summary>
    public static uint[] AnsiPaletteFor(ThemePalette palette) => palette.Id switch
    {
        ThemeCatalog.Paper => TerminalView.BuildLightAnsiPalette(),
        ThemeCatalog.HighContrast => TerminalView.BuildContrastAnsiPalette(),
        _ => TerminalView.BuildDefaultAnsiPalette(),
    };

}
