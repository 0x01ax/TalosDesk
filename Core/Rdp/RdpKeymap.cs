namespace TalosDesk.Rdp;

/// <summary>
/// X11 keysym → PS/2 扫描码。
///
/// 窗格那一层给所有会话发的都是 keysym(VNC 的 KeyEvent 就吃这个),RDP 的
/// TS_KEYBOARD_EVENT 要的却是 PS/2 扫描码 —— 中间这一层换算只能按物理键位做,
/// 不能按字符做:同一个字符在不同键盘布局下落在不同的键上,服务端拿到扫描码后
/// 会自己按它的布局翻译。
///
/// 扩展键(方向键/Home 族/右 Ctrl、右 Alt/Win/菜单/小键盘 ÷)必须同时置 Extended 位,
/// 否则服务端会把 0x48 当成小键盘上、把 0x1D 当成左 Ctrl。
/// </summary>
internal static class RdpKeymap
{
    /// <summary>换算一个 keysym。返回 false 表示这个键没有对应的物理扫描码。</summary>
    public static bool TryMap(int keysym, out ushort scanCode, out bool extended) =>
        TryMap(keysym, out scanCode, out extended, out _);

    /// <summary>
    /// 换算一个 keysym,并区分 E0(Extended)与 E1(Extended1)两种前缀。
    /// 只有 Pause 走 E1:它和 NumLock 共享扫描码 0x45,单靠 Extended 表达不出 E1 前缀。
    /// </summary>
    public static bool TryMap(int keysym, out ushort scanCode, out bool extended, out bool extended1)
    {
        extended = false;
        extended1 = false;
        scanCode = 0;

        // 小写字母:a=0x1E … z=0x2C,PS/2 的字母区排列是乱的,只能查表。
        if (keysym is >= 0x61 and <= 0x7A)
        {
            scanCode = LetterScanCodes[keysym - 0x61];
            return true;
        }

        // 大写字母:有些入口(自定义键序列、直接给字符 keysym 的调用方)给的是 'A'~'Z',
        // 物理键位和小写是同一颗键,不能因为大小写丢键。
        if (keysym is >= 0x41 and <= 0x5A)
        {
            scanCode = LetterScanCodes[keysym - 0x41];
            return true;
        }

        // 主键盘数字:0 在右端(0x0B),1~9 从 0x02 起。
        if (keysym is >= 0x30 and <= 0x39)
        {
            scanCode = keysym == 0x30 ? (ushort)0x0B : (ushort)(0x02 + (keysym - 0x31));
            return true;
        }

        // 小键盘数字:KP_0=0xFFB0 … KP_9=0xFFB9,按 NumLock 打开时的数字排布。
        if (keysym is >= 0xFFB0 and <= 0xFFB9)
        {
            scanCode = NumPadScanCodes[keysym - 0xFFB0];
            return true;
        }

        // F1~F12:F11/F12 是 0x57/0x58,不是扩展键。
        if (keysym is >= 0xFFBE and <= 0xFFC9)
        {
            scanCode = FunctionScanCodes[keysym - 0xFFBE];
            return true;
        }

        switch (keysym)
        {
            case 0x20: scanCode = 0x39; return true;                       // space
            case 0xFF09: scanCode = 0x0F; return true;                     // Tab
            case 0xFF0D: scanCode = 0x1C; return true;                     // Return
            case 0xFF08: scanCode = 0x0E; return true;                     // BackSpace
            case 0xFF1B: scanCode = 0x01; return true;                     // Escape

            case 0xFF50: return ExtKey(0x47, ref scanCode, ref extended);       // Home
            case 0xFF57: return ExtKey(0x4F, ref scanCode, ref extended);       // End
            case 0xFF55: return ExtKey(0x49, ref scanCode, ref extended);       // PageUp
            case 0xFF56: return ExtKey(0x51, ref scanCode, ref extended);       // PageDown
            case 0xFF63: return ExtKey(0x52, ref scanCode, ref extended);       // Insert
            case 0xFF9F: return ExtKey(0x53, ref scanCode, ref extended);       // KP_Delete
            case 0xFFFF: return ExtKey(0x53, ref scanCode, ref extended);       // Delete(主键盘)
            // 小键盘导航键(NumLock 关时的方向/Home 族):全是扩展键,不带 Extended 会被当成小键盘数字。
            case 0xFF95: return ExtKey(0x47, ref scanCode, ref extended);       // KP_Home
            case 0xFF96: return ExtKey(0x4B, ref scanCode, ref extended);       // KP_Left
            case 0xFF97: return ExtKey(0x48, ref scanCode, ref extended);       // KP_Up
            case 0xFF98: return ExtKey(0x4D, ref scanCode, ref extended);       // KP_Right
            case 0xFF99: return ExtKey(0x50, ref scanCode, ref extended);       // KP_Down
            case 0xFF9A: return ExtKey(0x49, ref scanCode, ref extended);       // KP_Page_Up
            case 0xFF9B: return ExtKey(0x51, ref scanCode, ref extended);       // KP_Page_Down
            case 0xFF9C: return ExtKey(0x4F, ref scanCode, ref extended);       // KP_End
            case 0xFF9D: return ExtKey(0x4C, ref scanCode, ref extended);       // KP_Begin
            case 0xFF9E: return ExtKey(0x52, ref scanCode, ref extended);       // KP_Insert
            case 0xFF8D: return ExtKey(0x1C, ref scanCode, ref extended);       // KP_Enter
            case 0xFF51: return ExtKey(0x4B, ref scanCode, ref extended);       // Left
            case 0xFF52: return ExtKey(0x48, ref scanCode, ref extended);       // Up
            case 0xFF53: return ExtKey(0x4D, ref scanCode, ref extended);       // Right
            case 0xFF54: return ExtKey(0x50, ref scanCode, ref extended);       // Down

            case 0xFFE1: scanCode = 0x2A; return true;                     // Shift_L
            case 0xFFE2: scanCode = 0x36; return true;                     // Shift_R
            case 0xFFE3: scanCode = 0x1D; return true;                     // Control_L
            case 0xFFE4: return ExtKey(0x1D, ref scanCode, ref extended);       // Control_R
            case 0xFFE9: scanCode = 0x38; return true;                     // Alt_L
            case 0xFFEA: return ExtKey(0x38, ref scanCode, ref extended);       // Alt_R
            case 0xFFEB: return ExtKey(0x5B, ref scanCode, ref extended);       // Super_L(Win)
            case 0xFFEC: return ExtKey(0x5C, ref scanCode, ref extended);       // Super_R
            case 0xFFE5: scanCode = 0x3A; return true;                     // CapsLock
            case 0xFF7F: return ExtKey(0x45, ref scanCode, ref extended);       // NumLock
            case 0xFF14: scanCode = 0x46; return true;                     // ScrollLock
            case 0xFF67: return ExtKey(0x5D, ref scanCode, ref extended);       // Menu(应用键)
            case 0xFF61: return ExtKey(0x37, ref scanCode, ref extended);       // Print(截屏)

            // 主键盘右半边的符号区。
            case 0x3B: scanCode = 0x27; return true;                       // ;
            case 0x3D: scanCode = 0x0D; return true;                       // =
            case 0x2C: scanCode = 0x33; return true;                       // ,
            case 0x2D: scanCode = 0x0C; return true;                       // -
            case 0x2E: scanCode = 0x34; return true;                       // .
            case 0x2F: scanCode = 0x35; return true;                       // /
            case 0x60: scanCode = 0x29; return true;                       // `
            case 0x5B: scanCode = 0x1A; return true;                       // [
            case 0x5C: scanCode = 0x2B; return true;                       // \
            case 0x5D: scanCode = 0x1B; return true;                       // ]
            case 0x27: scanCode = 0x28; return true;                       // '

            // 小键盘运算符。÷ 是扩展键,其余不是。
            case 0xFFAE: scanCode = 0x53; return true;                     // KP_Decimal
            case 0xFFAB: scanCode = 0x4E; return true;                     // KP_Add
            case 0xFFAD: scanCode = 0x4A; return true;                     // KP_Subtract
            case 0xFFAA: scanCode = 0x37; return true;                     // KP_Multiply
            case 0xFFAF: return ExtKey(0x35, ref scanCode, ref extended);       // KP_Divide

            // Pause:PS/2 上是 E1 1D 45,线上把码值写 0x45 并置 Extended1 位,
            // 服务端据此还原 E1 前缀(不带 Extended1 的 0x45 是 NumLock)。
            case 0xFF13: scanCode = 0x45; extended1 = true; return true;

            default: return false;
        }
    }

    /// <summary>扩展键:码值照填,另置 Extended 位。</summary>
    private static bool ExtKey(ushort code, ref ushort scanCode, ref bool extended)
    {
        scanCode = code;
        extended = true;
        return true;
    }

    private static readonly ushort[] LetterScanCodes =
    [
        0x1E, 0x30, 0x2E, 0x20, 0x12, 0x21, 0x22, 0x23, 0x17, 0x24, 0x25, 0x26, 0x32,
        0x31, 0x18, 0x19, 0x10, 0x13, 0x1F, 0x14, 0x16, 0x2F, 0x11, 0x2D, 0x15, 0x2C,
    ];

    private static readonly ushort[] NumPadScanCodes =
    [
        0x52, 0x4F, 0x50, 0x51, 0x4B, 0x4C, 0x4D, 0x47, 0x48, 0x49,
    ];

    private static readonly ushort[] FunctionScanCodes =
    [
        0x3B, 0x3C, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x42, 0x43, 0x44, 0x57, 0x58,
    ];
}
