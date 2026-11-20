using System.Windows;
using System.Windows.Media;

namespace TalosDesk;

/// <summary>
/// 一套配色方案:每个颜色键一个 <see cref="Color"/>。
///
/// 【★ 为什么主题是「色值表」而不是「一整个资源字典」】
/// <c>Themes/Dark.xaml</c> 里有 92 个资源、103 处引用,绝大多数是样式而不是颜色。
/// 真按主题各写一份字典,就是几百行重复,而且两套一旦有一处对不上,
/// 就会在某个控件上露出难看的颜色 —— 这种 bug 极难查。
///
/// 所以只抽**颜色**(真正需要按主题变的那些),样式永远只有一份。
///
/// 【★ 为什么换主题是「替换资源项」而不是「改画刷的颜色」】
/// 实测(<c>ThemeProbeTests</c> 钉死):
///   · BAML 里的画刷挂到 <c>Application.Resources</c> 上会被**冻结**;
///   · 画刷一旦被控件用上,也会被**封住(seal)** —— 之后改 <c>.Color</c> 抛「只读状态」。
/// 所以「原地改画刷颜色」这条路是死的,不管画刷放哪儿。
///
/// 唯一可行的路是**换掉资源项**:
///   · 引用必须改成 <c>{DynamicResource 键}</c>
///     (<c>StaticResource</c> 在解析时就固化了,换项永远不会更新);
///   · 字典要挂在**窗口级** <c>Resources</c>,挂应用级实测不生效;
///   · 变更通知是**异步**的,换完要让调度器跑一轮才能看到新颜色。
///
/// 这三条前提如果哪天变了,这个类的做法就要跟着改 —— 改之前先跑
/// <c>ThemeProbeTests</c>,那几条断言就是契约。
/// </summary>
public sealed class ThemePalette
{
    /// <summary>颜色键 → 色值。键就是 <c>Themes/Dark.xaml</c> 里的资源键名。</summary>
    private readonly Dictionary<string, Color> _colors;

    public string Id { get; }
    public string Name { get; }

    private ThemePalette(string id, string name, Dictionary<string, Color> colors)
    {
        Id = id;
        Name = name;
        _colors = colors;
    }

    /// <summary>主题列表。设置页按这个顺序排。</summary>
    public static IReadOnlyList<ThemePalette> All { get; } = new[]
    {
        Dark(),
        Light(),
        HighContrast(),
    };

    public static ThemePalette ById(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? All[0];

    public static bool IsKnown(string? id) =>
        All.Any(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>取某个键的颜色。键不存在返回 null。</summary>
    public Color? ColorOf(string key) => _colors.TryGetValue(key, out var c) ? c : null;

    /// <summary>
    /// 把这套配色写进一个资源字典:已有键就换成新画刷,没有就补上。
    ///
    /// 【为什么是「替换」而不是「就地改」】见类型注释:画刷被用上之后就被封住了,
    /// 改不了。只能换一个全新的画刷实例塞进去。
    ///
    /// 【★ 渐变也要整个换掉,不能只改色标】BAML 里的渐变色标同样是被封住的,
    /// 改 <c>stops[0].Color</c> 会抛「只读状态」。而且渐变的两个色标是一体的,
    /// 换掉整个画刷才干净。所有引用都是 <c>DynamicResource</c>,换项会自动生效。
    /// </summary>
    public void ApplyTo(ResourceDictionary dictionary)
    {
        foreach (var (key, color) in _colors)
        {
            // 品牌渐变是 LinearGradientBrush,不是纯色 —— 单独处理。
            if (key == "BrandTileBrush")
            {
                dictionary[key] = MakeGradient(color);
                continue;
            }

            dictionary[key] = new SolidColorBrush(color);
        }
    }

    /// <summary>新建一个品牌渐变(第一个色标是主色,第二个略深)。</summary>
    private static LinearGradientBrush MakeGradient(Color color) => new()
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(1, 1),
        GradientStops =
        {
            new GradientStop(color, 0),
            new GradientStop(Shift(color, -0.12), 1),
        },
    };

    /// <summary>把一个颜色调亮(+)/调暗(-)一点点。用于渐变的第二个色标。</summary>
    private static Color Shift(Color color, double amount)
    {
        var lighten = amount > 0;
        byte Adjust(byte channel)
        {
            var delta = (byte)Math.Round(Math.Abs(amount) * 255);
            return lighten
                ? (byte)Math.Min(255, channel + delta)
                : (byte)Math.Max(0, channel - delta);
        }

        return Color.FromRgb(Adjust(color.R), Adjust(color.G), Adjust(color.B));
    }

    // ---- 三套配色 ----

    /// <summary>默认深色。与原来的 <c>Themes/Dark.xaml</c> 完全一致,别改。</summary>
    private static ThemePalette Dark() => new(
        "dark",
        "深色",
        new Dictionary<string, Color>
        {
            ["BgBrush"] = Color.FromRgb(0x11, 0x13, 0x18),
            ["BgElevBrush"] = Color.FromRgb(0x17, 0x1A, 0x21),
            ["BgInsetBrush"] = Color.FromRgb(0x0C, 0x0E, 0x13),
            ["TermBgBrush"] = Color.FromRgb(0x0B, 0x0D, 0x12),
            ["Surface2Brush"] = Color.FromRgb(0x1D, 0x22, 0x2C),
            // Xshell 式 chrome 的两层:菜单栏 / 工具栏,依次下沉。
            ["MenuBarBrush"] = Color.FromRgb(0x17, 0x1A, 0x21),
            ["ToolbarBrush"] = Color.FromRgb(0x14, 0x17, 0x1E),
            ["RailBrush"] = Color.FromRgb(0x0C, 0x0E, 0x13),
            ["LineBrush"] = Color.FromRgb(0x23, 0x28, 0x33),
            ["LineStrongBrush"] = Color.FromRgb(0x33, 0x3B, 0x4A),
            ["TextBrush"] = Color.FromRgb(0xDC, 0xDF, 0xE6),
            ["TextDimBrush"] = Color.FromRgb(0x8B, 0x93, 0xA3),
            ["TextFaintBrush"] = Color.FromRgb(0x5C, 0x64, 0x74),
            ["AccentBrush"] = Color.FromRgb(0x5B, 0x8C, 0xFF),
            ["AccentFillBrush"] = Color.FromRgb(0x24, 0x30, 0x4B),
            ["AccentLineBrush"] = Color.FromRgb(0x37, 0x50, 0x7F),
            ["AccentHoverBrush"] = Color.FromRgb(0x70, 0x99, 0xFF),
            ["OnAccentBrush"] = Color.FromRgb(0x0E, 0x12, 0x20),
            ["HoverFillBrush"] = Color.FromRgb(0x1E, 0x23, 0x2C),
            // 经典按钮面三档:面 / 悬停提亮 / 按下沉底。
            ["ButtonFaceBrush"] = Color.FromRgb(0x23, 0x28, 0x33),
            ["ButtonFaceHoverBrush"] = Color.FromRgb(0x2C, 0x32, 0x3E),
            ["ButtonFacePressedBrush"] = Color.FromRgb(0x16, 0x1B, 0x24),
            ["BrandBronzeBrush"] = Color.FromRgb(0xD8, 0xA6, 0x57),
            ["BrandTileBrush"] = Color.FromRgb(0x3C, 0x63, 0xB8),
            ["TermCursorBrush"] = Color.FromArgb(0x9E, 0x5B, 0x8C, 0xFF),
            ["TermSelectionBrush"] = Color.FromArgb(0x3D, 0x5B, 0x8C, 0xFF),
            ["OkBrush"] = Color.FromRgb(0x4C, 0xC3, 0x8A),
            ["WarnBrush"] = Color.FromRgb(0xE5, 0xA4, 0x45),
            ["DangerBrush"] = Color.FromRgb(0xEF, 0x6B, 0x6B),
        });

    /// <summary>浅色。给在亮环境里长时间盯着屏幕的人。</summary>
    private static ThemePalette Light() => new(
        "light",
        "浅色",
        new Dictionary<string, Color>
        {
            ["BgBrush"] = Color.FromRgb(0xF7, 0xF8, 0xFA),
            ["BgElevBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["BgInsetBrush"] = Color.FromRgb(0xEE, 0xF0, 0xF4),
            ["TermBgBrush"] = Color.FromRgb(0xFC, 0xFC, 0xFD),
            ["Surface2Brush"] = Color.FromRgb(0xE9, 0xEC, 0xF1),
            // 浅色下 chrome 两层要比内容区略深,才看得出「上面是壳」。
            ["MenuBarBrush"] = Color.FromRgb(0xF2, 0xF3, 0xF6),
            ["ToolbarBrush"] = Color.FromRgb(0xF7, 0xF8, 0xFA),
            ["RailBrush"] = Color.FromRgb(0xEC, 0xEE, 0xF2),
            ["LineBrush"] = Color.FromRgb(0xDC, 0xE0, 0xE7),
            ["LineStrongBrush"] = Color.FromRgb(0xC2, 0xC8, 0xD2),
            ["TextBrush"] = Color.FromRgb(0x1E, 0x22, 0x2A),
            ["TextDimBrush"] = Color.FromRgb(0x5A, 0x62, 0x70),
            ["TextFaintBrush"] = Color.FromRgb(0x8A, 0x92, 0xA0),
            ["AccentBrush"] = Color.FromRgb(0x2F, 0x5F, 0xD8),
            ["AccentFillBrush"] = Color.FromRgb(0xDC, 0xE5, 0xFA),
            ["AccentLineBrush"] = Color.FromRgb(0xA8, 0xBE, 0xEE),
            ["AccentHoverBrush"] = Color.FromRgb(0x1E, 0x4C, 0xC0),
            ["OnAccentBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["HoverFillBrush"] = Color.FromRgb(0xEC, 0xEF, 0xF4),
            // 浅色下是 Win32 那种浅灰按钮面:比窗口底略深,悬停提亮、按下沉底。
            ["ButtonFaceBrush"] = Color.FromRgb(0xF0, 0xF1, 0xF4),
            ["ButtonFaceHoverBrush"] = Color.FromRgb(0xFA, 0xFB, 0xFC),
            ["ButtonFacePressedBrush"] = Color.FromRgb(0xDC, 0xDF, 0xE4),
            ["BrandBronzeBrush"] = Color.FromRgb(0xA8, 0x76, 0x2C),
            ["BrandTileBrush"] = Color.FromRgb(0x2F, 0x5F, 0xD8),
            ["TermCursorBrush"] = Color.FromArgb(0x9E, 0x2F, 0x5F, 0xD8),
            ["TermSelectionBrush"] = Color.FromArgb(0x40, 0x2F, 0x5F, 0xD8),
            ["OkBrush"] = Color.FromRgb(0x1E, 0x8E, 0x54),
            ["WarnBrush"] = Color.FromRgb(0xB4, 0x74, 0x0A),
            ["DangerBrush"] = Color.FromRgb(0xC8, 0x37, 0x37),
        });

    /// <summary>高对比。给眼神不好或者强光下用的人。</summary>
    private static ThemePalette HighContrast() => new(
        "contrast",
        "高对比",
        new Dictionary<string, Color>
        {
            ["BgBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            ["BgElevBrush"] = Color.FromRgb(0x0A, 0x0A, 0x0A),
            ["BgInsetBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            ["TermBgBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            ["Surface2Brush"] = Color.FromRgb(0x1A, 0x1A, 0x1A),
            // 高对比下 chrome 两层靠灰阶区分,不用纯黑(会跟内容区糊在一起)。
            ["MenuBarBrush"] = Color.FromRgb(0x14, 0x14, 0x14),
            ["ToolbarBrush"] = Color.FromRgb(0x0A, 0x0A, 0x0A),
            ["RailBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            ["LineBrush"] = Color.FromRgb(0x50, 0x50, 0x50),
            ["LineStrongBrush"] = Color.FromRgb(0x80, 0x80, 0x80),
            ["TextBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["TextDimBrush"] = Color.FromRgb(0xD0, 0xD0, 0xD0),
            ["TextFaintBrush"] = Color.FromRgb(0xA0, 0xA0, 0xA0),
            ["AccentBrush"] = Color.FromRgb(0x00, 0xD7, 0xFF),
            ["AccentFillBrush"] = Color.FromRgb(0x00, 0x3A, 0x4A),
            ["AccentLineBrush"] = Color.FromRgb(0x00, 0x77, 0x99),
            ["AccentHoverBrush"] = Color.FromRgb(0x66, 0xE6, 0xFF),
            ["OnAccentBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            ["HoverFillBrush"] = Color.FromRgb(0x22, 0x22, 0x22),
            ["ButtonFaceBrush"] = Color.FromRgb(0x1A, 0x1A, 0x1A),
            ["ButtonFaceHoverBrush"] = Color.FromRgb(0x2E, 0x2E, 0x2E),
            ["ButtonFacePressedBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            ["BrandBronzeBrush"] = Color.FromRgb(0xFF, 0xC8, 0x66),
            ["BrandTileBrush"] = Color.FromRgb(0x00, 0x77, 0x99),
            ["TermCursorBrush"] = Color.FromArgb(0xFF, 0x00, 0xD7, 0xFF),
            ["TermSelectionBrush"] = Color.FromArgb(0x60, 0x00, 0xD7, 0xFF),
            ["OkBrush"] = Color.FromRgb(0x00, 0xFF, 0x9C),
            ["WarnBrush"] = Color.FromRgb(0xFF, 0xD7, 0x00),
            ["DangerBrush"] = Color.FromRgb(0xFF, 0x5F, 0x5F),
        });
}
