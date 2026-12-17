using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace TalosDesk.Theming;

/// <summary>
/// 代码构筑的控件按资源键取当前主题画刷快照(WPF 的 DynamicResource 在 Avalonia
/// 代码里没有等价的一行写法,这里取当前主题值;换主题后由宿主再调一次刷新)。
/// </summary>
public static class ThemeLookup
{
    public static IBrush Brush(string key)
    {
        if (Application.Current is { } app
            && app.TryFindResource(key, out var value)
            && value is IBrush brush)
            return brush;

        return Brushes.Transparent;
    }

    /// <summary>
    /// 构造期(控件还没挂进可视树)取图标几何:此时 Control.FindResource 找不到应用级资源,
    /// 会返回 UnsetValue 而不是空几何,直接强转会崩。统一从这里查 Application 资源。
    /// </summary>
    public static Geometry? IconGeometry(string key)
    {
        if (Application.Current is { } app
            && app.TryFindResource(key, out var value)
            && value is Geometry geometry)
            return geometry;

        return null;
    }

    /// <summary>取当前主题的字体族(如 MonoFont);找不到回系统默认。</summary>
    public static FontFamily Font(string key)
    {
        if (Application.Current is { } app
            && app.TryFindResource(key, out var value)
            && value is FontFamily family)
            return family;

        return FontFamily.Default;
    }
}
