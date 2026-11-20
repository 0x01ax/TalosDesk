using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using TalosDesk.Chrome;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 左树搜索框 —— 也就是全应用唯一的那个「搜索主机」。
///
/// 【★ 这组测试钉的是「搜索框能打字,但什么都不过滤」】
/// 之前有个很隐蔽的次序问题:
/// <c>_filter</c> 只在 <c>ApplyFilter</c> 里赋值,而 <c>ApplyFilter</c>
/// 是宿主收到 <c>FilterChanged</c> 之后才调的 ——
/// 于是事件传出去的是**上一次的**关键词。
/// 第一次敲字传空串,第二次还是空串…… 搜索框看着能打字,实际从没过滤过。
///
/// 所以这里模拟「敲一个字」,断言事件带出来的是这个字,而不是空串。
/// </summary>
// 【不能和其他 WPF 类并行跑】整个程序集共用一个 Application 和它的主题资源字典,
// 并行时一个类装字典/换主题,另一个类的断言就拿到别人的状态 —— 假失败。同集合串行。
[Collection("WPF 共享 Application")]
public class SessionTreeSearchTests
{
    /// <summary>
    /// 装上主题资源。
    ///
    /// <c>SessionTree.xaml</c> 里有 <c>{StaticResource UiFont}</c> 这类引用,
    /// 资源字典不在就抛「Cannot find resource named 'UiFont'」。
    ///
    /// 【★ 为什么必须挂应用级】
    /// <c>StaticResource</c> 是在**解析那一刻**就找值的,
    /// 而解析发生在 <c>new SessionTree()</c> 的 InitializeComponent 里 ——
    /// 那时候控件还没被挂到窗口树上,窗口级字典够不着。
    /// 生产环境是靠 <c>App.xaml</c> 把主题字典合进 <c>Application.Resources</c>,
    /// 控件在任何树里都能查到。测试里的 Application 是代码 new 的,
    /// 不会走 App.xaml,所以这里手动补上这一份。
    ///
    /// 【★ 为什么还得再挂一份窗口级】
    /// 换主题时 <c>ThemeController</c> 是按窗口逐个换的,
    /// 窗口级没有字典它就管不到这个窗口。生产环境也是两层都挂。
    /// </summary>
    private static void InstallTheme(Window window)
    {
        var app = TestApp.Ensure();

        var appDict = app.Resources.MergedDictionaries
            .FirstOrDefault(d => d.Source?.OriginalString.Contains("Themes/Dark.xaml") == true);

        if (appDict is null)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/TalosDesk;component/Themes/Dark.xaml", UriKind.Absolute),
            });
        }

        ThemeController.Attach(window);
    }

    /// <summary>
    /// 敲字之后,FilterChanged 带出来的必须就是刚敲的那个字。
    /// </summary>
    [Fact]
    public void FilterChangedCarriesTheTypedKeyword()
    {
        Sta.Run(() =>
        {
            var window = new Window { Width = 400, Height = 300 };
            InstallTheme(window);

            var tree = new SessionTree();
            window.Content = tree;
            window.Show();

            string? seen = null;
            tree.FilterChanged += keyword => seen = keyword;

            // 找到搜索框。它带的是 AutomationProperties.Name="搜索主机"。
            var box = FindDescendant<TextBox>(tree, "搜索主机");
            Assert.NotNull(box);

            // 模拟用户敲了一个字。
            box!.Text = "12";

            Assert.Equal("12", seen);

            window.Close();
        });
    }

    /// <summary>敲第二个字时,带出去的应该是最新的那个字(不是第一个)。</summary>
    [Fact]
    public void FilterChangedFollowsSubsequentEdits()
    {
        Sta.Run(() =>
        {
            var window = new Window { Width = 400, Height = 300 };
            InstallTheme(window);

            var tree = new SessionTree();
            window.Content = tree;
            window.Show();

            var seen = new List<string>();
            tree.FilterChanged += keyword => seen.Add(keyword);

            var box = FindDescendant<TextBox>(tree, "搜索主机");
            Assert.NotNull(box);

            box!.Text = "1";
            box.Text = "19";
            box.Text = "192";

            Assert.Equal(new[] { "1", "19", "192" }, seen);

            window.Close();
        });
    }

    /// <summary>清空之后,事件要带空串出去 —— 不然主机页会一直卡在过滤状态。</summary>
    [Fact]
    public void ClearingTheBoxEmitsEmptyKeyword()
    {
        Sta.Run(() =>
        {
            var window = new Window { Width = 400, Height = 300 };
            InstallTheme(window);

            var tree = new SessionTree();
            window.Content = tree;
            window.Show();

            var seen = new List<string>();
            tree.FilterChanged += keyword => seen.Add(keyword);

            var box = FindDescendant<TextBox>(tree, "搜索主机");
            Assert.NotNull(box);

            box!.Text = "192";
            tree.ClearFilter();

            Assert.Equal(new[] { "192", "" }, seen);
            Assert.Equal("", box.Text);

            window.Close();
        });
    }

    /// <summary>在可视树里按 AutomationProperties.Name 找元素。</summary>
    private static T? FindDescendant<T>(DependencyObject root, string automationName)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);

        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);

            if (child is T typed &&
                AutomationProperties.GetName(typed) == automationName)
                return typed;

            var found = FindDescendant<T>(child, automationName);
            if (found is not null)
                return found;
        }

        return null;
    }
}
