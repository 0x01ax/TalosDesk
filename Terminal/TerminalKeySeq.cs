using System.Windows.Input;

namespace TalosDesk.Terminal;

/// <summary>
/// 按键 → 终端序列的编码器。从 TerminalControl.OnKeyDown 里抽出来单放,
/// 一是 OnKeyDown 里 WPF 修饰键判断和序列表混在一起没法测,二是 vim 这类
/// 全屏 TUI 对序列的要求比 shell 严得多,表得单独维护、单独写测试。
///
/// 序列口径跟 xterm 对齐:光标键带修饰走 CSI 1;mod,X 形式;F1-F4 走 SS3;
/// F5-F12 走 CSI 数字~;Alt+字符走 ESC 前缀(meta);Ctrl+字母走控制字符。
/// </summary>
internal static class TerminalKeySeq
{
    /// <summary>
    /// 把一次按键编成要发往远端的序列。返回 null 表示编码器不管这个键
    /// (普通可打印字符走 TextInput 那条路)。
    /// </summary>
    /// <param name="appCursor">DECCKM(?1h)。置真时光标键发 SS3(ESC O X),vim 靠它认方向键。</param>
    internal static string? Encode(Key key, bool ctrl, bool shift, bool alt, bool appCursor)
    {
        // AltGr 在一些布局上是 Ctrl+Alt,得留给 TextInput 出字符,不能当 meta 吃掉。
        var meta = alt && !ctrl;

        // 字母/数字不是 xterm 的 modified 键:Alt+字母是 meta(ESC 前缀),
        // Ctrl+字母是控制字符 —— 都不能落进 CSI 1;mod 那张表里。
        var isLetterOrDigit = key is (>= Key.A and <= Key.Z) or (>= Key.D0 and <= Key.D9);

        var mod = 0;
        if (shift) mod |= 1;
        if (alt) mod |= 2;
        if (ctrl) mod |= 4;

        // 带修饰的光标键/编辑键:xterm 的 modified 序列,mod = 1 + 修饰位。
        // vim 里 Ctrl+Left 跳词、Shift+End 选区都靠这套;不带修饰时保持普通序列。
        if (mod != 0 && !isLetterOrDigit)
        {
            var m = mod + 1;
            var modified = key switch
            {
                Key.Up => $"\x1b[1;{m}A",
                Key.Down => $"\x1b[1;{m}B",
                Key.Right => $"\x1b[1;{m}C",
                Key.Left => $"\x1b[1;{m}D",
                Key.Home => $"\x1b[1;{m}H",
                Key.End => $"\x1b[1;{m}F",
                Key.Insert => $"\x1b[2;{m}~",
                Key.Delete => $"\x1b[3;{m}~",
                Key.PageUp => $"\x1b[5;{m}~",
                Key.PageDown => $"\x1b[6;{m}~",
                Key.F1 => $"\x1b[1;{m}P",
                Key.F2 => $"\x1b[1;{m}Q",
                Key.F3 => $"\x1b[1;{m}R",
                Key.F4 => $"\x1b[1;{m}S",
                Key.F5 => $"\x1b[15;{m}~",
                Key.F6 => $"\x1b[17;{m}~",
                Key.F7 => $"\x1b[18;{m}~",
                Key.F8 => $"\x1b[19;{m}~",
                Key.F9 => $"\x1b[20;{m}~",
                Key.F10 => $"\x1b[21;{m}~",
                Key.F11 => $"\x1b[23;{m}~",
                Key.F12 => $"\x1b[24;{m}~",
                _ => null,
            };
            if (modified is not null)
                return modified;
        }

        // 不带修饰的功能键/编辑键/光标键。
        var plain = key switch
        {
            Key.Enter => "\r",
            Key.Back => "\x7f",
            Key.Tab when shift => "\x1b[Z", // 反向 Tab:vim 里 Shift+Tab 跳上一个补全
            Key.Tab => "\t",
            Key.Escape => "\x1b",
            Key.Up => appCursor ? "\x1bOA" : "\x1b[A",
            Key.Down => appCursor ? "\x1bOB" : "\x1b[B",
            Key.Right => appCursor ? "\x1bOC" : "\x1b[C",
            Key.Left => appCursor ? "\x1bOD" : "\x1b[D",
            Key.Home => "\x1b[H",
            Key.End => "\x1b[F",
            Key.Insert => "\x1b[2~",
            Key.Delete => "\x1b[3~",
            Key.PageUp => "\x1b[5~",
            Key.PageDown => "\x1b[6~",
            Key.F1 => "\x1bOP",
            Key.F2 => "\x1bOQ",
            Key.F3 => "\x1bOR",
            Key.F4 => "\x1bOS",
            Key.F5 => "\x1b[15~",
            Key.F6 => "\x1b[17~",
            Key.F7 => "\x1b[18~",
            Key.F8 => "\x1b[19~",
            Key.F9 => "\x1b[20~",
            Key.F10 => "\x1b[21~",
            Key.F11 => "\x1b[23~",
            Key.F12 => "\x1b[24~",
            _ => null,
        };
        if (plain is not null)
            return plain;

        // Ctrl+字母 → 控制字符。vim 的 Ctrl+W/Ctrl+D/Ctrl+R/Ctrl+O 全在这,
        // 以前只硬编码了 D/Z,其余 Ctrl 组合一个都发不出去 —— 「vim 不好用」的另一半原因。
        // 公式天然覆盖 Ctrl+I=Tab、Ctrl+M=回车、Ctrl+H=退格、Ctrl+J=换行。
        // Shift 位不算(Ctrl+Shift+字母在终端里就是那个控制字符,大写没有意义)。
        var modNoShift = mod & ~1;
        if (modNoShift == 4 && key >= Key.A && key <= Key.Z)
            return new string((char)(key - Key.A + 1), 1);

        // Alt+字母/数字 → ESC 前缀(meta)。vim 的 Alt 映射和 readline 的 Alt+F 跳词靠它。
        if (meta && key >= Key.A && key <= Key.Z)
            return "\x1b" + (shift ? (char)('A' + (key - Key.A)) : (char)('a' + (key - Key.A)));
        if (meta && key >= Key.D0 && key <= Key.D9)
            return "\x1b" + (char)('0' + (key - Key.D0));

        return null;
    }
}
