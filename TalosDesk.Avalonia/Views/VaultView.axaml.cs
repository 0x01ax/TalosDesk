using System.IO;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Hosts;
using TalosDesk.Notes;
using TalosDesk.Rdp;
using TalosDesk.Theming;
using TalosDesk.Tunnel;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>Vault 的全部可用分区。顺序就是左侧工具清单里从上到下的顺序。</summary>
public enum VaultSection
{
    Monitor,

    /// <summary>本机:这台机器自己的基础信息与实时指标。</summary>
    Local,

    NetworkDiagnostics,

    /// <summary>网络设置:路由、网卡启停与地址、系统代理。</summary>
    NetworkSettings,

    Keys,
    ProxySettings,
    PortForwarding,

    /// <summary>代码片段:可复用命令,一键发进当前终端。</summary>
    Snippets,

    /// <summary>独立笔记:与主机备注无关的随手记录。</summary>
    Notes,

    KnownHosts,
    Logs,
    TalosLink,
}

/// <summary>
/// 工作区视图(对齐 WPF 壳 Views/VaultView.xaml.cs)。
/// 纯内容区:工具栏 + 页面。这里只负责"看"和"选",连接与新建交给窗口。
/// 当前已迁移:密钥 / 主机指纹 / 运行日志;其余分区先占位,后续块接入。
/// </summary>
public partial class VaultView : UserControl
{
    public VaultSection CurrentSection { get; private set; } = VaultSection.Monitor;
    private TalosLinkView? _talosLink;
    public event Action<bool>? SharingChanged;
    public async ValueTask StopTalosLink()
    {
        if (_talosLink is { } page) { _talosLink = null; await page.DisposeAsync(); }
    }

    /// <summary>设备清单变了。外部据此重建左树的主机组。</summary>
    public event Action? HostsChanged;

    /// <summary>页面右上角的「关闭」被点了。退到哪里不归视图管。</summary>
    public event Action? CloseRequested;

    /// <summary>要把一段文本发进当前终端(片段页的「发送到终端」)。</summary>
    public event Action<string>? SendToTerminalRequested;

    public VaultView()
    {
        InitializeComponent();
        DetachedFromVisualTree += (_, _) => CancelMonitorCollection();

        // 转发状态与订阅同步都在后台线程上变化,回来时可能正停在其他页;事件里自己切回 UI 线程。
        ForwardRunner.Instance.Changed += OnForwardStateChanged;
        SubscriptionSync.Changed += OnSubscriptionChanged;
        Select(VaultSection.Monitor);

        // 「本机」页的基础信息(注册表 + 网卡枚举)先趁空闲在后台读好:
        // 第一次点进去就是完整的一页,不用先看着「正在读取」。
        RequestLocalFacts(reportError: false);
    }

    // ---- 导航 ----

    private void Select(VaultSection section)
    {
        // 本机页开着 1 秒的采样表:切页先停,免得走了之后还在后台采、还在写已经摘掉的控件。
        StopLocalSampling();
        CancelMonitorCollection();
        _monitorRows.Clear();
        CloseMonitorBatchMenu();
        CloseSortMenu();
        HidePageFlash();

        // 换了页就把上一页的筛选词清掉,不带着别人的条件看这一页。
        if (section != CurrentSection)
            _notebookFilter = "";

        CurrentSection = section;

        BuildToolbar();

        // 二级分段与整页宿主都归当前页所有:换页先收干净,不带进下一页。
        ClearPageTabs();
        ClearFillPage();
        PageHost.Children.Clear();
        switch (section)
        {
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
            case VaultSection.TalosLink:
                if (_talosLink is null)
                {
                    _talosLink = new TalosLinkView();
                    _talosLink.SharingChanged += sharing => SharingChanged?.Invoke(sharing);
                }
                ShowFillPage(_talosLink);
                break;
            case VaultSection.NetworkSettings:
                RenderNetworkSettingsPage();
                break;
            case VaultSection.KnownHosts:
                RenderKnownHostsPage();
                break;
            case VaultSection.Logs:
                RenderLogsPage();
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
            case VaultSection.Snippets:
                RenderSnippetsPage();
                break;
            case VaultSection.Notes:
                RenderNotesPage();
                break;
            default:
                RenderNotMigrated();
                break;
        }

        // 上一页滚到一半的位置带不过来:新页面从头看。
        PageScroll.ScrollToHome();
    }

    // ---- 二级功能点标签条 ----

    /// <summary>
    /// 把当前页的二级分段(路由/网卡/系统代理…)挂到滚动区上方:正文滚到底,标题不动。
    /// 标签条已经占掉页顶的留白,正文与它之间只留 8 就够。
    /// </summary>
    private void ShowPageTabs(Control tabs)
    {
        PageTabsHost.Children.Clear();
        PageTabsHost.Children.Add(tabs);
        PageTabsHost.IsVisible = true;
        PageHost.Margin = new Thickness(18, 0, 18, 24);
    }

    private void ClearPageTabs()
    {
        PageTabsHost.Children.Clear();
        PageTabsHost.IsVisible = false;
        PageHost.Margin = new Thickness(18, 16, 18, 24);
    }

    /// <summary>
    /// 整页自带内层滚动的页面:铺满内容槽,外层滚动收起来 ——
    /// 两层滚动套在一起时,滚轮归谁、滚到头会不会接上都不好说。
    /// </summary>
    private void ShowFillPage(Control page)
    {
        PageFillHost.Children.Clear();
        PageFillHost.Children.Add(page);
        PageFillHost.IsVisible = true;
        PageScroll.IsVisible = false;
    }

    private void ClearFillPage()
    {
        PageFillHost.Children.Clear();
        PageFillHost.IsVisible = false;
        PageScroll.IsVisible = true;
    }

    // ---- 工具栏 ----

    private void BuildToolbar()
    {
        ToolbarHost.Children.Clear();

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };

        left.Children.Add(new TextBlock
        {
            Text = ToolCatalog.SectionTitle(CurrentSection),
            Classes = { "pageHeading" },
        });

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (CurrentSection == VaultSection.Monitor)
        {
            right.Children.Add(BuildMonitorBatchButton());
            right.Children.Add(BuildMonitorCollectButton());
        }
        else if (CurrentSection == VaultSection.Keys)
        {
            AddCountPill(left, KeyStore.Instance.Keys.Count);
            right.Children.Add(BuildPrimaryButton(Loc.T("登记私钥"), "IconKey", AddKey));
        }
        else if (CurrentSection == VaultSection.NetworkSettings)
        {
            // 路由/网卡是外部状态:别处(手动改、其它软件)也可能变,给一个显式重读。
            // 这里必须走 ReloadNetworkSettings —— 它会把三份缓存一起作废,直接重画只是拿旧数据再画一遍。
            right.Children.Add(BuildGhostButton(Loc.T("刷新"), ReloadNetworkSettings));
        }
        else if (CurrentSection == VaultSection.PortForwarding)
        {
            AddCountPill(left, ForwardStore.Instance.Rules.Count);
            right.Children.Add(BuildPrimaryButton(Loc.T("新建规则"), "IconPlus", AddForward));
        }
        else if (CurrentSection == VaultSection.Snippets)
        {
            AddCountPill(left, NotesStore.Instance.Snippets.Count);
            right.Children.Add(BuildPrimaryButton(Loc.T("新建片段"), "IconPlus", () => AddSnippet()));
        }
        else if (CurrentSection == VaultSection.Notes)
        {
            AddCountPill(left, NotesStore.Instance.Notes.Count);
            right.Children.Add(BuildPrimaryButton(Loc.T("新建笔记"), "IconPlus", () => AddNote()));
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
            ToolTip.SetTip(systemProxy, Loc.T("拉订阅是否经这台机器当前的系统代理出去(测延迟与设备会话一律直连)"));
            systemProxy.Margin = new Thickness(0, 0, 6, 0);
            right.Children.Add(systemProxy);

            var import = BuildGhostButton(Loc.T("导入订阅"), AddSubscription);
            import.Margin = new Thickness(0, 0, 6, 0);
            right.Children.Add(import);
            right.Children.Add(BuildPrimaryButton(Loc.T("新建代理"), "IconPlus", AddProxy));
        }

        // 关闭常驻在右端最后一位:随手翻开看一眼的页,看完能原地合上。
        right.Children.Add(BuildCloseButton());

        ToolbarHost.Children.Add(left);
        ToolbarHost.Children.Add(right);
    }

    /// <summary>页面右上角的「关闭」:工具页盖满内容区,没这个口子退不回会话画面。</summary>
    private Button BuildCloseButton()
    {
        var icon = new Path
        {
            Data = ThemeLookup.IconGeometry("IconX"),
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            // Path 的 Fill 默认是黑色,不置空会被填成黑块。
            Fill = Brushes.Transparent,
            Stroke = ThemeLookup.Brush("TextDimBrush"),
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };

        var button = new Button
        {
            Classes = { "toolbarIcon" },
            Content = icon,
            Margin = new Thickness(8, 0, -4, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, Loc.T("关闭"));
        AutomationProperties.SetName(button, Loc.T("关闭"));
        button.Click += (_, _) =>
        {
            CancelMonitorCollection();
            CloseRequested?.Invoke();
        };
        return button;
    }

    /// <summary>标题后面的数量胶囊:它是标题的注解,不是正文。</summary>
    private static void AddCountPill(StackPanel left, int count)
    {
        left.Children.Add(new Border
        {
            Classes = { "countPill" },
            Child = new TextBlock
            {
                Text = count.ToString(),
                Classes = { "countPillText" },
            },
        });
    }

    /// <summary>工具栏上的主操作按钮(实心强调色)。</summary>
    private Button BuildPrimaryButton(string text, string iconKey, Action onClick)
    {
        var icon = new Path
        {
            Data = ThemeLookup.IconGeometry(iconKey),
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 6, 0),
            Fill = Brushes.Transparent,
            Stroke = ThemeLookup.Brush("OnAccentBrush"),
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(icon);
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeLookup.Brush("OnAccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });

        var button = new Button
        {
            // 实心强调色底才配 OnAccent 字色。
            Classes = { "accent" },
            Content = row,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>工具栏上的次要操作按钮(描边、空心)。</summary>
    internal static Button BuildGhostButton(string text, Action onClick)
    {
        var button = new Button
        {
            Classes = { "outline" },
            Content = new TextBlock
            {
                Text = text,
                FontSize = 11,
                Foreground = ThemeLookup.Brush("TextDimBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            },
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => onClick();
        return button;
    }

    // ---- 页面顶部回执 ----

    private TextBox? _pageFlash;
    private DispatcherTimer? _pageFlashTimer;

    /// <summary>在页面最上方闪一条操作回执:成功/中性 3 秒,失败 8 秒,到点自己消失。</summary>
    private void ShowPageFlash(string text, bool? ok)
    {
        HidePageFlash();

        // 回执里可能带着失败原因,要能拖选复制。鼠标停在上面时暂停倒计时。
        _pageFlash = ViewText.Plain(text, 11,
            ok switch { true => "OkBrush", false => "DangerBrush", null => "TextDimBrush" });
        _pageFlash.Margin = new Thickness(2, 0, 0, 10);
        _pageFlash.PointerEntered += (_, _) => _pageFlashTimer?.Stop();
        _pageFlash.PointerExited += (_, _) => _pageFlashTimer?.Start();
        PageHost.Children.Insert(0, _pageFlash);

        if (_pageFlashTimer is null)
        {
            _pageFlashTimer = new DispatcherTimer();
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

    // ---- 通用页面件 ----

    private void RenderNotMigrated()
    {
        RenderPlaceholder(ToolCatalog.SectionTitle(CurrentSection),
            Loc.T("这一页还没迁移到 Avalonia 壳,后续块接入。"));
    }

    private void RenderPlaceholder(string title, string detail)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeLookup.Brush("TextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });

        var body = ViewText.Plain(detail, 12, "TextDimBrush");
        body.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(body);

        PageHost.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(18, 16, 18, 16),
            Margin = new Thickness(0, 0, 0, 10),
            Background = ThemeLookup.Brush("BgElevBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            Child = stack,
        });
    }

    private void RenderKnownHostsPage()
    {
        var entries = KnownHosts.List();
        var rdpEntries = RdpKnownHosts.List();
        if (entries.Count == 0 && rdpEntries.Count == 0)
        {
            RenderPlaceholder(Loc.T("还没有主机指纹"),
                Loc.T("第一次连上某台设备时会记下它的主机密钥指纹,记在这里。"));
            return;
        }

        foreach (var entry in entries)
        {
            var target = ViewText.Plain(entry.Target, 12.5);

            // 指纹是最常被复制去核对的一行:等宽、单行给全,不截断。
            var fingerprint = ViewText.Plain(
                entry.Fingerprint, 11, "TextFaintBrush", mono: true, wrap: false);
            fingerprint.Margin = new Thickness(0, 3, 0, 0);

            var remove = BuildRemoveButton(() =>
            {
                KnownHosts.Remove(entry.Host, entry.Port);
                Select(VaultSection.KnownHosts);
            });

            PageHost.Children.Add(BuildRow(target, fingerprint, remove));
        }

        foreach (var entry in rdpEntries)
        {
            var targetRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var tag = ViewText.Plain("RDP", 10, "TextFaintBrush", mono: true);
            tag.Margin = new Thickness(0, 0, 6, 0);
            targetRow.Children.Add(tag);
            targetRow.Children.Add(ViewText.Plain(entry.Target, 12.5));

            var fingerprint = ViewText.Plain(
                entry.Fingerprint, 11, "TextFaintBrush", mono: true, wrap: false);
            fingerprint.Margin = new Thickness(0, 3, 0, 0);

            var remove = BuildRemoveButton(() =>
            {
                RdpKnownHosts.Remove(entry.Host, entry.Port);
                Select(VaultSection.KnownHosts);
            });

            PageHost.Children.Add(BuildRow(targetRow, fingerprint, remove));
        }
    }

    private static Button BuildRemoveButton(Action onClick)
    {
        var remove = new Button
        {
            Classes = { "flat" },
            Content = new TextBlock
            {
                Text = Loc.T("移除"),
                FontSize = 10.5,
                Foreground = ThemeLookup.Brush("TextDimBrush"),
            },
            VerticalAlignment = VerticalAlignment.Center,
        };
        remove.Click += (_, _) => onClick();
        return remove;
    }

    private void RenderLogsPage()
    {
        string text;
        try
        {
            // 走 AppLog 的共享读:常驻追加句柄还在,普通读会报「文件被占用」。
            text = string.Join(Environment.NewLine, AppLog.ReadLines().TakeLast(300));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            text = Loc.T($"读日志失败: {ex.Message}");
        }

        var path = ViewText.Plain(AppLog.FilePath, 11, "TextFaintBrush", wrap: false);
        path.Margin = new Thickness(0, 0, 0, 10);
        PageHost.Children.Add(path);

        var body = ViewText.Plain(
            string.IsNullOrEmpty(text) ? Loc.T("日志还是空的。") : text, 11.5, "TextDimBrush", mono: true);
        PageHost.Children.Add(body);
    }

    /// <summary>列表里的一行:左主文、右动作。中间那段当作次要信息挂在主文下面。</summary>
    private static Border BuildRow(Control primary, Control secondary, Control action)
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

        return new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(12, 9, 10, 9),
            Margin = new Thickness(0, 0, 0, 6),
            Background = ThemeLookup.Brush("BgElevBrush"),
            Child = grid,
        };
    }

    // ---- 对外 ----

    /// <summary>设备清单变了(新建/编辑/删除/连接过)之后调,重建当前页面。</summary>
    public void ReloadHosts()
    {
        BuildToolbar();
        if (CurrentSection == VaultSection.KnownHosts)
            RenderKnownHostsPage();

        HostsChanged?.Invoke();
    }

    public void ShowSection(VaultSection section) => Select(section);

    /// <summary>换主题后重建按快照着色的小件。</summary>
    public void RefreshTheme() => Select(CurrentSection);
}
