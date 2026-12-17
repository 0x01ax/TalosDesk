using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

namespace TalosDesk.Localization;

/// <summary>
/// 语言切换时把已经建好的界面原地翻译一遍。
/// 新建的控件由 XAML 标记扩展 / 代码里的 <see cref="Loc.T"/> 直接给出当前语言,
/// 这里只管切换前就在的窗口、对话框和弹出层。只翻文本属性,不碰可编辑输入与终端内容。
/// </summary>
public static class LocWalker
{
    public static void TranslateAll(bool toEnglish)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var window in desktop.Windows)
        {
            if (window is null)
                continue;
            TranslateControl(window, toEnglish);
            Walk(window, toEnglish, visited);
        }
    }

    private static void Walk(object node, bool toEnglish, HashSet<object> visited)
    {
        if (!visited.Add(node))
            return;

        if (node is Control control)
            TranslateControl(control, toEnglish);

        if (node is ILogical logical)
        {
            foreach (var child in logical.LogicalChildren)
                Walk(child, toEnglish, visited);
        }

        if (node is Visual visual)
        {
            foreach (var child in visual.GetVisualChildren())
                Walk(child, toEnglish, visited);
        }
    }

    private static void TranslateControl(Control control, bool toEnglish)
    {
        switch (control)
        {
            case Window window:
                window.Title = Loc.Translate(window.Title, toEnglish);
                break;

            case TextBlock textBlock when textBlock.Text is { Length: > 0 } text:
                textBlock.Text = Loc.Translate(text, toEnglish);
                break;

            case TextBox textBox:
                if (textBox.PlaceholderText is { Length: > 0 } watermark)
                    textBox.PlaceholderText = Loc.Translate(watermark, toEnglish);
                // 可编辑输入框里是用户的内容;只读/selectable 是展示文本,跟着翻。
                if ((textBox.IsReadOnly || textBox.Classes.Contains("selectable")) &&
                    textBox.Text is { Length: > 0 } boxText)
                    textBox.Text = Loc.Translate(boxText, toEnglish);
                break;
        }

        if (control is ContentControl { Content: string content } && content.Length > 0)
            control.SetCurrentValue(ContentControl.ContentProperty, Loc.Translate(content, toEnglish));

        if (control is HeaderedContentControl { Header: string header } && header.Length > 0)
            control.SetCurrentValue(HeaderedContentControl.HeaderProperty, Loc.Translate(header, toEnglish));
        else if (control is HeaderedSelectingItemsControl { Header: string header2 } && header2.Length > 0)
            control.SetCurrentValue(HeaderedSelectingItemsControl.HeaderProperty, Loc.Translate(header2, toEnglish));

        if (control is Avalonia.Controls.ToolTip tip)
            _ = tip;

        if (ToolTip.GetTip(control) is string tipText && tipText.Length > 0)
            ToolTip.SetTip(control, Loc.Translate(tipText, toEnglish));
    }
}
