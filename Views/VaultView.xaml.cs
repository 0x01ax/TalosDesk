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
/// 工作区视图。纯内容区:工具栏 + 页面 + 右侧详情面板。
///
/// 这里只负责"看"和"选",连接与新建交给窗口 —— 会话的生死归 MainWindow 管,
/// 视图不该持有会话。
///
/// 【原来左边那根分区导航没了】
/// 那些分区(主机/监控/密钥/…)挪到主窗口左侧那棵树里了(见 Chrome/SessionTree)。
/// 这里只管渲染页面,当前显示哪一页由外部调 <see cref="ShowSection"/> 决定。
/// </summary>
public partial class VaultView : UserControl
{
    private HostViewMode _hostView = HostViewMode.Grid;
    private HostSort _hostSort = HostSort.Name;
    private string _hostFilter = "";
    private DeviceRecord? _selectedHost;

    public VaultSection CurrentSection { get; private set; } = VaultSection.Hosts;

    /// <summary>用户要从这里连一台设备。窗口负责建会话、弹口令框。</summary>
    public event Action<DeviceRecord>? ConnectRequested;

    /// <summary>要新建或编辑设备。窗口负责弹窗与落盘。</summary>
    public event Action<DeviceRecord?>? EditHostRequested;

    /// <summary>要打开本机 shell。参数是 powershell / cmd。</summary>
    public event Action<string>? LocalShellRequested;

    public VaultView()
    {
        InitializeComponent();
        Select(VaultSection.Hosts);

        // 转发隧道在后台建连/断开,状态回来说不准用户正停在这一页,统一由它重画。
        ForwardRunner.Instance.Changed += OnForwardStateChanged;
    }

    // ---- 导航 ----

    private Style GlyphStyle() => (Style)FindResource("Glyph");

    private void Select(VaultSection section)
    {
        CurrentSection = section;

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

            right.Children.Add(BuildFilterChip());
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

    /// <summary>
    /// 主机页的过滤条件。
    ///
    /// 【★ 为什么这里没有搜索框】
    /// 左边那棵树顶上已经有一个「搜索主机」了,过滤的是同一批主机。
    /// 两个框做同一件事,用户会:
    ///   · 在左边敲了关键词,右边列表没动 —— 以为左边那个坏了;
    ///   · 在右边敲了关键词,左树没动 —— 以为搜索没生效。
    ///
    /// 所以只留左边那一个。这边的过滤条件由外部灌进来
    /// (见 <see cref="ApplyHostFilter"/>),两边永远一致。
    /// </summary>
    public void ApplyHostFilter(string keyword)
    {
        var next = keyword?.Trim() ?? string.Empty;
        if (next == _hostFilter)
            return;

        _hostFilter = next;

        if (CurrentSection == VaultSection.Hosts)
            RenderHostsPage();
    }

    /// <summary>当前生效的过滤关键词。给外部读(比如状态栏提示)。</summary>
    public string HostFilter => _hostFilter;

    /// <summary>
    /// 工具栏上那个「当前正在按什么过滤」的小条。
    ///
    /// 【★ 它替代了原来那个重复的搜索框】
    /// 左边树顶上已经有一个搜索框了,过滤的是同一批主机。
    /// 这里再放一个就是同一件事做两遍 —— 用户在一边敲字,
    /// 另一边不动,只会觉得「搜索坏了」。
    ///
    /// 所以这里不再放输入框,只做一个**只读的回显**:
    /// 有过滤时显示「按 X 过滤 · 清除」,没有过滤时整个隐藏。
    /// 用户在左边树里敲了关键词,右边能看见自己在过滤什么,
    /// 想清空也有一个明确的出口 —— 不必再跑回左边去。
    /// </summary>
    private FrameworkElement BuildFilterChip()
    {
        var chip = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 0, 5, 0),
            Height = 30,
            Margin = new Thickness(0, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = string.IsNullOrEmpty(_hostFilter) ? Visibility.Collapsed : Visibility.Visible,
        };
        chip.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");
        chip.SetResourceReference(Border.BorderBrushProperty, "AccentLineBrush");

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var icon = new Path { Style = GlyphStyle(), Margin = new Thickness(0, 0, 6, 0) };
        icon.SetResourceReference(Path.DataProperty, "IconSearch");
        icon.Width = 12;
        icon.Height = 12;
        icon.SetResourceReference(Shape.StrokeProperty, "AccentBrush");

        var label = new TextBlock
        {
            Text = _hostFilter,
            FontSize = 12,
            MaxWidth = 140,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = $"按「{_hostFilter}」过滤(在左边树的搜索框里改)",
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        // 清除:点一下把左树里的搜索框也清掉。
        var clear = new Button
        {
            Content = "×",
            FontSize = 13,
            Padding = new Thickness(4, 0, 4, 0),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = false,
            ToolTip = "清除过滤",
        };
        clear.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        clear.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        clear.Click += (_, _) => FilterCleared?.Invoke();

        // 【给「×」一个稳定的 UIA 标识】
        //
        // 界面上到处都有「×」(关标签、关搜索…),
        // 光按字符找会挑到别的那个去 —— 点错了就是「关掉一个会话」,
        // 这种误操作很伤。打个 AutomationId,脚本就知道点的是哪一个。
        System.Windows.Automation.AutomationProperties.SetAutomationId(clear, "FilterChipClear");

        row.Children.Add(icon);
        row.Children.Add(label);
        row.Children.Add(clear);
        chip.Child = row;

        return chip;
    }

    /// <summary>用户点了工具栏上的「清除过滤」。宿主负责把左树的搜索框也清掉。</summary>
    public event Action? FilterCleared;

    /// <summary>
    /// 重建工具栏 —— 过滤条件变了之后,那个回显小条得跟着换。
    ///
    /// 只在主机页重建:别的页面没有这个条,重建了也没变化。
    /// </summary>
    public void ReloadFilterChip()
    {
        if (CurrentSection != VaultSection.Hosts)
            return;

        BuildToolbar();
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

    /// <summary>
    /// 设备清单变了(新建/编辑/删除/连接过)之后调,重建当前页面。
    ///
    /// 内部自己改设备清单(比如删除)时也会走这里 —— 外面得知道清单变了,
    /// 好把左树的主机组一起重画。
    /// </summary>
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

        HostsChanged?.Invoke();
    }

    /// <summary>设备清单变了。外部据此重建左树的主机组。</summary>
    public event Action? HostsChanged;

    public void ShowSection(VaultSection section) => Select(section);
}
