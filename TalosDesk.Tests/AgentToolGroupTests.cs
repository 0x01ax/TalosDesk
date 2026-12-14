using System.Windows;
using System.Windows.Controls;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 工具调用合组:一轮(一个问题)只占一行,展开才看每条命令与结果。
/// 碰 WPF 元素,全部走 STA。
/// </summary>
public class AgentToolGroupTests
{
    private static TextBlock Header(AgentPanel.ToolGroupRow group) => (TextBlock)group.Root.Children[0];

    private static Border Body(AgentPanel.ToolGroupRow group) => (Border)group.Root.Children[1];

    private static StackPanel Entries(AgentPanel.ToolGroupRow group) => (StackPanel)Body(group).Child;

    [Fact]
    public void StartsCollapsedByDefault() => Sta.Run(() =>
    {
        var group = new AgentPanel.ToolGroupRow(expanded: false);

        Assert.Equal(Visibility.Collapsed, Body(group).Visibility);
        Assert.StartsWith("▸", Header(group).Text);
    });

    [Fact]
    public void FirstEntryStaysCollapsedAndCountsCommands() => Sta.Run(() =>
    {
        var group = new AgentPanel.ToolGroupRow(expanded: false);

        group.Begin("$ uname -a", isCommand: true);

        // 跑起来也不摊开:收起只累计数,要看就点标题。
        Assert.Equal(Visibility.Collapsed, Body(group).Visibility);
        Assert.Equal("▸ 1 条命令", Header(group).Text);
    });

    [Fact]
    public void DoneFillsCommandAndResultAndTotalsTime() => Sta.Run(() =>
    {
        var group = new AgentPanel.ToolGroupRow(expanded: false);
        var entry = group.Begin("$ uname -a", isCommand: true);

        entry.Done("Linux box 6.1", TimeSpan.FromMilliseconds(120));

        var row = (StackPanel)Entries(group).Children[0];
        Assert.Equal("$ uname -a · 0.1s", ((TextBox)row.Children[0]).Text);
        Assert.Equal("Linux box 6.1", ((TextBox)row.Children[1]).Text);
        Assert.Equal("▸ 1 条命令 · 0.1s", Header(group).Text);
    });

    [Fact]
    public void NonCommandToolSwitchesNoun() => Sta.Run(() =>
    {
        var group = new AgentPanel.ToolGroupRow(expanded: true);
        group.Begin("$ ls", isCommand: true);

        group.Begin("sftp_read", isCommand: false);

        Assert.Equal("▾ 2 条操作", Header(group).Text);
    });

    [Fact]
    public void FinishCollapsesToSingleLine() => Sta.Run(() =>
    {
        var group = new AgentPanel.ToolGroupRow(expanded: true);
        var entry = group.Begin("$ echo hi", isCommand: true);
        entry.Done("hi", TimeSpan.FromMilliseconds(100));

        group.Finish();

        Assert.Equal(Visibility.Collapsed, Body(group).Visibility);
        Assert.Equal("▸ 1 条命令 · 0.1s", Header(group).Text);
    });

    [Fact]
    public void ResultIsSelectableAndCapped() => Sta.Run(() =>
    {
        var group = new AgentPanel.ToolGroupRow(expanded: true);
        var entry = group.Begin("$ cat big", isCommand: true);

        entry.Done(new string('x', 5000), null);

        var row = (StackPanel)Entries(group).Children[0];
        var body = (TextBox)row.Children[1];
        // 结果必须能拖选复制,不吃内层滚动条。
        Assert.True(body.IsReadOnly);
        Assert.Equal(ScrollBarVisibility.Disabled, ScrollViewer.GetVerticalScrollBarVisibility(body));
        Assert.Contains("界面只显示前 4000 字符", body.Text);
    });

    [Fact]
    public void EmptyResultKeepsOnlyCommandLine() => Sta.Run(() =>
    {
        var group = new AgentPanel.ToolGroupRow(expanded: true);
        var entry = group.Begin("$ touch x", isCommand: true);

        entry.Done(null, null);

        var row = (StackPanel)Entries(group).Children[0];
        Assert.Single(row.Children);
    });
}
