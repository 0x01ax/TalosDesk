using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using TalosDesk.Hosts;
using TalosDesk.Sessions;

namespace TalosDesk.Chrome;

/// <summary>
/// 左侧常驻的那棵树。
///
/// 【它是什么】
/// MobaXterm 那种「左边一棵树,右边一片内容」的骨架。树上分三组:
///   · 会话 —— 已经开着的会话
///   · 主机 —— 主机树(按分组),单击打开主机页,双击直接连
///   · 工具 —— 监控/密钥/代理档/片段/笔记/转发/指纹/日志/SFTP
/// 选中树上的一项,右边的内容区就跟着换。
///
/// 【为什么自己画,不用 TreeView】
/// TreeView 的默认样式跟这套界面不搭(缩进、连接线、选中态都要重新覆盖),
/// 而且我们要的行有三种形状:会话行、主机行、工具行。直接用 StackPanel 拼行更省事,
/// 排版也完全可控。
///
/// 【数据从哪来】
/// 这棵树只负责「显示」和「发事件」,自己不持有会话 —— 会话的生死归 MainWindow。
/// </summary>
public partial class SessionTree : UserControl
{
    /// <summary>选中了一项(会话 / 工具页面)。</summary>
    public event Action<TreeSelection>? SelectionChanged;

    /// <summary>用户双击了一台主机,要求连过去。</summary>
    public event Action<DeviceRecord>? HostActivated;

    /// <summary>用户要求新建一个会话。</summary>
    public event Action? NewSessionRequested;

    /// <summary>树里选中的东西。</summary>
    public abstract class TreeSelection
    {
        private TreeSelection()
        {
        }

        /// <summary>选中了某个会话。</summary>
        public sealed class Session(SessionTab tab) : TreeSelection
        {
            public SessionTab Tab { get; } = tab;
        }

        /// <summary>选中了某个工具页面(含 SFTP)。</summary>
        public sealed class Tool(ToolKind kind) : TreeSelection
        {
            public ToolKind Kind { get; } = kind;
        }
    }

    /// <summary>工具页面的种类。</summary>
    public enum ToolKind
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
        Sftp,
    }

    private IReadOnlyList<SessionTab> _tabs = Array.Empty<SessionTab>();
    private IReadOnlyCollection<SessionTab> _detached = Array.Empty<SessionTab>();
    private SessionTab? _active;
    private ToolKind? _tool;

    /// <summary>折叠时要藏起来的文字(折叠后只剩图标)。</summary>
    private readonly List<UIElement> _collapsible = new();

    private bool _collapsed;

    private static readonly (ToolKind Kind, string Label, string IconKey)[] ToolSections =
    {
        (ToolKind.Hosts, "主机", "IconHosts"),
        (ToolKind.Monitor, "监控", "IconMonitor"),
        (ToolKind.Keys, "密钥", "IconKey"),
        (ToolKind.Proxies, "代理档", "IconProxy"),
        (ToolKind.Snippets, "代码片段", "IconSnippet"),
        (ToolKind.Notes, "笔记", "IconNote"),
        (ToolKind.PortForwarding, "端口转发", "IconPort"),
        (ToolKind.KnownHosts, "主机指纹", "IconShield"),
        (ToolKind.Logs, "运行日志", "IconLogs"),
        (ToolKind.Sftp, "文件传输", "IconSftp"),
    };

    public SessionTree()
    {
        InitializeComponent();
        BuildToolRows();
    }

    /// <summary>
    /// 重建整棵树。
    ///
    /// 树不大(会话 + 主机 + 10 个工具),每次全量重建比维护增量简单得多,
    /// 也不会出现「会话关了但树里还留着一条」这种不同步。
    /// </summary>
    /// <param name="tabs">所有会话(含分离出去的)。</param>
    /// <param name="detached">其中哪些已经被剥离到独立窗口了。</param>
    /// <param name="active">当前激活的会话。</param>
    /// <param name="tool">当前选中的工具页面(没有就 null)。</param>
    public void Rebuild(IReadOnlyList<SessionTab> tabs, IReadOnlyCollection<SessionTab> detached,
        SessionTab? active, ToolKind? tool)
    {
        _tabs = tabs;
        _detached = detached;
        _active = active;
        _tool = tool;

        _collapsible.Clear();
        BuildSessionRows();
        BuildHostRows();
        BuildToolRows();
        ApplyCollapsed();
    }

    // ---- 会话组 ----

    private void BuildSessionRows()
    {
        SessionList.Children.Clear();

        if (_tabs.Count == 0)
        {
            SessionList.Children.Add(new TextBlock
            {
                Text = "还没有打开的会话",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("TextFaintBrush"),
                Margin = new Thickness(22, 4, 10, 6),
            });
            return;
        }

        // 分离出去的会话**也在树上** —— 它有自己的窗口,但从这里能一眼看到
        // 「那个会话还开着,在另一个窗口里」。只是给它加个标记,免得用户以为主窗口能切过去。
        foreach (var tab in _tabs)
            SessionList.Children.Add(BuildSessionRow(tab));
    }

    /// <summary>一个会话行:状态点 + 标题 + 分屏标记。</summary>
    private Button BuildSessionRow(SessionTab tab)
    {
        var detached = _detached.Contains(tab);

        var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 7, 0) };
        // 断开过的会话用红点,还没连上用灰点,活着用绿点 —— 跟标签条一套语义。
        dot.SetResourceReference(Shape.FillProperty,
            tab.IsDisconnected ? "DangerBrush" : tab.IsAlive ? "OkBrush" : "TextFaintBrush");

        var title = new TextBlock
        {
            Text = detached ? $"{tab.Title} · 独立窗口" : tab.Title,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _collapsible.Add(title);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(dot);
        row.Children.Add(title);

        // 分屏的会话标一下 —— 它占两块地方,用户得知道。
        if (tab.IsSplit)
        {
            var badge = new TextBlock
            {
                Text = "分屏",
                FontSize = 10,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("TextFaintBrush"),
            };
            row.Children.Add(badge);
        }

        var chip = new Button
        {
            Style = (Style)FindResource("TreeItem"),
            Content = row,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ToolTip = detached
                ? $"{tab.Title} —— 已经在独立窗口里,关掉那个窗口就会回到这里"
                : tab.Title,
        };

        if (ReferenceEquals(tab, _active))
            chip.Tag = "active";

        AutomationProperties.SetName(chip, tab.Title);
        chip.Click += (_, _) => SelectionChanged?.Invoke(new TreeSelection.Session(tab));

        return chip;
    }

    // ---- 主机组 ----

    private void BuildHostRows()
    {
        HostList.Children.Clear();

        var hosts = DeviceStore.Instance.Devices;
        if (hosts.Count == 0)
        {
            HostList.Children.Add(new TextBlock
            {
                Text = "还没有保存的设备",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("TextFaintBrush"),
                Margin = new Thickness(22, 4, 10, 6),
            });
            return;
        }

        var grouped = hosts
            .GroupBy(h => string.IsNullOrWhiteSpace(h.Group) ? "未分组" : h.Group)
            .OrderBy(g => g.Key == "未分组" ? 1 : 0)
            .ThenBy(g => g.Key, StringComparer.CurrentCulture);

        foreach (var group in grouped)
        {
            HostList.Children.Add(BuildGroupHeader(group.Key, group.Count()));

            foreach (var host in group.OrderBy(h => string.IsNullOrWhiteSpace(h.Name) ? h.Host : h.Name,
                         StringComparer.CurrentCulture))
            {
                HostList.Children.Add(BuildHostRow(host));
            }
        }
    }

    /// <summary>一个主机行:首字母方块 + 名字 + 协议。</summary>
    private Button BuildHostRow(DeviceRecord host)
    {
        var avatar = new Border
        {
            Style = (Style)FindResource("AvatarBox"),
            Width = 18,
            Height = 18,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = host.Initial,
                Style = (Style)FindResource("AvatarText"),
                FontSize = 10,
            },
        };

        var label = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(host.Name) ? host.Host : host.Name,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        _collapsible.Add(label);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(avatar);
        row.Children.Add(label);

        // 协议标在右边 —— 一眼看出这台是 SSH 还是 RDP。
        var proto = new TextBlock
        {
            Text = host.ProtocolName,
            FontSize = 10,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("TextFaintBrush"),
        };
        row.Children.Add(proto);

        var chip = new Button
        {
            Style = (Style)FindResource("TreeItem"),
            Content = row,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ToolTip = $"{host.Target} · {host.ProtocolName}(双击连接)",
        };

        // UIA 名字取**显示出来的那个**。有的设备没起名字,界面上显示的是地址,
        // 这时名字不能留空 —— 自动化脚本(以及屏幕阅读器)得能认出这一行。
        AutomationProperties.SetName(chip, label.Text);

        // 单击 = 打开主机页看详情;双击 = 直接连。
        chip.Click += (_, _) => SelectionChanged?.Invoke(new TreeSelection.Tool(ToolKind.Hosts));
        chip.MouseDoubleClick += (_, _) => HostActivated?.Invoke(host);

        return chip;
    }

    /// <summary>分组标题行(主机树里的分组名)。</summary>
    private Border BuildGroupHeader(string name, int count)
    {
        var text = new TextBlock
        {
            Text = name,
            FontSize = 10.5,
            Foreground = (Brush)FindResource("TextFaintBrush"),
        };
        _collapsible.Add(text);

        var pill = new Border
        {
            Style = (Style)FindResource("CountPill"),
            Margin = new Thickness(5, 0, 0, 0),
            Child = new TextBlock
            {
                Text = count.ToString(),
                Style = (Style)FindResource("CountPillText"),
            },
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(text);
        row.Children.Add(pill);

        return new Border
        {
            Margin = new Thickness(8, 8, 8, 2),
            Child = row,
        };
    }

    // ---- 工具组 ----

    private void BuildToolRows()
    {
        if (ToolList is null)
            return;

        ToolList.Children.Clear();

        foreach (var (kind, label, iconKey) in ToolSections)
        {
            var chip = new Button
            {
                Style = (Style)FindResource("TreeItem"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };

            var icon = new Path { Style = (Style)FindResource("GlyphFit") };
            icon.SetResourceReference(Path.DataProperty, iconKey);
            // 图标跟着按钮前景色走:选中时按钮前景变亮,图标也跟着亮。
            icon.SetBinding(Shape.StrokeProperty,
                new Binding(nameof(Control.Foreground)) { Source = chip });

            var text = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                Margin = new Thickness(9, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _collapsible.Add(text);

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(icon);
            row.Children.Add(text);
            chip.Content = row;

            if (_tool == kind)
                chip.Tag = "active";

            AutomationProperties.SetName(chip, label);
            chip.Click += (_, _) => SelectionChanged?.Invoke(new TreeSelection.Tool(kind));

            ToolList.Children.Add(chip);
        }
    }

    // ---- 折叠 ----

    /// <summary>树上「+」:新建一个会话。</summary>
    private void OnNewSession(object sender, RoutedEventArgs e) => NewSessionRequested?.Invoke();

    private void OnToggleCollapse(object sender, RoutedEventArgs e)
    {
        _collapsed = !_collapsed;
        ApplyCollapsed();
        ColumnWidthChanged?.Invoke(_collapsed);
    }

    /// <summary>折叠状态变了:文字藏掉,只剩图标。</summary>
    private void ApplyCollapsed()
    {
        foreach (var element in _collapsible)
            element.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;

        // 折叠后:三个组标题和分组标题都藏掉,只留图标。
        SessionHeader.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        HostHeader.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        ToolHeader.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;    }

    /// <summary>折叠状态变了 —— 宿主据此改左列宽度。</summary>
    public event Action<bool>? ColumnWidthChanged;
}
