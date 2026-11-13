using TalosDesk.Sessions;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 工作区(多窗格平铺)的测试。
///
/// 【为什么单独测这一层】
/// 平铺的树操作是最容易悄悄错的地方:分了屏之后标签跑到别的块里、
/// 关掉一块之后剩下的挤错位置、拖拽之后一个会话出现在两个地方。
/// 这些在界面上看是「有点怪」,很难一眼定位,所以在模型层直接断言。
///
/// 【为什么每个测试都套 Sta.Run】
/// 工作区里要建 Grid / Border 这些 WPF 元素,而它们必须在 STA 线程上创建。
/// xunit 默认给的是 MTA 线程池线程,所以每段都得自己换一条 STA 线程。
/// </summary>
public class WorkspaceTests
{
    /// <summary>造一个最小的会话标签 —— 布局测试只关心它是不是同一个对象。</summary>
    private static SessionTab NewTab(string title) => new(title);

    [Fact]
    public void NewWorkspaceHasExactlyOneGroup() => Sta.Run(() =>
    {
        var ws = new Workspace();

        Assert.Single(ws.Groups);
        Assert.Empty(ws.AllTabs);
    });

    [Fact]
    public void SplitCreatesSecondGroupAndKeepsFirstOne() => Sta.Run(() =>
    {
        var ws = new Workspace();
        var first = ws.Groups[0];
        var tab = NewTab("a");
        first.Add(tab);

        var created = ws.Split(first, GroupDirection.Horizontal);

        Assert.Equal(2, ws.Groups.Count);
        Assert.Contains(first, ws.Groups);
        Assert.Contains(created, ws.Groups);
        // 原来的组不能被拆没了 —— 里面的会话还在。
        Assert.Contains(tab, ws.AllTabs);
        Assert.Single(ws.Groups, g => g.Contains(tab));
    });

    [Fact]
    public void SplitTwiceProducesThreeGroups() => Sta.Run(() =>
    {
        var ws = new Workspace();
        var first = ws.Groups[0];

        ws.Split(first, GroupDirection.Horizontal);
        ws.Split(first, GroupDirection.Vertical);

        Assert.Equal(3, ws.Groups.Count);
    });

    [Fact]
    public void SplitOfSecondGroupStillKeepsAllGroups() => Sta.Run(() =>
    {
        var ws = new Workspace();
        var first = ws.Groups[0];
        var second = ws.Split(first, GroupDirection.Horizontal);

        var third = ws.Split(second, GroupDirection.Vertical);

        Assert.Equal(3, ws.Groups.Count);
        Assert.Contains(first, ws.Groups);
        Assert.Contains(second, ws.Groups);
        Assert.Contains(third, ws.Groups);
    });

    [Fact]
    public void MoveToRemovesTabFromSourceGroup() => Sta.Run(() =>
    {
        var ws = new Workspace();
        var first = ws.Groups[0];
        var second = ws.Split(first, GroupDirection.Horizontal);

        var tab = NewTab("a");
        first.Add(tab);

        ws.MoveTo(tab, second);

        // 【关键断言】搬是搬,不是复制 —— 一个会话不能同时出现在两个组里。
        Assert.False(first.Contains(tab));
        Assert.True(second.Contains(tab));
        Assert.Single(ws.AllTabs);
    });

    [Fact]
    public void MoveToSameGroupIsJustActivate() => Sta.Run(() =>
    {
        var ws = new Workspace();
        var group = ws.Groups[0];
        var a = NewTab("a");
        var b = NewTab("b");
        group.Add(a);
        group.Add(b);

        ws.MoveTo(a, group);

        Assert.True(group.Contains(a));
        Assert.True(group.Contains(b));
        Assert.Equal(2, group.Tabs.Count);
    });

    [Fact]
    public void RemoveEmptyGroupDropsItFromLayout() => Sta.Run(() =>
    {
        var ws = new Workspace();
        var first = ws.Groups[0];
        var second = ws.Split(first, GroupDirection.Horizontal);

        ws.Remove(second);

        Assert.Single(ws.Groups);
        Assert.Contains(first, ws.Groups);
    });

    [Fact]
    public void GroupOfFindsTheRightGroup() => Sta.Run(() =>
    {
        var ws = new Workspace();
        var first = ws.Groups[0];
        var second = ws.Split(first, GroupDirection.Horizontal);

        var tab = NewTab("a");
        second.Add(tab);

        Assert.Same(second, ws.GroupOf(tab));
        Assert.Null(ws.GroupOf(NewTab("b")));
    });

    [Fact]
    public void TargetForNewTabPrefersEmptyGroup() => Sta.Run(() =>
    {
        var ws = new Workspace();
        var first = ws.Groups[0];
        var second = ws.Split(first, GroupDirection.Horizontal);
        first.Add(NewTab("a"));

        // 第二组是空的,新会话该落那儿。
        Assert.Same(second, ws.TargetForNewTab());
    });

    [Fact]
    public void AllTabsFollowsLayoutOrder() => Sta.Run(() =>
    {
        var ws = new Workspace();
        var first = ws.Groups[0];
        var second = ws.Split(first, GroupDirection.Horizontal);

        var a = NewTab("a");
        var b = NewTab("b");
        first.Add(a);
        second.Add(b);

        Assert.Equal(new[] { a, b }, ws.AllTabs);
    });

    [Fact]
    public void LayoutIntoProducesOneVisualPerGroup() => Sta.Run(() =>
    {
        var ws = new Workspace();
        var first = ws.Groups[0];
        var second = ws.Split(first, GroupDirection.Horizontal);

        var host = new System.Windows.Controls.Grid();
        ws.LayoutInto(host);

        // 两组的根容器都得真的在视觉树上。
        // 少一块就说明有一组的根容器没被铺上去 —— 那块屏会是空白。
        Assert.Contains(first.Root, AllDescendants(host));
        Assert.Contains(second.Root, AllDescendants(host));
    });

    [Fact]
    public void LayoutTwiceDoesNotThrowOnReparent() => Sta.Run(() =>
    {
        // 【回归:重复铺布局】
        //
        // 一个 UI 元素同时只能有一个父节点。第二次铺布局时,
        // 上一轮的容器虽然从屏幕上摘掉了,但它对叶子的引用还在 ——
        // 不显式摘就会抛「指定的元素已经是另一个元素的逻辑子级」。
        // 这是分屏后每次切换都要走一遍的路径,必须盖住。
        var ws = new Workspace();
        var first = ws.Groups[0];
        var second = ws.Split(first, GroupDirection.Horizontal);

        var host = new System.Windows.Controls.Grid();
        ws.LayoutInto(host);
        ws.LayoutInto(host);

        // 两组的根容器各只能出现一次 —— 出现两次就说明有一块屏是重影。
        var all = AllDescendants(host);
        Assert.Equal(1, all.Count(x => x == first.Root));
        Assert.Equal(1, all.Count(x => x == second.Root));
    });

    /// <summary>把一棵视觉树上的所有元素摊平(不含根自己)。</summary>
    private static List<System.Windows.DependencyObject> AllDescendants(System.Windows.DependencyObject root)
    {
        var result = new List<System.Windows.DependencyObject>();

        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            result.Add(child);
            result.AddRange(AllDescendants(child));
        }

        return result;
    }
}
