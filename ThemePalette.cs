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

    public static ThemePalette ById(string? id)
    {
        var match = All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            return match;

        // 新主题目录(glass/linear/mica/paper)在旧 WPF 壳里按明暗回退到 dark/light,
        // 旧壳不改界面也能把偏好显示成对应的明暗套。
        var canonical = ThemeCatalog.Normalize(id);
        var fallbackId = canonical switch
        {
            null => null,
            ThemeCatalog.Paper => "light",
            _ => "dark",
        };
        return fallbackId is null
            ? All[0]
            : All.FirstOrDefault(p => string.Equals(p.Id, fallbackId, StringComparison.OrdinalIgnoreCase)) ?? All[0];
    }

    public static bool IsKnown(string? id) => ThemeCatalog.IsKnown(id);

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

    /// <summary>
    /// Apple 毛玻璃深色。窗口级底色带透明度,毛玻璃从底下透出;面板与浮层
    /// 用更高不透明度叠在上面,保证文字可读。细亮描边(白低透明度)勾出边界。
    /// </summary>
    private static ThemePalette Dark() => new(
        "dark",
        "深色",
        new Dictionary<string, Color>
        {
            // 主窗口根底不透明:WPF 非分层窗口的透明底会被画成黑,浅色主题下会把玻璃色压暗。
            ["BgBrush"] = Color.FromRgb(0x17, 0x17, 0x19),
            ["WindowBgBrush"] = Color.FromRgb(0x17, 0x17, 0x19),
            ["BgElevBrush"] = Color.FromRgb(0x20, 0x20, 0x23),
            ["BgInsetBrush"] = Color.FromRgb(0x11, 0x11, 0x13),
            ["TermBgBrush"] = Color.FromRgb(0x0C, 0x0C, 0x0E),
            ["Surface2Brush"] = Color.FromRgb(0x2C, 0x2C, 0x2E),
            // 顶层 chrome:macOS Big Sur 式毛玻璃条。半透明蓝灰着色叠在窗口底上混合,
            // 标题栏/菜单/工具栏共用同一档近色。
            ["MenuBarBrush"] = Color.FromArgb(0x59, 0x31, 0x3A, 0x4E),
            ["ToolbarBrush"] = Color.FromArgb(0x4D, 0x2A, 0x31, 0x40),
            ["RailBrush"] = Color.FromArgb(0xCC, 0x1E, 0x20, 0x26),
            // 下拉菜单/右键菜单的浮层玻璃。
            ["MenuGlassBrush"] = Color.FromArgb(0xFA, 0x2A, 0x2E, 0x36),
            ["MenuGlassBorderBrush"] = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF),
            ["LineBrush"] = Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF),
            ["LineStrongBrush"] = Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF),
            ["TextBrush"] = Color.FromRgb(0xF5, 0xF5, 0xF7),
            ["TextDimBrush"] = Color.FromRgb(0xAE, 0xAE, 0xB2),
            ["TextFaintBrush"] = Color.FromRgb(0x8E, 0x8E, 0x93),
            ["AccentBrush"] = Color.FromRgb(0x0A, 0x84, 0xFF),
            ["AccentFillBrush"] = Color.FromArgb(0x38, 0x0A, 0x84, 0xFF),
            ["AccentLineBrush"] = Color.FromArgb(0x80, 0x0A, 0x84, 0xFF),
            ["AccentHoverBrush"] = Color.FromRgb(0x40, 0x9C, 0xFF),
            ["OnAccentBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["HoverFillBrush"] = Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF),
            ["ButtonFaceBrush"] = Color.FromRgb(0x2C, 0x2C, 0x2E),
            ["ButtonFaceHoverBrush"] = Color.FromRgb(0x3A, 0x3A, 0x3C),
            ["ButtonFacePressedBrush"] = Color.FromRgb(0x24, 0x24, 0x26),
            ["BrandBronzeBrush"] = Color.FromRgb(0xFF, 0xB8, 0x4D),
            ["BrandTileBrush"] = Color.FromRgb(0x0A, 0x84, 0xFF),
            ["TermCursorBrush"] = Color.FromArgb(0x9E, 0x0A, 0x84, 0xFF),
            ["TermSelectionBrush"] = Color.FromArgb(0x3D, 0x0A, 0x84, 0xFF),
            ["OkBrush"] = Color.FromRgb(0x30, 0xD1, 0x58),
            ["WarnBrush"] = Color.FromRgb(0xFF, 0xD6, 0x0A),
            ["DangerBrush"] = Color.FromRgb(0xFF, 0x45, 0x3A),
        });

    /// <summary>Apple 毛玻璃浅色。半透明亮底,深色文字配 Apple 浅色描边。</summary>
    private static ThemePalette Light() => new(
        "light",
        "浅色",
        new Dictionary<string, Color>
        {
            // 浅色:内容卡片纯白托起层次;chrome 叠浅蓝毛玻璃色,
            // 对应 Big Sur 浅色菜单栏的蓝调半透明。
            ["BgBrush"] = Color.FromRgb(0xF2, 0xF2, 0xF7),
            ["WindowBgBrush"] = Color.FromRgb(0xF2, 0xF2, 0xF7),
            ["BgElevBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["BgInsetBrush"] = Color.FromRgb(0xE5, 0xE5, 0xEA),
            ["TermBgBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["Surface2Brush"] = Color.FromRgb(0xE5, 0xE5, 0xEA),
            ["MenuBarBrush"] = Color.FromArgb(0xCC, 0xC2, 0xDB, 0xF4),
            ["ToolbarBrush"] = Color.FromArgb(0xCC, 0xDC, 0xE9, 0xF6),
            ["RailBrush"] = Color.FromArgb(0xCC, 0xE3, 0xE9, 0xF2),
            ["MenuGlassBrush"] = Color.FromArgb(0xFA, 0xEE, 0xF5, 0xFC),
            ["MenuGlassBorderBrush"] = Color.FromArgb(0x26, 0x00, 0x00, 0x00),
            ["LineBrush"] = Color.FromRgb(0xE3, 0xE3, 0xE8),
            ["LineStrongBrush"] = Color.FromRgb(0xC7, 0xC7, 0xCC),
            ["TextBrush"] = Color.FromRgb(0x1C, 0x1C, 0x1E),
            ["TextDimBrush"] = Color.FromRgb(0x6E, 0x6E, 0x73),
            ["TextFaintBrush"] = Color.FromRgb(0x8E, 0x8E, 0x93),
            ["AccentBrush"] = Color.FromRgb(0x00, 0x7A, 0xFF),
            ["AccentFillBrush"] = Color.FromArgb(0x1F, 0x00, 0x7A, 0xFF),
            ["AccentLineBrush"] = Color.FromArgb(0x70, 0x00, 0x7A, 0xFF),
            ["AccentHoverBrush"] = Color.FromRgb(0x00, 0x71, 0xE3),
            ["OnAccentBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["HoverFillBrush"] = Color.FromArgb(0x10, 0x00, 0x00, 0x00),
            ["ButtonFaceBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["ButtonFaceHoverBrush"] = Color.FromRgb(0xF2, 0xF2, 0xF7),
            ["ButtonFacePressedBrush"] = Color.FromRgb(0xE5, 0xE5, 0xEA),
            ["BrandBronzeBrush"] = Color.FromRgb(0xA8, 0x76, 0x2C),
            ["BrandTileBrush"] = Color.FromRgb(0x00, 0x7A, 0xFF),
            ["TermCursorBrush"] = Color.FromArgb(0x9E, 0x00, 0x7A, 0xFF),
            ["TermSelectionBrush"] = Color.FromArgb(0x40, 0x00, 0x7A, 0xFF),
            ["OkBrush"] = Color.FromRgb(0x34, 0xC7, 0x59),
            ["WarnBrush"] = Color.FromRgb(0xFF, 0x95, 0x00),
            ["DangerBrush"] = Color.FromRgb(0xFF, 0x3B, 0x30),
        });

    /// <summary>高对比。给眼神不好或者强光下用的人。</summary>
    private static ThemePalette HighContrast() => new(
        "contrast",
        "高对比",
        new Dictionary<string, Color>
        {
            ["BgBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            // 高对比不启用毛玻璃,根底纯黑不透明。
            ["WindowBgBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            ["BgElevBrush"] = Color.FromRgb(0x0A, 0x0A, 0x0A),
            ["BgInsetBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            ["TermBgBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            ["Surface2Brush"] = Color.FromRgb(0x1A, 0x1A, 0x1A),
            // 高对比下 chrome 两层靠灰阶区分,不用纯黑(会跟内容区糊在一起)。
            ["MenuBarBrush"] = Color.FromRgb(0x14, 0x14, 0x14),
            ["ToolbarBrush"] = Color.FromRgb(0x0A, 0x0A, 0x0A),
            ["RailBrush"] = Color.FromRgb(0x00, 0x00, 0x00),
            ["MenuGlassBrush"] = Color.FromRgb(0x14, 0x14, 0x14),
            ["MenuGlassBorderBrush"] = Color.FromRgb(0x80, 0x80, 0x80),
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
