using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Theming;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>
/// 左边竖条「工具」那一格的内容:十个工作区页面的清单。
/// 对齐 WPF 壳 Views/ToolsPanel.xaml.cs。
///
/// 这几行不是数据绑定出来的,是固定的十个入口。
/// 选中态其实是「当前内容区显示的是哪个页面」—— 那是外面的状态,不是这一栏自己的。
/// </summary>
public partial class ToolsPanel : UserControl
{
    /// <summary>一项工具。</summary>
    public sealed record ToolItem(string Label, string IconKey, object Tag);

    /// <summary>用户点了某一项。</summary>
    public event Action<ToolItem>? Selected;

    /// <summary>按钮 → 它代表的那一项。选中态靠这个找回对应项。</summary>
    private readonly Dictionary<Button, ToolItem> _items = new();

    private IReadOnlyList<ToolItem> _source = Array.Empty<ToolItem>();
    private object? _activeTag;

    public ToolsPanel()
    {
        InitializeComponent();
    }

    /// <summary>填入工具清单。清单由外部给,这里不抄业务的枚举。</summary>
    public void SetItems(IReadOnlyList<ToolItem> items)
    {
        _source = items;
        List.Children.Clear();
        _items.Clear();

        foreach (var item in items)
        {
            var button = BuildRow(item);
            _items[button] = item;
            List.Children.Add(button);
        }

        SetActive(_activeTag);
    }

    /// <summary>点亮当前正在看的那一项。</summary>
    public void SetActive(object? tag)
    {
        _activeTag = tag;
        foreach (var (button, item) in _items)
        {
            // 用 Tag="active" 而不是改 Background:样式里那条选择器负责底色,
            // 自己改的话,悬停色会把它盖掉,选中态就闪没了。
            button.Tag = Equals(item.Tag, tag) ? "active" : null;
        }
    }

    /// <summary>换主题后按快照色重画。</summary>
    public void Refresh() => SetItems(_source);

    private Button BuildRow(ToolItem item)
    {
        var icon = new Path
        {
            Width = 14,
            Height = 14,
            Margin = new Thickness(0, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
            // Path 的 Fill 默认是黑色,封闭几何不置空会变成黑块。
            Fill = Brushes.Transparent,
            Data = ThemeLookup.IconGeometry(item.IconKey),
            Stroke = ThemeLookup.Brush("TextFaintBrush"),
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };

        var label = new TextBlock
        {
            Text = Loc.T(item.Label),
            FontSize = 10.5,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(icon);
        row.Children.Add(label);

        var button = new Button
        {
            Classes = { "treeItem" },
            Content = row,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        ToolTip.SetTip(button, Loc.T(item.Label));

        AutomationProperties.SetName(button, Loc.T(item.Label));
        button.Click += (_, _) => Selected?.Invoke(item);

        return button;
    }
}
