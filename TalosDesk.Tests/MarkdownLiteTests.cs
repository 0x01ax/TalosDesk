using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 轻量 Markdown:代码块/标题/列表/行内记号。
/// Avalonia 版逐行一块(SelectableTextBlock),代码块是等宽只读 TextBox;
/// 碰界面的部分全部派发到 headless UI 线程。
/// </summary>
public class MarkdownLiteTests
{
    private static StackPanel Render(string text) => Assert.IsType<StackPanel>(AgentMarkdown.Render(text));

    private static List<SelectableTextBlock> TextLines(StackPanel panel) =>
        panel.Children.OfType<SelectableTextBlock>().ToList();

    private static TextBox CodeText(StackPanel panel) =>
        Assert.IsType<TextBox>(Assert.IsType<Border>(panel.Children[^1]).Child);

    [Fact]
    public void FencedCodeBecomesMonoBlockWithoutLanguageTag() => AvaloniaUi.Run(() =>
    {
        var panel = Render("看这个:\n```bash\nls -la\n```");

        // 代码块是等宽只读文本块,语言标记不进正文。
        var code = CodeText(panel);
        Assert.Equal("ls -la", code.Text);
        Assert.DoesNotContain("bash", code.Text);
        Assert.Contains("selectable", code.Classes);
    });

    [Fact]
    public void MultiLineCodeKeepsLineBreaks() => AvaloniaUi.Run(() =>
    {
        var panel = Render("```\nline1\nline2\n```");

        var code = CodeText(panel);
        Assert.Equal("line1\nline2", (code.Text ?? "").ReplaceLineEndings("\n"));
    });

    [Fact]
    public void PlainTextOutsideFenceStaysText() => AvaloniaUi.Run(() =>
    {
        var panel = Render("第一行\n第二行");

        var lines = TextLines(panel);
        Assert.Equal(2, lines.Count);
        Assert.Equal("第一行", lines[0].Text);
        Assert.Equal("第二行", lines[1].Text);
    });

    [Fact]
    public void InlineCodeAndBoldAreRendered() => AvaloniaUi.Run(() =>
    {
        var panel = Render("用 `ls` 看 **目录**");

        var line = Assert.Single(TextLines(panel));
        // 行内记号只去记号、保留原文。
        Assert.Equal("用 ls 看 目录", line.Text);
        Assert.DoesNotContain("`", line.Text);
        Assert.DoesNotContain("**", line.Text);
    });

    [Fact]
    public void HeadingsLoseHashesAndGainWeight() => AvaloniaUi.Run(() =>
    {
        var panel = Render("## 标题");

        var line = Assert.Single(TextLines(panel));
        Assert.Equal("标题", line.Text);
        Assert.Equal(FontWeight.SemiBold, line.FontWeight);
    });

    [Fact]
    public void ListItemsGetBullet() => AvaloniaUi.Run(() =>
    {
        var panel = Render("- 甲\n* 乙");

        var lines = TextLines(panel);
        Assert.Equal(2, lines.Count);
        Assert.StartsWith("•", lines[0].Text);
        Assert.Contains("甲", lines[0].Text);
        Assert.StartsWith("•", lines[1].Text);
        Assert.Contains("乙", lines[1].Text);
    });

    [Fact]
    public void UnmatchedMarkersDoNotSwallowText() => AvaloniaUi.Run(() =>
    {
        // 单个 * 原样保留;落单的反引号只去记号,不吞后头的字。
        var panel = Render("价格 5*3 和 `未闭合");

        var line = Assert.Single(TextLines(panel));
        Assert.Equal("价格 5*3 和 未闭合", line.Text);
    });

    [Fact]
    public void EmptyInputGivesEmptyDocument() => AvaloniaUi.Run(() =>
    {
        Assert.Empty(Render("").Children);
    });

    [Fact]
    public void RenderedBodyIsSelectable() => AvaloniaUi.Run(() =>
    {
        // 自由复制的底子:正文可选中、代码块 TextBox 挂 selectable 样式(只读、透明、无边框)。
        var panel = Render("随便一句话");

        Assert.IsType<SelectableTextBlock>(Assert.Single(panel.Children));

        var codePanel = Render("```\nhi\n```");
        var code = CodeText(codePanel);
        Assert.Contains("selectable", code.Classes);

        // 挂进窗口让样式生效:selectable 把 TextBox 设成只读。
        var window = new Window { Width = 300, Height = 200, Content = codePanel };
        window.Show();
        // 已经在 UI 线程上:直接泵队列,别再派发一次(会自锁)。
        Dispatcher.UIThread.RunJobs(null);
        Assert.True(code.IsReadOnly);
        window.Close();
    });
}
