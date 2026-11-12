using System.Windows.Media;
using TalosDesk.Terminal;

namespace TalosDesk;

/// <summary>
/// 终端的外观设置:字体、字号、ANSI 调色板。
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
    /// 幂等:重复调��不会出问题,设置页每改一次就调一次。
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

        terminal.SetAnsiPalette(AnsiPaletteFor(ThemeController.Current));
    }

    /// <summary>按当前主题挑一套 ANSI 调色板。</summary>
    public static uint[] AnsiPaletteFor(ThemePalette palette) => palette.Id switch
    {
        "light" => TerminalControl.BuildLightAnsiPalette(),
        "contrast" => TerminalControl.BuildContrastAnsiPalette(),
        _ => TerminalControl.BuildDefaultAnsiPalette(),
    };
}
