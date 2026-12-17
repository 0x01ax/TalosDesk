using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace TalosDesk.Theming;

/// <summary>
/// 窗口毛玻璃材质:Win10 1803+ 的 acrylic 模糊 + Win11 圆角 + 深色标题栏。
/// 颜色由主题调色板给:窗口底色带透明度,模糊后的桌面从底下透上来。
/// 高对比主题不启用模糊,保持纯色底保证可读性;系统不支持时静默回落。
/// </summary>
internal static class WindowGlass
{
    private const int WcaAccentPolicy = 19;
    private const int AccentDisabled = 0;
    private const int AccentEnableAcrylicBlurBehind = 4;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;
    private const int DwmwaWindowCornerPreference = 33;
    private const int CornerRound = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Apply(Window window, ThemePalette palette)
    {
        if (window is null)
            return;

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            var dark = palette.Id != "light";
            var flag = dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref flag, sizeof(int)) != 0)
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref flag, sizeof(int));

            var round = CornerRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));

            SetAccent(hwnd, palette.Id != "contrast", palette);
        }
        catch
        {
            // 材质只是观感,拿不到就保持普通窗口,不影响功能。
        }
    }

    private static void SetAccent(IntPtr hwnd, bool glass, ThemePalette palette)
    {
        var baseColor = palette.ColorOf("BgBrush") ?? Color.FromRgb(0x12, 0x14, 0x19);
        // DWM 的 GradientColor 是 AABBGGRR;给一层半透底色压住模糊,免得彩色壁纸把文字冲花。
        ApplyAccent(hwnd, glass, baseColor, 0x99);
    }

    /// <summary>给一个顶层窗口挂 acrylic 背景(颜色由主题给)。</summary>
    private static void ApplyAccent(IntPtr hwnd, bool glass, Color color, byte alpha)
    {
        var policy = new AccentPolicy { AccentState = AccentDisabled };
        if (glass)
        {
            policy.AccentState = AccentEnableAcrylicBlurBehind;
            policy.AccentFlags = 2;
            policy.GradientColor = ((uint)alpha << 24)
                | ((uint)color.B << 16)
                | ((uint)color.G << 8)
                | color.R;
        }

        var size = Marshal.SizeOf<AccentPolicy>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WcaAccentPolicy,
                Data = ptr,
                SizeOfData = size,
            };
            _ = SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
