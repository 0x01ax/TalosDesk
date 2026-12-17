using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TalosDesk.Terminal;
using TalosDesk.Theming;

namespace TalosDesk;

/// <summary>
/// 主题的施加方:把一套配色写进窗口的资源字典,并让界面重新解析颜色。
///
/// 【★ 为什么字典挂在窗口级,而不是 <c>Application.Resources</c>】
/// 实测(见 <c>ThemeProbeTests</c>):
///   · 挂应用级时,换掉资源项**不会**让窗口里的控件更新(实测取到的还是旧颜色);
///   · 挂窗口级时,换掉资源项**会**跟着更新。
/// 所以每个需要换主题的窗口,都要把自己的 <c>Resources</c> 交给这里管。
///
/// 【★ 为什么必须是 <c>DynamicResource</c>】
/// <c>StaticResource</c> 在解析时就把值固化了,之后换资源项它永远不会更新。
/// 所以 <c>Themes/Dark.xaml</c> 里的颜色引用必须写成 <c>{DynamicResource 键}</c>。
///
/// 【★ 换完要抽一轮调度器】
/// 资源变更通知是异步派发的。不同步跑一轮,界面上的颜色就是旧的。
/// </summary>
public static class ThemeController
{
    /// <summary>挂过主题的窗口。设置窗口也在内 —— 它也得跟着变,不然主窗口变了它不变会很割裂。</summary>
    private static readonly List<WeakReference<Window>> Windows = new();

    private static ThemePalette _current = ThemePalette.All[0];

    /// <summary>当前生效的主题。</summary>
    public static ThemePalette Current => _current;

    /// <summary>
    /// 给一个窗口装上主题资源。
    ///
    /// 窗口的 <c>Resources</c> 里先塞一份主题字典(样式 + 默认颜色),
    /// 再把当前配色的色值写进去。
    /// </summary>
    public static void Attach(Window window)
    {
        if (window is null)
            return;

        var dict = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TalosDesk;component/Themes/Dark.xaml", UriKind.Absolute),
        };
        window.Resources.MergedDictionaries.Add(dict);

        _current.ApplyTo(dict);

        // 毛玻璃材质要等窗口句柄建好才能挂。Attach 常在构造期调用(句柄还没有),
        // 所以订阅 SourceInitialized;已经建过句柄的(先显示后 Attach)就直接挂。
        if (new System.Windows.Interop.WindowInteropHelper(window).Handle != IntPtr.Zero)
            WindowGlass.Apply(window, _current);
        else
            window.SourceInitialized += (_, _) => WindowGlass.Apply(window, _current);

        lock (Windows)
        {
            Windows.RemoveAll(w => !w.TryGetTarget(out _));
            Windows.Add(new WeakReference<Window>(window));
        }
    }

    /// <summary>
    /// 切换主题。所有挂过的窗口一起换。
    ///
    /// 换完抽一轮调度器 —— 资源变更通知是异步的,不同步刷新就看不到新颜色。
    /// </summary>
    public static void Apply(ThemePalette palette, bool pump = true)
    {
        _current = palette;

        // 应用级也换一份:没挂窗口级字典的对话框(设备编辑、手动连接那些)
        // 是从这里取颜色的。它们是临时弹窗,下次打开时颜色就该是对的。
        var appResources = Application.Current?.Resources;
        if (appResources is not null)
        {
            var appDict = appResources.MergedDictionaries
                .FirstOrDefault(d => d.Source?.OriginalString.Contains("Themes/Dark.xaml") == true);
            palette.ApplyTo(appDict ?? appResources);
        }

        List<Window> alive;
        lock (Windows)
        {
            alive = Windows.Select(w => w.TryGetTarget(out var win) ? win : null)
                .Where(w => w is not null)
                .Select(w => w!)
                .ToList();
        }

        foreach (var window in alive)
        {
            var dict = window.Resources.MergedDictionaries
                .FirstOrDefault(d => d.Source?.OriginalString.Contains("Themes/Dark.xaml") == true);

            // 找不到字典说明这个窗口没走过 Attach —— 补一次,免得它停在旧配色。
            if (dict is null)
            {
                Attach(window);
                continue;
            }

            palette.ApplyTo(dict);
            WindowGlass.Apply(window, palette);
        }

        if (pump)
            Pump();
    }

    /// <summary>
    /// 抽一轮调度器,让资源变更通知真正发出去。
    ///
    /// WPF 的资源失效是排队派发的,不同步刷新,界面上还是旧颜色。
    /// </summary>
    public static void Pump()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;

        dispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
    }

    /// <summary>
    /// 终端前景色/背景色改成主题里的值。
    ///
    /// 终端用的是 <c>SetResourceReference</c>(DynamicResource 语义),所以主题换了它自己就跟着变,
    /// 这里只需要在换完主题后让终端重画一次。
    /// </summary>
    public static void RefreshTerminals(IEnumerable<TerminalControl> terminals)
    {
        foreach (var terminal in terminals)
            terminal.RefreshTheme();
    }
}
