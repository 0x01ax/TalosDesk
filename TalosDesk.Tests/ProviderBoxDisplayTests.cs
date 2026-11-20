using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 厂商下拉回归:自定义 FieldCombo 模板下 DisplayMemberPath 不生效,
/// 选中框曾露出 record 的 ToString。必须靠显式 ItemTemplate 显示厂商名。
///
/// 【为什么进共享集合】要改进程级 Application 的主题资源并构造窗口,
/// 与其它 WPF 界面测试并行会撞 ThemeManager 的并发坑 —— 同集合串行,且走调度器线程。
/// </summary>
[Collection("WPF 共享 Application")]
public class ProviderBoxDisplayTests
{
    private static readonly Application App = TestApp.Ensure();

    [Fact]
    public void SelectionBoxShowsVendorNameNotToString() => App.Dispatcher.Invoke(() =>
    {
        if (!App.Resources.MergedDictionaries.Any(d =>
                d.Source?.OriginalString.Contains("Themes/Dark.xaml") == true))
        {
            App.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/TalosDesk;component/Themes/Dark.xaml", UriKind.Absolute),
            });
        }

        var window = new SettingsWindow(new Settings(), new AppPreferences());
        var combo = (ComboBox)window.FindName("ProviderBox");
        combo.ApplyTemplate();

        // 选中框走 SelectionBoxItemTemplate;为空就会把对象 ToString 直接上屏。
        Assert.NotNull(combo.SelectionBoxItemTemplate);

        // 离群元素上绑定不取值,量一遍让选中框 ContentPresenter 真正生成模板子树。
        combo.Measure(new Size(400, 60));
        combo.Arrange(new Rect(0, 0, 400, 60));
        combo.UpdateLayout();

        var presenter = Descendants(combo).OfType<ContentPresenter>()
            .First(p => p.Content is ProviderView);
        var line = Descendants(presenter).OfType<TextBlock>().First();
        var view = (ProviderView)combo.SelectedItem;
        Assert.Equal(view.Name, line.Text);
        Assert.DoesNotContain("ProviderView", line.Text);
    });

    /// <summary>
    /// 助手面板的「模型」入口传 startTab=2,设置窗必须直落模型页,
    /// 不能还停在外观页让用户自己再点一次页签。
    /// </summary>
    [Fact]
    public void StartTabTwoLandsOnModelPage() => App.Dispatcher.Invoke(() =>
    {
        if (!App.Resources.MergedDictionaries.Any(d =>
                d.Source?.OriginalString.Contains("Themes/Dark.xaml") == true))
        {
            App.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/TalosDesk;component/Themes/Dark.xaml", UriKind.Absolute),
            });
        }

        var window = new SettingsWindow(new Settings(), new AppPreferences(), startTab: 2);

        var model = (FrameworkElement)window.FindName("ModelScroll");
        var appearance = (FrameworkElement)window.FindName("AppearanceScroll");
        var shortcuts = (FrameworkElement)window.FindName("ShortcutPanelHost");

        Assert.Equal(Visibility.Visible, model.Visibility);
        Assert.Equal(Visibility.Collapsed, appearance.Visibility);
        Assert.Equal(Visibility.Collapsed, shortcuts.Visibility);
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child))
                yield return d;
        }
    }
}
