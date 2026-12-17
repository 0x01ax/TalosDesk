using System.Globalization;

namespace TalosDesk.Terminal;

/// <summary>
/// 一块终端自己的配色:前景、背景、光标、选区,外加 16 色 ANSI 调色板。
///
/// 【为什么终端要有一套自己的配色,而不是只跟应用主题】
/// 应用主题管的是窗体外壳(菜单栏、边框、对话框);终端是内容区,
/// 输出里 ANSI 用得极密 —— 配色偏一点,<c>ls</c> 的目录色、<c>git status</c>
/// 的红绿、<c>systemctl</c> 的绿点就分不出来。所以像 Windows Terminal 那样
/// 给出几套成体系的终端配色;默认仍是「跟随主题」,选具体方案才覆盖。
///
/// 【★ 为什么是一张纯数据表,不带主题依赖】
/// 这里只管「这套配色长什么样」,不关心当前是深色还是浅色主题 ——
/// 方案本身自带底色,选了它就等于把终端从主题里摘出来。
/// 跟随主题那一项只在 <see cref="TalosDesk.TerminalAppearance"/> 里特殊处理。
/// </summary>
public sealed class TerminalColorScheme
{
    /// <summary>「跟随应用主题」的方案 id。偏好默认值,也是老配置的兜底。</summary>
    public const string FollowThemeId = "auto";

    /// <summary>用户自定义前景/背景色的方案 id,颜色存在偏好里。</summary>
    public const string CustomId = "custom";

    public string Id { get; }
    public string Name { get; }

    /// <summary>true 表示色值不写死,每次应用时取当前应用主题的终端色。</summary>
    public bool FollowsTheme { get; }

    public uint Background { get; }
    public uint Foreground { get; }
    public uint Cursor { get; }
    public uint Selection { get; }

    private readonly uint[] _ansi;

    /// <summary>16 色 ANSI 调色板(下标 0-15)。</summary>
    public ReadOnlySpan<uint> Ansi => _ansi;

    private TerminalColorScheme(string id, string name, bool followsTheme,
        uint background, uint foreground, uint cursor, uint selection, uint[] ansi)
    {
        Id = id;
        Name = name;
        FollowsTheme = followsTheme;
        Background = background;
        Foreground = foreground;
        Cursor = cursor;
        Selection = selection;
        _ansi = ansi;
    }

    /// <summary>可选方案。设置页按这个顺序排,第一项是「跟随主题」。</summary>
    public static IReadOnlyList<TerminalColorScheme> All { get; } = new[]
    {
        new TerminalColorScheme(FollowThemeId, "跟随主题", followsTheme: true,
            0, 0, 0, 0, Array.Empty<uint>()),
        OneDark(),
        Dracula(),
        Nord(),
        GruvboxDark(),
        TokyoNight(),
        SolarizedDark(),
        SolarizedLight(),
        Campbell(),
    };

    /// <summary>按 id 取方案;不认识的 id(老配置、手改坏的)退回「跟随主题」。</summary>
    public static TerminalColorScheme ById(string? id) =>
        All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? All[0];

    public static bool IsKnown(string? id) =>
        IsCustom(id) || All.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    public static bool IsCustom(string? id) =>
        string.Equals(id, CustomId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析 #RGB 或 #RRGGBB(可省 #)成 0xRRGGBB;不合法返回 false。
    /// 设置页手填色值、偏好读盘归一都用这一份,免得两处规则走偏。
    /// </summary>
    public static bool TryParseHex(string? text, out uint rgb)
    {
        rgb = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var s = text.Trim();
        if (s.StartsWith('#'))
            s = s[1..];

        if (s.Length == 3)
            s = string.Concat(s[0], s[0], s[1], s[1], s[2], s[2]);

        if (s.Length != 6 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            return false;

        rgb = value & 0xFFFFFF;
        return true;
    }

    /// <summary>0xRRGGBB → "#RRGGBB"。</summary>
    public static string ToHex(uint rgb) => $"#{rgb & 0xFFFFFF:X6}";

    // ---- 方案表 ----
    //
    // 色值都取自各家的官方配色,ANSI 16 色按「8 基础 + 8 亮色」排。
    // 自定义方案不在 All 里:前景/背景存偏好,这里只负责给预设与解析。
    // 背景取方案自己的底色,不跟应用主题混 —— 浅色终端配深色应用壳是正常的,
    // 就像 Windows Terminal 里 Solarized Light 旁边还挂着深色标题栏。

    private static TerminalColorScheme OneDark() => new(
        "one-dark", "One Dark", followsTheme: false,
        background: 0x282C34, foreground: 0xABB2BF, cursor: 0x528BFF, selection: 0x3E4452,
        new uint[]
        {
            0x1C1F26, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xD7DAE0,
            0x5C6370, 0xFF7B86, 0xB5E890, 0xFFD68A, 0x7CC4FF, 0xDDA0F0, 0x6FD6E0, 0xFFFFFF,
        });

    private static TerminalColorScheme Dracula() => new(
        "dracula", "Dracula", followsTheme: false,
        background: 0x282A36, foreground: 0xF8F8F2, cursor: 0xF8F8F2, selection: 0x44475A,
        new uint[]
        {
            0x21222C, 0xFF5555, 0x50FA7B, 0xF1FA8C, 0xBD93F9, 0xFF79C6, 0x8BE9FD, 0xF8F8F2,
            0x6272A4, 0xFF6E6E, 0x69FF94, 0xFFFFA5, 0xD6ACFF, 0xFF92DF, 0xA4FFFF, 0xFFFFFF,
        });

    private static TerminalColorScheme Nord() => new(
        "nord", "Nord", followsTheme: false,
        background: 0x2E3440, foreground: 0xD8DEE9, cursor: 0xD8DEE9, selection: 0x434C5E,
        new uint[]
        {
            0x3B4252, 0xBF616A, 0xA3BE8C, 0xEBCB8B, 0x81A1C1, 0xB48EAD, 0x88C0D0, 0xE5E9F0,
            0x4C566A, 0xBF616A, 0xA3BE8C, 0xEBCB8B, 0x81A1C1, 0xB48EAD, 0x8FBCBB, 0xECEFF4,
        });

    private static TerminalColorScheme GruvboxDark() => new(
        "gruvbox", "Gruvbox Dark", followsTheme: false,
        background: 0x282828, foreground: 0xEBDBB2, cursor: 0xEBDBB2, selection: 0x504945,
        new uint[]
        {
            0x282828, 0xCC241D, 0x98971A, 0xD79921, 0x458588, 0xB16286, 0x689D6A, 0xA89984,
            0x928374, 0xFB4934, 0xB8BB26, 0xFABD2F, 0x83A598, 0xD3869B, 0x8EC07C, 0xEBDBB2,
        });

    private static TerminalColorScheme TokyoNight() => new(
        "tokyo-night", "Tokyo Night", followsTheme: false,
        background: 0x1A1B26, foreground: 0xC0CAF5, cursor: 0xC0CAF5, selection: 0x283457,
        new uint[]
        {
            0x15161E, 0xF7768E, 0x9ECE6A, 0xE0AF68, 0x7AA2F7, 0xBB9AF7, 0x7DCFFF, 0xA9B1D6,
            0x414868, 0xF7768E, 0x9ECE6A, 0xE0AF68, 0x7AA2F7, 0xBB9AF7, 0x7DCFFF, 0xC0CAF5,
        });

    private static TerminalColorScheme SolarizedDark() => new(
        "solarized-dark", "Solarized Dark", followsTheme: false,
        background: 0x002B36, foreground: 0x839496, cursor: 0x839496, selection: 0x073642,
        new uint[]
        {
            0x073642, 0xDC322F, 0x859900, 0xB58900, 0x268BD2, 0xD33682, 0x2AA198, 0xEEE8D5,
            0x002B36, 0xCB4B16, 0x586E75, 0x657B83, 0x839496, 0x6C71C4, 0x93A1A1, 0xFDF6E3,
        });

    private static TerminalColorScheme SolarizedLight() => new(
        "solarized-light", "Solarized Light", followsTheme: false,
        background: 0xFDF6E3, foreground: 0x586E75, cursor: 0x586E75, selection: 0xEEE8D5,
        new uint[]
        {
            0x073642, 0xDC322F, 0x859900, 0xB58900, 0x268BD2, 0xD33682, 0x2AA198, 0xEEE8D5,
            0x002B36, 0xCB4B16, 0x586E75, 0x657B83, 0x839496, 0x6C71C4, 0x93A1A1, 0xFDF6E3,
        });

    /// <summary>Windows 终端 / PowerShell 的默认配色。用户点名 PowerShell,留这一套做对照。</summary>
    private static TerminalColorScheme Campbell() => new(
        "campbell", "Campbell", followsTheme: false,
        background: 0x0C0C0C, foreground: 0xCCCCCC, cursor: 0xFFFFFF, selection: 0x3A3A3A,
        new uint[]
        {
            0x0C0C0C, 0xC50F1F, 0x13A10E, 0xC19C00, 0x0037DA, 0x881798, 0x3A96DD, 0xCCCCCC,
            0x767676, 0xE74856, 0x16C60C, 0xF9F1A5, 0x3B78FF, 0xB4009E, 0x61D6D6, 0xF2F2F2,
        });
}
