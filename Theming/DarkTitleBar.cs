using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TalosDesk.Theming;

/// <summary>
/// 让窗口标题栏跟随深色主题。
/// 走的是 DWM 的 DWMWA_USE_IMMERSIVE_DARK_MODE:Win10 2004 之前属性号是 19,之后是 20。
/// 系统不支持就保持默认,不影响功能 —— 只是标题栏会白一条。
/// </summary>
internal static class DarkTitleBar
{
    private const int AttributeDarkMode = 20;
    private const int AttributeDarkModeLegacy = 19;

    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var enabled = 1;
        if (DwmSetWindowAttribute(hwnd, AttributeDarkMode, ref enabled, sizeof(int)) != 0)
            _ = DwmSetWindowAttribute(hwnd, AttributeDarkModeLegacy, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
