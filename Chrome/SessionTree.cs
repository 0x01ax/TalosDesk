using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TalosDesk.Hosts;
using TalosDesk.Sessions;
using TalosDesk.Views;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace TalosDesk.Chrome;

/// <summary>
/// 左侧常驻的那棵树。
///
/// 【它是什么】
/// MobaXterm 那种「左边一棵树,右边一片内容」的骨架。树上分两组:
///   · 会话 —— 已经开着的会话(悬停出现「分离到独立窗口」按钮)
///   · 主机 —— 主机树(按分组),单击浮出详情,双击直接连
/// 选中树上的一项,右边的内容区就跟着换。
///
/// 【★ 工具不再在树里】
/// 工具(监控/密钥/代理档/…)原来排在树底,10 项要滚动才看得全,
/// 而且跟会话、主机混在一棵树上,层级不对。2026-11 起挪到顶栏横幅,
/// 工具是横向的,横幅就是横向的位置。树现在只管「会话」和「主机」。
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

    /// <summary>用户要求新建一台主机。</summary>
    public event Action? HostCreateRequested;

    /// <summary>用户要求在某个分组里新建主机(参数是分组名,空串 = 默认分组)。</summary>
    public event Action<string>? HostCreateInGroupRequested;

    /// <summary>用户要求编辑某台主机。</summary>
    public event Action<DeviceRecord>? HostEditRequested;

    /// <summary>用户要求删除某台主机。</summary>
    public event Action<DeviceRecord>? HostDeleteRequested;

    /// <summary>用户要求新建一个会话。</summary>
    public event Action? NewSessionRequested;

    /// <summary>用户要求把某个会话分离到独立窗口。</summary>
    public event Action<SessionTab>? DetachRequested;

    /// <summary>用户要求把已经在独立窗口里的会话收回主窗口。</summary>
    public event Action<SessionTab>? ReattachRequested;

    /// <summary>用户要求关闭某个会话。</summary>
    public event Action<SessionTab>? CloseRequested;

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

    /// <summary>
    /// 工具页面的种类。
    ///
    /// 【★ 没有「主机」这一项】
    /// 主机页整页拿掉了 —— 主机统一从左边这棵树选。
    /// 这里只列还留在工作区里的那些页面(监控/密钥/…)。
    /// </summary>
    public enum ToolKind
    {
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

    /// <summary>搜索框里的关键词,空串表示不过滤。</summary>
    private string _filter = string.Empty;

    /// <summary>折叠时要藏起来的文字(折叠后只剩图标)。</summary>
    private readonly List<UIElement> _collapsible = new();

    private bool _collapsed;

    /// <summary>
    /// 被用户收起的主机组(点分组标题切换)。从偏好加载,
    /// 切换时落盘 —— 重启、树重画都不丢。大小写不敏感,跟分组名同一套比较。
    /// </summary>
    private readonly HashSet<string> _collapsedGroups =
        new(AppPreferences.Instance.CollapsedHostGroups, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>当前浮着的主机详情浮层(没有就 null)。</summary>
    private Popup? _peek;

    /// <summary>
    /// 拖拽归组的进行中状态:按在哪台主机上、起点在哪。
    /// 检测放在树级 PreviewMouseMove —— 见 <see cref="OnTreePreviewMouseMove"/>。
    /// </summary>
    private DeviceRecord? _dragHost;
    private Button? _dragChip;
    private Point _dragStart;

    /// <summary>
    /// 单击详情的延迟定时器:等一个双击间隔再浮,
    /// 双击的第二下落在间隔内就把浮层取消掉 —— 见 <see cref="QueueHostPeek"/>。
    /// </summary>
    private DispatcherTimer? _peekTimer;
    private DeviceRecord? _peekHost;
    private FrameworkElement? _peekAnchor;

    public SessionTree()
    {
        InitializeComponent();

        // 搜索框的外观:外壳自己画,这里只管「什么时候换什么样子」。
        SearchBox.TextChanged += (_, _) => UpdateSearchChrome();
        SearchBox.GotFocus += (_, _) => UpdateSearchChrome();
        SearchBox.LostFocus += (_, _) => UpdateSearchChrome();
        SearchClear.Click += (_, _) => ClearFilter();

        UpdateSearchChrome();

        // 拖拽归组的检测挂在树级预览事件上,不挂在主机行自己身上 ——
        // 主机行是 Button,ButtonBase 按下时把左键事件标成已处理并抓走鼠标捕获,
        // 冒泡的 MouseMove 到不了行上的处理器,拖拽永远发不起来。
        // Preview 隧道从树往下走,先于一切控件内部处理,不受影响。
        PreviewMouseLeftButtonDown += OnTreePreviewMouseLeftButtonDown;
        PreviewMouseMove += OnTreePreviewMouseMove;
        PreviewMouseLeftButtonUp += (_, _) => EndHostDrag();
    }

    /// <summary>按下的是主机行才记拖拽起点;点在别处(搜索框/分组标题)不记。</summary>
    private void OnTreePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
            return;

        // 从命中的元素往上找主机行(Button)。找不到就是点在别处,不记。
        DependencyObject? node = source;
        while (node is not null and not Button)
            node = VisualTreeHelper.GetParent(node);

        if (node is Button { Tag: DeviceRecord host } chip)
        {
            _dragHost = host;
            _dragChip = chip;
            _dragStart = e.GetPosition(chip);
        }
        else
        {
            EndHostDrag();
        }
    }

    /// <summary>
    /// 按住主机行拖过阈值就发起 OLE 拖拽,落点是分组标题行。
    /// 搜索过滤时禁用 —— 过滤态下组不完整,拖进去会落到看不见的地方。
    /// </summary>
    private void OnTreePreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragHost is not { } host || _dragChip is not { } chip)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndHostDrag();
            return;
        }
        if (_filter.Length > 0)
            return;

        var pos = e.GetPosition(chip);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        EndHostDrag();

        // 发起前放掉鼠标捕获:ButtonBase 按下时抓了捕获,不放 OLE 接管不了鼠标。
        if (Mouse.Captured is not null)
            Mouse.Capture(null);

        e.Handled = true;
        var effect = DragDrop.DoDragDrop(chip, new DataObject("TalosHost", host.Id), DragDropEffects.Move);
        AppLog.Write($"[拖拽] 主机 {host.Name} 发起,结果={effect}");
    }

    private void EndHostDrag()
    {
        _dragHost = null;
        _dragChip = null;
    }

    /// <summary>
    /// 搜索框的「当前状态」:占位文字要不要让位、清除按钮要不要露出来、
    /// 外壳描边是不是强调色。
    ///
    /// 拆成单独一个方法,是因为这几件事全都在「文字变了 / 焦点变了」时变,
    /// 分开写三处的话早晚会有一个地方忘了改。
    /// </summary>
    private void UpdateSearchChrome()
    {
        var hasText = !string.IsNullOrEmpty(SearchBox.Text);
        var focused = SearchBox.IsKeyboardFocusWithin;

        // 有内容 → 藏占位文字;没内容 → 显示(聚焦时也藏,免得光标压在字上)。
        SearchHint.Visibility = hasText || focused ? Visibility.Collapsed : Visibility.Visible;

        // 清除按钮只在有内容时出现 —— 空框上挂个按钮是噪声。
        SearchClear.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

        // 聚焦 → 描边转强调色。
        SearchShell.SetResourceReference(Border.BorderBrushProperty,
            focused ? "AccentLineBrush" : "LineBrush");
    }

    /// <summary>
    /// 重建整棵树。
    ///
    /// 树不大(会话 + 主机),每次全量重建比维护增量简单得多,
    /// 也不会出现「会话关了但树里还留着一条」这种不同步。
    /// </summary>
    /// <param name="tabs">所有会话(含分离出去的)。</param>
    /// <param name="detached">其中哪些已经被剥离到独立窗口了。</param>
    /// <param name="active">当前激活的会话。</param>
    public void Rebuild(IReadOnlyList<SessionTab> tabs, IReadOnlyCollection<SessionTab> detached,
        SessionTab? active)
    {
        _tabs = tabs;
        _detached = detached;
        _active = active;

        // 树要重画了,排队中的浮层锚点即将失效,取消掉。
        CancelQueuedPeek();
        _collapsible.Clear();
        BuildSessionRows();
        BuildHostRows();
        ApplyCollapsed();
    }

    /// <summary>
    /// 设置搜索关键词。
    ///
    /// 过滤的是主机组 —— 会话不受影响:用户搜的是「找一台机器」,
    /// 不是「在会话里找」。搜到的东西直接连,不用先在会话里翻。
    ///
    /// 返回值是「过滤后还剩几台主机」,调用方拿它更新状态栏。
    /// </summary>
    public int ApplyFilter(string keyword)
    {
        _filter = keyword?.Trim() ?? string.Empty;

        CancelQueuedPeek();
        // 会话行也要重画 —— _collapsible 是整棵树共用的,
        // 只重画主机组的话,会话那一段的文字在折叠状态下会漏掉恢复。
        _collapsible.Clear();
        BuildSessionRows();
        BuildHostRows();
        ApplyCollapsed();
        return _visibleHostCount;
    }

    /// <summary>过滤后露出来的主机台数。</summary>
    private int _visibleHostCount;

    /// <summary>关键词命中一个主机吗?名字、地址、分组名都算。</summary>
    private bool Matches(DeviceRecord host, string group)
    {
        if (_filter.Length == 0)
            return true;

        return Contains(host.Name, _filter)
            || Contains(host.Host, _filter)
            || Contains(group, _filter)
            || Contains(host.ProtocolName, _filter);
    }

    private static bool Contains(string? text, string filter) =>
        !string.IsNullOrEmpty(text) &&
        text.Contains(filter, StringComparison.CurrentCultureIgnoreCase);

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

    /// <summary>
    /// 一个会话行:状态点 + 标题 + 标记 + 「分离到独立窗口」按钮。
    ///
    /// 【★ 分离入口放在这儿,而不是顶栏标签条】
    /// 「把这一块搬到独立窗口」是**关于这个会话**的动作。
    /// 挂在会话自己身上,用户悬停到哪一行就知道能对哪一块动手;
    /// 挂在顶栏标签条上就变成「先在标签条里找到它,再在标签条上右键」——
    /// 两步,而且顶栏和树画的是同一批会话,两处入口反而分不清谁是谁。
    ///
    /// 按钮平时藏着(一行放不下三个字),悬停那一行才浮出来。
    /// 已经分离出去的那一行显示「已在独立窗口」,按钮换成收回。
    ///
    /// 返回的是 Grid 而不是 Button:行里有两个可点的东西(整行 + 那个小按钮),
    /// 而 Button 不能嵌套 Button —— 点了会触发两次。
    /// </summary>
    private Grid BuildSessionRow(SessionTab tab)
    {
        var detached = _detached.Contains(tab);

        var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 7, 0) };
        // 断开过的会话用红点,还没连上用灰点,活着用绿点 —— 跟标签条一套语义。
        dot.SetResourceReference(Shape.FillProperty,
            tab.IsDisconnected ? "DangerBrush" : tab.IsAlive ? "OkBrush" : "TextFaintBrush");

        var title = new TextBlock
        {
            Text = tab.Title,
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

        // 分离出去的会话标一下 —— 它在另一个窗口里,树上的这一行点不动画面。
        if (detached)
        {
            var badge = new TextBlock
            {
                Text = "独立窗口",
                FontSize = 10,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("TextFaintBrush"),
            };
            _collapsible.Add(badge);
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

        // 右键菜单:同一批动作,给习惯右键的人留一条路。
        chip.MouseRightButtonUp += (_, _) => ShowSessionMenu(chip, tab, detached);

        // 悬停浮出来的那个小按钮。
        //
        // 它不能是 chip 的子元素 —— chip 是 Button,里面再套 Button 在 WPF 里
        // 事件会打架(点一下触发两次)。所以它跟 chip 平级放在一个 Grid 里,
        // 用列宽对齐到右边。
        var action = BuildSessionAction(tab, detached);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(chip, 0);
        Grid.SetColumn(action, 1);
        grid.Children.Add(chip);
        grid.Children.Add(action);

        return grid;
    }

    /// <summary>会话行右边那个小动作按钮(分离 / 收回)。</summary>
    private Button BuildSessionAction(SessionTab tab, bool detached)
    {
        var button = new Button
        {
            Style = (Style)FindResource("RowActionButton"),
            Margin = new Thickness(0, 0, 4, 0),
            ToolTip = detached ? "收回主窗口" : "分离到独立窗口",
        };

        var icon = new Path { Style = (Style)FindResource("GlyphFit") };
        icon.SetResourceReference(Path.DataProperty, "IconDetach");
        // 图标颜色跟着按钮前景色走:按钮换前景色,图标就跟着换。
        icon.SetBinding(Shape.StrokeProperty,
            new Binding(nameof(Control.Foreground)) { Source = button });
        button.Content = icon;

        AutomationProperties.SetName(button, detached ? "收回主窗口" : "分离到独立窗口");

        button.Click += (_, _) =>
        {
            if (detached)
                ReattachRequested?.Invoke(tab);
            else
                DetachRequested?.Invoke(tab);
        };

        return button;
    }

    // ---- 主机组 ----

    private void BuildHostRows()
    {
        HostList.Children.Clear();
        _visibleHostCount = 0;

        var hosts = DeviceStore.Instance.Devices;
        var persisted = AppPreferences.Instance.HostGroups;
        if (hosts.Count == 0 && persisted.Count == 0)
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

        // 【★ 分组文件夹化】分组 = 设备里的 Group 值 ∪ 持久化的空分组。
        // 空分组也要有标题行 —— 不然用户刚建的文件夹看不见,
        // 也没法往里拖主机。
        var byGroup = hosts
            .GroupBy(h => string.IsNullOrWhiteSpace(h.Group) ? HostGroups.Ungrouped : h.Group)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.CurrentCultureIgnoreCase);

        foreach (var name in HostGroups.Names(hosts, persisted))
        {
            var members = byGroup.TryGetValue(name, out var list) ? list : new List<DeviceRecord>();

            // 【先过滤,再决定分组要不要露头】
            // 组里有匹配的主机、或分组名本身命中关键词,都要显示 ——
            // 否则用户搜到一台机器却看不到它在哪一组,会以为搜索坏了。
            var matched = members.Where(h => Matches(h, name)).ToList();
            if (_filter.Length > 0 && matched.Count == 0 && !Contains(name, _filter))
                continue;

            HostList.Children.Add(BuildGroupHeader(name, matched.Count));
            HostList.Children.Add(BuildGroupBody(name, matched));
        }

        // 默认分组排最后。非过滤状态下就算没有它的主机也留着标题行 ——
        // 它是「拖出分组」的落点,没了它主机就拖不出来了。
        var ungrouped = byGroup.TryGetValue(HostGroups.Ungrouped, out var rest) ? rest : new List<DeviceRecord>();
        var ungroupedMatched = ungrouped.Where(h => Matches(h, HostGroups.Ungrouped)).ToList();
        if (ungroupedMatched.Count > 0 || (_filter.Length == 0 && hosts.Count > 0))
        {
            HostList.Children.Add(BuildGroupHeader(HostGroups.Ungrouped, ungroupedMatched.Count));
            HostList.Children.Add(BuildGroupBody(HostGroups.Ungrouped, ungroupedMatched));
        }

        // 搜了个空:什么都不剩 —— 说清楚是「没匹配上」而不是「树空了」。
        if (_visibleHostCount == 0 && _filter.Length > 0)
        {
            var text = new TextBlock
            {
                Text = $"没有匹配「{_filter}」的主机",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("TextFaintBrush"),
                Margin = new Thickness(22, 4, 10, 6),
                TextWrapping = TextWrapping.Wrap,
            };
            HostList.Children.Add(text);
        }
    }

    /// <summary>把一批主机按名字排序画进指定容器,顺便计数。</summary>
    private void AddHostRows(List<DeviceRecord> matched, Panel target)
    {
        foreach (var host in matched.OrderBy(h => string.IsNullOrWhiteSpace(h.Name) ? h.Host : h.Name,
                     StringComparer.CurrentCulture))
        {
            target.Children.Add(BuildHostRow(host));
            _visibleHostCount++;
        }
    }

    /// <summary>一组的主机行容器:收起时整段藏掉,只留标题行。</summary>
    private StackPanel BuildGroupBody(string name, List<DeviceRecord> matched)
    {
        var body = new StackPanel();
        AddHostRows(matched, body);
        body.Visibility = IsGroupCollapsed(name) ? Visibility.Collapsed : Visibility.Visible;
        return body;
    }

    /// <summary>搜索时强制展开 —— 匹配的主机必须看得见,收起状态搜完再恢复。</summary>
    private bool IsGroupCollapsed(string name) =>
        _filter.Length == 0 && _collapsedGroups.Contains(name);

    /// <summary>点分组标题:切换收起、落盘、重画。搜索中不响应(匹配必须可见)。</summary>
    private void ToggleGroupCollapsed(string name)
    {
        if (_filter.Length > 0)
            return;

        if (!_collapsedGroups.Add(name))
            _collapsedGroups.Remove(name);

        AppPreferences.Instance.CollapsedHostGroups = _collapsedGroups.ToList();
        AppPreferences.Instance.Save();
        Rebuild(_tabs, _detached, _active);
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
            // 拖拽检测在树级预览事件里靠 Tag 认出主机行 —— 见 OnTreePreviewMouseLeftButtonDown。
            Tag = host,
        };

        // UIA 名字取**显示出来的那个**。有的设备没起名字,界面上显示的是地址,
        // 这时名字不能留空 —— 自动化脚本(以及屏幕阅读器)得能认出这一行。
        AutomationProperties.SetName(chip, label.Text);

        // 单击 = 就地看一眼这台机器的详情;双击 = 直接连。
        //
        // 【★ 详情为什么是浮层,不是一页】
        // 主机页整页拿掉了。以前点主机会跳到主机页看详情,
        // 现在中间那块默认是本机 shell —— 让用户为了看一个字段
        // 把正在跑的会话换掉,不值当。所以详情就贴在树这一行旁边浮出来。
        //
        // 【★ 单击为什么要延迟一个双击间隔】
        // 单击立刻开浮层的话,双击的第二下会被浮层吞掉(Popup 的关闭点击
        // 不会传给底下的控件),MouseDoubleClick 永远不触发 —— 双击直连就废了。
        // 所以单击先排队,双击在间隔内到达就取消排队直接连。
        chip.Click += (_, _) => QueueHostPeek(host, chip);
        chip.MouseDoubleClick += (_, _) =>
        {
            CancelQueuedPeek();
            ClosePeek();
            HostActivated?.Invoke(host);
        };

        // 右键:这一台机器的全套动作。
        chip.MouseRightButtonUp += (_, _) => ShowHostMenu(chip, host);

        return chip;
    }

    /// <summary>
    /// 主机行的右键菜单:连接 / 编辑 / 删除。
    ///
    /// 主机页拿掉之后,这个菜单就是主机在树上的「全部操作」入口 ——
    /// 以前卡片上的那三颗按钮现在收在这儿了。
    /// </summary>
    private void ShowHostMenu(UIElement target, DeviceRecord host)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = target };

        menu.Items.Add(BuildMenuEntry("连接", () => HostActivated?.Invoke(host)));
        menu.Items.Add(BuildMenuEntry("编辑", () => HostEditRequested?.Invoke(host)));

        // 移动到分组:拖拽归组的保底路 —— 拖不动/够不着时右键也能归组。
        var move = new MenuItem { Header = "移动到分组", Style = (Style)FindResource("MenuItemDark") };
        var current = string.IsNullOrWhiteSpace(host.Group) ? HostGroups.Ungrouped : host.Group;
        foreach (var name in HostGroups.Names(DeviceStore.Instance.Devices, AppPreferences.Instance.HostGroups)
                     .Append(HostGroups.Ungrouped))
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = name },
                Style = (Style)FindResource("MenuItemDark"),
                IsChecked = SameGroup(name, current),
            };
            var captured = name;
            item.Click += (_, _) => MoveHostToGroup(host, captured);
            move.Items.Add(item);
        }
        menu.Items.Add(move);

        menu.Items.Add(new Separator());
        menu.Items.Add(BuildMenuEntry("删除", () => HostDeleteRequested?.Invoke(host)));

        menu.IsOpen = true;
    }

    /// <summary>归组落盘并重画树。拖拽落下与右键菜单共用这一条路。</summary>
    private void MoveHostToGroup(DeviceRecord host, string groupName)
    {
        var target = groupName == HostGroups.Ungrouped ? "" : groupName;
        if (SameGroup(host.Group, target))
            return;

        AppLog.Write($"[拖拽] {host.Name} 归组:「{host.Group}」→「{target}」");
        DeviceStore.Instance.MoveToGroup(host, target);

        // 落进收起的组就自动展开 —— 用户得看见主机落去了哪。
        _collapsedGroups.Remove(groupName);
        AppPreferences.Instance.CollapsedHostGroups = _collapsedGroups.ToList();
        Rebuild(_tabs, _detached, _active);
    }

    /// <summary>
    /// 单击后把详情浮层排进队列:等一个双击间隔再开。
    /// 间隔内来了第二下(双击)就取消 —— 浮层不挡双击直连。
    /// </summary>
    private void QueueHostPeek(DeviceRecord host, FrameworkElement anchor)
    {
        _peekHost = host;
        _peekAnchor = anchor;

        if (_peekTimer is null)
        {
            _peekTimer = new DispatcherTimer
            {
                // 系统的双击间隔(WPF 的 SystemParameters 没暴露它,走 GetSystemMetrics)。
                // 511 = SM_MOUSEDOUBLECLICKTIME,元数据枚举里没收录这个名字,直接给值。
                Interval = TimeSpan.FromMilliseconds(
                    PInvoke.GetSystemMetrics((SYSTEM_METRICS_INDEX)511)),
            };
            _peekTimer.Tick += (_, _) =>
            {
                _peekTimer.Stop();
                if (_peekHost is { } h && _peekAnchor is { } a)
                    ShowHostPeek(h, a);
            };
        }

        _peekTimer.Stop();
        _peekTimer.Start();
    }

    /// <summary>取消排队中的详情浮层(双击直连 / 树重画时)。</summary>
    private void CancelQueuedPeek()
    {
        _peekTimer?.Stop();
        _peekHost = null;
        _peekAnchor = null;
    }

    /// <summary>
    /// 在某一行主机旁边浮出详情。
    ///
    /// 【★ 为什么浮在树上,而不是开一页】
    /// 中间那块默认是本机 shell。用户为了看一个字段把正在跑的会话换掉,
    /// 不值当 —— 所以详情就贴在这一行旁边,看完点别处就没了。
    ///
    /// 浮层用 <see cref="Popup"/> 而不是直接往树里插一块面板:
    /// 树是纵向滚动的,插进去的话会把下面的主机顶下去,看着像列表变了。
    /// </summary>
    private void ShowHostPeek(DeviceRecord host, FrameworkElement anchor)
    {
        ClosePeek();

        var content = HostPeek.Build(
            host,
            onConnect: () => { ClosePeek(); HostActivated?.Invoke(host); },
            onEdit: () => { ClosePeek(); HostEditRequested?.Invoke(host); },
            onDelete: () => { ClosePeek(); HostDeleteRequested?.Invoke(host); });

        var shell = new Border
        {
            Width = 268,
            Child = content,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 14,
                ShadowDepth = 3,
                Opacity = 0.35,
            },
        };
        shell.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        shell.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        shell.BorderThickness = new Thickness(1);
        shell.CornerRadius = new CornerRadius(2);

        var popup = new Popup
        {
            Child = shell,
            PlacementTarget = anchor,
            Placement = PlacementMode.Right,
            AllowsTransparency = true,
            // 【★ 不能用 StaysOpen=false】它关闭浮层时会把那次点击吞掉,
            // 不传给底下的控件 —— 浮层开着时用户双击主机,第一下被吞,
            // 双击就凑不齐。改成自己开着,在窗口层看「点了外面」再关,
            // 点击照常往下传。
            StaysOpen = true,
        };

        // 点浮层外面就收起来;窗口失焦也收 —— 浮层不该跟着用户去别的应用。
        var owner = Window.GetWindow(this);
        MouseButtonEventHandler? closer = null;
        if (owner is not null)
        {
            closer = (_, e) =>
            {
                var p = e.GetPosition(shell);
                if (p.X < 0 || p.Y < 0 || p.X >= shell.ActualWidth || p.Y >= shell.ActualHeight)
                    ClosePeek();
            };
            owner.PreviewMouseDown += closer;
            owner.Deactivated += OnOwnerDeactivated;
        }

        // 关闭之后把状态和钩子都清干净,不然下一次打开会叠一个旧的。
        popup.Closed += (_, _) =>
        {
            _peek = null;
            if (owner is not null && closer is not null)
            {
                owner.PreviewMouseDown -= closer;
                owner.Deactivated -= OnOwnerDeactivated;
            }
        };

        _peek = popup;
        popup.IsOpen = true;
    }

    private void OnOwnerDeactivated(object? sender, EventArgs e) => ClosePeek();

    /// <summary>收起当前浮着的主机详情(连排队中还没浮出来的也一并取消)。</summary>
    private void ClosePeek()
    {
        CancelQueuedPeek();

        if (_peek is null)
            return;

        var popup = _peek;
        _peek = null;
        popup.IsOpen = false;
    }

    /// <summary>
    /// 分组标题行:小箭头 + 文件夹图标 + 名字 + 计数。
    ///
    /// 【★ 它现在是一个「文件夹」】单击展开/收起组内主机(箭头右=收、下=开),
    /// 右键出管理菜单(重命名/删除/在此新建),
    /// 也是主机拖拽的落点 —— 拖过来时描边亮强调色,松手就归组。
    /// BorderThickness 恒为 1(平时透明)—— 拖拽高亮时才不会把布局顶一下。
    /// </summary>
    private Border BuildGroupHeader(string name, int count)
    {
        var collapsed = IsGroupCollapsed(name);

        // 小箭头:朝右=收起,转 90° 朝下=展开 —— 状态一眼可见,
        // 也是「这一行点得动」的暗示。
        var chevron = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 8,
            Height = 8,
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = Brushes.Transparent,
            Data = Geometry.Parse("M5,3 L11,8 L5,13"),
            LayoutTransform = collapsed ? null : new RotateTransform(90),
        };
        chevron.SetResourceReference(Shape.StrokeProperty, "TextFaintBrush");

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

        // 分组名前面一个文件夹图标 —— 让「这一段是分组」这件事一眼看得出,
        // 不用只靠那一行小字。
        var icon = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 12,
            Height = 12,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            // 【必须置空 Fill】Path 的 Fill 默认是黑色,封闭几何不置空会变成黑块。
            Fill = Brushes.Transparent,
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "IconFolder");
        icon.SetResourceReference(Shape.StrokeProperty, "TextFaintBrush");

        var head = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        head.Children.Add(chevron);
        head.Children.Add(icon);
        head.Children.Add(row);

        var header = new Border
        {
            Margin = new Thickness(8, 8, 8, 2),
            // 透明底也要设 —— 不设 Background 的 Border 不吃鼠标事件,右键/拖放都落不上。
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            CornerRadius = new CornerRadius(0),
            Child = head,
            Tag = name,
            AllowDrop = true,
            Cursor = Cursors.Hand,
        };

        // 悬停给一层浅底 —— 「点得动」的反馈;离开还原透明底(透明底也要在,不然不吃鼠标)。
        header.MouseEnter += (_, _) => header.SetResourceReference(Border.BackgroundProperty, "HoverFillBrush");
        header.MouseLeave += (_, _) => header.Background = Brushes.Transparent;

        // 单击切换展开/收起。按下/抬起配对才认 ——
        // 主机拖拽落在这行时抬起不算点击,不会把刚自动展开的组又收回去。
        var pressed = false;
        header.MouseLeftButtonDown += (_, _) => pressed = true;
        header.MouseLeftButtonUp += (_, _) =>
        {
            if (pressed)
                ToggleGroupCollapsed(name);
            pressed = false;
        };

        header.MouseRightButtonUp += (_, _) => ShowGroupMenu(header, name);
        header.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent("TalosHost") ? DragDropEffects.Move : DragDropEffects.None;
            if (e.Effects == DragDropEffects.Move)
                header.SetResourceReference(Border.BorderBrushProperty, "AccentLineBrush");
            e.Handled = true;
        };
        header.DragLeave += (_, _) => header.BorderBrush = Brushes.Transparent;
        header.Drop += OnGroupDrop;

        return header;
    }

    /// <summary>分组标题行的右键菜单。「默认分组」是兜底段,不能重命名/删除。</summary>
    private void ShowGroupMenu(Border header, string name)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = header };

        menu.Items.Add(BuildMenuEntry("在此新建主机…",
            () => HostCreateInGroupRequested?.Invoke(name == HostGroups.Ungrouped ? "" : name)));

        if (name != HostGroups.Ungrouped)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(BuildMenuEntry("重命名分组", () => RenameGroup(name)));
            menu.Items.Add(BuildMenuEntry("删除分组", () => DeleteGroup(name)));
        }

        menu.IsOpen = true;
    }

    /// <summary>主机拖到分组标题上:改 Group 落盘,重画树。</summary>
    private void OnGroupDrop(object sender, DragEventArgs e)
    {
        var header = (Border)sender;
        header.BorderBrush = Brushes.Transparent;

        if (e.Data.GetData("TalosHost") is not string id)
        {
            AppLog.Write("[拖拽] 落下了,但数据里没有主机 Id");
            return;
        }

        var device = DeviceStore.Instance.Devices.FirstOrDefault(d => d.Id == id);
        if (device is null)
        {
            AppLog.Write($"[拖拽] 落下了,但清单里找不到 Id={id[..6]}");
            return;
        }

        var target = (string)header.Tag == HostGroups.Ungrouped ? "" : (string)header.Tag;
        if (string.Equals(device.Group, target, StringComparison.CurrentCultureIgnoreCase))
            return;

        MoveHostToGroup(device, (string)header.Tag);
    }

    // ---- 分组的生与死 ----

    /// <summary>「主机」标题旁的文件夹按钮:先建一个空分组。</summary>
    private void OnNewGroup(object sender, RoutedEventArgs e)
    {
        var name = PromptDialog.Ask(Window.GetWindow(this), "新建分组", "分组名称", hint: "建好后可以把主机拖进去");
        if (name is null)
            return;

        if (name == HostGroups.Ungrouped)
        {
            MessageBox.Show(Window.GetWindow(this), $"「{HostGroups.Ungrouped}」是保留名,换一个吧。", "新建分组",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var prefs = AppPreferences.Instance;
        var exists = prefs.HostGroups.Any(g => SameGroup(g, name))
            || DeviceStore.Instance.Devices.Any(d => SameGroup(d.Group, name));
        if (!exists)
        {
            prefs.HostGroups.Add(name);
            prefs.Save();
        }

        Rebuild(_tabs, _detached, _active);
    }

    private void RenameGroup(string name)
    {
        var owner = Window.GetWindow(this);
        var newName = PromptDialog.Ask(owner, "重命名分组", "新分组名称", name);
        if (newName is null || SameGroup(newName, name))
            return;

        if (newName == HostGroups.Ungrouped)
        {
            MessageBox.Show(owner, $"「{HostGroups.Ungrouped}」是保留名,换一个吧。", "重命名分组",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var devices = DeviceStore.Instance.Devices;
        var affected = devices.Where(d => SameGroup(d.Group, name)).ToList();
        var prefs = AppPreferences.Instance;

        HostGroups.Rename(devices, prefs.HostGroups, name, newName);

        // 收起状态跟着名字走,别重命名后「折叠」丢了。
        if (_collapsedGroups.Remove(name))
            _collapsedGroups.Add(newName);
        prefs.CollapsedHostGroups = _collapsedGroups.ToList();

        foreach (var device in affected)
            DeviceStore.Instance.Upsert(device);
        prefs.Save();
        Rebuild(_tabs, _detached, _active);
    }

    private void DeleteGroup(string name)
    {
        var owner = Window.GetWindow(this);
        var devices = DeviceStore.Instance.Devices;
        var affected = devices.Where(d => SameGroup(d.Group, name)).ToList();

        // 删的是文件夹,不是里面的机器 —— 问清楚它们会去哪。
        var message = affected.Count > 0
            ? $"删除分组「{name}」?组内 {affected.Count} 台主机会移到{HostGroups.Ungrouped},不会被删除。"
            : $"删除空分组「{name}」?";
        if (MessageBox.Show(owner, message, "删除分组", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            != MessageBoxResult.OK)
            return;

        var prefs = AppPreferences.Instance;
        HostGroups.Delete(devices, prefs.HostGroups, name);

        _collapsedGroups.Remove(name);
        prefs.CollapsedHostGroups = _collapsedGroups.ToList();

        foreach (var device in affected)
            DeviceStore.Instance.Upsert(device);
        prefs.Save();
        Rebuild(_tabs, _detached, _active);
    }

    private static bool SameGroup(string a, string b) =>
        string.Equals(a, b, StringComparison.CurrentCultureIgnoreCase);

    // ---- 搜索 ----

    /// <summary>关键词变了:重新过滤主机组。</summary>
    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded)
            return;   // InitializeComponent 期间也会触发,那时候还没有设备清单

        // 【★ 这里必须先把 _filter 更新了再通知】
        //
        // _filter 原本只在 ApplyFilter 里赋值。而 ApplyFilter 是宿主
        // 收到 FilterChanged 之后才调的 —— 于是事件传出去的是**上一次的**关键词。
        //
        // 后果:第一次敲字传出去的是空串,谁都没过滤;
        // 第二次敲字传出去的还是上一次的空串……
        // 搜索框看着能打字,实际什么都没过滤掉。
        //
        // 所以先在这里把 _filter 设成框里的内容,再通知。
        _filter = SearchBox.Text.Trim();
        FilterChanged?.Invoke(_filter);
    }

    /// <summary>过滤条件变了,通知宿主(状态栏要显示「匹配到几台」)。</summary>
    public event Action<string>? FilterChanged;

    /// <summary>
    /// 清掉搜索框里的关键词。
    ///
    /// 【为什么需要它】
    /// 主机统一从左树选之后,这个搜索框是全应用唯一的「搜索主机」。
    /// 清空它只有一个入口 —— 这里。
    /// </summary>
    public void ClearFilter()
    {
        if (SearchBox.Text.Length == 0)
            return;

        // 直接改 Text 会触发 TextChanged,那边会把关键词通知出去,
        // 宿主据此更新状态栏的「匹配到几台」—— 一圈下来两边就同步了。
        SearchBox.Text = "";
    }

    /// <summary>
    /// 搜索框回车:把第一台匹配的主机连上。
    ///
    /// 「回车就找」比「回车就跳」更实用 —— 用户搜的往往是「就那台」,
    /// 找到就直接连,省一次双击。
    /// </summary>
    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;

        var hosts = DeviceStore.Instance.Devices;
        var host = hosts.FirstOrDefault(h => Matches(h, string.IsNullOrWhiteSpace(h.Group) ? HostGroups.Ungrouped : h.Group));
        if (host is not null)
            HostActivated?.Invoke(host);
    }

    // ---- 会话行的右键菜单 ----

    /// <summary>
    /// 会话行的右键菜单。
    ///
    /// 菜单里放的是「关于这个会话」的一串动作,跟顶栏标签条上那份是同一组 ——
    /// 留着两份是为了两条路都通:习惯拖标签的人继续拖标签,习惯用树的人就地右键。
    /// </summary>
    private void ShowSessionMenu(UIElement target, SessionTab tab, bool detached)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = target };

        if (detached)
            menu.Items.Add(BuildMenuEntry("收回主窗口", () => ReattachRequested?.Invoke(tab)));
        else
            menu.Items.Add(BuildMenuEntry("分离到独立窗口", () => DetachRequested?.Invoke(tab)));

        menu.Items.Add(new Separator());
        menu.Items.Add(BuildMenuEntry("关闭会话", () => CloseRequested?.Invoke(tab)));

        menu.IsOpen = true;
    }

    private MenuItem BuildMenuEntry(string header, Action action)
    {
        var item = new MenuItem { Header = header, Style = (Style)FindResource("MenuItemDark") };
        item.Click += (_, _) => action();
        return item;
    }

    // ---- 折叠 ----

    /// <summary>树上「+」:新建一个会话。</summary>
    private void OnNewSession(object sender, RoutedEventArgs e) => NewSessionRequested?.Invoke();

    /// <summary>树上「+」:新建一台主机。</summary>
    private void OnNewHost(object sender, RoutedEventArgs e) => HostCreateRequested?.Invoke();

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

        // 折叠后:两个组标题和分组标题都藏掉,只留图标。
        SessionHeader.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        HostHeader.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;

        // 搜索框也藏掉 —— 46px 宽的窄条里放不下一个输入框。
        SearchRow.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>折叠状态变了 —— 宿主据此改左列宽度。</summary>
    public event Action<bool>? ColumnWidthChanged;
}
