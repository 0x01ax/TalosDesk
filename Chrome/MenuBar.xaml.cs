using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Shell;
namespace TalosDesk.Chrome;

/// <summary>
/// 顶部菜单栏。
///
/// 【它是什么】
/// 一排一级菜单(文件/编辑/查看/工具/标签页/窗口/帮助)。点一级项弹出一个子菜单。
/// 菜单项只负责「描述动作」,动作由外部给 —— 这个控件自己不连任何东西,
/// 免得菜单栏变成第二个 MainWindow。
///
/// 【为什么不用 WPF 原生 Menu】
/// 原生 Menu 的下拉由系统绘制,边框、阴影、选中底色都不受资源字典控制 ——
/// 深色主题下会冒出一块白底系统控件。项目里已有的 ContextMenu 自绘样式
/// (MenuDark / MenuItemDark)解决过这个问题,这里复用同一套视觉语言。
///
/// 【子菜单的种类】
///   · 普通项   —— 点了执行一个动作
///   · 分隔线   —— 两组动作之间
///   · 勾选项   —— 开关型(「显示菜单栏」这类),勾状态跟着外部给
/// </summary>
public partial class MenuBar : UserControl
{
    /// <summary>一个子菜单项。</summary>
    public sealed class Entry
    {
        /// <summary>显示的文字。空串表示这是一条分隔线。</summary>
        public string Header { get; init; } = "";

        /// <summary>点击时执行的动作。分隔线没有动作。</summary>
        public Action? Action { get; init; }

        /// <summary>这是不是一个开关型菜单项。</summary>
        public bool IsCheckable { get; init; }

        /// <summary>开关当前是不是打开的。只有 IsCheckable 时才有意义。</summary>
        public bool IsChecked { get; init; }

        /// <summary>快捷键提示(显示在右侧,比如 "Ctrl+N")。</summary>
        public string? Hint { get; init; }
    }

    /// <summary>一个一级菜单。</summary>
    public sealed class TopMenu
    {
        /// <summary>一级项显示的文字。</summary>
        public string Header { get; init; } = "";

        /// <summary>这个一级菜单下面的所有项。</summary>
        public IReadOnlyList<Entry> Entries { get; init; } = Array.Empty<Entry>();
    }

    private readonly List<Button> _topButtons = new();
    private Popup? _popup;
    private Button? _openButton;

    public MenuBar()
    {
        InitializeComponent();
    }

    /// <summary>重建整条菜单栏。菜单内容会变(比如主题项跟着当前主题走),所以每次全量重建。</summary>
    public void SetMenus(IReadOnlyList<TopMenu> menus)
    {
        ItemsHost.Children.Clear();
        _topButtons.Clear();
        _popup = null;
        _openButton = null;

        foreach (var menu in menus)
        {
            var button = new Button
            {
                Style = (Style)FindResource("MenuBarItem"),
                Content = new TextBlock { Text = menu.Header, FontSize = 14, FontWeight = FontWeights.Medium },
                Tag = "closed",
            };

            // 菜单栏在标题栏行里,属于非客户区 —— 不标这一句点击会被当成拖窗。
            WindowChrome.SetIsHitTestVisibleInChrome(button, true);

            AutomationProperties.SetName(button, menu.Header);

            button.Click += (_, _) => Toggle(button, menu);
            _topButtons.Add(button);
            ItemsHost.Children.Add(button);
        }
    }

    /// <summary>点一级项:开着的就关掉,关着的就弹出来。</summary>
    private void Toggle(Button button, TopMenu menu)
    {
        if (_popup is not null && ReferenceEquals(_openButton, button))
        {
            Close();
            return;
        }

        Close();
        Open(button, menu);
    }

    private void Open(Button button, TopMenu menu)
    {
        _openButton = button;
        button.Tag = "open";

        var panel = BuildPanel(menu);
        var popup = new Popup
        {
            Child = panel,
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
            // 面板外面留了一圈给阴影的透明边,往左上偏回去让菜单贴着按钮下方。
            VerticalOffset = -6,
            HorizontalOffset = -10,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            // 点外面自动收回去。Popup 默认 StaysOpen=true,不设这个
            // 菜单会一直挂着 —— 注释里写了「点外面关掉」但以前没真做。
            StaysOpen = false,
        };
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_popup, popup))
            {
                _popup = null;
                _openButton = null;
                button.Tag = "closed";
            }
        };

        _popup = popup;
        popup.IsOpen = true;

        // 弹窗打开后,焦点给它 —— 不然按方向键还是回车都作用不到菜单上。
        panel.Focus();
    }

    private void Close()
    {
        if (_popup is not null)
        {
            _popup.IsOpen = false;
            _popup = null;
        }

        if (_openButton is not null)
        {
            _openButton.Tag = "closed";
            _openButton = null;
        }
    }

    /// <summary>造出下拉面板:macOS Big Sur 式毛玻璃圆角浮层,里面一行行菜单项。</summary>
    private FrameworkElement BuildPanel(TopMenu menu)
    {
        var stack = new StackPanel { Orientation = Orientation.Vertical };

        foreach (var entry in menu.Entries)
        {
            if (entry.Header.Length == 0)
            {
                stack.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(10, 5, 10, 5),
                    Background = (Brush)FindResource("LineBrush"),
                });
                continue;
            }

            stack.Children.Add(BuildEntry(entry));
        }

        var panel = new Border
        {
            Background = (Brush)FindResource("MenuGlassBrush"),
            BorderBrush = (Brush)FindResource("MenuGlassBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(6),
            MinWidth = 244,
            MaxHeight = 480,
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = stack,
            },
            Effect = new DropShadowEffect
            {
                BlurRadius = 26,
                ShadowDepth = 8,
                Direction = 270,
                Opacity = 0.32,
                Color = Colors.Black,
            },
        };

        // 留出投影空间,不然 Popup 会按内容裁剪画布把阴影切掉。
        return new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(12),
            Child = panel,
        };
    }

    /// <summary>一个菜单项:文字 + 右侧快捷键提示 + 勾选时左边一个小勾。</summary>
    private Border BuildEntry(Entry entry)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 勾选框:勾选项才有。没勾的位置留空,免得文字左边缘忽左忽右。
        Path? tick = null;
        if (entry.IsCheckable)
        {
            tick = new Path
            {
                Style = (Style)FindResource("GlyphFit"),
                Width = 12,
                Height = 12,
                // 勾的形状只有这一处用,不值得单独进主题资源。
                Data = Geometry.Parse("M 2.5,6 L 5.5,9 L 10,3"),
                // Path 默认 Fill 是黑的,闭合路径不置空就变成一个黑块。
                Fill = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = entry.IsChecked ? Visibility.Visible : Visibility.Collapsed,
            };
            tick.SetResourceReference(Shape.StrokeProperty, "TextBrush");
            Grid.SetColumn(tick, 0);
            grid.Children.Add(tick);
        }

        var text = new TextBlock
        {
            Text = entry.Header,
            FontSize = 14.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        TextBlock? hint = null;
        if (!string.IsNullOrEmpty(entry.Hint))
        {
            hint = new TextBlock
            {
                Text = entry.Hint,
                FontSize = 12.5,
                Margin = new Thickness(24, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            Grid.SetColumn(hint, 2);
            grid.Children.Add(hint);
        }

        var border = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(7),
            Margin = new Thickness(0, 1, 0, 1),
            Padding = new Thickness(9, 8, 10, 8),
            Child = grid,
            Cursor = Cursors.Hand,
        };

        border.MouseLeftButtonUp += (_, _) =>
        {
            Close();
            entry.Action?.Invoke();
        };

        // 悬停:macOS 蓝底白字,提示文字与勾一起反白。
        border.MouseEnter += (_, _) =>
        {
            border.Background = (Brush)FindResource("AccentBrush");
            text.SetResourceReference(TextBlock.ForegroundProperty, "OnAccentBrush");
            hint?.SetResourceReference(TextBlock.ForegroundProperty, "OnAccentBrush");
            tick?.SetResourceReference(Shape.StrokeProperty, "OnAccentBrush");
        };
        border.MouseLeave += (_, _) =>
        {
            border.Background = Brushes.Transparent;
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            hint?.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            tick?.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        };

        return border;
    }
}
