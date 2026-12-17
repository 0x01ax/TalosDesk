using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;

namespace TalosDesk.Theming;

/// <summary>
/// 把当前主题写进 <c>Application.Current.Resources</c>。
///
/// 样式全部用 <c>{DynamicResource 键}</c>,换主题只需替换资源项,
/// 所有窗口与控件即时更新。方案级样式差异(圆角/字距/描边高光)靠给顶层窗口
/// 挂 <c>scheme-*</c> class,由 Theme.axaml 末尾的 <c>Window.scheme-xxx</c> 规则覆盖。
/// </summary>
public static class ThemeController
{
    private static ThemePalette? _current;

    /// <summary>当前生效的主题;尚未应用时为 null。</summary>
    public static ThemePalette? Current => _current;

    /// <summary>应用一套配色。</summary>
    public static void Apply(ThemePalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        _current = palette;

        var app = Application.Current;
        if (app is not null)
        {
            // 基础控件主题(Semi.Avalonia)跟随我们的配色切换明暗变体。
            app.RequestedThemeVariant = palette.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
            palette.ApplyTo(app.Resources);

            // 已打开的窗口全部重新挂方案 class(设置窗即时换主题也靠这一步)。
            if (app.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                foreach (var window in desktop.Windows)
                    Decorate(window);
            }
        }
    }

    /// <summary>给一个顶层窗口挂当前主题的方案 class(先移除旧的 scheme-*)。</summary>
    public static void Decorate(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        foreach (var palette in ThemePalette.All)
            window.Classes.Remove(palette.SchemeClass);

        if (_current is not null)
            window.Classes.Add(_current.SchemeClass);
    }
}
