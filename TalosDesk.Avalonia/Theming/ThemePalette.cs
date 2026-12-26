using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace TalosDesk.Theming;

/// <summary>
/// 一套配色方案:每个颜色键一个 <see cref="Color"/>。
///
/// 【为什么主题是「色值表」而不是「一整个资源字典」】
/// 样式永远只有一份,只有真正需要按主题变的颜色才抽出来;五套配色各自是一张
/// 键 → 色值的表。旧的两套(深色/浅色)被四套设计方向替换,外加保留的「高对比」;
/// 旧偏好里的 dark/light 由 ThemeCatalog.Normalize 迁到 glass/paper。
///
/// 【换主题 = 替换 Application.Resources 里的资源项】
/// 所有样式引用一律写 <c>{DynamicResource 键}</c>,<see cref="ApplyTo"/> 把新画刷
/// 塞进资源字典,绑定会自动刷新;不需要 WPF 那套「窗口级资源 + 调度器跑一轮」的
/// 变通(<c>DynamicResource</c> 本来就是响应式的)。
///
/// 【画刷覆盖表】少数键不是纯色(窗口渐变底、侧栏光晕、头像渐变),
/// 在 <see cref="_brushes"/> 里单独给画刷,<see cref="ApplyTo"/> 最后写入,优先于纯色。
/// </summary>
public sealed class ThemePalette
{
    /// <summary>颜色键 → 色值。键就是 <c>Styles/Tokens.axaml</c> 里的资源键名。</summary>
    private readonly Dictionary<string, Color> _colors;

    /// <summary>需要渐变/透明覆盖的画刷(在 ApplyTo 最后写入,优先于纯色)。</summary>
    private readonly Dictionary<string, IBrush> _brushes;

    /// <summary>
    /// Semi.Avalonia 的语义令牌 → 我们的颜色键。
    /// 原生控件(输入框/下拉框/滚动条/菜单等)由 SemiTheme 出样式,
    /// 颜色仍然用同一套配色,不让壳里壳外两种蓝/两种灰。
    /// </summary>
    private static readonly (string Semi, string Source)[] SemiTokens =
    {
        ("SemiColorPrimary", "AccentBrush"),
        ("SemiColorPrimaryPointerover", "AccentHoverBrush"),
        ("SemiColorPrimaryActive", "AccentHoverBrush"),
        ("SemiColorPrimaryDisabled", "ButtonFacePressedBrush"),
        ("SemiColorPrimaryLight", "AccentFillBrush"),
        ("SemiColorPrimaryLightPointerover", "AccentFillBrush"),
        ("SemiColorPrimaryLightActive", "AccentFillBrush"),
        ("SemiColorSecondary", "ButtonFaceBrush"),
        ("SemiColorSecondaryPointerover", "ButtonFaceHoverBrush"),
        ("SemiColorSecondaryActive", "ButtonFacePressedBrush"),
        ("SemiColorSecondaryDisabled", "BgInsetBrush"),
        ("SemiColorSecondaryLight", "BgInsetBrush"),
        ("SemiColorSecondaryLightPointerover", "ButtonFaceHoverBrush"),
        ("SemiColorSecondaryLightActive", "ButtonFacePressedBrush"),
        ("SemiColorTertiary", "ButtonFaceBrush"),
        ("SemiColorTertiaryPointerover", "ButtonFaceHoverBrush"),
        ("SemiColorTertiaryActive", "ButtonFacePressedBrush"),
        ("SemiColorTertiaryLight", "BgInsetBrush"),
        ("SemiColorTertiaryLightPointerover", "ButtonFaceHoverBrush"),
        ("SemiColorTertiaryLightActive", "ButtonFacePressedBrush"),
        ("SemiColorDanger", "DangerBrush"),
        ("SemiColorDangerPointerover", "DangerBrush"),
        ("SemiColorDangerActive", "DangerBrush"),
        ("SemiColorWarning", "WarnBrush"),
        ("SemiColorWarningPointerover", "WarnBrush"),
        ("SemiColorWarningActive", "WarnBrush"),
        ("SemiColorSuccess", "OkBrush"),
        ("SemiColorSuccessPointerover", "OkBrush"),
        ("SemiColorSuccessActive", "OkBrush"),
        ("SemiColorInformation", "AccentBrush"),
        ("SemiColorInformationPointerover", "AccentHoverBrush"),
        ("SemiColorInformationActive", "AccentHoverBrush"),
        ("SemiColorText0", "TextBrush"),
        ("SemiColorText1", "TextBrush"),
        ("SemiColorText2", "TextDimBrush"),
        ("SemiColorText3", "TextFaintBrush"),
        ("SemiColorText4", "TextFaintBrush"),
        ("SemiColorBackground0", "BgElevBrush"),
        ("SemiColorBackground1", "BgElevBrush"),
        ("SemiColorBackground2", "BgElevBrush"),
        ("SemiColorBackground3", "BgElevBrush"),
        ("SemiColorBackground4", "BgElevBrush"),
        ("SemiColorFill0", "HoverFillBrush"),
        ("SemiColorFill1", "HoverFillBrush"),
        ("SemiColorFill2", "Surface2Brush"),
        ("SemiColorBorder", "LineBrush"),
        ("SemiColorFocusBorder", "AccentBrush"),
        ("SemiColorDisabledBorder", "LineBrush"),
        ("SemiColorDisabledFill", "BgInsetBrush"),
        ("SemiColorDisabledBackground", "BgInsetBrush"),
        ("SemiColorDisabledText", "TextFaintBrush"),
        ("SemiColorWindow", "BgBrush"),
        ("SemiColorWindowText", "TextBrush"),
        ("SemiColorButtonFace", "ButtonFaceBrush"),
        ("SemiColorButtonText", "TextBrush"),
        ("SemiColorGrayText", "TextFaintBrush"),
        ("SemiColorLink", "AccentBrush"),
        ("SemiColorHighlight", "AccentFillBrush"),
        ("SemiColorHighlightText", "TextBrush"),
        ("SemiColorNavBackground", "BgElevBrush"),
    };

    public string Id { get; }
    public string Name { get; }

    /// <summary>设置卡片副标题(一句话说清这套配色的性格)。</summary>
    public string Description { get; }

    /// <summary>是不是浅色底(只有「浅色纸感」为 true)。决定基础控件用浅色变体。</summary>
    public bool IsLight { get; }

    /// <summary>挂在顶层窗口上的方案 class(scheme-glass / scheme-linear / ...),供方案级样式覆盖。</summary>
    public string SchemeClass { get; }

    private ThemePalette(
        string id,
        string name,
        string description,
        Dictionary<string, Color> colors,
        Dictionary<string, IBrush> brushes)
    {
        Id = id;
        Name = name;
        Description = description;
        IsLight = id == ThemeCatalog.Paper;
        SchemeClass = $"scheme-{id}";
        _colors = colors;
        // 配色表可能先在后台线程初始化,跨线程共享的画刷必须不可变。
        _brushes = brushes.ToDictionary(pair => pair.Key, pair => (IBrush)pair.Value.ToImmutable());
    }

    /// <summary>主题列表。设置页按这个顺序排。</summary>
    public static IReadOnlyList<ThemePalette> All { get; } = new[]
    {
        Glass(),
        Linear(),
        Mica(),
        Paper(),
        HighContrast(),
    };

    public static ThemePalette ById(string? id)
    {
        var canonical = ThemeCatalog.Normalize(id);
        if (canonical is not null)
        {
            foreach (var palette in All)
            {
                if (string.Equals(palette.Id, canonical, StringComparison.OrdinalIgnoreCase))
                    return palette;
            }
        }

        return All[0];
    }

    public static bool IsKnown(string? id) => ThemeCatalog.IsKnown(id);

    /// <summary>取某个键的颜色。键不存在返回 null。</summary>
    public Color? ColorOf(string key) => _colors.TryGetValue(key, out var c) ? c : null;

    /// <summary>
    /// 把这套配色写进一个资源字典:已有键就换成新画刷,没有就补上。
    /// 所有引用都是 <c>DynamicResource</c>,换项会自动生效。
    /// </summary>
    public void ApplyTo(IResourceDictionary dictionary)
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

        foreach (var (semiKey, sourceKey) in SemiTokens)
        {
            if (_colors.TryGetValue(sourceKey, out var color))
                dictionary[semiKey] = new SolidColorBrush(color);
        }

        // 最后的画刷覆盖:渐变/透明优先于同键纯色。
        foreach (var (key, brush) in _brushes)
            dictionary[key] = brush;
    }

    // ---- 颜色/画刷小工具 ----

    private static Color C(uint argb) => Color.FromArgb(
        (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private static Color Rgb(uint rgb) => Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    /// <summary>新建一个品牌渐变(第一个色标是主色,第二个略深)。</summary>
    private static LinearGradientBrush MakeGradient(Color color) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(color, 0),
            new GradientStop(Shift(color, -0.12), 1),
        },
    };

    /// <summary>135° 线性渐变(左上 → 右下)。</summary>
    private static LinearGradientBrush MakeDiagonal(Color from, Color to) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(from, 0),
            new GradientStop(to, 1),
        },
    };

    /// <summary>垂直线性渐变(顶部 → 底部)。</summary>
    private static LinearGradientBrush MakeVertical(params (Color Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        };
        foreach (var (color, offset) in stops)
            brush.GradientStops.Add(new GradientStop(color, offset));
        return brush;
    }

    /// <summary>左上角径向光晕(侧栏玻璃高光):中心亮、70% 处渐隐到全透明。</summary>
    private static RadialGradientBrush MakeRadialGlow(Color color) => new()
    {
        Center = new RelativePoint(0, 0, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0, 0, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(1.0, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.6, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(color, 0),
            new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 0.7),
        },
    };

    private static Dictionary<string, IBrush> SolidBrushMap(params (string Key, uint Argb)[] entries)
    {
        var map = new Dictionary<string, IBrush>(StringComparer.Ordinal);
        foreach (var (key, argb) in entries)
            map[key] = new SolidColorBrush(C(argb));
        return map;
    }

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

    // ================= 五套配色 =================

    /// <summary>
    /// A 暗色玻璃(默认):macOS 原生质感。半透明侧栏 + 柔和背景光晕,
    /// 主机行去边框,分段控件是深槽浮卡,头像是蓝色渐变块。
    /// </summary>
    private static ThemePalette Glass() => new(
        ThemeCatalog.Glass,
        "暗色玻璃",
        "默认配色",
        new Dictionary<string, Color>
        {
            ["BgBrush"] = Rgb(0x1C1C1F),
            ["WindowBgBrush"] = Rgb(0x1C1C1F),
            ["BgElevBrush"] = Rgb(0x232326),
            ["BgInsetBrush"] = Rgb(0x151517),
            ["TermBgBrush"] = Rgb(0x161618),
            ["Surface2Brush"] = Rgb(0x2C2C30),
            ["MenuBarBrush"] = C(0xC7222226),
            ["ToolbarBrush"] = C(0xAD1E1E22),
            ["RailBrush"] = C(0xB8242429),
            ["MenuGlassBrush"] = C(0xF52B2B2E),
            ["MenuGlassBorderBrush"] = C(0x2EFFFFFF),
            ["LineBrush"] = C(0x13FFFFFF),
            ["LineStrongBrush"] = C(0x1AFFFFFF),
            ["TextBrush"] = Rgb(0xF5F5F7),
            ["TextDimBrush"] = Rgb(0xB0B0B8),
            ["TextFaintBrush"] = Rgb(0x86868F),
            ["AccentBrush"] = Rgb(0x0A84FF),
            ["AccentFillBrush"] = C(0x380A84FF),
            ["AccentLineBrush"] = C(0x660A84FF),
            ["AccentHoverBrush"] = Rgb(0x409CFF),
            ["OnAccentBrush"] = Rgb(0xFFFFFF),
            ["HoverFillBrush"] = C(0x14FFFFFF),
            ["ButtonFaceBrush"] = C(0x14FFFFFF),
            ["ButtonFaceHoverBrush"] = C(0x21FFFFFF),
            ["ButtonFacePressedBrush"] = C(0x0FFFFFFF),
            ["BrandBronzeBrush"] = Rgb(0xFFB84D),
            ["BrandTileBrush"] = Rgb(0x2F9BFF),
            ["TermCursorBrush"] = C(0x9E0A84FF),
            ["TermSelectionBrush"] = C(0x3D0A84FF),
            ["OkBrush"] = Rgb(0x30D158),
            ["WarnBrush"] = Rgb(0xFFD60A),
            ["DangerBrush"] = Rgb(0xFF453A),
            // 语义键(方案级)
            ["WindowBackdropBrush"] = Rgb(0x1C1C1F),
            ["RailGlowBrush"] = C(0x000A84FF),
            ["AvatarBrush"] = Rgb(0x2B97FF),
            ["TabStripBrush"] = Rgb(0x1C1C1F),
            ["StatusBarBrush"] = Rgb(0x1A1A1D),
            ["DialogBrush"] = C(0xE62C2C30),
            ["DialogLineBrush"] = C(0x24FFFFFF),
            ["SegTrackBrush"] = C(0x52000000),
            ["SegActiveBrush"] = Rgb(0x4D4D54),
            ["SegActiveForeBrush"] = Rgb(0xFFFFFF),
            ["TabActiveBrush"] = C(0x17FFFFFF),
            ["TabActiveLineBrush"] = C(0x00000000),
            ["InputBrush"] = C(0x42000000),
            ["InputLineBrush"] = C(0x17FFFFFF),
            ["CardBrush"] = C(0x0EFFFFFF),
            ["CardLineBrush"] = C(0x12FFFFFF),
            ["CardActiveBrush"] = C(0x1F0A84FF),
            ["HostCardBrush"] = C(0x00000000),
            ["HostCardLineBrush"] = C(0x00000000),
            ["HostCardHoverBrush"] = C(0x14FFFFFF),
            ["CountBadgeBrush"] = C(0x14FFFFFF),
            ["AvatarForeBrush"] = Rgb(0xFFFFFF),
            ["AvatarLineBrush"] = C(0x00000000),
        },
        new Dictionary<string, IBrush>
        {
            // 窗口根底不透明纯色;侧栏光晕 + 蓝色渐变头像。
            ["WindowBackdropBrush"] = new SolidColorBrush(Rgb(0x1C1C1F)),
            ["RailGlowBrush"] = MakeRadialGlow(C(0x290A84FF)),
            ["AvatarBrush"] = MakeDiagonal(Rgb(0x2B97FF), Rgb(0x0060DF)),
        });

    /// <summary>
    /// B 极简暗黑:Linear 式冷峻精密感。炭黑底 + 靛蓝唯一强调色,
    /// 更紧的密度与极细的 1px 焦点线,头像改小方块描边。
    /// </summary>
    private static ThemePalette Linear() => new(
        ThemeCatalog.Linear,
        "极简暗黑",
        "高密度 + 靛蓝",
        new Dictionary<string, Color>
        {
            ["BgBrush"] = Rgb(0x0D0E11),
            ["WindowBgBrush"] = Rgb(0x0D0E11),
            ["BgElevBrush"] = Rgb(0x13151B),
            ["BgInsetBrush"] = Rgb(0x0A0B0E),
            ["TermBgBrush"] = Rgb(0x0A0B0E),
            ["Surface2Brush"] = Rgb(0x1E212A),
            ["MenuBarBrush"] = Rgb(0x0D0E11),
            ["ToolbarBrush"] = Rgb(0x0D0E11),
            ["RailBrush"] = Rgb(0x0B0C0F),
            ["MenuGlassBrush"] = Rgb(0x12141A),
            ["MenuGlassBorderBrush"] = Rgb(0x262B38),
            ["LineBrush"] = Rgb(0x1D2027),
            ["LineStrongBrush"] = Rgb(0x232733),
            ["TextBrush"] = Rgb(0xE9EBEF),
            ["TextDimBrush"] = Rgb(0x9AA0AE),
            ["TextFaintBrush"] = Rgb(0x6D7383),
            ["AccentBrush"] = Rgb(0x8B97FF),
            ["AccentFillBrush"] = C(0x267C8CF8),
            ["AccentLineBrush"] = C(0x4D8B97FF),
            ["AccentHoverBrush"] = Rgb(0xA3AEFF),
            ["OnAccentBrush"] = Rgb(0xFFFFFF),
            ["HoverFillBrush"] = Rgb(0x171A22),
            ["ButtonFaceBrush"] = Rgb(0x191C25),
            ["ButtonFaceHoverBrush"] = Rgb(0x1E222C),
            ["ButtonFacePressedBrush"] = Rgb(0x111319),
            ["BrandBronzeBrush"] = Rgb(0xFFB84D),
            ["BrandTileBrush"] = Rgb(0x8B97FF),
            ["TermCursorBrush"] = C(0x9E8B97FF),
            ["TermSelectionBrush"] = C(0x3D8B97FF),
            ["OkBrush"] = Rgb(0x3DDC97),
            ["WarnBrush"] = Rgb(0xFFD60A),
            ["DangerBrush"] = Rgb(0xFF5C5C),
            // 语义键
            ["WindowBackdropBrush"] = Rgb(0x0D0E11),
            ["RailGlowBrush"] = C(0x00000000),
            ["AvatarBrush"] = C(0x247C8CF8),
            ["TabStripBrush"] = Rgb(0x0D0E11),
            ["StatusBarBrush"] = Rgb(0x0B0C0F),
            ["DialogBrush"] = Rgb(0x12141A),
            ["DialogLineBrush"] = Rgb(0x262B38),
            ["SegTrackBrush"] = Rgb(0x111319),
            ["SegActiveBrush"] = Rgb(0x1E212B),
            ["SegActiveForeBrush"] = Rgb(0xEEF0F5),
            ["TabActiveBrush"] = Rgb(0x171A22),
            ["TabActiveLineBrush"] = Rgb(0x242938),
            ["InputBrush"] = Rgb(0x111318),
            ["InputLineBrush"] = Rgb(0x1E212A),
            ["CardBrush"] = Rgb(0x161920),
            ["CardLineBrush"] = Rgb(0x222632),
            ["CardActiveBrush"] = Rgb(0x181C27),
            ["HostCardBrush"] = C(0x00000000),
            ["HostCardLineBrush"] = C(0x00000000),
            ["HostCardHoverBrush"] = Rgb(0x191C25),
            ["CountBadgeBrush"] = Rgb(0x16181F),
            ["AvatarForeBrush"] = Rgb(0xAAB4FF),
            ["AvatarLineBrush"] = C(0x4D8B97FF),
        },
        SolidBrushMap(
            ("WindowBackdropBrush", 0xFF0D0E11),
            ("RailGlowBrush", 0x00000000),
            ("AvatarBrush", 0x247C8CF8)));

    /// <summary>
    /// C 云母灰:Windows 11 原生质感。Mica 云母渐变底、顶部受光高光、
    /// 天蓝强调色、圆润控件与克制的浮起卡片。
    /// </summary>
    private static ThemePalette Mica() => new(
        ThemeCatalog.Mica,
        "云母灰",
        "Windows 11 质感",
        new Dictionary<string, Color>
        {
            ["BgBrush"] = Rgb(0x1C1D21),
            ["WindowBgBrush"] = Rgb(0x1C1D21),
            ["BgElevBrush"] = Rgb(0x26272C),
            ["BgInsetBrush"] = Rgb(0x18191C),
            ["TermBgBrush"] = Rgb(0x141416),
            ["Surface2Brush"] = Rgb(0x33343A),
            ["MenuBarBrush"] = Rgb(0x1B1C20),
            ["ToolbarBrush"] = Rgb(0x1D1E22),
            ["RailBrush"] = C(0xDB1C1D21),
            ["MenuGlassBrush"] = Rgb(0x2B2C31),
            ["MenuGlassBorderBrush"] = C(0x1AFFFFFF),
            ["LineBrush"] = C(0x12FFFFFF),
            ["LineStrongBrush"] = C(0x1FFFFFFF),
            ["TextBrush"] = Rgb(0xF3F4F6),
            ["TextDimBrush"] = Rgb(0xB9BCC4),
            ["TextFaintBrush"] = Rgb(0x8A8F99),
            ["AccentBrush"] = Rgb(0x60CDFF),
            ["AccentFillBrush"] = C(0x2460CDFF),
            ["AccentLineBrush"] = C(0x5960CDFF),
            ["AccentHoverBrush"] = Rgb(0x7AD6FF),
            ["OnAccentBrush"] = Rgb(0xFFFFFF),
            ["HoverFillBrush"] = C(0x14FFFFFF),
            ["ButtonFaceBrush"] = Rgb(0x2A2B30),
            ["ButtonFaceHoverBrush"] = Rgb(0x33343A),
            ["ButtonFacePressedBrush"] = Rgb(0x232428),
            ["BrandBronzeBrush"] = Rgb(0xFFB84D),
            ["BrandTileBrush"] = Rgb(0x7AD6FF),
            ["TermCursorBrush"] = C(0x9E60CDFF),
            ["TermSelectionBrush"] = C(0x3D60CDFF),
            ["OkBrush"] = Rgb(0x6CCB5F),
            ["WarnBrush"] = Rgb(0xFFD60A),
            ["DangerBrush"] = Rgb(0xFF453A),
            // 语义键
            ["WindowBackdropBrush"] = Rgb(0x1C1D21),
            ["RailGlowBrush"] = C(0x00000000),
            ["AvatarBrush"] = Rgb(0x0C8CE9),
            ["TabStripBrush"] = Rgb(0x1C1D21),
            ["StatusBarBrush"] = Rgb(0x18191C),
            ["DialogBrush"] = Rgb(0x2B2C31),
            ["DialogLineBrush"] = C(0x1AFFFFFF),
            ["SegTrackBrush"] = Rgb(0x292A2F),
            ["SegActiveBrush"] = Rgb(0x44464D),
            ["SegActiveForeBrush"] = Rgb(0xFFFFFF),
            ["TabActiveBrush"] = Rgb(0x2D2E33),
            ["TabActiveLineBrush"] = C(0x14FFFFFF),
            ["InputBrush"] = Rgb(0x2A2B30),
            ["InputLineBrush"] = C(0x14FFFFFF),
            ["CardBrush"] = Rgb(0x33343A),
            ["CardLineBrush"] = C(0x0EFFFFFF),
            ["CardActiveBrush"] = Rgb(0x35373E),
            ["HostCardBrush"] = Rgb(0x2A2B30),
            ["HostCardLineBrush"] = C(0x0EFFFFFF),
            ["HostCardHoverBrush"] = Rgb(0x33343A),
            ["CountBadgeBrush"] = Rgb(0x313238),
            ["AvatarForeBrush"] = Rgb(0xFFFFFF),
            ["AvatarLineBrush"] = C(0x24FFFFFF),
        },
        new Dictionary<string, IBrush>
        {
            // Mica 云母渐变底(垂直三段);侧栏光晕关闭。
            ["WindowBackdropBrush"] = MakeVertical(
                (Rgb(0x222329), 0),
                (Rgb(0x1C1C20), 0.55),
                (Rgb(0x18181B), 1)),
            ["RailGlowBrush"] = new SolidColorBrush(C(0x00000000)),
            ["AvatarBrush"] = new SolidColorBrush(Rgb(0x0C8CE9)),
        });

    /// <summary>
    /// D 浅色纸感:米白底 + 极浅灰侧栏,层次靠柔和阴影而不是深色描边。
    /// </summary>
    private static ThemePalette Paper() => new(
        ThemeCatalog.Paper,
        "浅色纸感",
        "亮环境更舒服",
        new Dictionary<string, Color>
        {
            ["BgBrush"] = Rgb(0xFFFFFF),
            ["WindowBgBrush"] = Rgb(0xF6F6F8),
            ["BgElevBrush"] = Rgb(0xFFFFFF),
            ["BgInsetBrush"] = Rgb(0xF2F2F5),
            ["TermBgBrush"] = Rgb(0xFFFFFF),
            ["Surface2Brush"] = Rgb(0xE9E9EE),
            ["MenuBarBrush"] = Rgb(0xF6F6F8),
            ["ToolbarBrush"] = Rgb(0xFFFFFF),
            ["RailBrush"] = Rgb(0xF6F6F8),
            ["MenuGlassBrush"] = Rgb(0xFFFFFF),
            ["MenuGlassBorderBrush"] = C(0x14000000),
            ["LineBrush"] = Rgb(0xEBEBEF),
            ["LineStrongBrush"] = Rgb(0xD9D9DF),
            ["TextBrush"] = Rgb(0x1C1C1E),
            ["TextDimBrush"] = Rgb(0x63636A),
            ["TextFaintBrush"] = Rgb(0x909098),
            ["AccentBrush"] = Rgb(0x0071E3),
            ["AccentFillBrush"] = C(0x1A0071E3),
            ["AccentLineBrush"] = C(0x330071E3),
            ["AccentHoverBrush"] = Rgb(0x0069D1),
            ["OnAccentBrush"] = Rgb(0xFFFFFF),
            ["HoverFillBrush"] = C(0x0D000000),
            ["ButtonFaceBrush"] = Rgb(0xF2F2F5),
            ["ButtonFaceHoverBrush"] = Rgb(0xEAEAEF),
            ["ButtonFacePressedBrush"] = Rgb(0xE0E0E6),
            ["BrandBronzeBrush"] = Rgb(0xA8762C),
            ["BrandTileBrush"] = Rgb(0x2F9BFF),
            ["TermCursorBrush"] = C(0x9E0071E3),
            ["TermSelectionBrush"] = C(0x400071E3),
            ["OkBrush"] = Rgb(0x34C759),
            ["WarnBrush"] = Rgb(0xFF9500),
            ["DangerBrush"] = Rgb(0xFF3B30),
            // 语义键
            ["WindowBackdropBrush"] = Rgb(0xF6F6F8),
            ["RailGlowBrush"] = C(0x00000000),
            ["AvatarBrush"] = Rgb(0xE6F0FF),
            ["TabStripBrush"] = Rgb(0xF6F6F8),
            ["StatusBarBrush"] = Rgb(0xF6F6F8),
            ["DialogBrush"] = Rgb(0xFFFFFF),
            ["DialogLineBrush"] = Rgb(0xE8E8ED),
            ["SegTrackBrush"] = Rgb(0xE9E9EE),
            ["SegActiveBrush"] = Rgb(0xFFFFFF),
            ["SegActiveForeBrush"] = Rgb(0x1C1C1E),
            ["TabActiveBrush"] = Rgb(0xFFFFFF),
            ["TabActiveLineBrush"] = Rgb(0xE6E6EB),
            ["InputBrush"] = Rgb(0xFFFFFF),
            ["InputLineBrush"] = Rgb(0xE7E7EC),
            ["CardBrush"] = Rgb(0xF6F6F8),
            ["CardLineBrush"] = Rgb(0xEFEFF3),
            ["CardActiveBrush"] = Rgb(0xFFFFFF),
            ["HostCardBrush"] = C(0x00000000),
            ["HostCardLineBrush"] = C(0x00000000),
            ["HostCardHoverBrush"] = Rgb(0xF2F2F5),
            ["CountBadgeBrush"] = Rgb(0xE9E9EE),
            ["AvatarForeBrush"] = Rgb(0x0071E3),
            ["AvatarLineBrush"] = C(0x240071E3),
        },
        SolidBrushMap(
            ("WindowBackdropBrush", 0xFFF6F6F8),
            ("RailGlowBrush", 0x00000000),
            ("AvatarBrush", 0xFFE6F0FF)));

    /// <summary>高对比。给眼神不好或者强光下用的人。</summary>
    private static ThemePalette HighContrast() => new(
        ThemeCatalog.HighContrast,
        "高对比",
        "纯黑底高饱和",
        new Dictionary<string, Color>
        {
            ["BgBrush"] = Rgb(0x000000),
            ["WindowBgBrush"] = Rgb(0x000000),
            ["BgElevBrush"] = Rgb(0x0A0A0A),
            ["BgInsetBrush"] = Rgb(0x000000),
            ["TermBgBrush"] = Rgb(0x000000),
            ["Surface2Brush"] = Rgb(0x1A1A1A),
            ["MenuBarBrush"] = Rgb(0x141414),
            ["ToolbarBrush"] = Rgb(0x0A0A0A),
            ["RailBrush"] = Rgb(0x000000),
            ["MenuGlassBrush"] = Rgb(0x141414),
            ["MenuGlassBorderBrush"] = Rgb(0x808080),
            ["LineBrush"] = Rgb(0x505050),
            ["LineStrongBrush"] = Rgb(0x808080),
            ["TextBrush"] = Rgb(0xFFFFFF),
            ["TextDimBrush"] = Rgb(0xD0D0D0),
            ["TextFaintBrush"] = Rgb(0xA0A0A0),
            ["AccentBrush"] = Rgb(0x00D7FF),
            ["AccentFillBrush"] = Rgb(0x003A4A),
            ["AccentLineBrush"] = Rgb(0x007799),
            ["AccentHoverBrush"] = Rgb(0x66E6FF),
            ["OnAccentBrush"] = Rgb(0x000000),
            ["HoverFillBrush"] = Rgb(0x222222),
            ["ButtonFaceBrush"] = Rgb(0x1A1A1A),
            ["ButtonFaceHoverBrush"] = Rgb(0x2E2E2E),
            ["ButtonFacePressedBrush"] = Rgb(0x000000),
            ["BrandBronzeBrush"] = Rgb(0xFFC866),
            ["BrandTileBrush"] = Rgb(0x007799),
            ["TermCursorBrush"] = C(0xFF00D7FF),
            ["TermSelectionBrush"] = C(0x6000D7FF),
            ["OkBrush"] = Rgb(0x00FF9C),
            ["WarnBrush"] = Rgb(0xFFD700),
            ["DangerBrush"] = Rgb(0xFF5F5F),
            // 语义键(同一风格补全)
            ["WindowBackdropBrush"] = Rgb(0x000000),
            ["RailGlowBrush"] = C(0x00000000),
            ["AvatarBrush"] = Rgb(0x003A4A),
            ["TabStripBrush"] = Rgb(0x000000),
            ["StatusBarBrush"] = Rgb(0x0A0A0A),
            ["DialogBrush"] = Rgb(0x0A0A0A),
            ["DialogLineBrush"] = Rgb(0x808080),
            ["SegTrackBrush"] = Rgb(0x141414),
            ["SegActiveBrush"] = Rgb(0x003A4A),
            ["SegActiveForeBrush"] = Rgb(0xFFFFFF),
            ["TabActiveBrush"] = Rgb(0x1A1A1A),
            ["TabActiveLineBrush"] = Rgb(0x505050),
            ["InputBrush"] = Rgb(0x0A0A0A),
            ["InputLineBrush"] = Rgb(0x808080),
            ["CardBrush"] = Rgb(0x0A0A0A),
            ["CardLineBrush"] = Rgb(0x505050),
            ["CardActiveBrush"] = Rgb(0x003A4A),
            ["HostCardBrush"] = C(0x00000000),
            ["HostCardLineBrush"] = Rgb(0x505050),
            ["HostCardHoverBrush"] = Rgb(0x222222),
            ["CountBadgeBrush"] = Rgb(0x1A1A1A),
            ["AvatarForeBrush"] = Rgb(0x00D7FF),
            ["AvatarLineBrush"] = Rgb(0x007799),
        },
        SolidBrushMap(
            ("WindowBackdropBrush", 0xFF000000),
            ("RailGlowBrush", 0x00000000),
            ("AvatarBrush", 0xFF003A4A)));
}
