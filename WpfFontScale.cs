using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace TalosDesk;

/// <summary>
/// WPF 壳的界面字号全局缩放,和 Avalonia 壳的 TalosDesk.Theming.UiFontScale 同一套口径:
/// 界面里写死的字号按 <c>UiFontSize / 11</c> 等比缩放,默认 11.5 让偏小的字整体大一点。
///
/// 【★ 只在控件自己声明了字号时才记】
/// 和 Avalonia 那边的 GetBaseValue 一个意思:用 <see cref="DependencyPropertyHelper.GetValueSource"/>
/// 判断声明来源,只有 Style / Local 这类自己写的值才记基准;Default / Inherited(从父级继承来的)
/// 一律跳过,交给父级带动 —— 否则会把父子继承关系割断,还会出现二次缩放。
///
/// 【★ 终端不受这里管】终端字号走 <see cref="AppPreferences.TerminalFontSize"/>,
/// 设置页的字体预览给 <see cref="IgnoreTag"/> 跳过缩放。
/// </summary>
public static class WpfFontScale
{
    /// <summary>界面字号基准,与 AppPreferences.UiFontSize 的出厂值同一口径。</summary>
    public const double BaseFontSize = 11;

    /// <summary>默认界面字号:比旧基准大 0.5,偏小的标签跟着略放大。</summary>
    public const double DefaultFontSize = 11.5;

    /// <summary>控件 Tag 等于它就不参与缩放(字号由别处控制,比如终端字体预览)。</summary>
    public const string IgnoreTag = "noUiScale";

    private static readonly ConditionalWeakTable<FrameworkElement, FontBase> Bases = new();
    private static readonly ConditionalWeakTable<Window, object> Attached = new();
    private static readonly List<WeakReference<FrameworkElement>> Tracked = new();
    private static double _fontSize = DefaultFontSize;
    private static bool _installed;

    private sealed class FontBase
    {
        public double Size;
    }

    /// <summary>当前生效的界面字号基准。</summary>
    public static double FontSize => _fontSize;

    /// <summary>
    /// 装全局钩子;进程里只装一次。
    /// 【为什么不用 FrameworkElement 的 Loaded 类处理器】WPF 的 Loaded 直接事件对
    /// 派生类的类处理器继承很不稳定(实测只抓到 Window 本身);改成在每个 Window
    /// Loaded 时扫一遍视觉树,再用 LayoutUpdated 补扫后来动态加进来的控件。
    /// </summary>
    public static void Install()
    {
        if (_installed)
            return;
        _installed = true;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window)
                    Attach(window);
            }));
    }

    /// <summary>给一个窗口挂上扫描;重复调只挂一次。</summary>
    public static void Attach(Window window)
    {
        if (!Attached.TryAdd(window, new object()))
            return;
        window.Loaded += (_, _) => Scan(window);
        window.LayoutUpdated += (_, _) => Scan(window);
        if (window.IsLoaded)
            Scan(window);
    }

    /// <summary>改界面字号并立刻应用到已经见过的控件上。</summary>
    public static void Apply(double fontSize)
    {
        if (double.IsNaN(fontSize))
            fontSize = DefaultFontSize;
        _fontSize = Math.Clamp(fontSize, 9, 18);
        var scale = _fontSize / BaseFontSize;

        for (var i = Tracked.Count - 1; i >= 0; i--)
        {
            if (!Tracked[i].TryGetTarget(out var element))
            {
                Tracked.RemoveAt(i);
                continue;
            }

            if (Bases.TryGetValue(element, out var fontBase))
                element.SetValue(TextElement.FontSizeProperty, fontBase.Size * scale);
        }
    }

    private static void Scan(DependencyObject root)
    {
        if (root is FrameworkElement element)
            Track(element);

        if (root is Visual || root is Visual3D)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
                Scan(VisualTreeHelper.GetChild(root, i));
            return;
        }

        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dependency)
                Scan(dependency);
        }
    }

    private static void Track(FrameworkElement element)
    {
        if (string.Equals(element.Tag as string, IgnoreTag, StringComparison.Ordinal))
            return;

        // 同一个控件被摘下再挂回来时只认第一次记下的基准,免得缩放滚雪球。
        if (Bases.TryGetValue(element, out _))
            return;

        var source = DependencyPropertyHelper.GetValueSource(element, TextElement.FontSizeProperty);
        // 只跳过继承来的值(跟着父级缩放自然就变);自己声明的(Local/Style)和根上的默认字号都记基准。
        if (source.BaseValueSource is BaseValueSource.Inherited or BaseValueSource.Unknown)
            return;

        if (element.GetValue(TextElement.FontSizeProperty) is not double size
            || double.IsNaN(size) || size <= 0)
            return;

        Bases.Add(element, new FontBase { Size = size });
        Tracked.Add(new WeakReference<FrameworkElement>(element));
        element.SetValue(TextElement.FontSizeProperty, size * (_fontSize / BaseFontSize));
    }
}
