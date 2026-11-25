using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace TalosDesk.Agent;

/// <summary>
/// 轻量 Markdown:代码块、行内代码、加粗、标题、列表。
/// 不引完整渲染器 —— 运维回答里就这几样常用,其余按原文显示。
/// </summary>
internal static class MarkdownLite
{
    public static StackPanel Render(string text)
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

    private static Border CodeBlock(string code)
    {
        var block = new TextBlock
        {
            Text = code,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        block.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");

        var border = new Border
        {
            Child = block,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 2, 0, 6),
        };
        border.SetResourceReference(Border.BackgroundProperty, "BgBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return border;
    }

    private static TextBlock TextLine(string line)
    {
        var trimmed = line.TrimStart();
        var block = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            LineHeight = 19,
            Margin = new Thickness(0, 0, 0, 3),
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var content = trimmed;
        if (trimmed.StartsWith("### "))
        {
            content = trimmed[4..];
            block.FontSize = 12.5;
            block.FontWeight = FontWeights.SemiBold;
        }
        else if (trimmed.StartsWith("## ") || trimmed.StartsWith("# "))
        {
            content = trimmed[(trimmed.IndexOf(' ') + 1)..];
            block.FontSize = 13.5;
            block.FontWeight = FontWeights.SemiBold;
        }
        else if (trimmed.StartsWith("- ") || trimmed.StartsWith("* "))
        {
            content = "•  " + trimmed[2..];
        }

        AddInlines(block, content);
        return block;
    }

    /// <summary>行内:**加粗** 与 `代码`,其余原样。</summary>
    private static void AddInlines(TextBlock block, string text)
    {
        var i = 0;
        var plain = new System.Text.StringBuilder();

        void Flush()
        {
            if (plain.Length > 0)
            {
                block.Inlines.Add(new Run(plain.ToString()));
                plain.Clear();
            }
        }

        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    Flush();
                    var code = new Run(text[(i + 1)..end]);
                    code.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont");
                    code.SetResourceReference(TextElement.BackgroundProperty, "BgBrush");
                    block.Inlines.Add(code);
                    i = end + 1;
                    continue;
                }
            }
            else if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    Flush();
                    block.Inlines.Add(new Bold(new Run(text[(i + 2)..end])));
                    i = end + 2;
                    continue;
                }
            }

            plain.Append(text[i]);
            i++;
        }

        Flush();
    }
}