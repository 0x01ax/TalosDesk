using System.Collections.Specialized;
using Avalonia.Controls;
using Xunit;
using AvSessionTab = TalosDesk.Sessions.SessionTab;
using AvTabGroup = TalosDesk.Sessions.TabGroup;
using AvWorkspace = TalosDesk.Sessions.Workspace;

namespace TalosDesk.Tests;

/// <summary>
/// Avalonia 壳工作区/标签组的「原地不动」语义。
///
/// 【为什么钉这些】
/// 把含焦点的窗格从可视树上摘下来,Avalonia 会立刻清掉焦点;
/// 远程窗格的键盘托管(LowLevel 钩子)以「焦点在窗格上」为前提,
/// 焦点一丢钩子就放行,按键掉回本机 —— 用户点进远程画面后快捷键全落到本机。
/// 触发链:窗格拿到焦点 → Activated → 刷标签条 → LayoutInto(host.Children.Clear)
/// + ShowContent(ContentHost.Children.Clear) 把窗格子树摘下来再挂回去。
/// 所以两者在「已经是同一份内容」时必须原地不动,不能重建。
/// </summary>
public class AvaloniaWorkspaceFocusTests
{
    // TabGroup 会首次解析共享的 LineBrush,创建与布局都必须在 headless UI 线程上。
    // 后台线程实例化这个延迟资源会让后续菜单渲染跨线程访问画刷。
    [Fact]
    public void ShowContent重复调用同一标签不重建内容区() => AvaloniaUi.Run(() =>
    {
        var group = new AvTabGroup();
        var tab = new AvSessionTab("a");
        group.Add(tab);

        group.ShowContent();
        Assert.Single(group.ContentHost.Children);
        Assert.Same(tab.Root, group.ContentHost.Children[0]);

        var changes = 0;
        ((INotifyCollectionChanged)group.ContentHost.Children).CollectionChanged += (_, _) => changes++;

        // 第二次:同一个标签、还在显示区里 —— 一次子节点增删都不该发生。
        group.ShowContent();
        group.ShowContent();

        Assert.Equal(0, changes);
        Assert.Same(tab.Root, group.ContentHost.Children[0]);
        Assert.Same(group.ContentHost, tab.Root.Parent);
    });

    [Fact]
    public void ShowContent换标签时才替换内容区() => AvaloniaUi.Run(() =>
    {
        var group = new AvTabGroup();
        var a = new AvSessionTab("a");
        var b = new AvSessionTab("b");
        group.Add(a);
        group.Add(b, activate: false);

        group.ShowContent();
        Assert.Same(a.Root, group.ContentHost.Children[0]);

        group.Activate(b);
        group.ShowContent();

        Assert.Single(group.ContentHost.Children);
        Assert.Same(b.Root, group.ContentHost.Children[0]);
    });

    [Fact]
    public void LayoutInto结构未变时不重建宿主子节点() => AvaloniaUi.Run(() =>
    {
        var ws = new AvWorkspace();
        var host = new Grid();

        ws.LayoutInto(host);
        Assert.Single(host.Children);
        var laid = host.Children[0];

        var changes = 0;
        ((INotifyCollectionChanged)host.Children).CollectionChanged += (_, _) => changes++;

        // 激活窗格 → 刷标签条会反复调 LayoutInto;树没变就不能 Clear 重建。
        ws.LayoutInto(host);
        ws.LayoutInto(host);

        Assert.Equal(0, changes);
        Assert.Same(laid, host.Children[0]);
    });

    [Fact]
    public void LayoutInto宿主被外部清空后会重新铺上() => AvaloniaUi.Run(() =>
    {
        var ws = new AvWorkspace();
        ws.Groups[0].Add(new AvSessionTab("a"));
        var host = new Grid();

        ws.LayoutInto(host);
        host.Children.Clear();

        ws.LayoutInto(host);
        Assert.Single(host.Children);
    });
}
