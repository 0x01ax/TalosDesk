using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
public class SessionTreeSearchTests
{
    private static (Window Window, SessionTree Tree, TextBox Box) Open()
    {
        var window = new Window { Width = 400, Height = 300 };
        var tree = new SessionTree();
        window.Content = tree;
        window.Show();
        Dispatcher.UIThread.RunJobs(null);

        var box = tree.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(b => AutomationProperties.GetName(b) == "搜索主机");
        Assert.NotNull(box);
        return (window, tree, box!);
    }

    /// <summary>
    /// 敲字之后,FilterChanged 带出来的必须就是刚敲的那个字。
    /// </summary>
    [Fact]
    public void FilterChangedCarriesTheTypedKeyword() => AvaloniaUi.Run(() =>
    {
        var (window, tree, box) = Open();
        try
        {
            string? seen = null;
            tree.FilterChanged += keyword => seen = keyword;

            // 模拟用户敲了一个字。
            box.Text = "12";
            Dispatcher.UIThread.RunJobs(null);

            Assert.Equal("12", seen);
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>敲第二个字时,带出去的应该是最新的那个字(不是第一个)。</summary>
    [Fact]
    public void FilterChangedFollowsSubsequentEdits() => AvaloniaUi.Run(() =>
    {
        var (window, tree, box) = Open();
        try
        {
            var seen = new List<string>();
            tree.FilterChanged += keyword => seen.Add(keyword);

            box.Text = "1";
            Dispatcher.UIThread.RunJobs(null);
            box.Text = "19";
            Dispatcher.UIThread.RunJobs(null);
            box.Text = "192";
            Dispatcher.UIThread.RunJobs(null);

            Assert.Equal(new[] { "1", "19", "192" }, seen);
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>清空之后,事件要带空串出去 —— 不然主机页会一直卡在过滤状态。</summary>
    [Fact]
    public void ClearingTheBoxEmitsEmptyKeyword() => AvaloniaUi.Run(() =>
    {
        var (window, tree, box) = Open();
        try
        {
            var seen = new List<string>();
            tree.FilterChanged += keyword => seen.Add(keyword);

            box.Text = "192";
            Dispatcher.UIThread.RunJobs(null);
            tree.ClearFilter();
            Dispatcher.UIThread.RunJobs(null);

            Assert.Equal(new[] { "192", "" }, seen);
            Assert.Equal("", box.Text);
        }
        finally
        {
            window.Close();
        }
    });
}
