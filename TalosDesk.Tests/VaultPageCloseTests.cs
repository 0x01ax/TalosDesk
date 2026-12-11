using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 工具页右上角「关闭」的回归。
///
/// 工具页盖满整块内容区,会话随之下沉到看不见的地方。没有这个口子,
/// 用户只能去左树点一个会话「绕出去」—— 看起来就是「这一页打开了关不掉」。
///
/// 这里钉住两件事:
/// 1) 每一页(含运行日志)的工具栏右端都停着一个「关闭」;
/// 2) 点它只报意图,退到哪一页由主窗口决定。
/// </summary>
// 【不能和其他 WPF 类并行跑】共用进程级 Application 与主题资源。同集合串行。
[Collection("WPF 共享 Application")]
public class VaultPageCloseTests
{
    private static readonly Application App = TestApp.Ensure();

    private static void OnUi(Action action) => App.Dispatcher.Invoke(action);

    private static void EnsureTheme()
    {
        if (App.Resources.MergedDictionaries.Any(d =>
                d.Source?.OriginalString.Contains("Themes/Dark.xaml") == true))
            return;

        App.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TalosDesk;component/Themes/Dark.xaml", UriKind.Absolute),
        });
    }

    /// <summary>工具栏右端那一格(左端是页名,右端是动作)。</summary>
    private static Button CloseButton(VaultView view)
    {
        var right = Assert.IsType<StackPanel>(view.ToolbarHost.Children[1]);
        var close = Assert.IsType<Button>(right.Children[^1]);
        Assert.Equal("关闭", AutomationProperties.GetName(close));
        return close;
    }

    [Fact]
    public void LogsPageCloseReportsTheIntent() => OnUi(() =>
    {
        EnsureTheme();
        var view = new VaultView();
        view.ShowSection(VaultSection.Logs);

        var fired = 0;
        view.CloseRequested += () => fired++;
        CloseButton(view).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        // 视图不自己切页:切到哪一面由主窗口决定,这里只报一次。
        Assert.Equal(1, fired);
        Assert.Equal(VaultSection.Logs, view.CurrentSection);
    });

    [Fact]
    public void EveryPageKeepsTheCloseButton() => OnUi(() =>
    {
        EnsureTheme();
        var view = new VaultView();

        foreach (var section in Enum.GetValues<VaultSection>())
        {
            view.ShowSection(section);
            CloseButton(view);
        }
    });
}
