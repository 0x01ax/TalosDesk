using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TalosDesk.Hosts;
using TalosDesk.Tunnel;
using Path = System.Windows.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>
/// Vault 的全部可用分区。顺序就是左侧导航里从上到下的顺序。
///
/// 【★ 没有「主机」这一项】
/// 主机页整页拿掉了 —— 主机统一从左边那棵树选。
/// 剩下的是那些没法靠「左树点一下」拿到的东西(监控、密钥、端口转发…)。
/// </summary>
public enum VaultSection
{
    Monitor,

    /// <summary>本机:这台机器自己的基础信息与实时指标(数据源是系统 API,不是 SSH)。</summary>
    Local,

    NetworkDiagnostics,

    /// <summary>网络设置:路由、网卡启停与地址、系统代理。写操作需要管理员(系统代理除外)。</summary>
    NetworkSettings,

    Keys,
    ProxySettings,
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
    public VaultSection CurrentSection { get; private set; } = VaultSection.Monitor;

    /// <summary>
    /// 设备清单变了。外部据此重建左树的主机组。
    /// </summary>
    public event Action? HostsChanged;

    /// <summary>
    /// 页面右上角的「关闭」被点了。
    ///
    /// 工具页是整块内容区,关掉之后退到哪里(会话画面)不归视图管 ——
    /// 这里只把「用户要关这一页」这个意图报出去。
    /// </summary>
    public event Action? CloseRequested;
    public VaultView()
    {
        InitializeComponent();
        Select(VaultSection.Monitor);

        // 「本机」页的基础信息(注册表 + 网卡枚举)先趁空闲在后台读好:
        // 第一次点进去就是完整的一页,不用先看着「正在读取」。
        RequestLocalFacts(reportError: false);

        // 转发隧道在后台建连/断开,状态回来说不准用户正停在这一页,统一由它重画。
        ForwardRunner.Instance.Changed += OnForwardStateChanged;

        // 订阅在后台线程上拉取,回来时可能正停在其他页;只在这一页才重画。
        SubscriptionSync.Changed += OnSubscriptionChanged;
    }

    private void OnSubscriptionChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (CurrentSection == VaultSection.ProxySettings)
            RefreshProxySettings();
    });

    // ---- 导航 ----

    private Style GlyphStyle() => (Style)FindResource("Glyph");

    private void Select(VaultSection section)
    {
        // 本机页开着 1 秒的采样表:切页先停,免得走了之后还在后台采、还在写已经摘掉的控件。
        StopLocalSampling();

        CurrentSection = section;

        BuildToolbar();

        // 二级分段与整页宿主都归当前页所有:换页先收干净,不带进下一页。
        ClearPageTabs();
        ClearFillPage();
        PageHost.Children.Clear();
        switch (section)
        {
            case VaultSection.KnownHosts:
                RenderKnownHostsPage();
                break;
            case VaultSection.Logs:
                RenderLogsPage();
                break;
            case VaultSection.Monitor:
                RenderMonitorPage();
                break;
            case VaultSection.Local:
                RenderLocalPage();
                break;
            case VaultSection.NetworkDiagnostics:
                // 这一页自己滚:类型标签与「开始测试」钉在顶上,结果再长也不推走它们。
                ShowFillPage(new NetworkDiagnosticsView());
                break;
            case VaultSection.NetworkSettings:
                RenderNetworkSettingsPage();
                break;
            case VaultSection.Keys:
                RenderKeysPage();
                break;
            case VaultSection.ProxySettings:
                RenderProxySettingsPage();
                break;
            case VaultSection.PortForwarding:
                RenderForwardsPage();
                break;
        }

        // 上一页滚到一半的位置带不过来:新页面从头看。
        PageScroll.ScrollToTop();
    }

    // ---- 二级功能点标签条 ----

    /// <summary>
    /// 把当前页的二级分段(路由/网卡/系统代理…)挂到滚动区上方:正文滚到底,标题不动。
    /// 标签条已经占掉页顶的留白,正文与它之间只留 8 就够。
    /// </summary>
    private void ShowPageTabs(UIElement tabs)
    {
        PageTabsHost.Children.Clear();
        PageTabsHost.Children.Add(tabs);
        PageTabsHost.Visibility = Visibility.Visible;
        PageHost.Margin = new Thickness(18, 0, 18, 24);
    }

    private void ClearPageTabs()
    {
        PageTabsHost.Children.Clear();
        PageTabsHost.Visibility = Visibility.Collapsed;
        PageHost.Margin = new Thickness(18, 16, 18, 24);
    }

    /// <summary>
    /// 整页自带内层滚动的页面:铺满内容槽,外层滚动收起来 ——
    /// 两层滚动套在一起时,滚轮归谁、滚到头会不会接上都不好说。
    /// </summary>
    private void ShowFillPage(UIElement page)
    {
        PageFillHost.Children.Clear();
        PageFillHost.Children.Add(page);
        PageFillHost.Visibility = Visibility.Visible;
        PageScroll.Visibility = Visibility.Collapsed;
    }

    private void ClearFillPage()
    {
        PageFillHost.Children.Clear();
        PageFillHost.Visibility = Visibility.Collapsed;
        PageScroll.Visibility = Visibility.Visible;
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

        if (CurrentSection == VaultSection.Monitor)
        {
            right.Children.Add(BuildMonitorBatchButton());
            right.Children.Add(BuildPrimaryButton("采集全部", "IconBolt", () => _ = CollectAllAsync()));
        }
        else if (CurrentSection == VaultSection.Keys)
        {
            AddCountPill(left, KeyStore.Instance.Keys.Count);
            right.Children.Add(BuildPrimaryButton("登记私钥", "IconKey", AddKey));
        }
        else if (CurrentSection == VaultSection.NetworkSettings)
        {
            // 路由/网卡是外部状态:别处(手动改、其它软件)也可能变,给一个显式重读。
            // 这里必须走 ReloadNetworkSettings —— 它会把三份缓存一起作废,直接重画只是拿旧数据再画一遍。
            right.Children.Add(BuildGhostButton("刷新", ReloadNetworkSettings));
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
        else if (CurrentSection == VaultSection.ProxySettings)
        {
            AddCountPill(left, ProxyStore.Instance.Proxies.Count);

            // 排序按钮在每张订阅卡上(点开就按那个源排);只有在没有订阅源、整页都是
            // 手建记录时,才在工具栏给平铺区留一个入口。
            if (SubscriptionStore.Instance.Sources.Count == 0)
                right.Children.Add(BuildSortButton(""));

            // 这个开关只管「拉订阅要不要借系统代理」。测延迟与设备/节点拨号
            // 一律直连,和真实会话同口径,不受它影响。
            var systemProxy = BuildGhostButton(SystemProxyLabel(), ToggleSystemProxy);
            systemProxy.ToolTip = "拉订阅是否经这台机器当前的系统代理出去(测延迟与设备会话一律直连)";
            right.Children.Add(systemProxy);

            right.Children.Add(BuildGhostButton("导入订阅", AddSubscription));
            right.Children.Add(BuildPrimaryButton("新建代理", "IconPlus", AddProxy));
        }

        // 关闭常驻在右端最后一位:日志/密钥这类随手翻开看一眼的页,看完能原地合上。
        right.Children.Add(BuildCloseButton());

        ToolbarHost.Children.Add(left);
        ToolbarHost.Children.Add(right);
    }

    /// <summary>
    /// 页面右上角的「关闭」。
    ///
    /// 【为什么工具页必须有它】
    /// 工具页盖满整块内容区,会话随之下沉到看不见的地方 ——
    /// 没有这个口子,用户只能去左树点一个会话来「绕出去」,
    /// 看起来就是「这一页打开了关不掉」。
    /// </summary>
    private Button BuildCloseButton()
    {
        var icon = new Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 12,
            Height = 12,
            // Path 的 Fill 默认是黑的,不置空会被填成黑块。
            Fill = Brushes.Transparent,
        };
        icon.SetResourceReference(Path.DataProperty, "IconX");

        var button = new Button
        {
            Style = (Style)FindResource("ToolbarIcon"),
            Content = icon,
            Margin = new Thickness(8, 0, -4, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetBinding(Shape.StrokeProperty,
            new Binding(nameof(Control.Foreground)) { Source = button });

        button.ToolTip = "关闭";
        AutomationProperties.SetName(button, "关闭");
        button.Click += (_, _) => CloseRequested?.Invoke();
        return button;
    }

    private static string SystemProxyLabel() =>
        $"穿透系统代理:{(AppPreferences.Instance.UseSystemProxy ? "开" : "关")}";

    /// <summary>一秒就能切完,不必进设置页:它在「现在能不能拉到订阅」这件事上是高频开关。</summary>
    private void ToggleSystemProxy()
    {
        var prefs = AppPreferences.Instance;
        prefs.UseSystemProxy = !prefs.UseSystemProxy;
        prefs.Save();
        BuildToolbar();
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

    private static string SectionTitle(VaultSection section) => ToolCatalog.SectionTitle(section);

    /// <summary>设备显示名:没起名字就用地址。</summary>
    private static string DisplayName(DeviceRecord device) =>
        string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

    /// <summary>把时间说成人话。</summary>
    private static string Humanize(DateTime time)
    {
        var span = DateTime.Now - time;
        if (span < TimeSpan.FromMinutes(1))
            return "刚刚";
        if (span < TimeSpan.FromHours(1))
            return $"{(int)span.TotalMinutes} 分钟前";
        if (span < TimeSpan.FromDays(1))
            return $"{(int)span.TotalHours} 小时前";
        if (span < TimeSpan.FromDays(7))
            return $"{(int)span.TotalDays} 天前";
        return time.ToString("MM-dd HH:mm");
    }

    /// <summary>工具栏上的次要操作按钮(描边、空心)。</summary>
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

    /// <summary>
    /// 一个菜单按钮:按钮上只写当前依据和方向(「延迟 ↓ ▾」),不再加「排序」两个字。
    /// scope 框住它管的那一组记录(订阅源 id;空串 = 不属于任何订阅源的)。
    /// </summary>
    private Button BuildSortButton(string scope)
    {
        var current = SortFor(scope);
        var ascending = IsAscending(scope);
        var name = $"{ProxySortLabel(current)} {(ascending ? "\u2191" : "\u2193")}";
        var label = new TextBlock
        {
            Text = name + " ▾",
            FontSize = 12,
        };
        label.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Control.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1),
        });

        var button = new Button
        {
            Style = (Style)FindResource("OutlineButton"),
            Content = label,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        // 读屏读到的就是按钮上写的依据和方向,不再额外塞一个「排序」。
        AutomationProperties.SetName(button, name);

        button.Click += (_, _) =>
        {
            var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = button };

            // 依据:当前这一项打勾 —— 菜单本身不带头选项样式,靠文字标。
            foreach (var (mode, text) in ProxySortOptions)
            {
                var header = mode == current ? "\u2713 " + text : text;
                menu.Items.Add(BuildMenuItem(header, () => SetSort(scope, mode)));
            }

            // 依据与方向之间拉一道线:上面选「看什么」,下面选「倒不倒过来」。
            menu.Items.Add(new Separator());

            // 方向:只改头尾,不重新测。
            foreach (var (asc, text) in new[] { (true, "升序 \u2191"), (false, "降序 \u2193") })
            {
                var header = asc == ascending ? "\u2713 " + text : text;
                menu.Items.Add(BuildMenuItem(header, () => SetSortAscending(scope, asc)));
            }

            menu.IsOpen = true;
        };

        return button;
    }

    /// <summary>下拉菜单项(深色主题)。</summary>
    private MenuItem BuildMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header, Style = (Style)FindResource("MenuItemDark") };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>工具栏上的主操作按钮(实心强调色)。</summary>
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
            // 实心强调色底才配 OnAccent 字色;灰面 PrimaryButton 会字底同色。
            Style = (Style)FindResource("AccentButton"),
            Content = row,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => onClick();
        return button;
    }

    // ---- 通用页面件 ----

    // 页面顶部的一句回执:亮几秒自己退场,不长期占着版面。
    private TextBlock? _pageFlash;
    private DispatcherTimer? _pageFlashTimer;

    /// <summary>在页面最上方闪一条操作回执:成功/中性 3 秒,失败 8 秒,到点自己消失。</summary>
    private void ShowPageFlash(string text, bool? ok)
    {
        HidePageFlash();

        _pageFlash = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Margin = new Thickness(2, 0, 0, 10),
            TextWrapping = TextWrapping.Wrap,
        };
        _pageFlash.SetResourceReference(TextBlock.ForegroundProperty,
            ok switch { true => "OkBrush", false => "DangerBrush", null => "TextDimBrush" });
        PageHost.Children.Insert(0, _pageFlash);

        if (_pageFlashTimer is null)
        {
            _pageFlashTimer = new DispatcherTimer(DispatcherPriority.Background);
            _pageFlashTimer.Tick += (_, _) => HidePageFlash();
        }

        _pageFlashTimer.Stop();
        _pageFlashTimer.Interval = TimeSpan.FromSeconds(ok == false ? 8 : 3);
        _pageFlashTimer.Start();
    }

    private void HidePageFlash()
    {
        _pageFlashTimer?.Stop();
        if (_pageFlash is null)
            return;

        // 页面重画时回执已经跟着摘掉了,Remove 一次不存在的子项没有副作用。
        PageHost.Children.Remove(_pageFlash);
        _pageFlash = null;
    }

    private void RenderPlaceholder(string title, string detail)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(18, 16, 18, 16),
            Margin = new Thickness(0, 0, 0, 10),
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        card.BorderThickness = new Thickness(1);

        var stack = new StackPanel();
        var head = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        head.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var body = new TextBlock { Text = detail, FontSize = 12, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        body.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        stack.Children.Add(head);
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
            // 走 AppLog 的读写共享读:File.ReadLines 默认共享读,会跟常驻追加句柄冲突。
            text = string.Join(Environment.NewLine, AppLog.ReadLines().TakeLast(300));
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
            CornerRadius = new CornerRadius(2),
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
        if (CurrentSection == VaultSection.KnownHosts)
            RenderKnownHostsPage();

        HostsChanged?.Invoke();
    }

    public void ShowSection(VaultSection section) => Select(section);
}
