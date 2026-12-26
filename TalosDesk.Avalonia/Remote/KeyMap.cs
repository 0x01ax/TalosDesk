using Avalonia.Input;

namespace TalosDesk.Remote;

/// <summary>
/// Avalonia 的键 → X11 keysym。VNC 的 KeyEvent 要的是 keysym,不是虚拟键码。
///
/// 这里发的是「没按 Shift 时的那个符号」:Shift 本身会作为独立按键先发给服务端,
/// 由服务端根据修饰键状态决定最终字符 —— 这才是 VNC 客户端的标准做法,
/// 直接按当前 Shift 状态换符号反而会在服务端重复大写。
///
/// 【两个入口】Avalonia 的按键事件给的是 <see cref="Key"/>;低层键盘钩子
/// (见 KeyboardGrab)给的是虚拟键码,走 <see cref="FromVirtualKey"/>。
/// 两条路翻出来的 keysym 必须一致,不然钩子活着和钩子失效时按键表现会不一样。
/// </summary>
internal static class KeyMap
{
    /// <summary>保留框架提供的物理 Enter 身份,与低层钩子 E0 映射一致。</summary>
    public static int ToKeysym(KeyEventArgs e) => e.PhysicalKey == PhysicalKey.NumPadEnter
        ? 0xFF8D : ToKeysym(e.Key);

    /// <summary>返回 0 表示这个键没有对应 keysym,调用方跳过。</summary>
    public static int ToKeysym(Key key)
    {
        // 【不按枚举数值做区间判断】Avalonia 的 Key 数值布局不作保证(WPF 那套
        // A..Z / D0..D9 连续的口径在这里不成立),字母、数字、小键盘、F 键
        // 一律按成员名认 —— 这样即使将来重排枚举也不会错位。
        var name = key.ToString();
        if (name.Length == 1)
        {
            if (name[0] is >= 'A' and <= 'Z')
                return 0x61 + (name[0] - 'A');
        }
        else if (name.Length == 2 && name[0] == 'D' && char.IsAsciiDigit(name[1]))
        {
            return 0x30 + (name[1] - '0');
        }
        else if (name.StartsWith("NumPad", StringComparison.Ordinal)
                 && int.TryParse(name.AsSpan(6), out var pad) && pad is >= 0 and <= 9)
        {
            return 0xFFB0 + pad;
        }
        else if (name.Length <= 3 && name[0] == 'F'
                 && int.TryParse(name.AsSpan(1), out var fn) && fn is >= 1 and <= 12)
        {
            return 0xFFBE + fn - 1;
        }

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
            Key.OemPipe => 0x5C,        // | (US 键盘 \ 键的 shift 态)
            Key.OemBackslash => 0x5C,   // \ (欧版 102 键 \ <> 键)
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
    /// 虚拟键码 → keysym(低层键盘钩子的入口)。
    ///
    /// 修饰键在这里直接是左右区分的物理码(0xA0-0xA5、0x5B/0x5C),
    /// 不是注入/UIA 才用的通用码(0x10/0x11/0x12)—— 只认通用码的话
    /// 远端永远只收到「左 Ctrl」。
    /// </summary>
    public static int FromVirtualKey(int vk)
    {
        if (vk is >= 0x41 and <= 0x5A)
            return 0x61 + (vk - 0x41);
        if (vk is >= 0x30 and <= 0x39)
            return 0x30 + (vk - 0x30);
        if (vk is >= 0x60 and <= 0x69)
            return 0xFFB0 + (vk - 0x60);
        if (vk is >= 0x70 and <= 0x7B)
            return 0xFFBE + (vk - 0x70);

        return vk switch
        {
            0x20 => 0x20,
            0x09 => 0xFF09,
            0x0D => 0xFF0D,
            0x08 => 0xFF08,
            0x1B => 0xFF1B,
            0x2E => 0xFFFF,
            0x2D => 0xFF63,
            0x24 => 0xFF50,
            0x23 => 0xFF57,
            0x21 => 0xFF55,
            0x22 => 0xFF56,
            0x25 => 0xFF51,
            0x26 => 0xFF52,
            0x27 => 0xFF53,
            0x28 => 0xFF54,
            0xA0 => 0xFFE1,
            0xA1 => 0xFFE2,
            0xA2 => 0xFFE3,
            0xA3 => 0xFFE4,
            0xA4 => 0xFFE9,
            0xA5 => 0xFFEA,
            0x5B => 0xFFEB,
            0x5C => 0xFFEC,
            0x14 => 0xFFE5,
            0x90 => 0xFF7F,
            0x91 => 0xFF14,
            0x5D => 0xFF67,
            0x2C => 0xFF61,
            0x13 => 0xFF13,
            0xBA => 0x3B,
            0xBB => 0x3D,
            0xBC => 0x2C,
            0xBD => 0x2D,
            0xBE => 0x2E,
            0xBF => 0x2F,
            0xC0 => 0x60,
            0xDB => 0x5B,
            0xDC => 0x5C,
            0xDD => 0x5D,
            0xDE => 0x27,
            0xE2 => 0x5C,
            0x6E => 0xFFAE,
            0x6B => 0xFFAB,
            0x6D => 0xFFAD,
            0x6A => 0xFFAA,
            0x6F => 0xFFAF,
            // 通用修饰码(注入/UIA 才有):扫描码/扩展位分左右由调用方给,
            // 这里按左边的 keysym 兜底,反正钩子迟早能拿到物理码。
            0x10 => 0xFFE1,
            0x11 => 0xFFE3,
            0x12 => 0xFFE9,
            _ => 0,
        };
    }

    /// <summary>框架兜底恢复虚拟键身份,使 VNC 烘进的两边沿仍走同一状态机。</summary>
    internal static int ToVirtualKey(int keysym)
    {
        if (keysym == 0xFF8D)
            return 0x0D;
        for (var vk = 1; vk <= 0xFE; vk++)
            if (FromVirtualKey(vk) == keysym)
                return vk;
        return 0;
    }

    /// <summary>
    /// 单个字符 → keysym(注入文本用)。
    ///
    /// 可打印 ASCII / Latin-1 的 keysym 和码点同值,直接用;其余走 X11 的
    /// Unicode keysym(0x01000000 | 码点)—— 中文、表情这类没有物理键位的字符
    /// 在 VNC 里只能这样送,服务端会把它映射到对应字符。
    /// 控制字符返回 0:它们该走键位通道(Enter/Tab),不能当文本再发一遍。
    /// </summary>
    public static int FromChar(int codepoint) => UnicodeKeysym.FromChar(codepoint);
}
