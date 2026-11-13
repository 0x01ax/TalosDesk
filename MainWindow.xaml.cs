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

    private readonly List<SessionTab> _tabs = new();
    private readonly Dictionary<string, int> _kindSerial = new();

    /// <summary>被剥离到独立窗口的会话:标签 → 窗口。</summary>
    private readonly Dictionary<SessionTab, DetachedSessionWindow> _detached = new();

    private SessionTab? _active;
    private AppViewKind _view = AppViewKind.Vault;

    /// <summary>
    /// 左树里当前选中的工具页面。
    ///
    /// 初始就是「主机」—— 启动时内容区显示的就是主机页,树上也该把它点亮,
    /// 状态栏也该写「主机」而不是笼统的「工作区」。
    /// </summary>
    private SessionTree.ToolKind? _tool = SessionTree.ToolKind.Hosts;

    private bool _agentOpen;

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
        VaultViewHost.ConnectRequested += ConnectDevice;
        VaultViewHost.EditHostRequested += EditDevice;
        VaultViewHost.LocalShellRequested += NewTab;

        // 视图里删了设备(或者改了分组),左树的主机组也得跟着变。
        VaultViewHost.HostsChanged += RebuildTree;

        // 左树:点哪项右边的内容区就换什么;双击主机直接连。
        Tree.SelectionChanged += OnTreeSelectionChanged;
        Tree.HostActivated += ConnectDevice;
        Tree.NewSessionRequested += () => NewTab("powershell");

        // 会话行上的那两个动作:分离到独立窗口 / 收回主窗口。
        // 以前这两个动作只挂在顶栏标签条的右键菜单上,标签条挪位置它们就得跟着搬;
        // 现在它们属于会话本身 —— 会话在树上,动作也在树上。
        Tree.DetachRequested += DetachTab;
        Tree.ReattachRequested += ReattachFromTree;
        Tree.CloseRequested += CloseTab;

        Tree.ColumnWidthChanged += collapsed =>
            TreeColumn.Width = new GridLength(collapsed ? 46 : 232);

        ApplyShortcuts();
        BuildToolBar();
        ShowView(AppViewKind.Vault);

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

        // 标签条是会话的导航,只在会话视图里有意义。
        var terminal = kind == AppViewKind.Terminal;
        TabScroll.Visibility = Vis(terminal);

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
        VaultSection.Hosts => SessionTree.ToolKind.Hosts,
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
                // 主机行的单击:打开主机页看详情。工具本身在顶栏横幅上,
                // 但「点一台主机看它的详情」这个动作还是得从树上走。
                ShowTool(t.Kind);
                break;
        }
    }

    /// <summary>切到某个工具页面。</summary>
    private void ShowTool(SessionTree.ToolKind kind)
    {
        _tool = kind;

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
        SessionTree.ToolKind.Hosts => VaultSection.Hosts,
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

    // ---- 顶栏工具条 ----

    /// <summary>
    /// 顶栏工具条:工具从左树搬上来之后,它们住在这儿。
    ///
    /// 【为什么是代码拼的不是 XAML 写死】
    /// 10 个按钮要按「工具种类 → 页面」的映射走,还要跟着当前选中项点亮/熄灭。
    /// 写死在 XAML 里的话,点亮逻辑就得再写一遍映射 —— 两处映射迟早对不上。
    /// 这里一处定义,点击和点亮都用它。
    /// </summary>
    private static readonly (SessionTree.ToolKind Kind, string Label, string IconKey)[] TopTools =
    {
        (SessionTree.ToolKind.Hosts, "主机", "IconHosts"),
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

    /// <summary>工具按钮 → 它对应哪个工具种类。点亮时要用。</summary>
    private readonly Dictionary<Button, SessionTree.ToolKind> _toolButtons = new();

    private void BuildToolBar()
    {
        ToolBar.Children.Clear();
        _toolButtons.Clear();

        foreach (var (kind, label, iconKey) in TopTools)
        {
            var button = new Button
            {
                Style = (Style)FindResource("TopToolIcon"),
                ToolTip = label,
            };

            var icon = new System.Windows.Shapes.Path
            {
                Style = (Style)FindResource("GlyphFit"),
                Width = 15,
                Height = 15,
                // 【必须显式置空 Fill】Path 的 Fill 默认是黑色。
                // IconHosts 这类几何是封闭路径(M...H...V...Z),不置空就会被填成黑块 ——
                // 看着像一个实心方块,完全认不出是什么。
                Fill = Brushes.Transparent,
            };
            icon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, iconKey);
            // 图标跟着按钮前景色走:按钮点亮时图标也跟着变亮。
            icon.SetBinding(Shape.StrokeProperty,
                new Binding(nameof(Control.Foreground)) { Source = button });
            button.Content = icon;

            AutomationProperties.SetName(button, label);
            button.Click += (_, _) => ShowTool(kind);

            _toolButtons[button] = kind;
            ToolBar.Children.Add(button);
        }
    }

    /// <summary>
    /// 点亮当前正在看的那一页对应的工具按钮。
    ///
    /// 看会话的时候一个都不亮 —— 会话不是工具。
    /// </summary>
    private void RefreshToolBarState()
    {
        foreach (var (button, kind) in _toolButtons)
            button.Tag = _tool == kind ? "active" : null;
    }

    /// <summary>
    /// 设备清单变了:工作区的主机页要重画,左树的主机组也要重画。
    /// 两边都得跟着变,不然树上还挂着已经删掉的机器。
    /// </summary>
    private void RefreshHosts()
    {
        VaultViewHost.ReloadHosts();
        RebuildTree();
    }

    private static Visibility Vis(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void OnToggleAgent(object sender, RoutedEventArgs e)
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
        Bind("view.vault", () => ShowTool(SessionTree.ToolKind.Hosts));
        Bind("view.terminal", () => ShowView(AppViewKind.Terminal));
        Bind("view.sftp", () => ShowTool(SessionTree.ToolKind.Sftp));
        Bind("app.agent", () => OnToggleAgent(this, new RoutedEventArgs()));
        Bind("app.settings", OpenSettingsDialog);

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

    private void OnSplit(object sender, RoutedEventArgs e)
    {
        var tab = _active;
        if (tab is null || tab.IsSplit)
            return;

        tab.Split();
        UpdateStatus();
        RebuildTabStrip();
        Dispatcher.InvokeAsync(tab.FocusActive, DispatcherPriority.Input);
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

        _tabs.Add(tab);

        // 新开的窗格要跟得上当前的界面偏好(字号、字体、改过的终端快捷键)。
        // 窗格自己构造时已经套了一次外观,这里补上快捷键那一半。
        foreach (var pane in tab.Panes)
            pane.Terminal.SetCustomShortcuts(BuildTerminalShortcuts(AppPreferences.Instance));

        // 先切视图再挂窗格:窗格量到的就是真实尺寸,不然会先按 0 宽算一遍。
        ShowView(AppViewKind.Terminal);
        ActivateTab(tab);
    }

    // ---- 设备 ----

    private void ConnectDevice(DeviceRecord device)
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
            var vncPassword = DeviceStore.ReadPassword(device);
            if (string.IsNullOrEmpty(vncPassword) && !PasswordPrompt.TryAsk(this, device, out vncPassword))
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
            var rdpPassword = DeviceStore.ReadPassword(device);
            if (string.IsNullOrEmpty(rdpPassword) && !PasswordPrompt.TryAsk(this, device, out rdpPassword))
                return;

            AddTab(new SessionTab(title, MakeRdpPane(title, $"{device.Host}:{device.Port}",
                device.Host, device.Port, device.User, rdpPassword, ProxyStore.Instance.Find(device.ProxyId))));
            DeviceStore.Instance.Touch(device);
            RefreshHosts();
            return;
        }

        var password = DeviceStore.ReadPassword(device);
        if (string.IsNullOrEmpty(password) && !PasswordPrompt.TryAsk(this, device, out password))
            return;

        var captured = password;
        AddTab(new SessionTab(title, () => TerminalPane.Ssh(device, title, captured)));

        DeviceStore.Instance.Touch(device);
        RefreshHosts();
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
                () => TerminalPane.Ssh(dialog.Host, dialog.Port, dialog.User, dialog.Password, title, dialog.KeyPath)),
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
        if (dialog.ShowDialog() != true)
            return;

        DeviceStore.Instance.Upsert(dialog.Record);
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

        PaneHost.Children.Clear();
        PaneHost.Children.Add(tab.Root);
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

        // 主窗口这边先把画面摘掉 —— 一个 UI 元素不能同时挂在两个父节点下。
        //
        // 【顺序很重要】必须在 new DetachedSessionWindow(...) 之前摘:
        // 那个构造函数会把 tab.Root 挂进新窗口,而一个 UI 元素同时只能有一个父节点。
        // 先挂后摘会抛 "指定的元素已经是另一个元素的逻辑子级"。
        //
        // 清空整个 PaneHost 而不是只 Remove —— 里面可能还有别的残留。
        PaneHost.Children.Clear();

        var window = new DetachedSessionWindow(tab);

        // 关掉独立窗口 = 把会话收回主窗口,而不是断开它。
        // 用户关窗口的直觉是「这块我先收起来」,不是「把连接杀了」。
        window.Closed += (_, _) => ReattachTab(tab);

        _detached[tab] = window;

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
        var index = _tabs.IndexOf(tab);
        if (index < 0)
            return;

        // 已分离到独立窗口的会话:先把那个小窗关掉。
        // 注意顺序 —— 关窗会触发 Closed → ReattachTab,所以要在 remove 之前做,
        // 不然 ReattachTab 里的 Remove 会找不到它。
        if (_detached.Remove(tab, out var window))
        {
            window.DetachContent();
            window.Close();
        }

        tab.Close();
        _tabs.RemoveAt(index);

        if (!ReferenceEquals(_active, tab))
        {
            RebuildTabStrip();
            return;
        }

        // 关掉当前标签后落到相邻的那个;一个都不剩就回工作区,窗口不留一块空白。
        PaneHost.Children.Clear();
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
        _tabs.Clear();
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

        ToastStack.Children.Add(toast);

        // 太多条会糊住半屏,留最近 4 条,老的先撤。
        while (ToastStack.Children.Count > 4)
            ToastStack.Children.RemoveAt(0);

        // 自己消失。断开这种要紧的事留久一点,12 秒。
        var lifetime = kind == ToastKind.Error ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(8);
        var timer = new DispatcherTimer { Interval = lifetime };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RemoveToast(toast);
        };
        timer.Start();
    }

    private void RemoveToast(UIElement toast)
    {
        if (ToastStack is null)
            return;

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

    // ---- 标签条 ----

    private void RebuildTabStrip()
    {
        TabStrip.Children.Clear();

        // 【左树跟着一起重建】
        //
        // 树上的「会话」组和标签条是同一批会话的两种画法,它们必须同步。
        // 会话的所有变化(开/关/激活/分离)最后都会走到 RebuildTabStrip,
        // 所以把树的重建挂在这儿,不用在每个地方都记得补一句。
        RebuildTree();

        // 【分离出去的会话不在主窗口的标签条上】
        //
        // 它已经有了自己的独立窗口,主窗口再留一个标签就是「同一个会话出现两次」——
        // 用户在两边都看得到它,关哪边都像是关了一半。
        // 主窗口这一边彻底不显示,收回(关掉独立窗口)时再回来。
        foreach (var tab in _tabs)
        {
            if (_detached.ContainsKey(tab))
                continue;

            TabStrip.Children.Add(BuildTabChip(tab));
        }

        // 标签条末尾那个“+”:菜单里选要开什么。手动连接也在这里,
        // 因为它和本机会话一样,属于「开一个新的」。
        var add = new Button
        {
            Style = (Style)FindResource("ChromeButton"),
            Content = new TextBlock { Text = "+", FontSize = 14 },
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "新建会话",
        };
        ((TextBlock)add.Content).SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = add };
        menu.Items.Add(BuildMenuEntry("本机 PowerShell", () => NewTab("powershell")));
        menu.Items.Add(BuildMenuEntry("本机命令提示符", () => NewTab("cmd")));
        menu.Items.Add(new Separator());
        menu.Items.Add(BuildMenuEntry("手动连接主机…", ConnectManual));
        add.Click += (_, _) => menu.IsOpen = true;

        TabStrip.Children.Add(add);
    }

    private MenuItem BuildMenuEntry(string header, Action action)
    {
        var item = new MenuItem { Header = header, Style = (Style)FindResource("MenuItemDark") };
        item.Click += (_, _) => action();
        return item;
    }

    private Border BuildTabChip(SessionTab tab)
    {
        var active = ReferenceEquals(tab, _active);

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
        };
        // 选中的标签用淡色块表示,和顶栏的视图按钮同一套语言。
        chip.SetResourceReference(Border.BackgroundProperty, active ? "AccentFillBrush" : "Transparent");

        // Border 不是 Control,没有 MouseDoubleClick 事件 —— 自己数点击次数。
        chip.MouseLeftButtonDown += (_, e) => ActivateTab(tab);

        // 分离出去的会话根本不在标签条上(见 RebuildTabStrip),
        // 所以这里不需要再处理「双击收回」那套 —— 收回的入口在独立窗口自己身上。
        chip.ToolTip = $"{tab.Title}(拖出标签条可单独开窗,右键有更多操作)";

        // 右键菜单:分离到独立窗口,和拖出来的效果一样。
        chip.MouseRightButtonUp += (_, _) => ShowTabMenu(chip, tab);

        // 【浏览器式拖出】按住标签往外拖,拖出标签条就单独开一个窗口。
        //
        // 这跟双击标签开新窗口不一样:双击是「复制一份」,拖出是「把这一份搬走」——
        // 会话不重建,连接不断。
        AttachTabDrag(chip, tab);

        return chip;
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
    /// </summary>
    private void AttachTabDrag(Border chip, SessionTab tab)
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
            if (TabStrip.IsMouseDirectlyOver)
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
        SessionTree.ToolKind.Hosts => "主机",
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
