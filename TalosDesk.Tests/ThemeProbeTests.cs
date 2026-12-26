using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using TalosDesk.Theming;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 钉死 Avalonia 壳换主题的实现前提:
///   ① 主题是一张键 → 色的表,换主题 = 替换 <c>Application.Resources</c> 里的画刷;
///      DynamicResource 绑定会自动刷新,不需要旧 WPF 那套「窗口级资源 + 调度器跑一轮」。
///   ② <see cref="ThemeLookup.Brush"/> 取的是当前主题画刷的快照;换主题后旧快照不变,
///      重新取一次才拿到新主题的刷子(<c>ThemeController.Apply</c> 不会原地改旧画刷)。
///   ③ 方案级样式(class <c>scheme-*</c>)由 <see cref="ThemeController.Decorate"/> 挂到窗口上。
/// </summary>
public class ThemeProbeTests
{
    [Fact]
    public void CachedPaletteBrushesAreImmutable()
    {
        // 先建立 headless 平台,避免画刷构造提前把全局 Dispatcher 绑定到测试线程。
        AvaloniaUi.Run(() => { });
        // 初始化后仍在非 UI 线程检查共享画刷,不可变断言保护生产跨线程使用。
        var field = typeof(ThemePalette).GetField("_brushes",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        foreach (var palette in ThemePalette.All)
            foreach (var brush in ((Dictionary<string, IBrush>)field.GetValue(palette)!).Values)
                Assert.IsAssignableFrom<IImmutableBrush>(brush);
    }

    [Fact]
    public void PaletteSwapUpdatesResourcesAndLiveBindings() => AvaloniaUi.Run(() =>
    {
        Window? window = null;
        try
        {
            var glass = ThemePalette.ById(ThemeCatalog.Glass);
            var paper = ThemePalette.ById(ThemeCatalog.Paper);

            ThemeController.Apply(glass);
            Assert.Same(glass, ThemeController.Current);
            Assert.Equal(ThemeCatalog.Glass, ThemeController.Current!.Id);
            Assert.Equal(ThemeVariant.Dark, Application.Current!.RequestedThemeVariant);
            var glassText = Assert.IsType<SolidColorBrush>(Application.Current.Resources["TextBrush"]);
            Assert.Equal(glass.ColorOf("TextBrush")!.Value, glassText.Color);

            // 窗口挂方案 class:换主题后旧的摘掉,新的挂上。
            window = new Window { Width = 160, Height = 120, Content = new TextBlock { Text = "probe" } };
            window.Show();
            Dispatcher.UIThread.RunJobs(null);
            ThemeController.Decorate(window);
            Assert.Contains(glass.SchemeClass, window.Classes);

            ThemeController.Apply(paper);
            Assert.Equal(ThemeCatalog.Paper, ThemeController.Current!.Id);
            Assert.Equal(ThemeVariant.Light, Application.Current.RequestedThemeVariant);
            var paperBg = Assert.IsType<SolidColorBrush>(Application.Current.Resources["BgBrush"]);
            Assert.Equal(paper.ColorOf("BgBrush")!.Value, paperBg.Color);

            ThemeController.Decorate(window);
            Assert.Contains(paper.SchemeClass, window.Classes);
            Assert.DoesNotContain(glass.SchemeClass, window.Classes);
        }
        finally
        {
            window?.Close();
            ThemeController.Apply(ThemePalette.ById(ThemeCatalog.Default));
        }
    });

    [Fact]
    public void BrushSnapshotsStayUntouchedWhenThemeChanges() => AvaloniaUi.Run(() =>
    {
        try
        {
            var glass = ThemePalette.ById(ThemeCatalog.Glass);
            var paper = ThemePalette.ById(ThemeCatalog.Paper);

            ThemeController.Apply(glass);
            var snapshot = Assert.IsAssignableFrom<ISolidColorBrush>(ThemeLookup.Brush("TextBrush"));
            Assert.Equal(glass.ColorOf("TextBrush")!.Value, snapshot.Color);

            ThemeController.Apply(paper);
            // 旧快照不被原地改色;重新取才拿到新主题的刷子。
            Assert.Equal(glass.ColorOf("TextBrush")!.Value, snapshot.Color);

            var fresh = Assert.IsAssignableFrom<ISolidColorBrush>(ThemeLookup.Brush("TextBrush"));
            Assert.Equal(paper.ColorOf("TextBrush")!.Value, fresh.Color);
            Assert.NotSame(snapshot, fresh);
        }
        finally
        {
            ThemeController.Apply(ThemePalette.ById(ThemeCatalog.Default));
        }
    });
}
