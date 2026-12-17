using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;

namespace TalosDesk.Theming;

/// <summary>
/// 界面字号全局缩放。
///
/// 界面里几百处字号都是写死的(9 / 9.5 / 10.5 / 11 …),样式表里也有一批;
/// 要让用户统一调大调小,不去改那两百行,而是在控件进入可视树时记下它自己声明的
/// 基准字号(<see cref="AvaloniaObject.GetBaseValue{T}"/> 不返回继承来的值),
/// 再按 <c>UiFontSize / 11</c> 等比覆盖。没有自己字号的控件跟着父级继承,自然一起缩放。
///
/// 【★ 只在控件自己声明了字号时才记】
/// 继承来的字号由父级带动;给它也写一份本地值,反而会把父子关系割断。
///
/// 【★ 终端不受这里管】终端字号走 <see cref="AppPreferences.TerminalFontSize"/>,
/// 终端字体预览等控件给 <see cref="IgnoreClass"/> class 跳过。
/// </summary>
public static class UiFontScale
{
    /// <summary>Theme.axaml 里 Window 的基准字号;UiFontSize 等于它时缩放比为 1。</summary>
    public const double BaseFontSize = 11;

    /// <summary>默认界面字号:比旧基准大 0.5,偏小的标签跟着略放大。</summary>
    public const double DefaultFontSize = 11.5;

    /// <summary>给控件加这个 class 就不参与界面缩放(字号由别处控制,比如终端字体预览)。</summary>
    public const string IgnoreClass = "noUiScale";

    private static readonly ConditionalWeakTable<Control, FontBase> Bases = new();
    private static readonly List<WeakReference<Control>> Tracked = new();
    private static double _fontSize = DefaultFontSize;
    private static bool _installed;

    private sealed class FontBase
    {
        public double Size;
    }

    /// <summary>当前生效的界面字号基准。</summary>
    public static double FontSize => _fontSize;

    /// <summary>挂全局的控件 Loaded 钩子;进程里只装一次,启动时在建窗口之前调。</summary>
    public static void Install()
    {
        if (_installed)
            return;
        _installed = true;
        Control.LoadedEvent.AddClassHandler<Control>((control, _) => Track(control));
    }

    /// <summary>改界面字号并立刻应用到已经见过的新旧控件上。</summary>
    public static void Apply(double fontSize)
    {
        if (double.IsNaN(fontSize))
            fontSize = DefaultFontSize;
        _fontSize = Math.Clamp(fontSize, 9, 18);
        var scale = _fontSize / BaseFontSize;

        for (var i = Tracked.Count - 1; i >= 0; i--)
        {
            if (!Tracked[i].TryGetTarget(out var control))
            {
                Tracked.RemoveAt(i);
                continue;
            }

            if (Bases.TryGetValue(control, out var fontBase))
                control.SetValue(TextElement.FontSizeProperty, fontBase.Size * scale);
        }
    }

    private static void Track(Control control)
    {
        if (control.Classes.Contains(IgnoreClass))
            return;

        // 同一个控件被摘下再挂回来时只认第一次记下的基准,免得缩放滚雪球。
        if (Bases.TryGetValue(control, out _))
            return;

        // 只取控件自己声明的字号(local / 样式);继承值返回 Empty,交给父级带动。
        var declared = control.GetBaseValue(TextElement.FontSizeProperty);
        if (!declared.HasValue)
            return;

        var size = declared.Value;
        if (double.IsNaN(size) || size <= 0)
            return;

        Bases.Add(control, new FontBase { Size = size });
        Tracked.Add(new WeakReference<Control>(control));
        control.SetValue(TextElement.FontSizeProperty, size * (_fontSize / BaseFontSize));
    }
}
