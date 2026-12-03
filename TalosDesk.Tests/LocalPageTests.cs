using System.Windows;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 「本机」页的构造与切页回归。
///
/// 这一页有两件容易在真机上才炸的事:
/// 1) 页面要读注册表、枚举网卡与卷 —— 某个 API 抛出去就会留下半张页面;
/// 2) 它带着一条 1 秒的采样表 —— 切走不停,就会一直在后台采、往已经摘掉的控件上写。
///
/// 这里只构造并切页(不 Show、不跑消息泵),覆盖的是 XAML 初始化与首帧渲染;
/// 采样表由 <see cref="VaultView"/> 自己在切页时停掉,断言只看它不抛。
/// </summary>
// 【不能和其他 WPF 类并行跑】共用进程级 Application 与主题资源。同集合串行。
[Collection("WPF 共享 Application")]
public class LocalPageTests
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

    [Fact]
    public void LocalPageBuildsItsCardsAndLeavesCleanly() => OnUi(() =>
    {
        EnsureTheme();
        var view = new VaultView();

        view.ShowSection(VaultSection.Local);
        Assert.Equal(VaultSection.Local, view.CurrentSection);

        // 概览(含实时指标) / 硬件与系统 / 网络接口 / 存储与进程:四块都得上,不能因为某项采不到而整页空掉。
        // 基础信息是后台读的,首帧只有概览卡与实时指标,块数不随读取快慢变。
        Assert.Equal(4, view.PageHost.Children.Count);

        // 切走 = 停表。这里不跑消息泵,只要不抛就说明停止路径没踩到空引用。
        view.ShowSection(VaultSection.Logs);
        Assert.Equal(VaultSection.Logs, view.CurrentSection);
    });
}
