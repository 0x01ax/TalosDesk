using System.Windows.Input;

namespace TalosDesk.Remote;

/// <summary>
/// WPF 的键 → X11 keysym。VNC 的 KeyEvent 要的是 keysym,不是虚拟键码。
///
/// 这里发的是「没按 Shift 时的那个符号」:Shift 本身会作为独立按键先发给服务端,
/// 由服务端根据修饰键状态决定最终字符 —— 这才是 VNC 客户端的标准做法,
/// 直接按当前 Shift 状态换符号反而会在服务端重复大写。
/// </summary>
internal static class KeyMap
{
    /// <summary>返回 0 表示这个键没有对应 keysym,调用方跳过。</summary>
    public static int ToKeysym(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
            return 0x61 + ((int)key - (int)Key.A);

        if (key is >= Key.D0 and <= Key.D9)
            return 0x30 + ((int)key - (int)Key.D0);

        if (key is >= Key.NumPad0 and <= Key.NumPad9)
            return 0xFFB0 + ((int)key - (int)Key.NumPad0);

        if (key is >= Key.F1 and <= Key.F12)
            return 0xFFBE + ((int)key - (int)Key.F1);

        return key switch
        {
            Key.Space => 0x20,
            Key.Tab => 0xFF09,
            Key.Enter => 0xFF0D,
            Key.Back => 0xFF08,
            Key.Escape => 0xFF1B,
            // 主键盘 Delete = XK_Delete(0xFFFF)。0xFF9F 是小键盘那个,
            // VNC 服务端做 SAS/快捷键判定只认主键盘键码。
            Key.Delete => 0xFFFF,
            Key.Insert => 0xFF63,
            Key.Home => 0xFF50,
            Key.End => 0xFF57,
            Key.PageUp => 0xFF55,
            Key.PageDown => 0xFF56,
            Key.Left => 0xFF51,
            Key.Up => 0xFF52,
            Key.Right => 0xFF53,
            Key.Down => 0xFF54,
            Key.LeftShift => 0xFFE1,
            Key.RightShift => 0xFFE2,
            Key.LeftCtrl => 0xFFE3,
            Key.RightCtrl => 0xFFE4,
            Key.LeftAlt => 0xFFE9,
            Key.RightAlt => 0xFFEA,
            Key.LWin => 0xFFEB,
            Key.RWin => 0xFFEC,
            Key.CapsLock => 0xFFE5,
            Key.NumLock => 0xFF7F,
            Key.Scroll => 0xFF14,
            Key.Apps => 0xFF67,
            Key.PrintScreen => 0xFF61,
            Key.Pause => 0xFF13,
            Key.OemSemicolon => 0x3B,   // ;
            Key.OemPlus => 0x3D,        // =
            Key.OemComma => 0x2C,       // ,
            Key.OemMinus => 0x2D,       // -
            Key.OemPeriod => 0x2E,      // .
            Key.OemQuestion => 0x2F,    // /
            Key.OemTilde => 0x60,       // `
            Key.OemOpenBrackets => 0x5B,// [
            Key.OemPipe => 0x5C,        // | (US 键盘 \ 键的 shift 态;WPF 里和 OemBackslash 是两个枚举)
            Key.OemBackslash => 0x5C,   // \ (欧版 102 键 \ <> 键;扫描码同为 0x2B/0x56,由服务端布局翻译)
            Key.OemCloseBrackets => 0x5D,// ]
            Key.OemQuotes => 0x27,      // '
            Key.Decimal => 0xFFAE,
            Key.Add => 0xFFAB,
            Key.Subtract => 0xFFAD,
            Key.Multiply => 0xFFAA,
            Key.Divide => 0xFFAF,
            _ => 0,
        };
    }

    /// <summary>
    /// 单个字符 → keysym(注入文本用)。
    ///
    /// 可打印 ASCII / Latin-1 的 keysym 和码点同值,直接用;其余走 X11 的
    /// Unicode keysym(0x01000000 | 码点)—— 中文、表情这类没有物理键位的字符
    /// 在 VNC 里只能这样送,服务端会把它映射到对应字符。
    /// 控制字符返回 0:它们该走键位通道(Enter/Tab),不能当文本再发一遍。
    /// </summary>
    public static int FromChar(int codepoint)
    {
        if (codepoint < 0x20 || codepoint is >= 0x7F and <= 0x9F)
            return 0;
        return codepoint <= 0xFF ? codepoint : 0x01000000 | codepoint;
    }
}
