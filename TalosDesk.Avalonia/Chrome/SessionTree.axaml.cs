using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TalosDesk.Controls;
using TalosDesk.Hosts;
using TalosDesk.Sessions;
using TalosDesk.Theming;
using TalosDesk.Views;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk.Chrome;

/// <summary>
/// 左侧常驻的那棵树(对齐 WPF 壳 Chrome/SessionTree.cs)。
///
/// 【它是什么】
/// 主流客户端那种「左边一棵树,右边一片内容」的骨架。树上分两组:
///   · 会话 —— 已经开着的会话
///   · 主机 —— 主机树(按分组),单击浮出详情,双击直接连
///
/// 【为什么自己画,不用 TreeView】
/// TreeView 的默认样式跟这套界面不搭(缩进、连接线、选中态都要重新覆盖),
/// 直接用 StackPanel 拼行更省事,排版也完全可控。
///
/// 【数据从哪来】
/// 这棵树只负责「显示」和「发事件」,自己不持有会话 —— 会话的生死归 MainWindow。
/// 分离出去的会话也在树上,带「独立窗口」标记;行尾小按钮负责分离 / 收回。
/// </summary>
public partial class SessionTree : UserControl
{
    /// <summary>选中了某个会话。</summary>
    public event Action<SessionTab>? SessionActivated;

    /// <summary>用户双击了一台主机(或在搜索框回车),要求连过去。</summary>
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

    /// <summary>过滤条件变了,通知宿主(状态栏要显示「匹配到几台」)。</summary>
    public event Action<string>? FilterChanged;

    /// <summary>进程内拖拽载荷:承载主机 Id。</summary>
    private static readonly DataFormat<string> HostFormat = DataFormat.CreateInProcessFormat<string>("TalosHost");

    private const double DragThreshold = 4;

    private IReadOnlyList<SessionTab> _tabs = Array.Empty<SessionTab>();
    private IReadOnlyCollection<SessionTab> _detached = Array.Empty<SessionTab>();
    private SessionTab? _active;

    /// <summary>搜索框里的关键词,空串表示不过滤。</summary>
    private string _filter = string.Empty;

    /// <summary>构造完成前(InitializeComponent 期间)不广播过滤。</summary>
    private bool _ready;

    /// <summary>
    /// 被用户收起的主机组(点分组标题切换)。从偏好加载,
    /// 切换时落盘 —— 重启、树重画都不丢。大小写不敏感,跟分组名同一套比较。
    /// </summary>
    private readonly HashSet<string> _collapsedGroups =
        new(AppPreferences.Instance.CollapsedHostGroups, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>当前浮着的主机详情浮层(没有就 null)。</summary>
    private Popup? _peek;
    private Window? _peekOwner;
    private EventHandler<PointerPressedEventArgs>? _peekCloser;

    /// <summary>当前开着的树内右键菜单(没有就 null)。</summary>
    private Popup? _menuPopup;

    /// <summary>
    /// 拖拽归组的进行中状态:按在哪台主机上、起点在哪、当初按下的参数。
    /// 检测挂在树级隧道事件上 —— 主机行是 Button,冒泡事件会被它先吃掉。
    /// </summary>
    private DeviceRecord? _dragHost;
    private Button? _dragChip;
    private Point _dragStart;
    private PointerPressedEventArgs? _dragPress;

    /// <summary>
    /// 单击详情的延迟定时器:等一个双击间隔再浮,
    /// 双击的第二下落在间隔内就把浮层取消掉 —— 见 <see cref="QueueHostPeek"/>。
    /// </summary>
    private DispatcherTimer? _peekTimer;
    private DeviceRecord? _peekHost;
    private Control? _peekAnchor;

    public SessionTree()
    {
        InitializeComponent();

        AutomationProperties.SetName(SearchBox, Loc.T("搜索主机"));
        AutomationProperties.SetName(SearchClear, Loc.T("清空搜索"));
        AutomationProperties.SetName(NewSessionButton, Loc.T("新建会话"));
        AutomationProperties.SetName(NewGroupButton, Loc.T("新建分组"));
        AutomationProperties.SetName(NewHostButton, Loc.T("新建主机"));

        // 搜索框的外观:外壳自己画,这里只管「什么时候换什么样子」。
        SearchBox.GotFocus += (_, _) => UpdateSearchChrome();
        SearchBox.LostFocus += (_, _) => UpdateSearchChrome();
        SearchClear.Click += (_, _) => ClearFilter();

        UpdateSearchChrome();

        // 拖拽归组的检测挂在树级隧道事件上,不挂在主机行自己身上 ——
        // 主机行是 Button,按下时会把指针事件标成已处理并接管指针,
        // 冒泡的 PointerMoved 到不了行上的处理器,拖拽永远发不起来。
        AddHandler(PointerMovedEvent, new EventHandler<PointerEventArgs>(OnTreePointerMoved),
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, new EventHandler<PointerReleasedEventArgs>(OnTreePointerReleased),
            RoutingStrategies.Tunnel, handledEventsToo: true);

        _ready = true;
    }

    // ---- 搜索框外观 ----

    /// <summary>
    /// 搜索框的「当前状态」:占位文字要不要让位、清除按钮要不要露出来、
    /// 外壳描边是不是强调色。
    /// </summary>
    private void UpdateSearchChrome()
    {
        var hasText = !string.IsNullOrEmpty(SearchBox.Text);
        var focused = SearchBox.IsFocused;

        // 有内容 → 藏占位文字;没内容 → 显示(聚焦时也藏,免得光标压在字上)。
        SearchHint.IsVisible = !(hasText || focused);

        // 清除按钮只在有内容时出现 —— 空框上挂个按钮是噪声。
        SearchClear.IsVisible = hasText;

        // 聚焦 → 描边转强调色。
        SearchShell.BorderBrush = ThemeLookup.Brush(focused ? "AccentLineBrush" : "LineBrush");
    }

    // ---- 对外入口 ----

    /// <summary>
    /// 重建整棵树。
    ///
    /// 树不大(会话 + 主机),每次全量重建比维护增量简单得多,
    /// 也不会出现「会话关了但树里还留着一条」这种不同步。
    /// </summary>
    /// <param name="tabs">所有会话(含分离出去的)。</param>
    /// <param name="detached">其中哪些已经被剥离到独立窗口了。</param>
    /// <param name="active">当前激活的会话。</param>
    public void Rebuild(IReadOnlyList<SessionTab> tabs, IReadOnlyCollection<SessionTab> detached, SessionTab? active)
    {
        _tabs = tabs;
        _detached = detached;
        _active = active;

        // 树要重画了,排队中的浮层锚点即将失效,取消掉。
        CancelQueuedPeek();
        CloseTreeMenu();
        BuildSessionRows();
        BuildHostRows();
    }

    /// <summary>
    /// 只同步会话部分(切换激活会话 / 标签增删 / 分离状态变化)。
    ///
    /// 主机清单与这些操作无关 —— 每次都重画整棵树会让主机列表整块销毁重建,
    /// 视觉上就是切标签时左栏闪一下,悬停浮层和滚动位置也会被重置。
    /// </summary>
    public void SyncSessions(IReadOnlyList<SessionTab> tabs, IReadOnlyCollection<SessionTab> detached, SessionTab? active)
    {
        _tabs = tabs;
        _detached = detached;
        _active = active;

        BuildSessionRows();
    }

    /// <summary>
    /// 设置搜索关键词。
    ///
    /// 过滤的是主机组 —— 会话不受影响:用户搜的是「找一台机器」,
    /// 不是「在会话里找」。返回值是「过滤后还剩几台主机」,调用方拿它更新状态栏。
    /// </summary>
    public int ApplyFilter(string keyword)
    {
        _filter = keyword?.Trim() ?? string.Empty;

        CancelQueuedPeek();
        BuildSessionRows();
        BuildHostRows();
        return _visibleHostCount;
    }

    /// <summary>
    /// 清掉搜索框里的关键词。
    /// 直接改 Text 会触发 TextChanged,那边会把关键词通知出去,
    /// 宿主据此更新状态栏的「匹配到几台」—— 一圈下来两边就同步了。
    /// </summary>
    public void ClearFilter()
    {
        if (string.IsNullOrEmpty(SearchBox.Text))
            return;

        SearchBox.Text = "";
    }

    /// <summary>换主题后重建按快照着色的树内容。</summary>
    public void RefreshTheme()
    {
        ClosePeek();
        CloseTreeMenu();
        UpdateSearchChrome();
        Rebuild(_tabs, _detached, _active);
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

    // ---- 拖拽归组 ----

    /// <summary>
    /// 按住主机行拖过阈值就发起拖拽,落点是分组标题行。
    /// 搜索过滤时禁用 —— 过滤态下组不完整,拖进去会落到看不见的地方。
    /// </summary>
    private async void OnTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragHost is not { } host || _dragChip is not { } chip)
            return;
        if (!e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed)
        {
            EndHostDrag();
            return;
        }
        if (_filter.Length > 0)
            return;

        var pos = e.GetPosition(chip);
        if (Math.Abs(pos.X - _dragStart.X) < DragThreshold
            && Math.Abs(pos.Y - _dragStart.Y) < DragThreshold)
            return;

        var press = _dragPress;
        EndHostDrag();
        if (press is null)
            return;

        e.Handled = true;

        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(HostFormat, host.Id));
        try
        {
            var effect = await DragDrop.DoDragDropAsync(press, transfer, DragDropEffects.Move);
            AppLog.Write($"[拖拽] 主机 {host.Name} 发起,结果={effect}");
        }
        catch (Exception ex)
        {
            AppLog.Write($"[拖拽] 发起失败: {ex.Message}");
        }
    }

    private void OnTreePointerReleased(object? sender, PointerReleasedEventArgs e) => EndHostDrag();

    private void EndHostDrag()
    {
        _dragHost = null;
        _dragChip = null;
        _dragPress = null;
    }

    // ---- 会话组 ----

    private void BuildSessionRows()
    {
        SessionList.Children.Clear();

        if (_tabs.Count == 0)
        {
            var empty = ViewText.Plain(Loc.T("还没有打开的会话"), 10.5, "TextFaintBrush");
            empty.Margin = new Thickness(14, 4, 8, 6);
            SessionList.Children.Add(empty);
            return;
        }

        foreach (var tab in _tabs)
            SessionList.Children.Add(BuildSessionRow(tab));
    }

    /// <summary>
    /// 一个会话行:状态点 + 标题 + 标记 + 「分离到独立窗口」按钮。
    ///
    /// 【分离入口放在这儿,而不是顶栏标签条】
    /// 「把这一块搬到独立窗口」是关于这个会话的动作,挂在会话自己身上,
    /// 用户悬停到哪一行就知道能对哪一块动手。
    /// 已经分离出去的那一行显示「独立窗口」,按钮换成收回。
    ///
    /// 返回的是 Grid 而不是 Button:行里有两个可点的东西(整行 + 那个小按钮),
    /// 而 Button 不能嵌套 Button —— 点了会触发两次。
    /// </summary>
    private Grid BuildSessionRow(SessionTab tab)
    {
        var detached = _detached.Contains(tab);

        var dot = new Ellipse
        {
            Width = 5,
            Height = 5,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            // 断开过的会话用红点,还没连上用灰点,活着用绿点 —— 跟标签条一套语义。
            Fill = ThemeLookup.Brush(tab.IsDisconnected ? "DangerBrush" : tab.IsAlive ? "OkBrush" : "TextFaintBrush"),
        };

        var title = new TextBlock
        {
            Text = tab.Title,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            // 右侧留出行尾动作按钮的位置:卡片撑满整行,动作图标浮在它上面。
            Margin = new Thickness(0, 0, 22, 0),
        };
        row.Children.Add(dot);
        row.Children.Add(title);

        // 分屏的会话标一下 —— 它占两块地方,用户得知道。
        if (tab.IsSplit)
        {
            row.Children.Add(new TextBlock
            {
                Text = Loc.T("分屏"),
                FontSize = 9.5,
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeLookup.Brush("TextFaintBrush"),
            });
        }

        // 分离出去的会话标一下 —— 它在另一个窗口里,树上的这一行点下去会把它收回来。
        if (detached)
        {
            row.Children.Add(new TextBlock
            {
                Text = Loc.T("独立窗口"),
                FontSize = 9.5,
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeLookup.Brush("TextFaintBrush"),
            });
        }

        var chip = new Button
        {
            Classes = { "treeItem" },
            Content = row,
            // 会话卡片和主机卡片一样撑满左栏,不按内容宽度收缩居中。
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Tag = ReferenceEquals(tab, _active) ? "active" : null,
        };
        ToolTip.SetTip(chip, detached
            ? Loc.T($"{tab.Title} —— 已经在独立窗口里,关掉那个窗口就会回到这里")
            : tab.Title);
        AutomationProperties.SetName(chip, tab.Title);
        chip.Click += (_, _) => SessionActivated?.Invoke(tab);

        // 右键菜单:同一批动作,给习惯右键的人留一条路。
        chip.AddHandler(PointerPressedEvent, new EventHandler<PointerPressedEventArgs>((_, e) =>
        {
            if (!e.GetCurrentPoint(chip).Properties.IsRightButtonPressed)
                return;

            e.Handled = true;
            ShowSessionMenu(chip, tab, detached);
        }), RoutingStrategies.Tunnel, handledEventsToo: true);

        // 行尾的小动作按钮跟 chip 平级盖在它右端上面 ——
        // chip 是 Button,里面再套 Button 点一下会触发两次。
        var action = BuildSessionAction(tab, detached);
        action.HorizontalAlignment = HorizontalAlignment.Right;

        var grid = new Grid();
        grid.Children.Add(chip);
        grid.Children.Add(action);

        return grid;
    }

    /// <summary>会话行右边那个小动作按钮(分离 / 收回)。</summary>
    private Button BuildSessionAction(SessionTab tab, bool detached)
    {
        var action = detached ? Loc.T("收回主窗口") : Loc.T("分离到独立窗口");

        var icon = new Path
        {
            Classes = { "glyphFit" },
            Width = 9,
            Height = 9,
            Stretch = Stretch.Uniform,
            Fill = Brushes.Transparent,
            Data = ThemeLookup.IconGeometry(detached ? "IconReattach" : "IconDetach"),
            Stroke = ThemeLookup.Brush("TextFaintBrush"),
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };

        var button = new Button
        {
            Classes = { "rowAction" },
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Content = icon,
        };

        // 图标颜色跟着按钮前景色走:悬停换强调色时图标一起换。
        icon.Bind(Shape.StrokeProperty, button.GetObservable(TemplatedControl.ForegroundProperty));

        ToolTip.SetTip(button, action);
        AutomationProperties.SetName(button, action);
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
            var empty = ViewText.Plain(Loc.T("还没有保存的设备"), 10.5, "TextDimBrush");
            empty.Margin = new Thickness(14, 6, 8, 6);
            HostList.Children.Add(empty);
            return;
        }

        // 【★ 分组文件夹化】分组 = 设备里的 Group 值 ∪ 持久化的空分组。
        // 空分组也要有标题行 —— 不然用户刚建的文件夹看不见,也没法往里拖主机。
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
            var text = ViewText.Plain(Loc.T($"没有匹配「{_filter}」的主机"), 10.5, "TextDimBrush");
            text.Margin = new Thickness(14, 6, 8, 6);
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
        body.IsVisible = !IsGroupCollapsed(name);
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

    /// <summary>一个主机行:蓝底首字母方块 + 地址 + 右箭头(分组列表卡片行,单行;协议/账号等详情走悬停提示)。</summary>
    private Button BuildHostRow(DeviceRecord host)
    {
        var avatar = new Border
        {
            Classes = { "hostAvatarBox" },
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = host.Initial,
                Classes = { "hostAvatarText" },
            },
        };

        // 列表优先显示名称;没起名字的才回到地址。协议、账号等详情走悬停提示。
        var label = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(host.Name) ? host.Host : host.Name,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeLookup.Brush("TextBrush"),
        };

        var chevron = new Path
        {
            Classes = { "glyphFit" },
            Width = 8,
            Height = 8,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
            Fill = Brushes.Transparent,
            Data = ThemeLookup.IconGeometry("IconChevronRight"),
            Stroke = ThemeLookup.Brush("TextFaintBrush"),
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(avatar, 0);
        Grid.SetColumn(label, 1);
        Grid.SetColumn(chevron, 2);
        content.Children.Add(avatar);
        content.Children.Add(label);
        content.Children.Add(chevron);

        var chip = new Button
        {
            Classes = { "hostCardItem" },
            Content = content,
            // 卡片一律撑满左栏 —— 不按内容宽度收缩,否则短内容的分组(默认分组)会缩进、与其它分组对不齐。
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            // 拖拽检测靠 Tag 认出主机行 —— 见 OnTreePointerMoved / chip 的按下处理。
            Tag = host,
        };

        // 悬停详情:名称(起过名的才带) · 协议 · 账号@地址 · 识别类型。
        var tip = string.IsNullOrWhiteSpace(host.Name) || host.Name == host.Host
            ? Loc.T($"{host.ProtocolName} · {host.Target}")
            : Loc.T($"{host.Name} · {host.ProtocolName} · {host.Target}");
        if (!string.IsNullOrWhiteSpace(host.DetectedLabel))
            tip += Loc.T($" · {host.DetectedLabel}");
        ToolTip.SetTip(chip, tip);

        // UIA 名字取**显示出来的那个**。有的设备没起名字,界面上显示的是地址。
        AutomationProperties.SetName(chip, label.Text);

        // 单击 = 就地看一眼这台机器的详情;双击 = 直接连。
        //
        // 【★ 单击为什么要延迟一个双击间隔】
        // 单击立刻开浮层的话,双击的第二下会被浮层吞掉,双击直连就废了。
        // 所以单击先排队,双击在间隔内到达就取消排队直接连。
        chip.Click += (_, _) => QueueHostPeek(host, chip);

        // 按下事件走隧道:右键菜单与双击直连都要抢在 Button 处理之前。
        chip.AddHandler(PointerPressedEvent, new EventHandler<PointerPressedEventArgs>((_, e) =>
        {
            var props = e.GetCurrentPoint(chip).Properties;

            if (props.IsRightButtonPressed)
            {
                e.Handled = true;
                EndHostDrag();
                CancelQueuedPeek();
                ClosePeek();
                ShowHostMenu(chip, host);
                return;
            }

            if (!props.IsLeftButtonPressed)
                return;

            if (e.ClickCount >= 2)
            {
                e.Handled = true;
                EndHostDrag();
                CancelQueuedPeek();
                ClosePeek();
                HostActivated?.Invoke(host);
                return;
            }

            _dragHost = host;
            _dragChip = chip;
            _dragStart = e.GetPosition(chip);
            _dragPress = e;
        }), RoutingStrategies.Tunnel, handledEventsToo: true);

        return chip;
    }

    // ---- 右键菜单 ----

    /// <summary>一条树内菜单项。Action 为空且 Checked 为空 → 小标题;Checked 非空 → 带勾选位。</summary>
    private sealed record TreeMenuEntry(string Header, Action? Action = null, bool? Checked = null);

    private void ShowHostMenu(Control target, DeviceRecord host)
    {
        var entries = new List<TreeMenuEntry>
        {
            new(Loc.T("连接"), () => HostActivated?.Invoke(host)),
            new(Loc.T("编辑"), () => HostEditRequested?.Invoke(host)),
            new(""),
            new(Loc.T("移动到分组")),
        };

        // 移动到分组:拖拽归组的保底路 —— 拖不动/够不着时右键也能归组。
        // 自绘菜单没有子菜单,分组直接平铺出来,当前组打勾。
        var current = string.IsNullOrWhiteSpace(host.Group) ? HostGroups.Ungrouped : host.Group;
        foreach (var name in HostGroups.Names(DeviceStore.Instance.Devices, AppPreferences.Instance.HostGroups)
                     .Append(HostGroups.Ungrouped))
        {
            var captured = name;
            entries.Add(new(Loc.T(captured), () => MoveHostToGroup(host, captured), SameGroup(captured, current)));
        }

        entries.Add(new(""));
        entries.Add(new(Loc.T("删除"), () => HostDeleteRequested?.Invoke(host)));

        ShowTreeMenu(target, entries);
    }

    private void ShowSessionMenu(Control target, SessionTab tab, bool detached)
    {
        var entries = new List<TreeMenuEntry>();
        if (detached)
            entries.Add(new(Loc.T("收回主窗口"), () => ReattachRequested?.Invoke(tab)));
        else
            entries.Add(new(Loc.T("分离到独立窗口"), () => DetachRequested?.Invoke(tab)));

        entries.Add(new(""));
        entries.Add(new(Loc.T("关闭会话"), () => CloseRequested?.Invoke(tab)));

        ShowTreeMenu(target, entries);
    }

    /// <summary>分组标题行的右键菜单。「默认分组」是兜底段,不能重命名/删除。</summary>
    private void ShowGroupMenu(Control header, string name)
    {
        var entries = new List<TreeMenuEntry>
        {
            new(Loc.T("在此新建主机…"),
                () => HostCreateInGroupRequested?.Invoke(name == HostGroups.Ungrouped ? "" : name)),
        };

        if (name != HostGroups.Ungrouped)
        {
            entries.Add(new(""));
            entries.Add(new(Loc.T("重命名分组"), () => RenameGroup(name)));
            entries.Add(new(Loc.T("删除分组"), () => DeleteGroup(name)));
        }

        ShowTreeMenu(header, entries);
    }

    private void ShowTreeMenu(Control target, IReadOnlyList<TreeMenuEntry> entries)
    {
        CloseTreeMenu();
        ClosePeek();

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        foreach (var entry in entries)
        {
            if (entry.Header.Length == 0)
            {
                stack.Children.Add(new Border { Classes = { "menuSeparator" } });
                continue;
            }

            // 小标题:不可点,只是把平铺的分组项归到「移动到分组」名下。
            if (entry.Action is null && entry.Checked is null)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = entry.Header,
                    FontSize = 10,
                    Margin = new Thickness(8, 4, 8, 2),
                    Foreground = ThemeLookup.Brush("TextFaintBrush"),
                });
                continue;
            }

            stack.Children.Add(BuildTreeMenuEntry(entry));
        }

        var panel = new Border
        {
            Classes = { "menuPopup" },
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = stack,
            },
        };

        var popup = new Popup
        {
            // 留出投影空间,不然 Popup 会按内容裁剪画布把阴影切掉。
            Child = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(12),
                Child = panel,
            },
            PlacementTarget = target,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            VerticalOffset = -5,
            HorizontalOffset = -8,
            IsLightDismissEnabled = true,
        };
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menuPopup, popup))
                _menuPopup = null;
            PopupHost.Children.Remove(popup);
        };

        _menuPopup = popup;
        PopupHost.Children.Add(popup);
        popup.IsOpen = true;
    }

    /// <summary>一个树内菜单项:左侧勾选位 + 文字。</summary>
    private Button BuildTreeMenuEntry(TreeMenuEntry entry)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (entry.Checked is not null)
        {
            var tick = new Path
            {
                Classes = { "menuCheck" },
                Data = ThemeLookup.IconGeometry("IconCheck"),
                Fill = Brushes.Transparent,
                IsVisible = entry.Checked.Value,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(tick, 0);
            grid.Children.Add(tick);
        }

        var text = new TextBlock
        {
            Text = entry.Header,
            FontSize = 10.5,
            Classes = { "menuText" },
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var button = new Button
        {
            Classes = { "menuEntry" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 1, 0, 1),
            Content = grid,
        };
        button.Click += (_, _) =>
        {
            CloseTreeMenu();
            entry.Action?.Invoke();
        };
        return button;
    }

    private void CloseTreeMenu()
    {
        var popup = _menuPopup;
        _menuPopup = null;
        if (popup is null)
            return;

        popup.IsOpen = false;
        PopupHost.Children.Remove(popup);
    }

    // ---- 归组 ----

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
        AppPreferences.Instance.Save();
        Rebuild(_tabs, _detached, _active);
    }

    /// <summary>主机拖到分组标题上:改 Group 落盘,重画树。</summary>
    private void OnGroupDrop(object? sender, DragEventArgs e)
    {
        if (sender is not Border header)
            return;

        header.BorderBrush = Brushes.Transparent;
        e.Handled = true;

        var id = e.DataTransfer is { } transfer && transfer.Contains(HostFormat)
            ? transfer.TryGetValue(HostFormat)
            : null;
        if (string.IsNullOrEmpty(id))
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

        var groupName = header.Tag as string ?? HostGroups.Ungrouped;
        var target = groupName == HostGroups.Ungrouped ? "" : groupName;
        if (string.Equals(device.Group, target, StringComparison.CurrentCultureIgnoreCase))
            return;

        MoveHostToGroup(device, groupName);
    }

    // ---- 分组的生与死 ----

    /// <summary>「主机」标题旁的文件夹按钮:先建一个空分组。</summary>
    private async void OnNewGroupClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var name = await PromptDialog.AskAsync(owner, Loc.T("新建分组"), Loc.T("分组名称"), hint: Loc.T("建好后可以把主机拖进去"));
        if (name is null)
            return;

        if (name == HostGroups.Ungrouped)
        {
            await MessageDialog.ShowAsync(owner, Loc.T("新建分组"), Loc.T($"「{Loc.T(HostGroups.Ungrouped)}」是保留名,换一个吧。"));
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

    private async void RenameGroup(string name)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var newName = await PromptDialog.AskAsync(owner, Loc.T("重命名分组"), Loc.T("新分组名称"), name);
        if (newName is null || SameGroup(newName, name))
            return;

        if (newName == HostGroups.Ungrouped)
        {
            await MessageDialog.ShowAsync(owner, Loc.T("重命名分组"), Loc.T($"「{Loc.T(HostGroups.Ungrouped)}」是保留名,换一个吧。"));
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

    private async void DeleteGroup(string name)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var devices = DeviceStore.Instance.Devices;
        var affected = devices.Where(d => SameGroup(d.Group, name)).ToList();

        // 删的是文件夹,不是里面的机器 —— 问清楚它们会去哪。
        var message = affected.Count > 0
            ? Loc.T($"删除分组「{name}」?组内 {affected.Count} 台主机会移到{Loc.T(HostGroups.Ungrouped)},不会被删除。")
            : Loc.T($"删除空分组「{name}」?");
        if (!await ConfirmDialog.AskAsync(owner, Loc.T("删除分组"), message))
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

    // ---- 分组标题行 ----

    /// <summary>
    /// 分组标题行:小箭头 + 文件夹图标 + 名字 + 计数。
    ///
    /// 【★ 它现在是一个「文件夹」】单击展开/收起组内主机(箭头右=收、下=开),
    /// 右键出管理菜单(重命名/删除/在此新建),也是主机拖拽的落点 ——
    /// 拖过来时描边亮强调色,松手就归组。
    /// BorderThickness 恒为 1(平时透明)—— 拖拽高亮时才不会把布局顶一下。
    /// </summary>
    private Border BuildGroupHeader(string name, int count)
    {
        var collapsed = IsGroupCollapsed(name);

        // 小箭头:朝右=收起,转 90° 朝下=展开 —— 状态一眼可见。
        var chevron = new Path
        {
            Classes = { "glyphFit" },
            Width = 8,
            Height = 8,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
            Fill = Brushes.Transparent,
            Data = Geometry.Parse("M5,3 L11,8 L5,13"),
            Stroke = ThemeLookup.Brush("TextFaintBrush"),
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };
        if (!collapsed)
        {
            chevron.RenderTransform = new RotateTransform(90);
            chevron.RenderTransformOrigin = RelativePoint.Center;
        }

        var text = new TextBlock
        {
            Text = Loc.T(name),
            FontSize = 10.5,
            FontWeight = FontWeight.Medium,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
        };

        var pill = new Border
        {
            Classes = { "countPill" },
            Margin = new Thickness(5, 0, 0, 0),
            Child = new TextBlock
            {
                Text = count.ToString(),
                Classes = { "countPillText" },
            },
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(text);
        row.Children.Add(pill);

        // 分组名前面一个文件夹图标 —— 让「这一段是分组」这件事一眼看得出。
        var icon = new Path
        {
            Classes = { "glyphFit" },
            Width = 10,
            Height = 10,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
            // 【必须置空 Fill】Path 的 Fill 默认是黑色,封闭几何不置空会变成黑块。
            Fill = Brushes.Transparent,
            Data = ThemeLookup.IconGeometry("IconFolder"),
            Stroke = ThemeLookup.Brush("TextFaintBrush"),
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };

        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        head.Children.Add(chevron);
        head.Children.Add(icon);
        head.Children.Add(row);

        var header = new Border
        {
            Margin = new Thickness(4, 6, 4, 3),
            // 透明底也要设 —— 不设 Background 的 Border 不吃鼠标事件,右键/拖放都落不上。
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            CornerRadius = new CornerRadius(7),
            Child = head,
            Tag = name,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        DragDrop.SetAllowDrop(header, true);

        // 悬停给一层浅底 —— 「点得动」的反馈;离开还原透明底。
        header.PointerEntered += (_, _) => header.Background = ThemeLookup.Brush("HoverFillBrush");

        // 单击切换展开/收起。按下/抬起配对才认 ——
        // 主机拖拽落在这行时抬起不算点击,不会把刚自动展开的组又收回去。
        var pressed = false;
        header.PointerExited += (_, _) =>
        {
            header.Background = Brushes.Transparent;
            pressed = false;
        };
        header.PointerPressed += (_, e) =>
        {
            var props = e.GetCurrentPoint(header).Properties;
            if (props.IsRightButtonPressed)
            {
                pressed = false;
                e.Handled = true;
                ShowGroupMenu(header, name);
                return;
            }

            if (props.IsLeftButtonPressed)
                pressed = true;
        };
        header.PointerReleased += (_, _) =>
        {
            if (pressed)
                ToggleGroupCollapsed(name);
            pressed = false;
        };

        DragDrop.AddDragOverHandler(header, (_, e) =>
        {
            var ok = e.DataTransfer?.Contains(HostFormat) == true;
            e.DragEffects = ok ? DragDropEffects.Move : DragDropEffects.None;
            header.BorderBrush = ok ? ThemeLookup.Brush("AccentLineBrush") : Brushes.Transparent;
            e.Handled = true;
        });
        DragDrop.AddDragLeaveHandler(header, (_, _) => header.BorderBrush = Brushes.Transparent);
        DragDrop.AddDropHandler(header, OnGroupDrop);

        return header;
    }

    // ---- 单击详情浮层 ----

    /// <summary>
    /// 单击后把详情浮层排进队列:等一个双击间隔再开。
    /// 间隔内来了第二下(双击)就取消 —— 浮层不挡双击直连。
    /// </summary>
    private void QueueHostPeek(DeviceRecord host, Control anchor)
    {
        _peekHost = host;
        _peekAnchor = anchor;

        if (_peekTimer is null)
        {
            _peekTimer = new DispatcherTimer { Interval = DoubleTapInterval() };
            _peekTimer.Tick += (_, _) =>
            {
                _peekTimer?.Stop();
                if (_peekHost is { } h && _peekAnchor is { } a)
                    ShowHostPeek(h, a);
            };
        }
        else
        {
            _peekTimer.Interval = DoubleTapInterval();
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

    private TimeSpan DoubleTapInterval()
    {
        // 系统的双击间隔:和 OS 的双击判定保持一致,浮层才不会抢在双击之前冒出来。
        var settings = Application.Current?.PlatformSettings;
        return settings?.GetDoubleTapTime(PointerType.Mouse) ?? TimeSpan.FromMilliseconds(500);
    }

    /// <summary>
    /// 在某一行主机旁边浮出详情。
    ///
    /// 【★ 为什么浮在树上,而不是开一页】
    /// 中间那块默认是本机 shell。用户为了看一个字段把正在跑的会话换掉,
    /// 不值当 —— 所以详情就贴在这一行旁边,看完点别处就没了。
    /// </summary>
    private void ShowHostPeek(DeviceRecord host, Control anchor)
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
            Classes = { "hostPeek" },
            Child = content,
        };

        // 留出投影空间:Popup 按内容裁剪画布,不垫一圈透明边会把阴影切掉。
        var wrapper = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(12),
            Child = shell,
        };

        var popup = new Popup
        {
            Child = wrapper,
            PlacementTarget = anchor,
            Placement = PlacementMode.Right,
            HorizontalOffset = -12,
            VerticalOffset = -12,
            // 【★ 不能用 light dismiss】它关闭浮层时会把那次点击吞掉,不传给底下的控件 ——
            // 浮层开着时用户双击主机,第一下被吞,双击就凑不齐。
            // 改成自己开着,在窗口层看「点了外面」再关,点击照常往下传。
            IsLightDismissEnabled = false,
        };

        // 点浮层外面就收起来;窗口失焦也收 —— 浮层不该跟着用户去别的应用。
        // 【★ 浮层里面的按下要排除掉】Avalonia 的 Popup 渲染在同一窗口的可视树里,
        // 宿主窗口的隧道 PointerPressed 连浮层内的点击也会收到 —— 不排除掉的话,
        // 按下「编辑/连接/删除」的瞬间就把浮层关了,按钮等不到抬起,点了没反应。
        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            _peekOwner = owner;
            _peekCloser = (_, e) =>
            {
                if (IsInside(e.Source, shell))
                    return;
                ClosePeek();
            };
            owner.AddHandler(PointerPressedEvent, _peekCloser, RoutingStrategies.Tunnel, handledEventsToo: true);
            owner.Deactivated += OnOwnerDeactivated;
        }

        // 关闭之后把状态和钩子都清干净,不然下一次打开会叠一个旧的。
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_peek, popup))
                _peek = null;
            DetachPeekOwner();
            PopupHost.Children.Remove(popup);
        };

        _peek = popup;
        PopupHost.Children.Add(popup);
        popup.IsOpen = true;
    }

    /// <summary>按下点(source)是否落在 container 这个可视子树里。</summary>
    private static bool IsInside(object? source, Visual container)
    {
        for (var node = source as Visual; node is not null; node = node.GetVisualParent())
        {
            if (ReferenceEquals(node, container))
                return true;
        }

        return false;
    }

    private void OnOwnerDeactivated(object? sender, EventArgs e) => ClosePeek();

    /// <summary>把挂在宿主窗口上的「点外面关闭 / 失焦关闭」钩子摘干净。</summary>
    private void DetachPeekOwner()
    {
        var owner = _peekOwner;
        var closer = _peekCloser;
        _peekOwner = null;
        _peekCloser = null;
        if (owner is null)
            return;

        if (closer is not null)
            owner.RemoveHandler(PointerPressedEvent, closer);
        owner.Deactivated -= OnOwnerDeactivated;
    }

    /// <summary>收起当前浮着的主机详情(连排队中还没浮出来的也一并取消)。</summary>
    private void ClosePeek()
    {
        CancelQueuedPeek();

        var popup = _peek;
        if (popup is null)
            return;

        _peek = null;
        popup.IsOpen = false;
        DetachPeekOwner();
        PopupHost.Children.Remove(popup);
    }

    // ---- 搜索 ----

    /// <summary>关键词变了:重新过滤主机组。</summary>
    private void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        UpdateSearchChrome();

        if (!_ready)
            return;

        // 【★ 这里必须先把 _filter 更新了再通知】
        // 宿主收到 FilterChanged 后会用 ApplyFilter 拿可见台数;先赋值,
        // 过滤才不会落后一拍(第一次敲字传出去的是空串那种)。
        _filter = (SearchBox.Text ?? string.Empty).Trim();
        FilterChanged?.Invoke(_filter);
    }

    /// <summary>搜索框回车:把第一台匹配的主机连上。</summary>
    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;

        var hosts = DeviceStore.Instance.Devices;
        var host = hosts.FirstOrDefault(h => Matches(h, string.IsNullOrWhiteSpace(h.Group) ? HostGroups.Ungrouped : h.Group));
        if (host is not null)
            HostActivated?.Invoke(host);
    }

    private void OnClearSearch(object? sender, RoutedEventArgs e) => ClearFilter();

    // ---- 树上按钮 ----

    /// <summary>树上「+」:新建一个会话。</summary>
    private void OnNewSession(object? sender, RoutedEventArgs e) => NewSessionRequested?.Invoke();

    /// <summary>树上「+」:新建一台主机。</summary>
    private void OnNewHost(object? sender, RoutedEventArgs e) => HostCreateRequested?.Invoke();
}
