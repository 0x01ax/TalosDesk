using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using TalosDesk.Hosts;
using Path = System.Windows.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>
/// Vault 的全部可用分区。顺序就是左侧导航里从上到下的顺序。
/// </summary>
public enum VaultSection
{
    Hosts,
    Monitor,
    Keys,
    Proxies,
    Snippets,
    Notes,
    PortForwarding,
    KnownHosts,
    Logs,
}

/// <summary>
/// 左侧工作区视图。分成三块:分区导航、页面、右侧详情面板。
///
/// 这里只负责"看"和"选",连接与新建交给窗口 —— 会话的生死归 MainWindow 管,
/// 视图不该持有会话。
/// </summary>
public partial class VaultView : UserControl
{
    private sealed record NavEntry(VaultSection Section, string Label, string IconKey);

    private static readonly NavEntry[] Entries =
    {
        new(VaultSection.Hosts, "主机", "IconHosts"),
        new(VaultSection.Monitor, "监控", "IconMonitor"),
        new(VaultSection.Keys, "密钥", "IconKey"),
        new(VaultSection.Proxies, "代理档", "IconProxy"),
        new(VaultSection.Snippets, "代码片段", "IconSnippet"),
        new(VaultSection.Notes, "笔记", "IconNote"),
        new(VaultSection.PortForwarding, "端口转发", "IconPort"),
        new(VaultSection.KnownHosts, "主机指纹", "IconShield"),
        new(VaultSection.Logs, "运行日志", "IconLogs"),
    };

    private readonly Dictionary<VaultSection, Button> _navButtons = new();
    private readonly List<TextBlock> _navLabels = new();

    private HostViewMode _hostView = HostViewMode.Grid;
    private HostSort _hostSort = HostSort.Name;
    private string _hostFilter = "";
    private DeviceRecord? _selectedHost;
    private bool _navCollapsed;

    public VaultSection CurrentSection { get; private set; } = VaultSection.Hosts;

    /// <summary>用户要从这里连一台设备。窗口负责建会话、弹口令框。</summary>
    public event Action<DeviceRecord>? ConnectRequested;

    /// <summary>要新建或编辑设备。窗口负责弹窗与落盘。</summary>
    public event Action<DeviceRecord?>? EditHostRequested;

    /// <summary>要打开本机 shell。参数是 powershell / cmd。</summary>
    public event Action<string>? LocalShellRequested;

    public event Action? SettingsRequested;

    public VaultView()
    {
        InitializeComponent();
        BuildNav();
        Select(VaultSection.Hosts);

        // 转发隧道在后台建连/断开,状态回来说不准用户正停在这一页,统一由它重画。
        ForwardRunner.Instance.Changed += OnForwardStateChanged;
    }

    // ---- 导航 ----

    private void BuildNav()
    {
        foreach (var entry in Entries)
        {
            var icon = new Path { Style = GlyphStyle() };
            icon.SetResourceReference(Path.DataProperty, entry.IconKey);

            var label = new TextBlock
            {
                Text = entry.Label,
                FontSize = 12.5,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _navLabels.Add(label);

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(icon);
            row.Children.Add(label);

            var button = new Button { Style = (Style)FindResource("NavItem"), Content = row };
            // 内容本身是「图标 + 文本」的组合,不给名字的话 UIA(以及屏幕阅读器)读到的是空字符串。
            AutomationProperties.SetName(button, entry.Label);
            button.Click += (_, _) => Select(entry.Section);

            // 图标跟着按钮前景色走:选中时按钮前景变亮,图标也跟着亮。
            icon.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { Source = button });

            _navButtons[entry.Section] = button;
            NavPanel.Children.Add(button);
        }

        _navLabels.Add(NavSettingsLabel);
    }

    private Style GlyphStyle() => (Style)FindResource("Glyph");

    private void Select(VaultSection section)
    {
        CurrentSection = section;

        foreach (var (key, button) in _navButtons)
            button.Tag = key == section ? "active" : null;
        NavSettingsButton.Tag = null;

        CloseAside();
        BuildToolbar();

        PageHost.Children.Clear();
        switch (section)
        {
            case VaultSection.Hosts:
                RenderHostsPage();
                break;
            case VaultSection.KnownHosts:
                RenderKnownHostsPage();
                break;
            case VaultSection.Logs:
                RenderLogsPage();
                break;
            case VaultSection.Monitor:
                RenderMonitorPage();
                break;
            case VaultSection.Keys:
                RenderKeysPage();
                break;
            case VaultSection.Proxies:
                RenderProxiesPage();
                break;
            case VaultSection.Snippets:
                RenderPlaceholder("代码片段",
                    "常用命令片段库还没做。", pending: true);
                break;
            case VaultSection.Notes:
                RenderPlaceholder("笔记",
                    "设备笔记现在放在设备详情的“备注”里;独立的笔记面板还没做。", pending: true);
                break;
            case VaultSection.PortForwarding:
                RenderForwardsPage();
                break;
        }
    }

    private void OnToggleNav(object sender, RoutedEventArgs e)
    {
        _navCollapsed = !_navCollapsed;
        NavColumn.Width = new GridLength(_navCollapsed ? 56 : 208);

        foreach (var label in _navLabels)
            label.Visibility = _navCollapsed ? Visibility.Collapsed : Visibility.Visible;

        NavTitlePanel.Visibility = _navCollapsed ? Visibility.Collapsed : Visibility.Visible;
        // 折叠后标题让位,折叠按钮改成靠左,不然 56px 里会挤成一团。
        NavCollapseButton.HorizontalAlignment = _navCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        NavSettingsButton.HorizontalContentAlignment = _navCollapsed
            ? HorizontalAlignment.Center
            : HorizontalAlignment.Left;
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    // ---- 工具栏 ----

    private void BuildToolbar()
    {
        ToolbarHost.Children.Clear();

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var heading = new TextBlock
        {
            Text = SectionTitle(CurrentSection),
            Style = (Style)FindResource("PageHeading"),
        };
        left.Children.Add(heading);

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (CurrentSection == VaultSection.Hosts)
        {
            // 数量用胶囊挂在标题后面:它是标题的注解,不是正文。
            var pill = new Border { Style = (Style)FindResource("CountPill") };
            pill.Child = new TextBlock
            {
                Text = DeviceStore.Instance.Devices.Count.ToString(),
                Style = (Style)FindResource("CountPillText"),
            };
            left.Children.Add(pill);

            right.Children.Add(BuildSearchBox());
            right.Children.Add(new Border { Style = (Style)FindResource("ToolDivider") });
            right.Children.Add(BuildViewSwitch());
            right.Children.Add(BuildSortButton());
            right.Children.Add(new Border { Style = (Style)FindResource("ToolDivider") });
            right.Children.Add(BuildPrimaryButton("新建主机", "IconPlus", () => EditHostRequested?.Invoke(null)));
            right.Children.Add(BuildGhostButton("本机终端", () => LocalShellRequested?.Invoke("powershell")));
        }
        else if (CurrentSection == VaultSection.Monitor)
        {
            right.Children.Add(BuildPrimaryButton("采集全部", "IconBolt", () => _ = CollectAllAsync()));
        }
        else if (CurrentSection == VaultSection.Keys)
        {
            AddCountPill(left, KeyStore.Instance.Keys.Count);
            right.Children.Add(BuildPrimaryButton("登记私钥", "IconKey", AddKey));
        }
        else if (CurrentSection == VaultSection.PortForwarding)
        {
            AddCountPill(left, ForwardStore.Instance.Rules.Count);
            right.Children.Add(BuildPrimaryButton("新建规则", "IconPlus", () =>
            {
                var owner = Window.GetWindow(this);
                if (ForwardDialog.TryAsk(owner, null, out _))
                    RefreshForwards();
            }));
        }
        else if (CurrentSection == VaultSection.Proxies)
        {
            AddCountPill(left, ProxyStore.Instance.Proxies.Count);
            right.Children.Add(BuildPrimaryButton("新建代理档", "IconPlus", AddProxy));
        }

        ToolbarHost.Children.Add(left);
        ToolbarHost.Children.Add(right);
    }

    /// <summary>标题后面的数量胶囊:它是标题的注解,不是正文。</summary>
    private void AddCountPill(StackPanel left, int count)
    {
        var pill = new Border { Style = (Style)FindResource("CountPill") };
        pill.Child = new TextBlock
        {
            Text = count.ToString(),
            Style = (Style)FindResource("CountPillText"),
        };
        left.Children.Add(pill);
    }

    private static string SectionTitle(VaultSection section) => section switch
    {
        VaultSection.Hosts => "主机",
        VaultSection.Monitor => "监控",
        VaultSection.Keys => "密钥",
        VaultSection.Proxies => "代理档",
        VaultSection.Snippets => "代码片段",
        VaultSection.Notes => "笔记",
        VaultSection.PortForwarding => "端口转发",
        VaultSection.KnownHosts => "主机指纹",
        VaultSection.Logs => "运行日志",
        _ => "",
    };

    private FrameworkElement BuildSearchBox()
    {
        var box = new TextBox
        {
            Width = 176,
            Text = _hostFilter,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontFamily = (FontFamily)FindResource("UiFont"),
            FontSize = 12,
            Padding = new Thickness(0),
        };
        box.SetResourceReference(TextBox.ForegroundProperty, "TextBrush");
        box.SetResourceReference(TextBox.CaretBrushProperty, "AccentBrush");

        // 占位文字:WPF 的 TextBox 没有 watermark,叠一层不可点的 TextBlock 自己画。
        var hint = new TextBlock
        {
            Text = "搜索主机",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        hint.Visibility = string.IsNullOrEmpty(box.Text) ? Visibility.Visible : Visibility.Collapsed;

        var field = new Grid();
        field.Children.Add(box);
        field.Children.Add(hint);

        box.TextChanged += (_, _) =>
        {
            hint.Visibility = string.IsNullOrEmpty(box.Text) ? Visibility.Visible : Visibility.Collapsed;
            _hostFilter = box.Text.Trim();
            RenderHostsPage();
        };

        var icon = new Path { Style = GlyphStyle(), Margin = new Thickness(0, 0, 7, 0) };
        icon.SetResourceReference(Path.DataProperty, "IconSearch");
        icon.Width = 13;
        icon.Height = 13;

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(icon);
        row.Children.Add(field);

        var shell = new Border
        {
            Height = 30,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(0, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = row,
        };
        shell.SetResourceReference(Border.BackgroundProperty, "BgInsetBrush");
        shell.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        // 聚焦时描边转强调色:光标进没进来,不用试就知道。
        box.GotFocus += (_, _) => shell.SetResourceReference(Border.BorderBrushProperty, "AccentLineBrush");
        box.LostFocus += (_, _) => shell.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return shell;
    }

    private FrameworkElement BuildViewSwitch()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        panel.Children.Add(BuildSegButton("IconGrid", HostViewMode.Grid, "网格"));
        panel.Children.Add(BuildSegButton("IconList", HostViewMode.List, "列表"));
        panel.Children.Add(BuildSegButton("IconTree", HostViewMode.Tree, "树形"));

        // 三个按钮包一层内凹底:一眼能看出它们是一组互斥选项。
        return new Border
        {
            Style = (Style)FindResource("SegGroup"),
            Margin = new Thickness(0, 0, 2, 0),
            Child = panel,
        };
    }

    private Button BuildSegButton(string iconKey, HostViewMode mode, string tip)
    {
        var icon = new Path
        {
            Style = GlyphStyle(),
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(1),
        };
        icon.SetResourceReference(Path.DataProperty, iconKey);
        // 图标颜色跟着按钮的前景色走,选中时不会只有底板亮、图标还是暗的。
        icon.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1),
        });

        var button = new Button
        {
            Style = (Style)FindResource("SegButton"),
            Content = icon,
            Tag = _hostView == mode ? "active" : null,
            ToolTip = tip,
        };
        button.Click += (_, _) =>
        {
            _hostView = mode;
            BuildToolbar();
            RenderHostsPage();
        };
        return button;
    }

    private FrameworkElement BuildSortButton()
    {
        var label = new TextBlock
        {
            Text = _hostSort switch
            {
                HostSort.Recent => "最近连接",
                HostSort.Group => "按分组",
                _ => "按名称",
            },
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Control.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1),
        });

        var caret = new Path
        {
            Style = GlyphStyle(),
            Width = 10,
            Height = 10,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(6, 1, 0, 0),
        };
        caret.SetResourceReference(Path.DataProperty, "IconChevronDown");
        caret.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1),
        });

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(label);
        row.Children.Add(caret);

        var button = new Button
        {
            Style = (Style)FindResource("OutlineButton"),
            Content = row,
            Margin = new Thickness(0, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark") };
        menu.Items.Add(BuildMenuItem("按名称", () => ApplySort(HostSort.Name)));
        menu.Items.Add(BuildMenuItem("按最近连接", () => ApplySort(HostSort.Recent)));
        menu.Items.Add(BuildMenuItem("按分组", () => ApplySort(HostSort.Group)));
        button.ContextMenu = menu;
        button.Click += (_, _) =>
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        };
        return button;
    }

    private void ApplySort(HostSort sort)
    {
        _hostSort = sort;
        RenderHostsPage();
    }

    private Button BuildPrimaryButton(string text, string iconKey, Action onClick)
    {
        var icon = new Path
        {
            Style = GlyphStyle(),
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 6, 0),
        };
        icon.SetResourceReference(Path.DataProperty, iconKey);
        icon.SetResourceReference(Shape.StrokeProperty, "OnAccentBrush");

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "OnAccentBrush");
        row.Children.Add(icon);
        row.Children.Add(label);

        var button = new Button
        {
            Style = (Style)FindResource("PrimaryButton"),
            Content = row,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => onClick();
        return button;
    }

    private Button BuildGhostButton(string text, Action onClick)
    {
        var label = new TextBlock { Text = text, FontSize = 12 };
        label.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Control.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1),
        });

        var button = new Button
        {
            Style = (Style)FindResource("OutlineButton"),
            Content = label,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => onClick();
        return button;
    }

    private MenuItem BuildMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header, Style = (Style)FindResource("MenuItemDark") };
        item.Click += (_, _) => action();
        return item;
    }

    // ---- 通用页面件 ----

    private void RenderPlaceholder(string title, string detail, bool pending = false)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(18, 16, 18, 16),
            Margin = new Thickness(0, 0, 0, 10),
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        card.BorderThickness = new Thickness(1);

        var stack = new StackPanel();
        var head = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        head.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(head);
        if (pending)
        {
            var chip = new Border { Style = (Style)FindResource("ChipBorder"), Margin = new Thickness(8, 0, 0, 0) };
            chip.Child = new TextBlock { Text = "未实现", Style = (Style)FindResource("ChipText") };
            header.Children.Add(chip);
        }

        var body = new TextBlock { Text = detail, FontSize = 12, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        body.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        stack.Children.Add(header);
        stack.Children.Add(body);
        card.Child = stack;
        PageHost.Children.Add(card);
    }

    private void RenderKnownHostsPage()
    {
        var entries = KnownHosts.List();
        if (entries.Count == 0)
        {
            RenderPlaceholder("还没有主机指纹",
                "第一次连上某台设备时会记下它的主机密钥指纹,记在这里。");
            return;
        }

        foreach (var entry in entries)
        {
            var target = new TextBlock { Text = entry.Target, FontSize = 12.5 };
            target.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

            var fingerprint = new TextBlock
            {
                Text = entry.Fingerprint,
                FontSize = 11,
                Margin = new Thickness(0, 3, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            fingerprint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

            var remove = new Button
            {
                Style = (Style)FindResource("FlatButton"),
                Content = new TextBlock { Text = "移除", FontSize = 11.5 },
                VerticalAlignment = VerticalAlignment.Center,
            };
            ((TextBlock)remove.Content).SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
            remove.Click += (_, _) =>
            {
                KnownHosts.Remove(entry.Host, entry.Port);
                Select(VaultSection.KnownHosts);
            };

            PageHost.Children.Add(BuildRow(target, fingerprint, remove));
        }
    }

    private void RenderLogsPage()
    {
        string text;
        try
        {
            text = System.IO.File.Exists(AppLog.FilePath)
                ? string.Join(Environment.NewLine, System.IO.File.ReadLines(AppLog.FilePath).TakeLast(300))
                : "";
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            text = $"读日志失败: {ex.Message}";
        }

        var path = new TextBlock { Text = AppLog.FilePath, FontSize = 11, Margin = new Thickness(0, 0, 0, 10) };
        path.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        PageHost.Children.Add(path);

        var body = new TextBlock
        {
            Text = string.IsNullOrEmpty(text) ? "日志还是空的。" : text,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
        };
        body.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        PageHost.Children.Add(body);
    }

    /// <summary>列表里的一行:左主文、右动作。中间那段当作次要信息挂在主文下面。</summary>
    private Border BuildRow(FrameworkElement primary, FrameworkElement secondary, FrameworkElement action)
    {
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(primary);
        stack.Children.Add(secondary);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(stack);
        Grid.SetColumn(action, 1);
        grid.Children.Add(action);

        var row = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(12, 9, 10, 9),
            Margin = new Thickness(0, 0, 0, 6),
            Child = grid,
        };
        row.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        return row;
    }

    // ---- 对外 ----

    /// <summary>设备清单变了(新建/编辑/删除/连接过)之后调,重建当前页面。</summary>
    public void ReloadHosts()
    {
        BuildToolbar();
        if (CurrentSection == VaultSection.Hosts)
            RenderHostsPage();
        else if (CurrentSection == VaultSection.KnownHosts)
            RenderKnownHostsPage();

        // 详情面板是叠在列表旁的独立区,RenderHostsPage 不会碰它。编辑后若不重刷,
        // 用户眼前的详情还是旧值 —— 从详情面板点「编辑」保存,看着就像「没生效」。
        RefreshAside();
    }

    public void ShowSection(VaultSection section) => Select(section);
}
