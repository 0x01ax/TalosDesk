using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TalosDesk.Hosts;
using TalosDesk.Chrome;
using TalosDesk.Rdp;
using TalosDesk.Remote;
using TalosDesk.Sessions;
using TalosDesk.Terminal;
using TalosDesk.Theming;
using TalosDesk.Views;
using TalosDesk.Vnc;

namespace TalosDesk;

/// <summary>顶栏切的三块地方。</summary>
public enum AppViewKind
{
    Vault,
    Terminal,
    Sftp,
}

/// <summary>
/// 主窗口只做三件事:切视图、管会话、把视图要的动作接上。
/// 设备清单的画面归 VaultView,会话的画面归 TerminalPane,这里不画东西。
/// </summary>
public partial class MainWindow : Window
{
    private const double AgentWidth = 368;

    /// <summary>
    /// 工作区:一棵树,里面是若干标签组。
    ///
    /// 【为什么不再直接用 List&lt;SessionTab&gt;】
    /// 分屏是工作区级别的事:屏幕上一块 = 一个标签组 = 一条自己的标签条。
    /// 标签归组、组怎么排,是两件事,混在一个列表里就分不开了。
    /// </summary>
    private readonly Workspace _workspace = new();

    private readonly Dictionary<string, int> _kindSerial = new();

    /// <summary>被剥离到独立窗口的会话:标签 → 窗口。</summary>
    private readonly Dictionary<SessionTab, DetachedSessionWindow> _detached = new();

    /// <summary>所有会话(按屏幕上的布局顺序)。</summary>
    private List<SessionTab> _tabs => _workspace.AllTabs.ToList();

    private SessionTab? _active;
    private AppViewKind _view = AppViewKind.Vault;

    /// <summary>
    /// 左树里当前选中的工具页面。
    ///
    /// 初始是「监控」—— 主机页整页拿掉了,启动落点是本地 shell,
    /// 树上没有哪一项是"天然"被点亮的,先给一个中性的。
    /// </summary>
    private SessionTree.ToolKind? _tool = SessionTree.ToolKind.Monitor;

    private bool _agentOpen;

    /// <summary>左栏是不是折叠着(折叠后只剩图标)。</summary>
    private bool _treeCollapsed;

    /// <summary>左边竖条现在选的是哪一格。</summary>
    private Chrome.Rail.Pane _railPane = Chrome.Rail.Pane.Sessions;

    /// <summary>左栏是不是整个收起来了(点 rail 上已经亮着的那一格就会收)。</summary>
    private bool _railCollapsed;

    /// <summary>本机剪贴板 ↔ 远端会话的桥。整个应用一个,挂在主窗口句柄上。</summary>
    private HostClipboard? _clipboard;

    /// <summary>
    /// 版本号取 exe 的 ProductVersion(打包脚本用 -p:Version 注入)。
    /// informational version 默认会带 +commit 后缀,打包时已关,这里再兜一层剥掉;
    /// 开发构建没注入过版本就显示 dev。
    /// </summary>
    private static string AppVersion()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (path is not null)
            {
                var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductVersion;
                if (!string.IsNullOrEmpty(v))
                    return v.Split('+')[0];
            }
        }
        catch
        {
            // 取不到版本不该影响开窗口。
        }

        return "dev";
    }

    public MainWindow()
    {
        // 先读设备清单再建界面:VaultView 在构造时就会把主机画出来,
        // 放在 InitializeComponent 之后读会先闪一下空页。
        DeviceStore.Instance.Load();
        KeyStore.Instance.Load();
        ForwardStore.Instance.Load();
        ProxyStore.Instance.Load();

        // 界面偏好要早于界面创建:主题决定颜色,字号决定终端格子大小。
        AppPreferences.Load();

        InitializeComponent();

        // 主题字典挂在**窗口级**,不是应用级 —— 实测挂应用级时换主题不会生效
        // (见 ThemeProbeTests)。每个独立窗口都要各自挂一份。
        ThemeController.Attach(this);
        ThemeController.Apply(ThemePalette.ById(AppPreferences.Instance.Theme), pump: false);

        // 状态栏右下角放版本号:用户确认装的是哪个包,不用去翻 exe 属性。
        StatusVersion.Text = "v" + AppVersion();

        // 智能体只认当前活动的窗格:切标签、分屏之后不用再通知它。
        AgentHost.PaneProvider = () => _active?.ActivePane;

        // 会话清单也只列还在主窗口里的:分离出去的会话在独立窗口上,
        // 主窗口这边碰不到它,列出来只会让用户以为助手能管它。
        AgentHost.SessionProvider = () => _tabs
            .Where(t => !_detached.ContainsKey(t))
            .Select(t => t.IsSplit ? $"{t.Title} (分屏)" : t.Title)
            .ToList();

        // 视图自己不建会话:要连接、要新建、要设置,都交回窗口。
        //
        // 【主机页整页拿掉之后】
        // VaultView 只剩监控/密钥/端口转发这些工具页,不再碰主机的生死。
        // 主机的连接、新建、编辑、删除全部由左树发起(见下面 Tree.Host* 的接线)。
        VaultViewHost.HostsChanged += RebuildTree;

        // 左树:点哪项右边的内容区就换什么;双击主机直接连。
        Tree.SelectionChanged += OnTreeSelectionChanged;
        Tree.HostActivated += device => ConnectDevice(device);
        Tree.NewSessionRequested += () => NewTab("powershell");

        // 主机的新增/编辑/删除也归左树管了 ——
        // 主机页整页拿掉之后,左树是唯一能看到主机的地方,
        // 这三个动作必须在这儿有出口,不然主机就没法维护了。
        Tree.HostCreateRequested += () => EditDevice(null);
        Tree.HostCreateInGroupRequested += group => NewDeviceFrom(new DeviceRecord { Group = group });
        Tree.HostEditRequested += EditDevice;
        Tree.HostDeleteRequested += DeleteDevice;

        // 会话行上的那两个动作:分离到独立窗口 / 收回主窗口。
        // 以前这两个动作只挂在顶栏标签条的右键菜单上,标签条挪位置它们就得跟着搬;
        // 现在它们属于会话本身 —— 会话在树上,动作也在树上。
        Tree.DetachRequested += DetachTab;
        Tree.ReattachRequested += ReattachFromTree;
        Tree.CloseRequested += CloseTab;

        Tree.ColumnWidthChanged += collapsed =>
        {
            _treeCollapsed = collapsed;
            ApplyRailLayout();
        };

        // 左边竖条:点一下换左栏显示什么(会话树 / 工具清单 / 传输流水)。
        RailHost.PaneRequested += ShowRailPane;

        // 工具清单:点一项就切到那个页面,跟菜单栏的「工具」菜单是同一批页面。
        ToolsPanelHost.SetItems(TopTools
            .Select(t => new Views.ToolsPanel.ToolItem(t.Label, t.IconKey, t.Kind))
            .ToList());
        ToolsPanelHost.Selected += item =>
        {
            if (item.Tag is SessionTree.ToolKind kind)
                ShowTool(kind);
        };

        // 搜索框:过滤主机,状态栏报「匹配到几台」。
        //
        // 【★ 只有一个搜索框,在左树顶上】
        // 主机页整页拿掉之后,这里是全应用唯一的「搜索主机」。
        // 之前主机页的工具栏里还有第二个,两个框过滤同一批主机 ——
        // 用户在一边敲字另一边不动,只会觉得「搜索坏了」。
        Tree.FilterChanged += keyword =>
        {
            var count = Tree.ApplyFilter(keyword);

            if (keyword.Length == 0)
            {
                StatusFilter.Visibility = Visibility.Collapsed;
                StatusFilter.Text = "";
            }
            else
            {
                StatusFilter.Text = count == 0 ? "没有匹配的主机" : $"匹配到 {count} 台";
                StatusFilter.Visibility = Visibility.Visible;
            }
        };

        ApplyShortcuts();
        BuildMenuBar();
        BuildToolBar();
        InitQuickConnect();

        // 【工作区】
        //
        // 最开始只有一组,占满整个显示区。它也能接住拖过来的标签 ——
        // 分屏之后新分出来的组也要能接,那是在 SplitWorkspace 里挂的。
        AttachGroupDrop(_workspace.Groups[0]);

        // 工作区的任何变化(加了标签、切了标签、拖了标签、分了屏)都要重画。
        //
        // 【为什么挂在这里而不是每处都记得调】
        // 组的增删改现在有好几条路径:加标签、关标签、跨组拖拽、分屏。
        // 每处都记得补一句 RebuildTabStrip 的话,漏一处就会出现
        // 「标签条上的标签和屏幕上显示的对不上」。
        _workspace.Changed += RebuildTabStrip;

        // 【★ 启动直接开本机 shell】
        //
        // 以前这里停在主机页 —— 打开就面对一屏主机卡片,想干活得先自己开一个会话。
        // 现在默认开一个本机 PowerShell:打开就能敲命令,
        // 想连别的机器从左树双击,主机页整页拿掉了。
        NewTab("powershell");

        // 顶栏自己当标题栏(见 MainWindow.xaml 的 WindowChrome):窗口状态变了要换图标 ——
        // 最大化之后那个方块得变成"还原"的样子,否则用户没有任何地方能看出当前是哪种状态。
        StateChanged += (_, _) => UpdateWindowStateVisual();
        UpdateWindowStateVisual();

        Closed += (_, _) =>
        {
            CloseAllTabs();

            // 转发连接要显式断:进程直接消失的话,服务端要等 TCP 超时才回收 -R 的监听端口。
            ForwardRunner.Instance.StopAll();
        };

        // 验收开关(--rdp-verify):等窗口画完再连,不然窗格量不到尺寸。
        if (App.RdpVerify is { } verify)
            Dispatcher.InvokeAsync(() => OpenRdpPane(verify.Host, verify.Port, verify.User, verify.Password),
                DispatcherPriority.ApplicationIdle);

        // 验收开关(--settings):直接开设置窗口,方便截它那三页。
        if (App.OpenSettings)
            Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    OpenSettingsDialog();
                }
                catch (Exception ex)
                {
                    // 验收开关是开发期用的,这里挂了要看得见 —— 不能被调度器静默吞掉。
                    AppLog.Write($"打开设置窗口失败: {ex}");
                }
            }, DispatcherPriority.ApplicationIdle);
    }

    private void OpenRdpPane(string host, int port, string user, string password)
    {
        var title = $"{user}@{host}";
        AddTab(new SessionTab(title, MakeRdpPane(title, $"{host}:{port}", host, port, user, password)));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkTitleBar.Apply(this);

        // 剪贴板桥要窗口句柄,只能在这之后建。它只把内容交给「当前那一格远程会话」,
        // 终端标签、SFTP 标签一概不碰远端剪贴板。
        _clipboard = new HostClipboard(this);
        _clipboard.LocalChanged += snap => _active?.Remote?.SendLocalClipboard(snap);
        Closed += (_, _) => _clipboard?.Dispose();
    }

    // ---- 窗口按钮 ----

    // 顶栏就是标题栏,所以这三个按钮自己做 —— 系统那一栏已经去掉了(不用 WindowStyle=None 的话
    // 它们会和顶栏叠在一起,白占一行)。

    private void OnMinimizeWindow(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnToggleMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    /// <summary>最大化/还原的图标跟着状态换,提示文字一起改。</summary>
    private void UpdateWindowStateVisual()
    {
        if (MaximizeGlyph is null)
            return;

        var maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = (Geometry)FindResource(maximized ? "IconWinRestore" : "IconWinMax");
        MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
    }

    // ---- 内容区切换 ----

    /// <summary>
    /// 切到某个页面。
    ///
    /// 【单壳】中间那列只有一个内容区,工作区/会话/文件传输叠在一起,
    /// 靠这个方法决定显示哪一个。树上点了哪项就调它。
    /// </summary>
    private void ShowView(AppViewKind kind)
    {
        _view = kind;

        VaultViewHost.Visibility = Vis(kind == AppViewKind.Vault);
        TerminalViewHost.Visibility = Vis(kind == AppViewKind.Terminal);
        SftpViewHost.Visibility = Vis(kind == AppViewKind.Sftp);

        var terminal = kind == AppViewKind.Terminal;

        // 分屏绑在当前窗格上,别的页面没对象可绑;助手是全局的,一直都在。
        SplitButton.Visibility = Vis(terminal);
        ApplyAgentWidth();

        // 会话视图里一个会话都没有时,把新建入口露出来。
        PaneEmpty.Visibility = Vis(terminal && _active is null);

        // 树上高亮的那一项必须跟右边显示的页面对得上:
        //   · 看会话      → 树上是那个会话(工具不高亮)
        //   · 看文件传输  → 树上高亮「文件传输」
        //   · 看工作区    → 树高亮工作区当前那一页
        //
        // 第三条靠 VaultView 自己记着当前分区 —— 它切页的时候树也得跟着切。
        _tool = kind switch
        {
            AppViewKind.Sftp => SessionTree.ToolKind.Sftp,
            AppViewKind.Vault => ToToolKind(VaultViewHost.CurrentSection),
            _ => null,
        };

        UpdateStatus();
        RebuildTree();
        RefreshToolBarState();
    }

    /// <summary>工作区的分区 ↔ 树上用的工具种类。</summary>
    private static SessionTree.ToolKind ToToolKind(VaultSection section) => section switch
    {
        VaultSection.Monitor => SessionTree.ToolKind.Monitor,
        VaultSection.Keys => SessionTree.ToolKind.Keys,
        VaultSection.Proxies => SessionTree.ToolKind.Proxies,
        VaultSection.Snippets => SessionTree.ToolKind.Snippets,
        VaultSection.Notes => SessionTree.ToolKind.Notes,
        VaultSection.PortForwarding => SessionTree.ToolKind.PortForwarding,
        VaultSection.KnownHosts => SessionTree.ToolKind.KnownHosts,
        _ => SessionTree.ToolKind.Logs,
    };

    /// <summary>
    /// 树上选中了什么。
    ///
    /// 现在树上只有会话(工具已经搬到顶栏横幅上了),所以只剩这一种。
    /// </summary>
    private void OnTreeSelectionChanged(SessionTree.TreeSelection selection)
    {
        switch (selection)
        {
            case SessionTree.TreeSelection.Session s:
                // 分离出去的会话在独立窗口里,主窗口切不过去 —— 那就把它收回来看。
                if (_detached.ContainsKey(s.Tab))
                {
                    ReattachTab(s.Tab);
                    return;
                }

                ActivateTab(s.Tab);
                break;

            case SessionTree.TreeSelection.Tool t:
                // 工具页面的切换。主机页整页拿掉了,主机行的单击不再走这里 ——
                // 主机的事(看详情/编辑/删除)都在树上就地解决。
                ShowTool(t.Kind);
                break;
        }
    }

    /// <summary>切到某个工具页面。</summary>
    private void ShowTool(SessionTree.ToolKind kind)
    {
        _tool = kind;

        // 左栏是「工具」那一格的话,顺手把选中项点亮 ——
        // 用户是从左栏点进来的,列表里得看得出自己点的是哪一行。
        ToolsPanelHost.SetActive(kind);

        if (kind == SessionTree.ToolKind.Sftp)
        {
            ShowView(AppViewKind.Sftp);
            return;
        }

        // 工作区的页面要跟着树上的选中项一起换。
        VaultViewHost.ShowSection(ToVaultSection(kind));
        ShowView(AppViewKind.Vault);
    }

    /// <summary>树上用的工具种类 ↔ 工作区的分区。</summary>
    private static VaultSection ToVaultSection(SessionTree.ToolKind kind) => kind switch
    {
        SessionTree.ToolKind.Monitor => VaultSection.Monitor,
        SessionTree.ToolKind.Keys => VaultSection.Keys,
        SessionTree.ToolKind.Proxies => VaultSection.Proxies,
        SessionTree.ToolKind.Snippets => VaultSection.Snippets,
        SessionTree.ToolKind.Notes => VaultSection.Notes,
        SessionTree.ToolKind.PortForwarding => VaultSection.PortForwarding,
        SessionTree.ToolKind.KnownHosts => VaultSection.KnownHosts,
        _ => VaultSection.Logs,
    };

    /// <summary>重建左树。树的规模不大,全量重建最省心。</summary>
    private void RebuildTree()
    {
        Tree.Rebuild(_tabs, _detached.Keys.ToList(), _active);
    }

    // ---- 左边竖条 ----

    /// <summary>
    /// 左边竖条点了某一格:换左栏显示什么。
    ///
    /// 【三栏是叠在一起的,不是换列宽】
    /// 三种内容都放在同一列里,靠 Visibility 切换。
    /// 换列宽的话,每次切换都要重新量,容易出「上一次的内容还露着一条边」。
    ///
    /// 【再点当前格 = 把左栏整个收起来】
    /// 内容区能越宽越好。点 rail 上已经亮着的那一格,左栏就整个收起来,
    /// 再点一下才回来。跟 Xshell 的行为一致。
    /// </summary>
    private void ShowRailPane(Chrome.Rail.Pane pane)
    {
        var alreadyShowing = _railPane == pane && !_railCollapsed;

        if (alreadyShowing)
        {
            _railCollapsed = true;
            ApplyRailLayout();
            return;
        }

        _railPane = pane;
        _railCollapsed = false;

        RailHost.Select(pane);
        ApplyRailLayout();

        // 换到工具栏:顺手把当前正在看的那一项点亮。
        if (pane == Chrome.Rail.Pane.Tools)
            ToolsPanelHost.SetActive(_tool);
    }

    /// <summary>把左栏的可见性和宽度按当前状态摆好。</summary>
    private void ApplyRailLayout()
    {
        Tree.Visibility = _railPane == Chrome.Rail.Pane.Sessions && !_railCollapsed
            ? Visibility.Visible
            : Visibility.Collapsed;
        ToolsPanelHost.Visibility = _railPane == Chrome.Rail.Pane.Tools && !_railCollapsed
            ? Visibility.Visible
            : Visibility.Collapsed;
        TransfersPanelHost.Visibility = _railPane == Chrome.Rail.Pane.Transfers && !_railCollapsed
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 收起来的时候树也一并折叠 —— 树自己那个折叠按钮管的是树内部,
        // 这里管的是「整个左栏要不要占地方」,两件事。
        var treeWidth = _railCollapsed ? 0 : (_treeCollapsed ? 46 : 232);
        TreeColumn.Width = new GridLength(treeWidth);
    }

    // ---- 菜单与工具栏的动作 ----

    /// <summary>
    /// 新建一台主机。
    ///
    /// 主机页整页拿掉之后,新建主机只有一个入口:左树「主机」组标题旁边的「+」。
    /// 菜单和工具栏也各留一个,免得用户不知道还能从那儿建。
    /// </summary>
    private void NewHost() => EditDevice(null);

    /// <summary>菜单里的「新建会话」:给一个菜单,选开什么。</summary>
    private void NewTabFromMenu()
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = MenuBarHost };
        menu.Items.Add(BuildMenuEntry("本机 PowerShell", () => NewTab("powershell")));
        menu.Items.Add(BuildMenuEntry("本机命令提示符", () => NewTab("cmd")));
        menu.Items.Add(new Separator());
        menu.Items.Add(BuildMenuEntry("手动连接主机…", ConnectManual));
        menu.IsOpen = true;
    }

    /// <summary>工具栏的「连接」:连当前选中的主机;没选中就走手动连接。</summary>
    private void ConnectFromToolbar()
    {
        if (_active is { } tab && tab.Panes.Count > 0)
        {
            Notify("当前会话已经在连着", tab.Title, ToastKind.Info);
            return;
        }

        ConnectManual();
    }

    /// <summary>工具栏的「断开」:关掉当前会话。</summary>
    private void DisconnectActiveTab()
    {
        if (_active is not { } tab)
            return;

        CloseTab(tab);
    }

    /// <summary>把当前会话分离到独立窗口(已在独立窗口里则收回来)。</summary>
    private void DetachActiveTab()
    {
        if (_active is { } tab)
            DetachTab(tab);
    }

    /// <summary>把当前会话收回主窗口。</summary>
    private void ReattachActiveTab()
    {
        if (_active is not { } tab)
            return;

        if (_detached.ContainsKey(tab))
            ReattachFromTree(tab);
        else
            Notify("这个会话还在主窗口里", tab.Title, ToastKind.Info);
    }

    /// <summary>关掉当前标签之外的所有标签。</summary>
    private void CloseOtherTabs()
    {
        foreach (var tab in _tabs.Where(t => !ReferenceEquals(t, _active)).ToList())
            CloseTab(tab);
    }

    /// <summary>关掉主窗口里的全部会话(分离出去的另算)。</summary>
    private void CloseAllTabsInWindow()
    {
        foreach (var tab in _tabs.Where(t => !_detached.ContainsKey(t)).ToList())
            CloseTab(tab);
    }

    /// <summary>上下分屏:把当前标签所在的组劈成两块,新块空着。</summary>
    private void OnSplitVertical() => SplitWorkspace(GroupDirection.Vertical);

    /// <summary>菜单里的最大化/还原。</summary>
    private void OnToggleMaximizeFromMenu() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>切换主题。菜单里三个主题项各调一次。</summary>
    private void SwitchTheme(string id)
    {
        if (!ThemePalette.IsKnown(id))
            return;

        AppPreferences.Instance.Theme = id;
        AppPreferences.Instance.Save();

        ThemeController.Apply(ThemePalette.ById(id));
        ApplyAppearanceToTerminals();

        // 菜单里的勾选状态跟着主题变,得重画一遍。
        BuildMenuBar();
    }

    /// <summary>折叠/展开左栏。</summary>
    private void ToggleTreeCollapsed()
    {
        _treeCollapsed = !_treeCollapsed;
        ApplyRailLayout();
    }

    /// <summary>把当前终端里选中的文字复制出去。</summary>
    private void CopyFromTerminal()
    {
        var pane = _active?.ActivePane;
        if (pane is null)
            return;

        var text = pane.GetSelectedText();
        if (string.IsNullOrEmpty(text))
        {
            Notify("先在终端里选中一段文字", null, ToastKind.Info);
            return;
        }

        Clipboard.SetText(text);
        Notify("已复制", $"{text.Length} 个字符", ToastKind.Success);
    }

    /// <summary>把剪贴板里的文字贴进当前终端。</summary>
    private void PasteToTerminal()
    {
        var pane = _active?.ActivePane;
        if (pane is null)
            return;

        if (!Clipboard.ContainsText())
        {
            Notify("剪贴板里没有文字", null, ToastKind.Info);
            return;
        }

        pane.Send(Clipboard.GetText());
    }

    /// <summary>在当前终端里打开查找条。</summary>
    private void FindInTerminal() => _active?.ActivePane?.ShowSearch();
    /// <summary>快捷键一览。</summary>
    private void ShowShortcutsDialog()
    {
        var text = string.Join(Environment.NewLine, ShortcutCatalog.All
            .OrderBy(a => a.Category)
            .ThenBy(a => a.Name)
            .Select(a => $"{a.Category} · {a.Name}    {a.DefaultGesture}"));

        MessageBox.Show(this, text, "快捷键一览",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>关于对话框。</summary>
    private void ShowAboutDialog()
    {
        MessageBox.Show(this,
            $"TalosDesk {AppVersion()}\n\nSSH / Telnet / 串口 / RDP / VNC 多协议运维终端。",
            "关于 TalosDesk", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---- Xshell 式外壳:菜单栏 / 工具栏 ----

    /// <summary>
    /// 工作区页面的清单:工具种类 ↔ 页面。
    ///
    /// 【一处定义,到处用】
    /// 菜单栏的「工具」菜单、左栏的「工具」页、状态栏显示当前页名,都要这张表。
    /// 以前工具图标在顶栏上,现在撤了,表的用处反而更多了 ——
    /// 散成三份映射的话,加一个工具页面就得改三个地方,漏一个就出现
    /// 「菜单里有这一项但点了没反应」。
    /// </summary>
    private static readonly (SessionTree.ToolKind Kind, string Label, string IconKey)[] TopTools =
    {
        (SessionTree.ToolKind.Monitor, "监控", "IconMonitor"),
        (SessionTree.ToolKind.Keys, "密钥", "IconKey"),
        (SessionTree.ToolKind.Proxies, "代理档", "IconProxy"),
        (SessionTree.ToolKind.Snippets, "代码片段", "IconSnippet"),
        (SessionTree.ToolKind.Notes, "笔记", "IconNote"),
        (SessionTree.ToolKind.PortForwarding, "端口转发", "IconPort"),
        (SessionTree.ToolKind.KnownHosts, "主机指纹", "IconShield"),
        (SessionTree.ToolKind.Logs, "运行日志", "IconLogs"),
        (SessionTree.ToolKind.Sftp, "文件传输", "IconSftp"),
    };

    // ---- 菜单栏 ----

    /// <summary>
    /// 造出整条菜单栏。
    ///
    /// 菜单项全部有真实动作 —— 一个点了没反应的菜单项比没有更糟,
    /// 用户会以为是程序卡了。
    /// </summary>
    private void BuildMenuBar()
    {
        var menus = new List<MenuBar.TopMenu>
        {
            new()
            {
                Header = "文件",
                Entries = new List<MenuBar.Entry>
                {
                    new() { Header = "新建会话", Action = () => NewTab("powershell"), Hint = "本机 PowerShell" },
                    new() { Header = "新建主机…", Action = NewHost },
                    new() { Header = "手动连接主机…", Action = ConnectManual },
                    new() { Header = "" },
                    new() { Header = "分离当前会话到独立窗口", Action = DetachActiveTab },
                    new() { Header = "关闭当前标签", Action = CloseActiveTab },
                    new() { Header = "" },
                    new() { Header = "退出", Action = Close },
                },
            },
            new()
            {
                Header = "编辑",
                Entries = new List<MenuBar.Entry>
                {
                    new() { Header = "复制", Action = CopyFromTerminal, Hint = "Ctrl+Shift+C" },
                    new() { Header = "粘贴", Action = PasteToTerminal, Hint = "Ctrl+Shift+V" },
                    new() { Header = "" },
                    new() { Header = "在终端里查找", Action = FindInTerminal, Hint = "Ctrl+F" },
                },
            },
            new()
            {
                Header = "查看",
                Entries = new List<MenuBar.Entry>
                {
                    new() { Header = "折叠左栏", Action = ToggleTreeCollapsed },
                    new() { Header = "" },
                    new() { Header = "显示菜单栏", IsCheckable = true, IsChecked = true },
                    new() { Header = "显示工具栏", IsCheckable = true, IsChecked = true },
                    new() { Header = "" },
                    new() { Header = "主题:深色", Action = () => SwitchTheme("dark") },
                    new() { Header = "主题:浅色", Action = () => SwitchTheme("light") },
                    new() { Header = "主题:高对比", Action = () => SwitchTheme("contrast") },
                },
            },
            new()
            {
                Header = "工具",
                Entries = TopTools.Select(t => new MenuBar.Entry { Header = t.Label, Action = () => ShowTool(t.Kind) })
                    .ToList(),
            },
            new()
            {
                Header = "标签页",
                Entries = new List<MenuBar.Entry>
                {
                    new() { Header = "下一个标签", Action = () => CycleTab(1), Hint = "Ctrl+Tab" },
                    new() { Header = "上一个标签", Action = () => CycleTab(-1), Hint = "Ctrl+Shift+Tab" },
                    new() { Header = "" },
                    new() { Header = "关闭当前标签", Action = CloseActiveTab },
                    new() { Header = "关闭其他标签", Action = CloseOtherTabs },
                    new() { Header = "关闭全部标签", Action = CloseAllTabsInWindow },
                },
            },
            new()
            {
                Header = "窗口",
                Entries = new List<MenuBar.Entry>
                {
                    new() { Header = "最小化", Action = () => WindowState = WindowState.Minimized },
                    new() { Header = "最大化 / 还原", Action = OnToggleMaximizeFromMenu },
                    new() { Header = "" },
                    new() { Header = "收回当前会话到主窗口", Action = ReattachActiveTab },
                    new() { Header = "大模型助手", IsCheckable = true, IsChecked = _agentOpen, Action = ToggleAgent },
                },
            },
            new()
            {
                Header = "帮助",
                Entries = new List<MenuBar.Entry>
                {
                    new() { Header = "快捷键一览", Action = ShowShortcutsDialog },
                    new() { Header = "" },
                    new() { Header = "关于 TalosDesk", Action = ShowAboutDialog },
                },
            },
        };

        MenuBarHost.SetMenus(menus);
    }

    // ---- 工具栏 ----

    /// <summary>
    /// 工具栏:一排纯图标的高频动作。
    ///
    /// 【为什么工具栏里没有那 10 个工作区页面】
    /// 它们已经从顶栏撤下来了(见 MainWindow.xaml 的注释)——
    /// 现在由「工具」菜单和左栏的「工具」页承载。
    /// 工具栏只留真正的高频动作:新建、连接、断开、分屏。
    /// 同一件事只该有一个入口,三个地方都摆一遍只会让人分不清。
    /// </summary>
    private void BuildToolBar()
    {
        ToolBarHost.Children.Clear();

        AddToolButton("IconNewDoc", "新建会话", NewTabFromMenu);
        AddToolButton("IconPlus", "新建主机", NewHost);

        AddToolSeparator();

        AddToolButton("IconLink", "连接", ConnectFromToolbar);
        AddToolButton("IconUnlink", "断开", DisconnectActiveTab);
        AddToolButton("IconSplitH", "左右分屏", () => OnSplit(this, new RoutedEventArgs()));
        AddToolButton("IconSplitV", "上下分屏", OnSplitVertical);

        AddToolSeparator();

        AddToolButton("IconSftp", "文件传输", () => ShowTool(SessionTree.ToolKind.Sftp));
        AddToolButton("IconFolder", "会话文件面板", ToggleActiveFilePane);
        AddToolButton("IconBolt", "大模型助手", ToggleAgent);
        AddToolButton("IconSliders", "设置", () => OnOpenSettings(this, new RoutedEventArgs()));
    }

    // ---- 快速连接栏 ----

    /// <summary>协议下拉的候选项。显示名与 DeviceRecord.ProtocolName 一致。</summary>
    private static readonly (string Name, HostProtocol Proto)[] QuickProtocols =
    {
        ("SSH", HostProtocol.Ssh),
        ("Telnet", HostProtocol.Telnet),
        ("RDP", HostProtocol.Rdp),
        ("VNC", HostProtocol.Vnc),
        ("串口", HostProtocol.Serial),
    };

    private HostProtocol _quickProtocol = HostProtocol.Ssh;

    /// <summary>历史翻到第几条(-1 = 没在翻,框里是用户自己敲的)。</summary>
    private int _quickHistoryIndex = -1;

    /// <summary>程序在回填历史/预填地址 —— 这时的 TextChanged 不算「用户敲了字」。</summary>
    private bool _quickFilling;

    private void InitQuickConnect()
    {
        var saved = AppPreferences.Instance.QuickConnectProtocol;
        var match = QuickProtocols.FirstOrDefault(p => p.Name == saved);
        _quickProtocol = match.Name is null ? HostProtocol.Ssh : match.Proto;

        RefreshQuickProtoButton();
        UpdateQuickHint();
    }

    private void RefreshQuickProtoButton()
    {
        var name = QuickProtocols.First(p => p.Proto == _quickProtocol).Name;
        QuickProtoButton.Content = $"{name} ▾";
    }

    /// <summary>占位文字:有内容或聚焦时让位,免得光标压在字上。</summary>
    private void UpdateQuickHint() =>
        QuickHint.Visibility = QuickAddress.Text.Length == 0 && !QuickAddress.IsKeyboardFocusWithin
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void OnQuickProto(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = QuickProtoButton };
        foreach (var (name, proto) in QuickProtocols)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = name },
                Style = (Style)FindResource("MenuItemDark"),
            };
            var captured = proto;
            var capturedName = name;
            item.Click += (_, _) =>
            {
                _quickProtocol = captured;
                RefreshQuickProtoButton();
                var prefs = AppPreferences.Instance;
                prefs.QuickConnectProtocol = capturedName;
                prefs.Save();
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    private void OnQuickAddressTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateQuickHint();

        // 用户敲了字:上一次解析失败的红色描边/提示收掉,历史指针归零。
        QuickAddress.ClearValue(BorderBrushProperty);
        QuickAddress.ToolTip = null;
        if (!_quickFilling)
            _quickHistoryIndex = -1;
    }

    private void OnQuickAddressFocus(object sender, RoutedEventArgs e) => UpdateQuickHint();

    private void OnQuickAddressKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                QuickConnect();
                break;
            case Key.Up:
                e.Handled = true;
                NavigateQuickHistory(1);
                break;
            case Key.Down:
                e.Handled = true;
                NavigateQuickHistory(-1);
                break;
        }
    }

    /// <summary>↑ 往旧里翻,↓ 往新里退;退到头(-1)清空框。</summary>
    private void NavigateQuickHistory(int direction)
    {
        var history = AppPreferences.Instance.QuickConnectHistory;
        if (history.Count == 0)
            return;

        _quickHistoryIndex = Math.Clamp(_quickHistoryIndex + direction, -1, history.Count - 1);

        _quickFilling = true;
        QuickAddress.Text = _quickHistoryIndex < 0 ? "" : history[_quickHistoryIndex];
        _quickFilling = false;
        QuickAddress.CaretIndex = QuickAddress.Text.Length;
    }

    private void OnQuickHistory(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = QuickHistoryButton };
        var history = AppPreferences.Instance.QuickConnectHistory;

        if (history.Count == 0)
        {
            menu.Items.Add(new MenuItem
            {
                Header = new TextBlock { Text = "还没有连接历史" },
                Style = (Style)FindResource("MenuItemDark"),
                IsEnabled = false,
            });
        }
        else
        {
            foreach (var entry in history)
            {
                var item = new MenuItem
                {
                    Header = new TextBlock { Text = entry },
                    Style = (Style)FindResource("MenuItemDark"),
                };
                var captured = entry;
                item.Click += (_, _) =>
                {
                    _quickFilling = true;
                    QuickAddress.Text = captured;
                    _quickFilling = false;
                    QuickAddress.Focus();
                    QuickAddress.CaretIndex = QuickAddress.Text.Length;
                };
                menu.Items.Add(item);
            }
        }

        menu.IsOpen = true;
    }

    /// <summary>
    /// 回车直连:解析成临时设备(不落盘)走 ConnectDevice ——
    /// 口令提示/记住那套逻辑原样复用。解析失败不弹窗,
    /// 描边变红 + ToolTip 说原因,敲下一个字就恢复。
    /// </summary>
    private void QuickConnect()
    {
        var text = QuickAddress.Text.Trim();
        if (!TryParseQuickAddress(out var record))
            return;

        ConnectDevice(record);

        var prefs = AppPreferences.Instance;
        prefs.AddQuickHistory(text);
        prefs.Save();
        _quickHistoryIndex = -1;
        QuickAddress.SelectAll();
    }

    /// <summary>「存为主机」:当前地址预填进新建设备对话框,接上保存并连接那条路。</summary>
    private void OnQuickSave(object sender, RoutedEventArgs e)
    {
        if (!TryParseQuickAddress(out var record))
            return;

        NewDeviceFrom(record);
    }

    /// <summary>
    /// 解析 + 连接前置校验(RDP 必须带用户名),失败不弹窗 ——
    /// 描边变红 + ToolTip 说原因,敲下一个字就恢复。回车直连和存为主机共用。
    /// </summary>
    private bool TryParseQuickAddress(out DeviceRecord record)
    {
        var parsed = QuickConnectParser.Parse(QuickAddress.Text, _quickProtocol, out var error);
        var problem = parsed is null ? error : QuickConnectParser.ConnectError(parsed);
        if (parsed is null || problem is not null)
        {
            QuickAddress.BorderBrush = (Brush)FindResource("DangerBrush");
            QuickAddress.ToolTip = problem;
            record = new DeviceRecord();
            return false;
        }

        record = parsed;
        return true;
    }

    /// <summary>Ctrl+K 的落点:聚焦地址框并全选,敲新地址直接覆盖。</summary>
    private void FocusQuickAddress()
    {
        QuickAddress.Focus();
        QuickAddress.SelectAll();
    }

    /// <summary>
    /// 手动开/关当前会话底部的文件面板。
    ///
    /// 【为什么自动挂了还要一个手动开关】
    /// 自动挂载是有前提的:连上了、探测出支持 SFTP。
    /// 有两种情况自动那条路走不通 ——
    ///   · 这台设备之前被记成「不支持」(用户后来刷了新固件,现在支持了)
    ///   · 探测那一下正好赶上网络抖动,被判成了「未成功」
    /// 这两种都得给用户一个手动重试的口子,不然就是「明明有文件功能却用不上」。
    ///
    /// 手动开的时候不做能力缓存检查 —— 用户明确要了,就去试;
    /// 试出来真的不支持,才记缓存。
    /// </summary>
    private void ToggleActiveFilePane()
    {
        if (_active is not { } tab)
        {
            Notify("当前没有会话", "先开一个会话", ToastKind.Info);
            return;
        }

        if (tab.FilePane is Views.SessionFilePane pane)
        {
            // 面板已经在:开 = 收起,关 = 断开并撤掉。
            if (tab.IsFilePaneExpanded)
            {
                tab.CollapseFilePane();
                return;
            }

            _ = ReopenFilePane(tab, pane);
            return;
        }

        if (tab.Ssh is not { } options)
        {
            Notify("这个会话没有文件服务", "只有 SSH 会话才有文件面板", ToastKind.Info);
            return;
        }

        // 手动试之前,先把「不支持」这条旧结论抹掉 ——
        // 那条结论可能是过期信息(固件升级了)。
        AppPreferences.Instance.ClearSftpUnsupported(options.Host, options.Port);

        _ = ReopenFilePane(tab, new Views.SessionFilePane(), options);
    }

    private async Task ReopenFilePane(SessionTab tab, Views.SessionFilePane pane, SshOptions? options = null)
    {
        options ??= tab.Ssh;
        if (options is null)
            return;

        if (pane.Parent is null)
            tab.AttachFilePane(pane, new GridLength(220));

        var ok = await pane.ConnectAsync(options);
        if (!ok)
        {
            tab.DetachFilePane();
            Notify("这台设备不提供文件服务", $"{options.Host} 没有 SFTP 子系统", ToastKind.Warn);
            return;
        }

        tab.ExpandFilePane();
    }

    private void AddToolButton(string iconKey, string label, Action action)
    {
        var button = new Button
        {
            Style = (Style)FindResource("ToolbarIcon"),
            ToolTip = label,
        };

        var icon = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 14,
            Height = 14,
            // 【必须显式置空 Fill】Path 的 Fill 默认是黑色,
            // 封闭几何不置空就会被填成黑块(之前踩过这个坑)。
            Fill = Brushes.Transparent,
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, iconKey);
        icon.SetBinding(Shape.StrokeProperty,
            new Binding(nameof(Control.Foreground)) { Source = button });
        button.Content = icon;

        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => action();

        ToolBarHost.Children.Add(button);
    }

    private void AddToolSeparator()
    {
        ToolBarHost.Children.Add(new Border
        {
            Style = (Style)FindResource("ToolDivider"),
            Margin = new Thickness(6, 0, 6, 0),
            Height = 15,
            VerticalAlignment = VerticalAlignment.Center,
        });
    }

    /// <summary>
    /// 点亮当前正在看的那一页对应的入口。
    ///
    /// 现在工具按钮里没有页面入口了(它们在菜单和左栏里),所以这一步只管
    /// 工具栏上的「文件传输」那一个 —— 它指向的是工作区的一个页面。
    /// </summary>
    private void RefreshToolBarState()
    {
        foreach (var button in ToolBarHost.Children.OfType<Button>())
        {
            var name = AutomationProperties.GetName(button);
            if (name == "文件传输")
                button.Tag = _tool == SessionTree.ToolKind.Sftp ? "active" : null;
        }
    }

    /// <summary>
    /// 设备清单变了:左树的主机组要重画。
    ///
    /// 主机页整页拿掉之后,右边不再有第二份清单,
    /// 树上这一份就是唯一的 —— 变了就重画,没有别处要同步。
    /// </summary>
    private void RefreshHosts()
    {
        RebuildTree();
    }

    private static Visibility Vis(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void OnToggleAgent(object sender, RoutedEventArgs e)
    {
        ToggleAgent();
    }

    /// <summary>开/关助手面板。菜单项和工具栏按钮都走这里。</summary>
    private void ToggleAgent()
    {
        _agentOpen = !_agentOpen;
        ApplyAgentWidth();
    }

    /// <summary>助手面板在所有视图里都能开:开着就占右列 368,不跟着视图切换收起来。</summary>
    private void ApplyAgentWidth()
    {
        AgentColumn.Width = _agentOpen ? new GridLength(AgentWidth) : new GridLength(0);
        AgentHost.Visibility = Vis(_agentOpen);
        AgentToggleButton.Tag = _agentOpen ? "active" : null;
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e) => OpenSettingsDialog();

    // ---- 设置 ----

    /// <summary>
    /// 打开设置窗口。
    ///
    /// 外观和快捷键是**即时生效**的:设置页改了之后,这边的终端和按键立刻跟着变。
    /// 所以设置页要拿到回调,改完当场通知。
    /// </summary>
    private void OpenSettingsDialog()
    {
        AppLog.Write("打开设置窗口");
        var window = new Agent.SettingsWindow(AgentHost.ModelSettings, AppPreferences.Instance)
        {
            Owner = this,
        };
        AppLog.Write("设置窗口已构造");

        window.AppearanceChanged = ApplyAppearanceToTerminals;
        window.ShortcutsChanged = ApplyShortcuts;

        window.ShowDialog();
    }

    /// <summary>把外观偏好套到所有开着的终端上。</summary>
    private void ApplyAppearanceToTerminals()
    {
        foreach (var tab in _tabs)
        {
            foreach (var pane in tab.Panes)
            {
                pane.ApplyAppearance();
            }
        }
    }

    /// <summary>
    /// 按当前偏好重新绑定快捷键。
    ///
    /// 【★ 为什么用 PreviewKeyDown 而不是 InputBinding】
    /// <see cref="InputBinding"/> 是在事件**冒泡完之后**才被 CommandManager 捡走的,
    /// 终端一旦把按键标成 Handled,窗口级的绑定就永远收不到。
    ///
    /// 实测踩到的坑:
    ///   · 终端把 Ctrl+D 吃成 \x04(EOF),于是「左右分屏」在终端里按不动;
    ///   · 焦点在终端里时,Ctrl+1/2/3 切视图也完全没反应。
    ///
    /// <c>PreviewKeyDown</c> 是**隧道**事件,从窗口往焦点元素走,
    /// 比终端的 OnKeyDown 先到 —— 窗口级快捷键总能抢在终端前面。
    ///
    /// 终端自己的那几个(复制/粘贴/查找/清屏)不走这里,它们由 TerminalControl 处理。
    /// </summary>
    private void ApplyShortcuts()
    {
        var prefs = AppPreferences.Instance;

        _shortcutMap = new Dictionary<Key, List<(ModifierKeys Mods, Action Action)>>();

        Bind("tab.new", () => NewTab("powershell"));
        Bind("tab.close", CloseActiveTab);
        Bind("tab.next", () => CycleTab(1));
        Bind("tab.prev", () => CycleTab(-1));
        Bind("tab.detach", ToggleDetachActive);
        Bind("pane.split", () => OnSplit(this, new RoutedEventArgs()));
        Bind("view.vault", () => ShowTool(SessionTree.ToolKind.Monitor));
        Bind("view.terminal", () => ShowView(AppViewKind.Terminal));
        Bind("view.sftp", () => ShowTool(SessionTree.ToolKind.Sftp));
        Bind("app.agent", () => OnToggleAgent(this, new RoutedEventArgs()));
        Bind("app.settings", OpenSettingsDialog);
        Bind("connect.quick", FocusQuickAddress);

        // 终端的几个:把用户改过的键位交给终端自己。
        var terminalShortcuts = BuildTerminalShortcuts(prefs);
        foreach (var tab in _tabs)
        {
            foreach (var pane in tab.Panes)
            {
                pane.Terminal.SetCustomShortcuts(terminalShortcuts);
            }
        }

        void Bind(string actionId, Action action)
        {
            var catalog = ShortcutCatalog.Find(actionId);
            if (catalog is null)
                return;

            var gesture = AppPreferences.ParseGesture(prefs.GetShortcut(actionId, catalog.DefaultGesture));
            if (gesture is null)
                return;

            if (!_shortcutMap.TryGetValue(gesture.Key, out var list))
            {
                list = new List<(ModifierKeys, Action)>();
                _shortcutMap[gesture.Key] = list;
            }
            list.Add((gesture.Modifiers, action));
        }
    }

    /// <summary>窗口级快捷键:主键 -> (修饰键, 动作)。</summary>
    private Dictionary<Key, List<(ModifierKeys Mods, Action Action)>>? _shortcutMap;

    /// <summary>
    /// 窗口级快捷键的入口。
    ///
    /// 隧道事件,比终端的 OnKeyDown 先到 —— 所以终端把 Ctrl+D 吃成 EOF 之前,
    /// 窗口就已经把「左右分屏」执行掉了。
    /// </summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        if (_shortcutMap is null || e.Handled)
            return;

        // 只按修饰键不算(用户可能只是按着 Ctrl 想按字母)。
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return;

        if (!_shortcutMap.TryGetValue(e.Key, out var list))
            return;

        // 修饰键要**完全一致**:Ctrl+1 在 Shift 也按着的时候不该触发。
        foreach (var (mods, action) in list)
        {
            if (mods != Keyboard.Modifiers)
                continue;

            action();
            e.Handled = true;
            return;
        }
    }

    /// <summary>
    /// 收集用户改过的终端快捷键。
    ///
    /// 只收**改过的**:默认的那些在 <c>TerminalControl</c> 里硬编码着
    /// (Ctrl+C 没选区时是中断,这约定不能被改掉)。
    /// </summary>
    private static Dictionary<KeyGesture, TerminalControl.TerminalShortcut> BuildTerminalShortcuts(AppPreferences prefs)
    {
        var map = new Dictionary<KeyGesture, TerminalControl.TerminalShortcut>
        {
            [new KeyGesture(Key.C, ModifierKeys.Control)] = TerminalControl.TerminalShortcut.Copy,
            [new KeyGesture(Key.V, ModifierKeys.Control)] = TerminalControl.TerminalShortcut.Paste,
            [new KeyGesture(Key.F, ModifierKeys.Control)] = TerminalControl.TerminalShortcut.Search,
            [new KeyGesture(Key.L, ModifierKeys.Control)] = TerminalControl.TerminalShortcut.Clear,
        };

        var result = new Dictionary<KeyGesture, TerminalControl.TerminalShortcut>();

        foreach (var (actionId, action) in new (string, TerminalControl.TerminalShortcut)[]
                 {
                     ("term.copy", TerminalControl.TerminalShortcut.Copy),
                     ("term.paste", TerminalControl.TerminalShortcut.Paste),
                     ("term.search", TerminalControl.TerminalShortcut.Search),
                     ("term.clear", TerminalControl.TerminalShortcut.Clear),
                 })
        {
            var catalog = ShortcutCatalog.Find(actionId);
            if (catalog is null)
                continue;

            var text = prefs.GetShortcut(actionId, catalog.DefaultGesture);

            // 用户没改过就跳过 —— 默认键位由终端自己处理,不用重复登记。
            if (text == catalog.DefaultGesture)
                continue;

            var gesture = AppPreferences.ParseGesture(text);
            if (gesture is null)
                continue;

            result[gesture] = action;
        }

        return result;
    }

    /// <summary>关掉当前标签。</summary>
    private void CloseActiveTab()
    {
        if (_active is { } tab)
            CloseTab(tab);
    }

    /// <summary>在标签之间循环。delta 是方向。</summary>
    private void CycleTab(int delta)
    {
        // 【只循环还在主窗口里的会话】
        //
        // 分离出去的会话不在主窗口显示,循环到它就等于「按了没反应」。
        // 这一列是主窗口的可见标签(顺序跟 _tabs 一致)。
        var visible = _tabs.Where(t => !_detached.ContainsKey(t)).ToList();
        if (visible.Count == 0)
            return;

        var index = _active is null ? 0 : visible.IndexOf(_active);
        if (index < 0)
            index = 0;

        index = (index + delta + visible.Count) % visible.Count;
        ActivateTab(visible[index]);
    }

    // ---- 会话 ----

    private void OnLocalPowerShell(object sender, RoutedEventArgs e) => NewTab("powershell");

    private void OnLocalCmd(object sender, RoutedEventArgs e) => NewTab("cmd");

    /// <summary>左右分屏:把当前标签所在的组劈成两块,新块空着。</summary>
    private void OnSplit(object sender, RoutedEventArgs e) => SplitWorkspace(GroupDirection.Horizontal);

    /// <summary>
    /// 分屏。
    ///
    /// 【它切的是工作区,不是标签】
    /// 原来一个标签内部能左右分屏,现在分屏是屏幕级的事:
    /// 当前组所在的那一块被切成两块,原组留在第一块,新块空着等新的会话。
    ///
    /// 【为什么新块是空的而不是复制一份会话】
    /// 复制的话用户会以为「原会话还在左边活着」,实际上一个会话占了两个位置,
    /// 关一边另一边也断 —— 很容易误操作。空的更符合预期:
    /// 分了屏就去那边开一个新会话。
    /// </summary>
    private void SplitWorkspace(GroupDirection direction)
    {
        var group = _active is not null ? _workspace.GroupOf(_active) : _workspace.Groups.FirstOrDefault();
        if (group is null)
            return;

        var created = _workspace.Split(group, direction);

        // 新组也得能接住拖过来的标签。
        AttachGroupDrop(created);

        RebuildTabStrip();
        UpdateStatus();
    }

    private void NewTab(string kind)
    {
        var name = kind == "cmd" ? "Command Prompt" : "PowerShell";
        _kindSerial.TryGetValue(kind, out var serial);
        _kindSerial[kind] = ++serial;
        var title = serial == 1 ? name : $"{name} {serial}";

        var tab = new SessionTab(title, () => TerminalPane.Local(kind, title));
        AddTab(tab);
    }

    private void AddTab(SessionTab tab)
    {
        tab.PaneExited += OnPaneExited;

        // 远端复制的文本/文件落到本机剪贴板。回环由 HostClipboard 挡(它认得刚写进去的那一份)。
        if (tab.Remote is { } remote)
        {
            remote.ClipboardFromRemote += (_, text) => _clipboard?.WriteFromRemote(text);
            remote.ClipboardFilesFromRemote += (_, files) => _clipboard?.WriteFromRemoteFiles(files);
            // 连上就把本机现成的内容交出去。时机不用挑:协议层在服务端那句就绪通知之前
            // 只记不发,就绪之后才把格式表报出去(初始化第 5 步,少这一步服务端两个方向都不推)。
            if (_clipboard is { } bridge)
                remote.SendLocalClipboard(bridge.CurrentSnapshot());
        }

        tab.RemoteClosed += (t, code) =>
        {
            AppLog.Write($"{t.Title} 远程会话结束 code={code}");
            UpdateStatus();
            RebuildTabStrip();

            // 断开必须主动告诉用户。之前这里只写日志,界面上一点动静都没有,
            // 用户只看到画面停在断前那一帧,像是卡住了。
            Notify($"「{t.Title}」连接已断开", t.DisconnectReason, ToastKind.Error,
                "重新连接", () => ReconnectTab(t));
        };
        tab.RemoteGridChanged += t =>
        {
            if (ReferenceEquals(_active, t))
                UpdateStatus();
        };
        tab.RemoteRestored += t =>
        {
            // 重连成功了,状态栏里那个「已断开」要撤掉。
            UpdateStatus();
            RebuildTabStrip();
        };
        tab.PaneActivated += (_, _) =>
        {
            UpdateStatus();
            RebuildTabStrip();
        };
        tab.PaneGridChanged += (t, _) =>
        {
            if (ReferenceEquals(_active, t))
                UpdateStatus();
        };

        // 【SSH 连上 → 自动展开文件面板】
        tab.SshConnected += OnSshConnected;

        // 放进工作区。
        //
        // 【新标签落在哪】
        // 第一优先:空的组 —— 那是用户刚用「分屏」切出来的那块屏,
        // 明显是等着放新会话的。落在那儿才是用户预期的结果。
        //
        // 第二优先:当前会话所在的那组 —— 用户在第 2 块屏上正干活,
        // 新标签就该挨着它,而不是跳回第一块去。
        //
        // 都没有就放最后一块。
        var emptyGroup = _workspace.Groups.FirstOrDefault(g => g.Tabs.Count == 0);
        var group = emptyGroup
                    ?? (_active is not null ? _workspace.GroupOf(_active) : null)
                    ?? _workspace.TargetForNewTab();

        group.Add(tab);

        // 新开的窗格要跟得上当前的界面偏好(字号、字体、改过的终端快捷键)。
        // 窗格自己构造时已经套了一次外观,这里补上快捷键那一半。
        foreach (var pane in tab.Panes)
            pane.Terminal.SetCustomShortcuts(BuildTerminalShortcuts(AppPreferences.Instance));

        // 先切视图再挂窗格:窗格量到的就是真实尺寸,不然会先按 0 宽算一遍。
        ShowView(AppViewKind.Terminal);
        ActivateTab(tab);
    }

    // ---- SFTP 自动挂载 ----

    /// <summary>
    /// SSH 认证通过了:探一下远端有没有 SFTP,有就把文件面板挂到会话下面。
    ///
    /// 【为什么是「探一下」而不是直接开】
    /// 网络交换机、路由器这类设备能开 SSH 终端,但没有 SFTP 子系统 ——
    /// 服务端对 subsystem 请求回 CHANNEL_FAILURE。
    /// 不探就硬开的话,用户看到的是一个永远空着的面板,或者一串看不懂的协议报错。
    ///
    /// 【不支持的时候怎么办】
    /// 安静地收起。**不弹窗、不提示条**。
    /// 理由:对一台交换机来说「没有文件服务」是它的常态,不是错误。
    /// 弹个窗等于每次连交换机都打扰用户一次。
    /// 而且这台机器会被记进偏好,下次连它就不再试了。
    ///
    /// 【那用户怎么知道有这回事】
    /// 工具栏上那个「文件传输」按钮点得开 ——
    /// 用户主动要文件功能时,再告诉他「这台设备不提供」。
    /// 自动挂载是锦上添花,不该反过来变成噪音。
    /// </summary>
    private void OnSshConnected(SessionTab tab)
    {
        if (tab.Ssh is not { } options)
            return;

        // 已知不支持的机器直接跳过,连试都不用试。
        if (AppPreferences.Instance.IsSftpUnsupported(options.Host, options.Port))
            return;

        // 探测是网络操作,不能占着 UI 线程。
        Dispatcher.InvokeAsync(async () =>
        {
            var support = await Task.Run(() => SftpCapability.Probe(options, AppLog.Write));

            switch (support)
            {
                case SftpSupport.Supported:
                    await AttachFilePane(tab, options);
                    break;

                case SftpSupport.Unsupported:
                    // 记下来,下次不再试。静默 —— 见上面的说明。
                    AppPreferences.Instance.MarkSftpUnsupported(options.Host, options.Port);
                    AppPreferences.Instance.Save();
                    AppLog.Write($"[{options.Host}:{options.Port}] 不支持 SFTP,已记下,以后不再自动探测");
                    break;

                default:
                    // 别的错(网络抖动之类):不算「不支持」,下次还得再试。
                    AppLog.Write($"[{options.Host}:{options.Port}] SFTP 探测未成功,下次仍会重试");
                    break;
            }
        }, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>把文件面板挂到这个会话的下面。</summary>
    private async Task AttachFilePane(SessionTab tab, SshOptions options)
    {
        // 已经挂过了就复用 —— 同一个会话重连一次,面板应该还在,
        // 只是重新连一下远端。
        if (tab.FilePane is Views.SessionFilePane existing)
        {
            var reopened = await existing.ConnectAsync(options);
            if (reopened)
                tab.ExpandFilePane();
            else
                tab.DetachFilePane();
            return;
        }

        var pane = new Views.SessionFilePane();
        tab.AttachFilePane(pane, new GridLength(220));

        var ok = await pane.ConnectAsync(options);
        if (!ok)
        {
            // 连不上就把面板撤掉,不留一条空白的窄条在屏幕下面。
            tab.DetachFilePane();
            return;
        }

        tab.ExpandFilePane();
    }

    // ---- 设备 ----

    private void ConnectDevice(DeviceRecord device, string? passwordOverride = null)
    {
        var title = string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

        // 串口和 Telnet 没有认证环节,也不碰口令存储,拿参数直接开。
        if (device.Protocol == HostProtocol.Serial)
        {
            AddTab(new SessionTab(title, () => TerminalPane.Serial(device.Host, device.BaudRate, title)));
            DeviceStore.Instance.Touch(device);
            RefreshHosts();
            return;
        }

        if (device.Protocol == HostProtocol.Telnet)
        {
            AddTab(new SessionTab(title,
                () => TerminalPane.Telnet(device.Host, device.Port, title, ProxyStore.Instance.Find(device.ProxyId))));
            DeviceStore.Instance.Touch(device);
            RefreshHosts();
            return;
        }

        // VNC 只有口令。设备里存过就直接用,没存就当场问一次。
        if (device.Protocol == HostProtocol.Vnc)
        {
            var vncPassword = FirstNonEmpty(passwordOverride, DeviceStore.ReadPassword(device));
            if (string.IsNullOrEmpty(vncPassword) && !AskPassword(device, out vncPassword))
                return;

            AddTab(new SessionTab(title, MakeVncPane(title, $"{device.Host}:{device.Port}", device.Host, device.Port, vncPassword,
                ProxyStore.Instance.Find(device.ProxyId))));
            DeviceStore.Instance.Touch(device);
            RefreshHosts();
            return;
        }

        // RDP 要「账号 + 口令」,没有只给口令就能进的情况。
        if (device.Protocol == HostProtocol.Rdp)
        {
            var rdpPassword = FirstNonEmpty(passwordOverride, DeviceStore.ReadPassword(device));
            if (string.IsNullOrEmpty(rdpPassword) && !AskPassword(device, out rdpPassword))
                return;

            AddTab(new SessionTab(title, MakeRdpPane(title, $"{device.Host}:{device.Port}",
                device.Host, device.Port, device.User, rdpPassword, ProxyStore.Instance.Find(device.ProxyId))));
            DeviceStore.Instance.Touch(device);
            RefreshHosts();
            return;
        }

        var password = FirstNonEmpty(passwordOverride, DeviceStore.ReadPassword(device));
        if (string.IsNullOrEmpty(password) && !AskPassword(device, out password))
            return;

        var captured = password;
        AddTab(new SessionTab(title, () => TerminalPane.Ssh(device, title, captured)));

        DeviceStore.Instance.Touch(device);
        RefreshHosts();
    }

    private static string? FirstNonEmpty(string? first, string? second) =>
        !string.IsNullOrEmpty(first) ? first : second;

    /// <summary>
    /// 当场问口令。勾了「记住」且设备在清单里,就加密落盘 ——
    /// 下次连接不再问。临时设备(快速连接栏直连、不在清单里)不落盘,
    /// 不然「临时连一下」会静悄悄变成一台永久主机。
    /// </summary>
    private bool AskPassword(DeviceRecord device, out string password)
    {
        var prompt = new PasswordPrompt(device) { Owner = this };
        if (prompt.ShowDialog() != true)
        {
            password = string.Empty;
            return false;
        }

        password = prompt.Password;

        if (prompt.Remember && DeviceStore.Instance.Devices.Any(d => d.Id == device.Id))
        {
            device.RememberPassword = true;
            DeviceStore.WritePassword(device, password);
            DeviceStore.Instance.Upsert(device);
        }

        return true;
    }

    /// <summary>
    /// 连一台没存过的设备:参数只用于当前会话。勾了「保存到主机清单」才落盘,
    /// 落盘之后工作区那边也能看到。
    /// </summary>
    private void ConnectManual()
    {
        if (!ManualConnectDialog.TryAsk(this, out var dialog))
            return;

        var title = dialog.Protocol is HostProtocol.Serial or HostProtocol.Vnc
            ? dialog.Host
            : $"{dialog.User}@{dialog.Host}";

        SessionTab tab = dialog.Protocol switch
        {
            HostProtocol.Serial => new SessionTab(title,
                () => TerminalPane.Serial(dialog.Host, dialog.BaudRate, title)),
            HostProtocol.Telnet => new SessionTab(title,
                () => TerminalPane.Telnet(dialog.Host, dialog.Port, title)),
            HostProtocol.Vnc => new SessionTab(title,
                MakeVncPane(title, $"{dialog.Host}:{dialog.Port}", dialog.Host, dialog.Port, dialog.Password)),
            HostProtocol.Rdp => new SessionTab(title,
                MakeRdpPane(title, $"{dialog.Host}:{dialog.Port}", dialog.Host, dialog.Port, dialog.User, dialog.Password)),
            _ => new SessionTab(title,
                () => TerminalPane.Ssh(
                    SshOptions.FromQuick(dialog.Host, dialog.Port, dialog.User, dialog.Password) with
                    {
                        KeyPath = string.IsNullOrWhiteSpace(dialog.KeyPath) ? null : dialog.KeyPath,
                    },
                    title)),
        };

        AddTab(tab);
        dialog.SaveIfRequested();
        RefreshHosts();
    }

    /// <summary>
    /// 建一块远程画面窗格。握手是同步的,失败由窗格自己把原因画在画面中间 ——
    /// 这里不再 try/catch,免得同一个错误既弹框又画画。
    /// VNC 的尺寸由服务端定,窗格给的两个参数它用不上。
    /// </summary>
    private static RemotePane MakeVncPane(string title, string subtitle, string host, int port, string password,
        ProxyRecord? proxy = null) =>
        new(title, subtitle, (_, _) => VncClient.Connect(host, port, password, AppLog.Write, proxy));

    /// <summary>
    /// RDP 画面窗格。桌面尺寸跟着窗格走:连接时就按它当前大小要一块桌面,
    /// 之后窗口拖动/最大化会通过显示器布局通道(MS-RDPEDISP)让服务端改分辨率。
    /// </summary>
    private static RemotePane MakeRdpPane(string title, string subtitle, string host, int port, string user, string password,
        ProxyRecord? proxy = null) =>
        new(title, subtitle, (width, height) =>
        {
            var client = RdpClient.Connect(host, port, user, password, AppLog.Write, width: width, height: height,
                proxy: proxy);

            // 诊断开关:把服务端发的原始位图码流落盘。
            // 离线重放这份码流得到的画面就是「解码层」的真相,
            // 拿它和窗口截图一比,就能分清是解码坏了还是渲染坏了。
            var dumpPath = Environment.GetEnvironmentVariable("TALOSDESK_RDP_DUMP");
            if (!string.IsNullOrEmpty(dumpPath))
            {
                var stream = File.Create(dumpPath);
                var writer = new BinaryWriter(stream);
                client.RawBitmapData = raw =>
                {
                    lock (writer)
                    {
                        writer.Write(raw.Length);
                        writer.Write(raw);
                        writer.Flush();
                    }
                };
            }

            return client;
        });

    private void OnManualConnect(object sender, RoutedEventArgs e) => ConnectManual();

    private void EditDevice(DeviceRecord? device)
    {
        var dialog = new DeviceDialog(device) { Owner = this };
        RunDeviceDialog(dialog);
    }

    /// <summary>
    /// 预填一台新设备进对话框(快速连接栏「存为主机」/ 按分组新建)。
    /// asNew 让标题保持「新建设备」—— 预填不是编辑。
    /// </summary>
    private void NewDeviceFrom(DeviceRecord prefill)
    {
        var dialog = new DeviceDialog(prefill, asNew: true) { Owner = this };
        RunDeviceDialog(dialog);
    }

    /// <summary>
    /// 设备对话框的公共后半段:落盘、刷树。
    /// 点了「保存并连接」就紧接着连 —— 刚填的口令直接传过去,
    /// 不再问第二次(Xshell 式一步到位)。
    /// </summary>
    private void RunDeviceDialog(DeviceDialog dialog)
    {
        if (dialog.ShowDialog() != true)
            return;

        DeviceStore.Instance.Upsert(dialog.Record);
        RefreshHosts();

        if (dialog.ConnectAfterSave)
            ConnectDevice(dialog.Record, dialog.EnteredPassword);
    }

    /// <summary>
    /// 删掉一台主机。
    ///
    /// 主机页拿掉之后,删除的入口只剩左树上的右键菜单。
    /// 删之前问一句 —— 主机清单是用户攒了半天的家底,
    /// 手滑点错一次就没了,这种事一次就够记很久。
    /// </summary>
    private void DeleteDevice(DeviceRecord device)
    {
        var name = string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

        var answer = MessageBox.Show(
            this, $"删除主机「{name}」?", "删除主机",
            MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;

        DeviceStore.Instance.Remove(device);
        RefreshHosts();
    }

    private void ActivateTab(SessionTab tab)
    {
        // 【分离出去的会话不在主窗口显示】
        //
        // 它已经有了自己的独立窗口,主窗口再显示一份就是「同一个会话出现两次」。
        // 标签条里也已经把它摘掉了(见 RebuildTabStrip),这里再挡一道:
        // 万一有什么路径把一个已分离的会话设成当前,主窗口就落到还留在主窗口的那个上,
        // 而不是停在一块看不见的空白里。
        if (_detached.ContainsKey(tab))
        {
            var visible = _tabs.FirstOrDefault(t => !_detached.ContainsKey(t));
            if (visible is not null)
            {
                ActivateTab(visible);
                return;
            }

            _active = null;
            PaneHost.Children.Clear();
            PaneEmpty.Visibility = Visibility.Visible;
            UpdateStatus();
            RebuildTabStrip();
            return;
        }

        _active = tab;

        // 切到它所在的那一组,并让它成为那一组的当前标签。
        // 这一步是分屏之后的关键:点了第 2 块屏里的标签,
        // 第 1 块屏不该跟着换画面 —— 每组各自记住自己显示的是谁。
        var group = _workspace.GroupOf(tab);
        if (group is not null)
        {
            group.Activate(tab);
            group.ShowContent(t => !_detached.ContainsKey(t));
        }

        PaneEmpty.Visibility = Visibility.Collapsed;

        // 选会话就切到会话画面 —— 单壳里内容区只有一个,
        // 在树上点一个会话,右边就得显示那个会话。
        if (_view != AppViewKind.Terminal)
            ShowView(AppViewKind.Terminal);
        else
        {
            UpdateStatus();
            RebuildTabStrip();
        }

        Dispatcher.InvokeAsync(tab.FocusActive, DispatcherPriority.Input);
    }

    // ---- 剥离 / 收回 ----

    /// <summary>
    /// 把会话剥离到独立窗口。
    ///
    /// 【★ 会话不会重建】
    /// 底下的连接、终端缓冲、远端会话全都还是原来那一份 ——
    /// 这里只是把 <c>SessionTab.Root</c> 这个 UI 元素从主窗口挪到新窗口里。
    /// 所以画面不会闪、SSH 不会重连、正在跑的进程不受影响。
    ///
    /// （反过来「收回主窗口」也一样:还是同一个元素挪回去。）
    /// </summary>
    private void DetachTab(SessionTab tab)
    {
        if (_detached.ContainsKey(tab))
            return;

        var group = _workspace.GroupOf(tab);

        // 主窗口这边先把画面摘掉 —— 一个 UI 元素不能同时挂在两个父节点下。
        //
        // 【顺序很重要】必须在 new DetachedSessionWindow(...) 之前摘:
        // 那个构造函数会把 tab.Root 挂进新窗口,而一个 UI 元素同时只能有一个父节点。
        // 先挂后摘会抛 "指定的元素已经是另一个元素的逻辑子级"。
        //
        // 只清这一组的内容区,不去动整个 PaneHost —— 分屏之后 PaneHost 里
        // 还摆着别的组,清空了那些屏就跟着没了。
        if (group is not null)
            group.ContentHost.Children.Remove(tab.Root);

        var window = new DetachedSessionWindow(tab);

        // 关掉独立窗口 = 把会话收回主窗口,而不是断开它。
        // 用户关窗口的直觉是「这块我先收起来」,不是「把连接杀了」。
        window.Closed += (_, _) => ReattachTab(tab);

        _detached[tab] = window;

        // 组里的「当前」也得让位:分离走的画面归独立窗口,
        // 不让位的话下一次 ShowContent 会把它从独立窗口偷回主窗口。
        if (group is not null && ReferenceEquals(group.Active, tab))
        {
            var next = group.Tabs.FirstOrDefault(t => !ReferenceEquals(t, tab) && !_detached.ContainsKey(t));
            if (next is not null)
                group.Activate(next);
            else
                group.Active = null;
        }

        window.Show();

        // 【主窗口这边把位置腾出来】
        //
        // 被分离走的正好是当前会话时,主窗口不能就这么空着 —— 落到还留在主窗口的那个上。
        // 一个都不剩就显示空状态(「没有会话」)。
        if (ReferenceEquals(_active, tab))
        {
            var visible = _tabs.FirstOrDefault(t => !_detached.ContainsKey(t));
            if (visible is not null)
            {
                ActivateTab(visible);
                return;
            }

            _active = null;
            PaneHost.Children.Clear();
            PaneEmpty.Visibility = Visibility.Visible;
            UpdateStatus();
            RebuildTabStrip();
            return;
        }

        UpdateStatus();
        RebuildTabStrip();
    }

    /// <summary>
    /// 快捷键:分离 / 收回当前会话。
    ///
    /// 已经是分离状态的就收回,不然就分离出去。
    /// </summary>
    private void ToggleDetachActive()
    {
        if (_active is not { } tab)
            return;

        if (_detached.ContainsKey(tab))
            ReattachTab(tab);
        else
            DetachTab(tab);
    }

    /// <summary>把独立窗口里的会话收回主窗口的标签栏。</summary>
    private void ReattachTab(SessionTab tab)    {
        // 找不到登记 = 这个会话已经被彻底关掉了(不是「关小窗」而是「关会话」)。
        // 这时不能再把画面塞回主窗口 —— 会话已经 Close 了。
        if (!_detached.Remove(tab, out var window))
            return;

        window.DetachContent();

        // 会话已经被主窗口关掉了的话,就别往回捞。
        if (!_tabs.Contains(tab))
            return;

        // 【收回来的会话直接显示出来】
        //
        // 用户刚点的「关掉那个小窗」,就是想让它回到眼前。
        // 分离期间它不在主窗口的标签条上、不在画面区里,收回时它就是新出现的一个标签 ——
        // 自然要切过去,不然用户看到的是「标签多了一个但画面没变」。
        ActivateTab(tab);
    }

    /// <summary>
    /// 从树上把一个独立窗口里的会话收回主窗口。
    ///
    /// 【和 <see cref="ReattachTab"/> 的区别】
    /// <c>ReattachTab</c> 是「独立窗口被关掉了」的回调 —— 那时候窗口已经没了,
    /// 只要把画面挪回来就行。
    ///
    /// 这里反过来了:窗口还开着,是用户主动点了树上的「收回」,
    /// 所以**必须把那个窗口也关掉**,否则同一块画面会同时挂在两个窗口里。
    ///
    /// 关窗会触发 Closed → ReattachTab,所以要先摘登记 ——
    /// 不然 ReattachTab 里的 Remove 找不到条目,会走错分支。
    /// </summary>
    private void ReattachFromTree(SessionTab tab)
    {
        if (!_detached.Remove(tab, out var window))
        {
            // 已经不在独立窗口里了(可能刚被关掉),走普通收回路径。
            ReattachTab(tab);
            return;
        }

        window.DetachContent();
        window.Close();

        if (!_tabs.Contains(tab))
            return;

        ActivateTab(tab);
    }

    private void CloseTab(SessionTab tab)
    {
        var group = _workspace.GroupOf(tab);
        if (group is null)
            return;

        var index = _tabs.IndexOf(tab);

        // 已分离到独立窗口的会话:先把那个小窗关掉。
        // 注意顺序 —— 关窗会触发 Closed → ReattachTab,所以要在 remove 之前做,
        // 不然 ReattachTab 里的 Remove 会找不到它。
        if (_detached.Remove(tab, out var window))
        {
            window.DetachContent();
            window.Close();
        }

        tab.Close();
        group.Remove(tab);

        // 组里一个标签都不剩了,就把这块屏收掉 —— 屏幕上留一块空标签条没意义。
        //
        // 【只留一个组的时候不能拆】
        // 工作区至少得有一组,拆到零组的话下面 LayoutInto 就没东西可铺了。
        if (group.Tabs.Count == 0 && _workspace.Groups.Count > 1)
            _workspace.Remove(group);

        if (!ReferenceEquals(_active, tab))
        {
            RebuildTabStrip();
            return;
        }

        // 关掉当前标签后落到相邻的那个;一个都不剩就回工作区,窗口不留一块空白。
        _active = null;

        // 【落到还留在主窗口的那个】
        //
        // 相邻位置的那个可能正好是分离出去的 —— 它不在主窗口显示,
        // 切过去就等于「画面空着但状态栏说有个会话」。
        // 挑离关闭掉位置最近的那个可见标签。
        var visible = _tabs
            .Where(t => !_detached.ContainsKey(t))
            .OrderBy(t => Math.Abs(_tabs.IndexOf(t) - index))
            .FirstOrDefault();

        if (visible is not null)
        {
            ActivateTab(visible);
            return;
        }

        PaneHost.Children.Clear();
        PaneEmpty.Visibility = Visibility.Visible;
        ShowView(AppViewKind.Vault);
    }

    private void CloseAllTabs()
    {
        // 独立窗口也得关 —— 它们属于这个会话,主窗口退出时不能留在后台。
        //
        // 先把登记清掉再关窗:关窗会触发 Closed → ReattachTab,
        // 那边的 Remove 就找不到条目了,自然什么也不做(不会把会话又塞回主窗口)。
        var windows = _detached.Values.ToList();
        _detached.Clear();

        foreach (var window in windows)
        {
            window.DetachContent();
            window.Close();
        }

        foreach (var tab in _tabs)
            tab.Close();

        // 全清空之后,工作区退回「只有一组、这一组是空的」。
        foreach (var group in _workspace.Groups.ToList())
            group.Clear();

        _active = null;
    }

    private void OnPaneExited(SessionTab tab, TerminalPane pane, int code)
    {
        AppLog.Write($"{pane.Title} 退出 code={code}");
        UpdateStatus();
        RebuildTabStrip();

        // 本机 shell 退出是用户自己敲 exit,正常收工,不用打扰。
        // SSH/Telnet/串口这类连着远端的会话断开,是意外,要主动提示。
        if (pane.IsLocal)
            return;

        Notify($"「{pane.Title}」连接已断开", DescribeSessionExit(code), ToastKind.Error);
    }

    /// <summary>把终端会话的退出码翻译成一句人话。</summary>
    private static string DescribeSessionExit(int code) => code switch
    {
        0 => "远端会话已正常结束",
        -1 => "远端会话被信号终止",
        _ => $"连接已断开,退出码 {code}",
    };

    /// <summary>
    /// 重新连一个断掉的远程标签。标签还在,只是连接没了 —— 重连比关掉重开省事。
    /// </summary>
    private void ReconnectTab(SessionTab tab)
    {
        if (!_tabs.Contains(tab))
            return;

        tab.ReconnectRemote();
        UpdateStatus();
        RebuildTabStrip();
    }

    // ---- 主动提示 ----

    /// <summary>
    /// 在右上角弹一条提示。
    ///
    /// 会话断开这类事必须让用户看见:以前只写日志,界面上一点变化都没有,
    /// 用户盯着停在断前那一帧的画面,只当程序卡死了。
    ///
    /// 提示条自己会消失(默认 8 秒),也可以点掉。
    /// </summary>
    /// <param name="title">一行标题,例如「连接已断开」。</param>
    /// <param name="body">可空的补充说明。</param>
    /// <param name="kind">性质,决定竖条颜色。</param>
    /// <param name="action">可空的按钮文字;给了就在提示条上加一个按钮。</param>
    /// <param name="actionHandler">点了按钮之后做什么。</param>
    private void Notify(string title, string? body = null, ToastKind kind = ToastKind.Info,
        string? action = null, Action? actionHandler = null)
    {
        // 窗口已经关了还弹提示会抛异常,直接不管。
        if (!IsLoaded)
            return;

        // 同一件事不叠第二条:标题+正文和还在屏上的某条相同就只给它续命。
        // 分屏两个窗格一起断、重连又失败这类场景,不然一模一样的两条糊在右上角。
        var key = title + "\n" + body + "\n" + action;
        foreach (var existing in ToastStack.Children.OfType<Border>())
        {
            if ((string?)existing.Tag != key)
                continue;

            if (_toastTimers.TryGetValue(existing, out var running))
            {
                running.Stop();
                running.Start();
            }
            return;
        }

        var bar = new Border { Style = (Style)FindResource("ToastBar") };
        bar.SetResourceReference(Border.BackgroundProperty, kind switch
        {
            ToastKind.Error => "DangerBrush",
            ToastKind.Warn => "WarnBrush",
            ToastKind.Success => "OkBrush",
            _ => "AccentBrush",
        });

        var toast = new Border { Style = (Style)FindResource("Toast") };
        var text = new StackPanel();
        var heading = new TextBlock { Text = title, Style = (Style)FindResource("ToastTitle") };
        text.Children.Add(heading);
        if (!string.IsNullOrWhiteSpace(body))
        {
            var detail = new TextBlock { Text = body, Style = (Style)FindResource("ToastBody") };
            text.Children.Add(detail);
        }

        if (!string.IsNullOrEmpty(action) && actionHandler is not null)
        {
            var button = new Button
            {
                Content = action,
                Style = (Style)FindResource("OutlineButton"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 10, 0, 0),
                Padding = new Thickness(11, 4, 11, 4),
                Cursor = Cursors.Hand,
            };
            button.Click += (_, _) =>
            {
                actionHandler();
                RemoveToast(toast);
            };
            text.Children.Add(button);
        }

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(bar, 0);
        Grid.SetColumn(text, 1);
        row.Children.Add(bar);
        row.Children.Add(text);
        toast.Child = row;

        // 点提示条本身也能关掉 —— 用户看到了就够了。
        toast.MouseLeftButtonDown += (_, _) => RemoveToast(toast);
        toast.ToolTip = "点击关闭";
        toast.Tag = key;

        ToastStack.Children.Add(toast);

        // 太多条会糊住半屏,留最近 4 条,老的先撤。
        while (ToastStack.Children.Count > 4)
            RemoveToast((UIElement)ToastStack.Children[0]);

        // 自己消失。断开这种要紧的事留久一点,12 秒。
        var lifetime = kind == ToastKind.Error ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(8);
        var timer = new DispatcherTimer { Interval = lifetime };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RemoveToast(toast);
        };
        _toastTimers[toast] = timer;
        timer.Start();
    }

    /// <summary>每条提示条的自毁计时器:去重续命和撤条停表都要找它。</summary>
    private readonly Dictionary<Border, DispatcherTimer> _toastTimers = new();

    private void RemoveToast(UIElement toast)
    {
        if (ToastStack is null)
            return;

        if (toast is Border bar && _toastTimers.Remove(bar, out var timer))
            timer.Stop();

        ToastStack.Children.Remove(toast);
    }

    /// <summary>提示条的性质,决定竖条颜色。</summary>
    private enum ToastKind
    {
        Info,
        Success,
        Warn,
        Error,
    }

    // ---- 标签组与工作区 ----

    /// <summary>
    /// 重建整个工作区:每组一条标签条 + 把树铺进显示区。
    ///
    /// 【为什么标签条搬到了组里】
    /// 分屏之后屏幕上并排着好几块,每一块里的标签属于哪一组,光看画面分不出来。
    /// 所以每组自己带一条标签条 —— 标签条画在哪块屏上,那个标签就属于那块。
    /// 顶栏那条全局标签条撤掉了,不然同一个标签会出现两次。
    ///
    /// 【谁会走到这里】
    /// 会话的所有变化(开/关/激活/分离/分屏)最后都归到这一处,
    /// 所以左树的重建也挂在这儿 —— 不用在每个调用点都记得补一句。
    /// </summary>
    private void RebuildTabStrip()
    {
        RebuildTree();

        foreach (var group in _workspace.Groups)
        {
            group.StripHost.Children.Clear();

            // 【分离出去的会话不在这一组的标签条上】
            //
            // 它已经有了自己的独立窗口,这边再留一个标签就是「同一个会话出现两次」——
            // 用户在两边都看得到它,关哪边都像是关了一半。
            foreach (var tab in group.Tabs)
            {
                if (_detached.ContainsKey(tab))
                    continue;

                group.StripHost.Children.Add(BuildTabChip(group, tab));
            }

            group.StripHost.Children.Add(BuildAddButton());
        }

        // 铺进屏幕。
        _workspace.LayoutInto(PaneHost);

        // 每组显示自己当前那个标签的画面。分离出去的不挂 —— 它的画面在独立窗口里。
        foreach (var group in _workspace.Groups)
            group.ShowContent(t => !_detached.ContainsKey(t));

        // 「这一格是被切出来的」这个标记跟着组数走。
        var multi = _workspace.Groups.Count > 1;
        foreach (var tab in _tabs)
            tab.IsSplit = multi;
    }

    /// <summary>标签条末尾那个「+」:菜单里选要开什么。</summary>
    private Button BuildAddButton()
    {
        var add = new Button
        {
            Style = (Style)FindResource("ChromeButton"),
            Content = new TextBlock { Text = "+", FontSize = 14 },
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Height = 24,
            ToolTip = "新建会话",
        };
        ((TextBlock)add.Content).SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = add };
        menu.Items.Add(BuildMenuEntry("本机 PowerShell", () => NewTab("powershell")));
        menu.Items.Add(BuildMenuEntry("本机命令提示符", () => NewTab("cmd")));
        menu.Items.Add(new Separator());
        menu.Items.Add(BuildMenuEntry("手动连接主机…", ConnectManual));
        add.Click += (_, _) => menu.IsOpen = true;

        return add;
    }

    private MenuItem BuildMenuEntry(string header, Action action)
    {
        var item = new MenuItem { Header = header, Style = (Style)FindResource("MenuItemDark") };
        item.Click += (_, _) => action();
        return item;
    }

    private Border BuildTabChip(TabGroup group, SessionTab tab)
    {
        var active = ReferenceEquals(tab, group.Active);

        var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 7, 0) };
        // 断开过的标签用红点标出来 —— 「还没连上」是灰点,「断了」是红点,两回事。
        dot.SetResourceReference(Shape.FillProperty,
            tab.IsDisconnected ? "DangerBrush" : tab.IsAlive ? "OkBrush" : "TextFaintBrush");

        var title = new TextBlock
        {
            Text = tab.Title,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, active ? "TextBrush" : "TextDimBrush");

        // 【给标签一个稳定的 UIA 标识】
        //
        // 标签是代码拼出来的 Border,UIA 里没有名字,自动化脚本分不清
        // 「标签条上的那个标签」和「终端画面里恰好有同样文字的一行」。
        // 打个 AutomationId,脚本就能精确地问「标签条上还有没有这个会话」。
        AutomationProperties.SetAutomationId(title, "TabTitle:" + tab.Title);

        var close = new Button
        {
            Content = "×",
            FontSize = 13,
            Padding = new Thickness(4, 0, 4, 1),
            Margin = new Thickness(2, 0, -4, 0),
            Focusable = false,
        };
        close.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        close.SetResourceReference(Control.ForegroundProperty, "TextFaintBrush");
        close.Click += (_, e) =>
        {
            e.Handled = true;
            CloseTab(tab);
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(dot);
        row.Children.Add(title);
        row.Children.Add(close);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(5, 5, 5, 5),
            Padding = new Thickness(12, 0, 8, 0),
            Margin = new Thickness(0, 0, 3, 0),
            Child = row,
            Cursor = Cursors.Hand,

            // 【固定高度、垂直居中】
            //
            // 标签条只有 28px。不写高度的话,Border 会按内容的 DesiredSize 撑,
            // 加上标签条自身的对齐方式,标签会贴着上沿或者溢出。
            // 定成 24px 再居中,视觉上就是一条正常的标签带。
            Height = 24,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // 选中的标签用淡色块表示,和顶栏的视图按钮同一套语言。
        chip.SetResourceReference(Border.BackgroundProperty, active ? "AccentFillBrush" : "Transparent");

        // Border 不是 Control,没有 MouseDoubleClick 事件 —— 自己数点击次数。
        chip.MouseLeftButtonDown += (_, e) => ActivateTab(tab);

        // 分离出去的会话根本不在标签条上(见 RebuildTabStrip),
        // 所以这里不需要再处理「双击收回」那套 —— 收回的入口在独立窗口自己身上。
        chip.ToolTip = $"{tab.Title}(拖到别的组可以换块屏,拖出标签条可单独开窗)";

        // 右键菜单:分离到独立窗口,和拖出来的效果一样。
        chip.MouseRightButtonUp += (_, _) => ShowTabMenu(chip, tab);

        // 【浏览器式拖出】按住标签往外拖,拖出标签条就单独开一个窗口。
        //
        // 这跟双击标签开新窗口不一样:双击是「复制一份」,拖出是「把这一份搬走」——
        // 会话不重建,连接不断。
        AttachTabDrag(chip, group, tab);

        // 【组内拖拽 + 跨组拖拽】
        //
        // 拖到同一组的别的位置 = 调顺序;拖到别的组 = 换一个屏。
        // 这两件事走 WPF 的 DragDrop,而不是自己算鼠标位置 ——
        // 系统已经算好了落点,还自带拖影和「能不能放」的提示。
        chip.DragEnter += (_, _) => { };
        chip.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed)
                return;

            if (!chip.IsMouseOver)
                return;

            // 还没拖够距离就别急着起拖 —— 免得每次点标签都拖出一个半透明的方块。
            if (Math.Abs(e.GetPosition(chip).X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(e.GetPosition(chip).Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            DragDrop.DoDragDrop(chip, new TabDragPayload(tab, group), DragDropEffects.Move);
        };

        return chip;
    }

    /// <summary>拖拽标签时带的数据:哪个标签、从哪一组拖出来的。</summary>
    private sealed record TabDragPayload(SessionTab Tab, TabGroup Source);

    /// <summary>
    /// 让一组能接住拖过来的标签。
    ///
    /// 落点在标签条上就换组;落在显示区上就换组并切过去 ——
    /// 后者是 Xshell 的习惯:把标签甩到某块屏幕中央,那块屏就显示它。
    /// </summary>
    private void AttachGroupDrop(TabGroup group)
    {
        group.StripHost.AllowDrop = true;
        group.ContentHost.AllowDrop = true;

        foreach (var host in new FrameworkElement[] { group.StripHost, group.ContentHost })
        {
            host.DragOver += (_, e) =>
            {
                if (e.Data.GetData(typeof(TabDragPayload)) is TabDragPayload)
                {
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                }
                else
                {
                    e.Effects = DragDropEffects.None;
                }
            };

            host.Drop += (_, e) =>
            {
                if (e.Data.GetData(typeof(TabDragPayload)) is not TabDragPayload payload)
                    return;

                e.Handled = true;

                // 【搬而不是复制】
                //
                // 同一个会话不能同时出现在两个组里 —— 关哪边都像是关了一半。
                // 所以先从原组摘掉,再放进新组。
                _workspace.MoveTo(payload.Tab, group);
                group.Activate(payload.Tab);

                _active = payload.Tab;
                RebuildTabStrip();
                UpdateStatus();
                ShowView(AppViewKind.Terminal);
            };
        }
    }

    /// <summary>标签的右键菜单。</summary>
    private void ShowTabMenu(UIElement target, SessionTab tab)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = target };

        menu.Items.Add(BuildMenuEntry("分离到独立窗口", () => DetachTab(tab)));
        menu.Items.Add(new Separator());
        menu.Items.Add(BuildMenuEntry("关闭会话", () => CloseTab(tab)));

        menu.IsOpen = true;
    }

    /// <summary>
    /// 给标签装上「拖出即分离」的交互。
    ///
    /// 判定:按下之后鼠标移动到标签条**外面**,并且确实拖动了一段距离
    /// (超过 6px,免得只是手抖就算拖),就把它分离出去。
    ///
    /// 【和组内/跨组拖拽的区别】
    /// 那两件事走的是 WPF 的 DragDrop(见 BuildTabChip),这一件是鼠标捕获 + 自己判断 ——
    /// 因为「拖出到屏幕外开新窗口」没有系统级的落点,DragDrop 帮不上忙。
    /// 两套机制会抢同一个手势:所以这里只在**离开了所在组的标签条**时才动手,
    /// 还在标签条里挪的一律交给 DragDrop。
    /// </summary>
    private void AttachTabDrag(Border chip, TabGroup group, SessionTab tab)
    {
        var origin = new Point();
        var dragging = false;

        chip.MouseLeftButtonDown += (_, e) =>
        {
            origin = e.GetPosition(null);
            dragging = false;
            chip.CaptureMouse();
        };

        chip.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed)
                return;

            var now = e.GetPosition(null);

            // 还没超过阈值:可能只是点一下,别急着拖。
            if (!dragging)
            {
                if (Math.Abs(now.X - origin.X) < 6 && Math.Abs(now.Y - origin.Y) < 6)
                    return;

                dragging = true;
            }

            // 必须拖出标签条才算「撕下来」。还在标签条里挪动就是普通拖动,不管。
            if (group.StripHost.IsMouseDirectlyOver)
                return;

            chip.ReleaseMouseCapture();
            dragging = false;

            DetachTab(tab);
        };

        chip.MouseLeftButtonUp += (_, _) => chip.ReleaseMouseCapture();
    }

    /// <summary>
    /// 状态栏左侧显示当前页面的名字。
    ///
    /// 单壳之后内容区里有好几页,状态栏得告诉用户「我现在看的是哪一页」——
    /// 顶栏没有视图切换按钮了,这个位置就是那个信息。
    /// </summary>
    private string CurrentPageName() => _tool switch
    {
        SessionTree.ToolKind.Monitor => "监控",
        SessionTree.ToolKind.Keys => "密钥",
        SessionTree.ToolKind.Proxies => "代理档",
        SessionTree.ToolKind.Snippets => "代码片段",
        SessionTree.ToolKind.Notes => "笔记",
        SessionTree.ToolKind.PortForwarding => "端口转发",
        SessionTree.ToolKind.KnownHosts => "主机指纹",
        SessionTree.ToolKind.Logs => "运行日志",
        SessionTree.ToolKind.Sftp => "文件传输",
        _ => "工作区",
    };

    private void UpdateStatus()
    {
        SplitButton.IsEnabled = false;

        // 状态点默认是灰的(就绪)。有会话断了就转红 —— 颜色是这条提示的一部分。
        StatusDot.SetResourceReference(Shape.FillProperty, "TextFaintBrush");
        StatusSession.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        if (_view != AppViewKind.Terminal)
        {
            StatusSession.Text = _view == AppViewKind.Vault ? CurrentPageName() : "文件传输";
            StatusSize.Text = "— × —";
            return;
        }

        var pane = _active?.ActivePane;
        if (_active is null)
        {
            StatusSession.Text = "没有会话";
            StatusSize.Text = "— × —";
            return;
        }

        // 远程图形会话没有列行数,只报分辨率。
        if (pane is null)
        {
            var remote = _active.Remote;
            var (remoteWidth, remoteHeight) = remote?.ScreenSize ?? (0, 0);
            StatusSession.Text = remote is null ? _active.Title : $"{remote.Title} · {remote.Subtitle}";
            StatusSize.Text = remoteWidth > 0 ? $"{remoteWidth} × {remoteHeight}" : "— × —";

            // 断开了:状态栏要点红,并且写明是断了,别只留一个红点让人猜。
            if (_active.IsDisconnected)
            {
                StatusDot.SetResourceReference(Shape.FillProperty, "DangerBrush");
                StatusSession.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
                StatusSession.Text += " · 已断开";
            }

            return;
        }

        var (cols, rows) = pane.Terminal.GridSize;
        StatusSize.Text = $"{cols} × {rows}";
        StatusSession.Text = _active.IsSplit
            ? $"{pane.Title} · {pane.Subtitle} · 分屏"
            : $"{pane.Title} · {pane.Subtitle}";

        // 本机 shell 退出是正常收工,不标红;远端会话断了才要标。
        if (!pane.IsLocal && !pane.IsAlive)
        {
            StatusDot.SetResourceReference(Shape.FillProperty, "DangerBrush");
            StatusSession.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            StatusSession.Text += " · 已断开";
        }

        // 远程图形会话不分屏。
        SplitButton.IsEnabled = !_active.IsSplit && _active.Remote is null;
    }
}
