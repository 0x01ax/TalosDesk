using System.Runtime.InteropServices;

namespace TalosDesk.Remote;

/// <summary>
/// VNC 的字符烘进:本端算好这一击的最终字符,直接变成 keysym。
///
/// 【为什么】Shift/CapsLock 的线路时序是对的,但远端(输入法、服务端键处理)
/// 会吞修饰键状态:Shift+字母出不来大写、CapsLock 也点不亮。而小写是好的 ——
/// 那就让大写和小写一样不依赖远端状态:大小写烘进字符 keysym,
/// 可打印键不再把 Shift/CapsLock 发给远端。
///
/// 布局跟本地走(ToUnicodeEx 用当前线程键盘布局),用户所见即所得。
/// RDP 走扫描码,远端自己算字符,不需要这一路。
///
/// 【入参是虚拟键码而不是 Avalonia 的 Key】这条路的调用方是低层键盘钩子,
/// 它手里只有 vk/scan;Avalonia 的 Key 在钩子活着时根本收不到。
/// </summary>
internal static class VncCharBake
{
    /// <summary>只烘可打印键;方向/F/Enter 等仍走老的修饰键组合路径。</summary>
    internal static bool IsPrintable(int vk) => vk switch
    {
        >= 0x41 and <= 0x5A => true,   // A-Z
        >= 0x30 and <= 0x39 => true,   // 0-9
        0x20 => true,                  // Space
        0xBA or 0xBB or 0xBC or 0xBD or 0xBE or 0xBF // ; = , - . /
            or 0xC0 or 0xDB or 0xDC or 0xDD or 0xDE or 0xE2 // ` [ \ ] ' 及欧版 102 键
            => true,
        _ => false,
    };

    /// <summary>
    /// 给定 Shift/Caps 状态算这一击的字符。返回 0 表示翻不出来(死键、非 ASCII),
    /// 调用方退回老路径(发未移位 keysym + 修饰键)。
    /// </summary>
    internal static char ToChar(int vk, int scan, bool shift, bool caps)
    {
        // 非 Windows 的框架路径直接使用 keysym;显式虚拟键调用按 US 布局转换。
        if (!OperatingSystem.IsWindows())
            return ToUsChar(vk, shift, caps);

        var state = new byte[256];
        if (shift)
            state[0x10] = 0x80;
        if (caps)
            state[0x14] = 0x01;

        var buffer = new char[4];
        try
        {
            var hkl = GetKeyboardLayout(0);
            var written = ToUnicodeEx((uint)vk, (uint)scan, state, buffer, buffer.Length, 0, hkl);
            if (written < 0)
            {
                // 死键:同参数再调一次清掉组合态,不然会粘到下一击上。
                ToUnicodeEx((uint)vk, (uint)scan, state, buffer, buffer.Length, 0, hkl);
                return '\0';
            }

            return written == 1 && buffer[0] is >= ' ' and <= '~' ? buffer[0] : '\0';
        }
        catch (Exception ex)
        {
            // 没有键盘布局/被沙箱挡住:退回老路径,不让一击键把整个窗格搞崩。
            AppLog.Write($"VNC 字符烘进失败(vk={vk} scan={scan}): {ex.Message}");
            return '\0';
        }
    }

    internal static char ToUsChar(int vk, bool shift, bool caps)
    {
        if (vk is >= 0x41 and <= 0x5A)
            return (char)(vk + (shift ^ caps ? 0 : 32));
        if (vk is >= 0x30 and <= 0x39)
            return shift ? ")!@#$%^&*("[vk - 0x30] : (char)vk;
        var pair = vk switch
        {
            0x20 => "  ", 0xBA => ";:", 0xBB => "=+", 0xBC => ",<",
            0xBD => "-_", 0xBE => ".>", 0xBF => "/?", 0xC0 => "`~",
            0xDB => "[{", 0xDC or 0xE2 => "\\|", 0xDD => "]}", 0xDE => "'\"",
            _ => "",
        };
        return pair.Length == 0 ? '\0' : pair[shift ? 1 : 0];
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint wVirtKey, uint wScanCode, byte[] lpKeyState,
        [Out] char[] pwszBuff, int cchBuff, uint wFlags, IntPtr dwhkl);
}
