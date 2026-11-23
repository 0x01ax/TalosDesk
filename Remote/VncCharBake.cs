using System.Windows.Input;
using Windows.Win32;
using Windows.Win32.Foundation;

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
/// </summary>
internal static class VncCharBake
{
    /// <summary>只烘可打印键;方向/F/Enter 等仍走老的修饰键组合路径。</summary>
    internal static bool IsPrintable(Key key) => key switch
    {
        >= Key.A and <= Key.Z => true,
        >= Key.D0 and <= Key.D9 => true,
        Key.Space => true,
        Key.OemSemicolon or Key.OemPlus or Key.OemComma or Key.OemMinus
            or Key.OemPeriod or Key.OemQuestion or Key.OemTilde
            or Key.OemOpenBrackets or Key.OemPipe or Key.OemBackslash
            or Key.OemCloseBrackets or Key.OemQuotes => true,
        _ => false,
    };

    /// <summary>
    /// 给定 Shift/Caps 状态算这一击的字符。返回 0 表示翻不出来(死键、非 ASCII),
    /// 调用方退回老路径(发未移位 keysym + 修饰键)。
    /// </summary>
    internal static char ToChar(int vk, int scan, bool shift, bool caps)
    {
        var state = new byte[256];
        if (shift)
            state[0x10] = 0x80;
        if (caps)
            state[0x14] = 0x01;

        var buffer = new char[4];
        var hkl = PInvoke.GetKeyboardLayout(0);
        int written;
        unsafe
        {
            fixed (byte* pState = state)
            fixed (char* pBuf = buffer)
            {
                written = PInvoke.ToUnicodeEx((uint)vk, (uint)scan, pState, new PWSTR(pBuf), buffer.Length, 0, hkl);
                if (written < 0)
                {
                    // 死键:同参数再调一次清掉组合态,不然会粘到下一击上。
                    PInvoke.ToUnicodeEx((uint)vk, (uint)scan, pState, new PWSTR(pBuf), buffer.Length, 0, hkl);
                    return '\0';
                }
            }
        }

        return written == 1 && buffer[0] is >= ' ' and <= '~' ? buffer[0] : '\0';
    }
}
