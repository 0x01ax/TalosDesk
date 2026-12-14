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
    // Paragraph 的 ContentEnd 带一个段落回车,取可见文本时去掉。
    private static string TextOf(TextElement element) =>
        new TextRange(element.ContentStart, element.ContentEnd).Text.TrimEnd('\r', '\n');

    [Fact]
    public void FencedCodeBecomesMonoBlockWithoutLanguageTag() => Sta.Run(() =>
    {
        var box = MarkdownLite.Render("看这个:\n```bash\nls -la\n```");

        // 代码块是流内段落(可折行、可选中),不是内嵌控件
        var code = box.Document.Blocks.OfType<Paragraph>().Last();
        Assert.Equal("ls -la", TextOf(code));
        Assert.DoesNotContain("bash", TextOf(code));
    });

    [Fact]
    public void MultiLineCodeKeepsLineBreaks() => Sta.Run(() =>
    {
        var box = MarkdownLite.Render("```\nline1\nline2\n```");

        var code = box.Document.Blocks.OfType<Paragraph>().Single();
        Assert.Single(code.Inlines.OfType<LineBreak>());
        Assert.Equal("line1\r\nline2", TextOf(code));
    });

    [Fact]
    public void PlainTextOutsideFenceStaysText() => Sta.Run(() =>
    {
        var box = MarkdownLite.Render("第一行\n第二行");

        var lines = box.Document.Blocks.OfType<Paragraph>().ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal("第一行", TextOf(lines[0]));
        Assert.Equal("第二行", TextOf(lines[1]));
    });

    [Fact]
    public void InlineCodeAndBoldAreRendered() => Sta.Run(() =>
    {
        var box = MarkdownLite.Render("用 `ls` 看 **目录**");

        var line = box.Document.Blocks.OfType<Paragraph>().Single();
        var bold = line.Inlines.OfType<Bold>().Single();
        Assert.Equal("目录", new TextRange(bold.ContentStart, bold.ContentEnd).Text);
        // 行内代码是独立 Run,正文里不再带反引号。
        Assert.DoesNotContain("`", TextOf(line));
        Assert.True(line.Inlines.OfType<Run>().Count() >= 3);
    });

    [Fact]
    public void HeadingsLoseHashesAndGainWeight() => Sta.Run(() =>
    {
        var box = MarkdownLite.Render("## 标题");

        var line = box.Document.Blocks.OfType<Paragraph>().Single();
        Assert.Equal("标题", TextOf(line));
        Assert.Equal(FontWeights.SemiBold, line.FontWeight);
    });

    [Fact]
    public void ListItemsGetBullet() => Sta.Run(() =>
    {
        var box = MarkdownLite.Render("- 甲\n* 乙");

        var lines = box.Document.Blocks.OfType<Paragraph>().ToList();
        Assert.Equal(2, lines.Count);
        Assert.StartsWith("•", TextOf(lines[0]));
        Assert.Contains("甲", TextOf(lines[0]));
        Assert.StartsWith("•", TextOf(lines[1]));
    });

    [Fact]
    public void UnmatchedMarkersStayLiteral() => Sta.Run(() =>
    {
        // 没闭合的 ` 和 ** 不该吞字,原样显示。
        var box = MarkdownLite.Render("价格 5*3 和 `未闭合");

        var line = box.Document.Blocks.OfType<Paragraph>().Single();
        Assert.Equal("价格 5*3 和 `未闭合", TextOf(line));
    });

    [Fact]
    public void EmptyInputGivesEmptyDocument() => Sta.Run(() =>
    {
        Assert.Empty(MarkdownLite.Render("").Document.Blocks);
    });

    [Fact]
    public void RenderedBodyIsSelectable() => Sta.Run(() =>
    {
        // 自由复制的底子:正文控件必须可选中、只读,且不带内层滚动条。
        var box = MarkdownLite.Render("随便一句话");

        Assert.True(box.IsReadOnly);
        Assert.Equal(ScrollBarVisibility.Disabled, ScrollViewer.GetVerticalScrollBarVisibility(box));
    });
}
