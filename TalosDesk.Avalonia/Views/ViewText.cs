using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// 代码构筑的可拖选只读文本,对齐 WPF 侧 SelectableText.Plain。
/// 走 TextBox.selectable 样式:只读、透明、无边框,拖选 + Ctrl+C 是原生行为。
/// 外层滚动交给宿主 ScrollViewer。
/// </summary>
internal static class ViewText
{
    public static TextBox Plain(
        string text, double fontSize = 10.5, string brushKey = "TextBrush",
        bool mono = false, bool wrap = true)
    {
        var box = new TextBox
        {
            Classes = { "selectable" },
            Text = text,
            FontSize = fontSize,
            Foreground = ThemeLookup.Brush(brushKey),
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        if (mono)
            box.FontFamily = ThemeLookup.Font("MonoFont");

        return box;
    }
}
