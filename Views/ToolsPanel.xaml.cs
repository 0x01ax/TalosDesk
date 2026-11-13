using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TalosDesk.Views;

/// <summary>
/// 左边竖条「工具」那一格的内容:十个工作区页面的清单。
///
/// 【为什么不用 ListBox】
/// 这几行不是数据绑定出来的,是固定的十个入口。
/// 拿 ListBox 的话还得管选中态样式,而这里的"选中"其实是
/// 「当前内容区显示的是哪个页面」—— 那是外面的状态,不是这一栏自己的。
/// </summary>
public partial class ToolsPanel : UserControl
{
    /// <summary>一项工具。</summary>
    public sealed record ToolItem(string Label, string IconKey, object Tag);

    /// <summary>用户点了某一项。</summary>
    public event Action<ToolItem>? Selected;

    /// <summary>按钮 → 它代表的那一项。选中态靠这个找回对应项。</summary>
    private readonly Dictionary<Button, ToolItem> _items = new();

    public ToolsPanel()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 填入工具清单。
    ///
    /// 清单由外部给 —— 工具的种类是窗口的状态(和 SessionTree.ToolKind 对应),
    /// 放在这个控件里就等于把业务的枚举抄一份,以后加工具得改两个地方。
    /// </summary>
    public void SetItems(IReadOnlyList<ToolItem> items)
    {
        List.Children.Clear();
        _items.Clear();

        foreach (var item in items)
        {
            var button = BuildRow(item);
            _items[button] = item;
            List.Children.Add(button);
        }
    }

    /// <summary>点亮当前正在看的那一项。</summary>
    public void SetActive(object? tag)
    {
        foreach (var (button, item) in _items)
        {
            // 【用 Tag="active" 而不是改 Background】
            // TreeItem 样式里已经有一条 Tag="active" 的触发器负责底色,
            // 自己改 Background 的话,鼠标移上去时的悬停色会把它盖掉,选中态就闪没了。
            button.Tag = Equals(item.Tag, tag) ? "active" : null;
        }
    }

    private Button BuildRow(ToolItem item)
    {
        var icon = new Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 14,
            Height = 14,
            Margin = new Thickness(0, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            // 【必须置空 Fill】Path 的 Fill 默认是黑色,封闭几何不置空会变成黑块。
            Fill = Brushes.Transparent,
        };
        icon.SetResourceReference(Path.DataProperty, item.IconKey);
        icon.SetResourceReference(Shape.StrokeProperty, "TextFaintBrush");

        var label = new TextBlock
        {
            Text = item.Label,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(icon);
        row.Children.Add(label);

        var button = new Button
        {
            Style = (Style)FindResource("TreeItem"),
            Content = row,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ToolTip = item.Label,
        };

        AutomationProperties.SetName(button, item.Label);
        button.Click += (_, _) => Selected?.Invoke(item);

        return button;
    }
}
