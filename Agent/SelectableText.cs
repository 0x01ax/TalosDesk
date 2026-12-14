using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace TalosDesk.Agent;

/// <summary>
/// 可自由选中的文本:气泡正文、工具结果都走这里,不再只能点「复制」按钮。
/// 只读控件、透明底、无边框、不显光标,内层滚动条全部禁掉,
/// 滚轮与翻页交给外层 DialogScroll 统一管。
/// </summary>
internal static class SelectableText
{
    /// <summary>
    /// 纯文本:等宽可选的命令行/结果。行高交给控件自己算,不硬套 TextBlock 的值。
    /// wrap=false 用于原本靠 TextTrimming 单行截断的位置。
    /// </summary>
    public static TextBox Plain(
        string text, double fontSize = 12.5, string brushKey = "TextBrush", bool mono = false,
        bool wrap = true)
    {
        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            IsUndoEnabled = false,
            IsTabStop = false,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            FontSize = fontSize,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        box.SetResourceReference(Control.ForegroundProperty, brushKey);
        if (mono)
            box.SetResourceReference(Control.FontFamilyProperty, "MonoFont");

        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Disabled);
        RouteWheelOuter(box);
        return box;
    }

    /// <summary>富文本(行内加粗/行内代码),用只读 RichTextBox 承载 FlowDocument,选择与复制是原生行为。</summary>
    public static RichTextBox Rich(FlowDocument document)
    {
        var box = new RichTextBox
        {
            Document = document,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            IsUndoEnabled = false,
            IsTabStop = false,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Top,
        };

        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Disabled);
        RouteWheelOuter(box);
        return box;
    }

    /// <summary>
    /// 文本框自带内层 ScrollViewer,滚轮会被它吞掉(哪怕滚动条已禁用),
    /// 光标停在气泡上就滚不动对话。这里把滚轮原样转给外层 ScrollViewer。
    /// </summary>
    private static void RouteWheelOuter(UIElement element)
    {
        element.PreviewMouseWheel += (sender, e) =>
        {
            var parent = VisualTreeHelper.GetParent((DependencyObject)sender);
            while (parent is not null && parent is not ScrollViewer)
                parent = VisualTreeHelper.GetParent(parent);
            if (parent is not ScrollViewer outer)
                return;

            e.Handled = true;
            outer.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = outer,
            });
        };
    }
}
