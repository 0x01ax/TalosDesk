using System.Windows.Input;

namespace TalosDesk;

/// <summary>
/// 键位文本 -> WPF <see cref="Key"/> 的解析。
///
/// 【★ 为什么要自己解析,不能直接 Enum.Parse】
/// <see cref="Key"/> 的成员名是 "D1" / "OemComma" 这种,**没有**裸的 "1" / ","。
///
/// 【★ 最坑的地方】
/// <c>Enum.TryParse&lt;Key&gt;("3")</c> **不会失败** —— 数字字符串会按数值解析,
/// 而 3 正好是 <see cref="Key.Tab"/>!于是「Ctrl+3」会静悄悄地变成「Ctrl+Tab」。
/// 同样 "1" 会变成 <see cref="Key.Capital}/> 之类的怪键。
///
/// 所以:**数字和标点必须先查白名单**,查不到直接失败,绝不能落到 Enum 手里。
/// </summary>
public static class KeyNames
{
    /// <summary>用户会写的键名 -> WPF 的 Key。</summary>
    private static readonly Dictionary<string, Key> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0"] = Key.D0, ["1"] = Key.D1, ["2"] = Key.D2, ["3"] = Key.D3,
        ["4"] = Key.D4, ["5"] = Key.D5, ["6"] = Key.D6, ["7"] = Key.D7,
        ["8"] = Key.D8, ["9"] = Key.D9,

        [". "] = Key.OemPeriod, ["."] = Key.OemPeriod,
        [","] = Key.OemComma,
        ["/"] = Key.OemQuestion,   // WPF 里 "/" 是 OemQuestion,不是 OemSlash
        [";"] = Key.OemSemicolon,
        ["'"] = Key.OemQuotes,
        ["["] = Key.OemOpenBrackets,
        ["]"] = Key.OemCloseBrackets,
        ["\\"] = Key.OemPipe,
        ["-"] = Key.OemMinus,
        ["="] = Key.OemPlus,
        ["`"] = Key.OemTilde,

        ["space"] = Key.Space,
        ["enter"] = Key.Enter, ["return"] = Key.Enter,
        ["esc"] = Key.Escape, ["escape"] = Key.Escape,
        ["tab"] = Key.Tab,
        ["backspace"] = Key.Back, ["bs"] = Key.Back,
        ["del"] = Key.Delete, ["delete"] = Key.Delete,
        ["insert"] = Key.Insert,
        ["home"] = Key.Home, ["end"] = Key.End,
        ["pageup"] = Key.PageUp, ["pagedown"] = Key.PageDown,
        ["up"] = Key.Up, ["down"] = Key.Down,
        ["left"] = Key.Left, ["right"] = Key.Right,
    };

    /// <summary>把一个键名翻成 <see cref="Key"/>。翻不了返回 false。</summary>
    public static bool TryParse(string? text, out Key key)
    {
        key = Key.None;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        text = text.Trim();

        // 先查白名单。数字和标点只能走这条路 ——
        // Enum.TryParse<Key>("3") 会当成数值 3,而 3 是 Key.Tab。
        if (Aliases.TryGetValue(text, out key))
            return true;

        // 纯数字但不在白名单里(比如 "13"):拒绝。
        // 不拒绝的话 Enum 会按数值解析,得到一个莫名其妙的键。
        if (text.Length > 0 && text.All(char.IsDigit))
            return false;

        return Enum.TryParse(text, ignoreCase: true, out key);
    }
}
