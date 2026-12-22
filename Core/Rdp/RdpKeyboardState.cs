using System.Runtime.InteropServices;

namespace TalosDesk.Rdp;

/// <summary>
/// 读本机三个锁键(CapsLock/NumLock/ScrollLock)的开关状态,用来在建连后
/// 给服务端补一条 FastPath 同步事件(MS-RDPBCGR 2.2.8.1.2.2)。
/// 只有 Windows 有现成的 GetKeyState;其他平台拿不到就回全 false,
/// 不为了这个指示灯状态去拖起整套 X11/Wayland 查询。
/// </summary>
public static class RdpKeyboardState
{
    public static (bool NumLock, bool CapsLock, bool ScrollLock) Read()
    {
        if (!OperatingSystem.IsWindows())
            return (false, false, false);

        try
        {
            // GetKeyState 返回的 bit0 是 toggle 状态(灯亮),和按住状态无关。
            return (Toggled(0x90), Toggled(0x14), Toggled(0x91));
        }
        catch
        {
            return (false, false, false);
        }
    }

    private static bool Toggled(int virtualKey) => (GetKeyState(virtualKey) & 0x0001) != 0;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);
}
