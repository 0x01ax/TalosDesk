using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TalosDesk.Theming;
using TalosDesk.Views;

namespace TalosDesk.Agent;

/// <summary>
/// 轻量 Markdown:代码块、标题、列表。对齐 WPF 壳 Agent/MarkdownLite。
///
/// Avalonia 的 SelectableTextBlock 只能整段一种样式(行内混排要动 Inlines,12.x 上
/// 行为不稳),所以这里**逐行一块**:行内 ** 与 ` 只去掉记号、保留原文 —— 回答正文
/// 能选中复制是第一位的,样式是第二位的。代码块单独给底与描边。
/// </summary>
internal static class AgentMarkdown
{
    public static Control Render(string text)
    {
        var panel = new StackPanel();

        var parts = text.Split("```");
        for (var i = 0; i < parts.Length; i++)
        {
            if (i % 2 == 1)
            {
                // 围栏里是代码:去掉首行的语言标记,等宽深底。
                var code = parts[i];
                var firstBreak = code.IndexOf('\n');
                if (firstBreak >= 0 && firstBreak <= 20 && !code[..firstBreak].Contains(' '))
                    code = code[(firstBreak + 1)..];

                panel.Children.Add(CodeBlock(code.TrimEnd()));
            }
            else
            {
                foreach (var line in parts[i].ReplaceLineEndings("\n").Split('\n'))
                {
                    if (line.Trim().Length == 0)
                        continue;
                    panel.Children.Add(TextLine(line));
                }
            }
        }

        return panel;
    }

    /// <summary>代码块:等宽字体 + 深底描边;整块可拖选复制。</summary>
    private static Border CodeBlock(string code) => new()
    {
        Background = ThemeLookup.Brush("BgBrush"),
        BorderBrush = ThemeLookup.Brush("LineBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(8, 6),
        Margin = new Thickness(0, 2, 0, 8),
        Child = ViewText.Plain(code, AgentUi.MonoFont, "TextBrush", mono: true),
    };

    private static SelectableTextBlock TextLine(string line)
    {
        var trimmed = line.TrimStart();
        var block = new SelectableTextBlock
        {
            FontSize = AgentUi.BodyFont,
            LineHeight = AgentUi.BodyLineHeight,
            Foreground = ThemeLookup.Brush("TextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 3),
        };

        var content = trimmed;
        if (trimmed.StartsWith("### "))
        {
            content = trimmed[4..];
            block.FontWeight = FontWeight.SemiBold;
        }
        else if (trimmed.StartsWith("## ") || trimmed.StartsWith("# "))
        {
            content = trimmed[(trimmed.IndexOf(' ') + 1)..];
            block.FontSize = AgentUi.HeadingFont;
            block.FontWeight = FontWeight.SemiBold;
        }
        else if (trimmed.StartsWith("- ") || trimmed.StartsWith("* "))
        {
            content = "•  " + trimmed[2..];
        }

        block.Text = StripInline(content);
        return block;
    }

    /// <summary>行内标记只去记号:`代码`、**加粗** 都按原字显示。</summary>
    private static string StripInline(string text)
    {
        if (!text.Contains('*') && !text.Contains('`'))
            return text;

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '`')
                continue;
            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i++;
                continue;
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }
}
