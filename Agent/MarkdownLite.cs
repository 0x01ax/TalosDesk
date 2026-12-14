using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace TalosDesk.Agent;

/// <summary>
/// 轻量 Markdown:代码块、行内代码、加粗、标题、列表。
/// 不引完整渲染器 —— 运维回答里就这几样常用,其余按原文显示。
///
/// 输出 FlowDocument 而不是一堆 TextBlock:回答正文必须能拖选复制,
/// 而只有 RichTextBox/FlowDocument 能同时保住行内样式与原生选择行为。
/// </summary>
internal static class MarkdownLite
{
    public static RichTextBox Render(string text)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            ColumnWidth = double.PositiveInfinity,
            FontSize = 12.5,
            LineHeight = 19,
            TextAlignment = TextAlignment.Left,
        };
        doc.SetResourceReference(TextElement.ForegroundProperty, "TextBrush");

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

                doc.Blocks.Add(CodeBlock(code.TrimEnd()));
            }
            else
            {
                foreach (var line in parts[i].ReplaceLineEndings("\n").Split('\n'))
                {
                    if (line.Trim().Length == 0)
                        continue;
                    doc.Blocks.Add(TextLine(line));
                }
            }
        }

        return SelectableText.Rich(doc);
    }

    /// <summary>
    /// 代码块:等宽字体 + 深底描边。不走 BlockUIContainer —— 内嵌控件按自身宽度布局,
    /// 长行会被直接裁掉;段落随文档宽度自动折行,选择也不出问题。
    /// </summary>
    private static Block CodeBlock(string code)
    {
        var paragraph = new Paragraph
        {
            FontSize = 11.5,
            LineHeight = 17,
            Margin = new Thickness(0, 2, 0, 8),
            Padding = new Thickness(8, 6, 8, 6),
            BorderThickness = new Thickness(1),
        };
        paragraph.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont");
        paragraph.SetResourceReference(TextElement.BackgroundProperty, "BgBrush");
        paragraph.SetResourceReference(Block.BorderBrushProperty, "LineBrush");

        var lines = code.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
                paragraph.Inlines.Add(new LineBreak());
            paragraph.Inlines.Add(new Run(lines[i]));
        }
        return paragraph;
    }

    private static Paragraph TextLine(string line)
    {
        var trimmed = line.TrimStart();
        var paragraph = new Paragraph
        {
            Margin = new Thickness(0, 0, 0, 3),
            FontSize = 12.5,
            LineHeight = 19,
        };

        var content = trimmed;
        if (trimmed.StartsWith("### "))
        {
            content = trimmed[4..];
            paragraph.FontWeight = FontWeights.SemiBold;
        }
        else if (trimmed.StartsWith("## ") || trimmed.StartsWith("# "))
        {
            content = trimmed[(trimmed.IndexOf(' ') + 1)..];
            paragraph.FontSize = 13.5;
            paragraph.FontWeight = FontWeights.SemiBold;
        }
        else if (trimmed.StartsWith("- ") || trimmed.StartsWith("* "))
        {
            content = "•  " + trimmed[2..];
        }

        AddInlines(paragraph, content);
        return paragraph;
    }

    /// <summary>行内:**加粗** 与 `代码`,其余原样。</summary>
    private static void AddInlines(Paragraph paragraph, string text)
    {
        var i = 0;
        var plain = new System.Text.StringBuilder();

        void Flush()
        {
            if (plain.Length > 0)
            {
                paragraph.Inlines.Add(new Run(plain.ToString()));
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
                    paragraph.Inlines.Add(code);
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
                    paragraph.Inlines.Add(new Bold(new Run(text[(i + 2)..end])));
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
