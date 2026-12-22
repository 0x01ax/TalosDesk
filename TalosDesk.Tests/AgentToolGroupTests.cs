using Avalonia.Controls;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 工具调用合组:一轮(一个问题)只占一行,展开才看每条命令与结果。
/// Avalonia 版折叠头是 AgentFoldHeader,展开状态用体部 IsVisible 表示;
/// 碰界面元素的部分全部派发到 headless UI 线程。
/// </summary>
public class AgentToolGroupTests
{
    private static AgentFoldHeader Header(AgentToolGroup group) =>
        Assert.IsType<AgentFoldHeader>(group.Root.Children[0]);

    private static Border Body(AgentToolGroup group) =>
        Assert.IsType<Border>(group.Root.Children[1]);

    private static StackPanel Entries(AgentToolGroup group) =>
        Assert.IsType<StackPanel>(Body(group).Child);

    [Fact]
    public void StartsCollapsedByDefault() => AvaloniaUi.Run(() =>
    {
        var group = new AgentToolGroup(expanded: false);

        Assert.False(Body(group).IsVisible);
        Assert.False(Header(group).Expanded);
    });

    [Fact]
    public void FirstEntryStaysCollapsedAndCountsCommands() => AvaloniaUi.Run(() =>
    {
        var group = new AgentToolGroup(expanded: false);

        group.Begin("$ uname -a", isCommand: true);

        // 跑起来也不摊开:收起只累计数,要看就点标题。
        Assert.False(Body(group).IsVisible);
        Assert.Equal("1 条命令", Header(group).Text);
    });

    [Fact]
    public void DoneFillsCommandAndResultAndTotalsTime() => AvaloniaUi.Run(() =>
    {
        var group = new AgentToolGroup(expanded: false);
        var entry = group.Begin("$ uname -a", isCommand: true);

        entry.Done("Linux box 6.1", TimeSpan.FromMilliseconds(120));

        var row = Assert.IsType<StackPanel>(Entries(group).Children[0]);
        Assert.Equal("$ uname -a · 0.1s", ((TextBox)row.Children[0]).Text);
        Assert.Equal("Linux box 6.1", ((TextBox)row.Children[1]).Text);
        Assert.Equal("1 条命令 · 0.1s", Header(group).Text);
    });

    [Fact]
    public void NonCommandToolSwitchesNoun() => AvaloniaUi.Run(() =>
    {
        var group = new AgentToolGroup(expanded: true);
        group.Begin("$ ls", isCommand: true);

        group.Begin("sftp_read", isCommand: false);

        Assert.Equal("2 条操作", Header(group).Text);
    });

    [Fact]
    public void FinishCollapsesToSingleLine() => AvaloniaUi.Run(() =>
    {
        var group = new AgentToolGroup(expanded: true);
        var entry = group.Begin("$ echo hi", isCommand: true);
        entry.Done("hi", TimeSpan.FromMilliseconds(100));

        group.Finish();

        Assert.False(Body(group).IsVisible);
        Assert.Equal("1 条命令 · 0.1s", Header(group).Text);
    });

    [Fact]
    public void ResultIsSelectableAndCapped() => AvaloniaUi.Run(() =>
    {
        var group = new AgentToolGroup(expanded: true);
        var entry = group.Begin("$ cat big", isCommand: true);

        entry.Done(new string('x', 5000), null);

        var row = Assert.IsType<StackPanel>(Entries(group).Children[0]);
        var body = (TextBox)row.Children[1];
        // 结果必须能拖选复制:挂 selectable 样式(只读、透明、无边框)。
        Assert.Contains("selectable", body.Classes);
        Assert.Contains("界面只显示前 4000 字符", body.Text);
    });

    [Fact]
    public void EmptyResultKeepsOnlyCommandLine() => AvaloniaUi.Run(() =>
    {
        var group = new AgentToolGroup(expanded: true);
        var entry = group.Begin("$ touch x", isCommand: true);

        entry.Done(null, null);

        var row = Assert.IsType<StackPanel>(Entries(group).Children[0]);
        Assert.Single(row.Children);
    });
}
