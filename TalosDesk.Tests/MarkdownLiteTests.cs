using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 轻量 Markdown:代码块/行内代码/加粗/标题/列表。
/// 碰 WPF 元素,全部走 STA。
/// </summary>
public class MarkdownLiteTests
{
    // TextBlock 走 Inlines 渲染后 .Text 恒为空串,取可见文本要走 TextRange。
    private static string TextOf(TextBlock line) => new TextRange(line.ContentStart, line.ContentEnd).Text;

    [Fact]
    public void FencedCodeBecomesMonoBlockWithoutLanguageTag() => Sta.Run(() =>
    {
        var panel = MarkdownLite.Render("看这个:\n```bash\nls -la\n```");

        var border = panel.Children.OfType<Border>().Single();
        var block = (TextBlock)border.Child;
        Assert.Equal("ls -la", block.Text);
    });

    [Fact]
    public void PlainTextOutsideFenceStaysText() => Sta.Run(() =>
    {
        var panel = MarkdownLite.Render("第一行\n第二行");

        var lines = panel.Children.OfType<TextBlock>().ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal("第一行", TextOf(lines[0]));
        Assert.Equal("第二行", TextOf(lines[1]));
    });

    [Fact]
    public void InlineCodeAndBoldAreRendered() => Sta.Run(() =>
    {
        var panel = MarkdownLite.Render("用 `ls` 看 **目录**");

        var line = panel.Children.OfType<TextBlock>().Single();
        var bold = line.Inlines.OfType<Bold>().Single();
        Assert.Equal("目录", new TextRange(bold.ContentStart, bold.ContentEnd).Text);
        // 行内代码是独立 Run,正文里不再带反引号。
        Assert.DoesNotContain("`", TextOf(line));
        Assert.True(line.Inlines.OfType<Run>().Count() >= 3);
    });

    [Fact]
    public void HeadingsLoseHashesAndGainWeight() => Sta.Run(() =>
    {
        var panel = MarkdownLite.Render("## 标题");

        var line = panel.Children.OfType<TextBlock>().Single();
        Assert.Equal("标题", TextOf(line));
        Assert.Equal(FontWeights.SemiBold, line.FontWeight);
    });

    [Fact]
    public void ListItemsGetBullet() => Sta.Run(() =>
    {
        var panel = MarkdownLite.Render("- 甲\n* 乙");

        var lines = panel.Children.OfType<TextBlock>().ToList();
        Assert.Equal(2, lines.Count);
        Assert.StartsWith("•", TextOf(lines[0]));
        Assert.Contains("甲", TextOf(lines[0]));
        Assert.StartsWith("•", TextOf(lines[1]));
    });

    [Fact]
    public void UnmatchedMarkersStayLiteral() => Sta.Run(() =>
    {
        // 没闭合的 ` 和 ** 不该吞字,原样显示。
        var panel = MarkdownLite.Render("价格 5*3 和 `未闭合");

        var line = panel.Children.OfType<TextBlock>().Single();
        Assert.Equal("价格 5*3 和 `未闭合", TextOf(line));
    });

    [Fact]
    public void EmptyInputGivesEmptyPanel() => Sta.Run(() =>
    {
        Assert.Empty(MarkdownLite.Render("").Children);
    });
}