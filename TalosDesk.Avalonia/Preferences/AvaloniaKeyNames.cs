using Avalonia.Input;

namespace TalosDesk;

/// <summary>
/// 键位文本 -> Avalonia <see cref="Key"/> 的解析。
///
/// 【★ 为什么要自己解析,不能直接 Enum.Parse】与 WPF 的 KeyNames 同理:
/// Avalonia 的 Key 成员名也是 "D1" / "OemComma",没有裸的 "1" / ",";
/// 而 Enum.TryParse&lt;Key&gt;("3") 会按数值解析成某个莫名其妙的键。
/// 所以数字和标点必须先查白名单,查不到直接失败。
/// </summary>
public static class AvaloniaKeyNames
{
    /// <summary>用户会写的键名 -> Avalonia 的 Key。</summary>
    private static readonly Dictionary<string, Key> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0"] = Key.D0, ["1"] = Key.D1, ["2"] = Key.D2, ["3"] = Key.D3,
        ["4"] = Key.D4, ["5"] = Key.D5, ["6"] = Key.D6, ["7"] = Key.D7,
        ["8"] = Key.D8, ["9"] = Key.D9,

        ["."] = Key.OemPeriod,
        [","] = Key.OemComma,
        ["/"] = Key.OemQuestion,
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

        // 先查白名单。数字和标点只能走这条路。
        if (Aliases.TryGetValue(text, out key))
            return true;

        // 纯数字但不在白名单里(比如 "13"):拒绝,不让 Enum 按数值解析。
        if (text.Length > 0 && text.All(char.IsDigit))
            return false;

        return Enum.TryParse(text, ignoreCase: true, out key) && key != Key.None;
    }
}
