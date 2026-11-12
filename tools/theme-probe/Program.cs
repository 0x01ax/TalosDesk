using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using TalosDesk;

// 独立探针:直接拿**应用真正的窗口**来试换主题。
//
// 前面几轮都是拿裸 Window 试的,机制本身是通的(全 PASS)。
// 这一轮换成真的 MainWindow / SettingsWindow ——
// 如果这里换不动,说明问题不在「换资源的机制」,而在「这个窗口的资源查找路径」。
//
// 入口是 STA:Windows 上创建任何控件都要求 STA 线程。

internal static class Program
{
    private static Application _app = null!;
    private static int _failures;

    [STAThread]
    private static void Main()
    {
        _app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        // 模拟 App.xaml:应用级合一份 Dark.xaml。
        _app.Resources.MergedDictionaries.Add(Sourced());

        Case_RealMainWindow();
        Case_RealSettingsWindow();

        Console.WriteLine(_failures == 0 ? "ALL PASS" : $"{_failures} FAILED");
        Environment.Exit(_failures == 0 ? 0 : 1);
    }

    private static void Check(string name, bool ok, string detail)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  {detail}");
        if (!ok)
            _failures++;
    }

    private static void Drain()
    {
        _app.Dispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
        _app.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        _app.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
    }

    private static ResourceDictionary Sourced()
    {
        var dict = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TalosDesk;component/Themes/Dark.xaml", UriKind.Absolute),
        };
        return dict;
    }

    /// <summary>真 MainWindow:换主题后窗口背景该变成浅色。</summary>
    private static void Case_RealMainWindow()
    {
        ThemeController.Apply(ThemePalette.ById("dark"));
        Drain();

        var window = new MainWindow { ShowActivated = false };
        window.Show();
        Drain();

        Console.WriteLine($"[probe] MainWindow 合并字典数 = {window.Resources.MergedDictionaries.Count}");
        foreach (var d in window.Resources.MergedDictionaries)
            Console.WriteLine($"[probe]   字典 Source = {d.Source?.OriginalString ?? "(无)"} 条目数 = {d.Count}");

        var before = BrushColor(window.Background);

        ThemeController.Apply(ThemePalette.ById("light"));
        Drain();

        var after = BrushColor(window.Background);
        var expected = ThemePalette.ById("light").ColorOf("BgBrush")!.Value;
        Check("真 MainWindow:深色 → 浅色", after == expected && before != expected,
            $"before={before} after={after} expected={expected}");

        window.Close();
    }

    /// <summary>真 SettingsWindow:换主题后窗口背景该变成浅色。</summary>
    private static void Case_RealSettingsWindow()
    {
        ThemeController.Apply(ThemePalette.ById("dark"));
        Drain();

        var window = new TalosDesk.Agent.SettingsWindow(new TalosDesk.Agent.Settings()) { ShowActivated = false };
        window.Show();
        Drain();

        var before = BrushColor(window.Background);

        ThemeController.Apply(ThemePalette.ById("light"));
        Drain();

        var after = BrushColor(window.Background);
        var expected = ThemePalette.ById("light").ColorOf("BgBrush")!.Value;
        Check("真 SettingsWindow:深色 → 浅色", after == expected && before != expected,
            $"before={before} after={after} expected={expected}");

        window.Close();
    }

    private static Color BrushColor(Brush? brush) =>
        brush is SolidColorBrush solid ? solid.Color : Colors.Transparent;
}
