using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TalosDesk.Agent;
using TalosDesk.Controls;
using TalosDesk.Hosts;
using TalosDesk.Remote;
using TalosDesk.Sessions;
using TalosDesk.TalosLink;
using TalosDesk.Theming;
using TalosDesk.Views;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk;

/// <summary>
/// 主窗口外壳:顶栏 / 菜单栏 / 工具栏 / 左栏 / 内容宿主 / Toast / 状态栏 / 快捷键。
/// 菜单、工具栏、Toast 按职责拆在同名 partial 文件里。
/// </summary>
public partial class MainWindow : Window
{
    private const double LeftColumnWidth = 208;

    private Dictionary<Key, List<(KeyModifiers Mods, Action Action)>>? _shortcutMap;
    private AppViewKind _view = AppViewKind.Terminal;
    private LeftPane _leftPane = LeftPane.Sessions;
    private bool _leftCollapsed;
    private Button? _leftPaneToggle;
    private Button? _remoteKeysButton;
    private SessionTab? _talosLinkTab;
    private TalosLinkView? _talosLinkView;

    public MainWindow()
    {
        InitializeComponent();

        ThemeController.Apply(ThemePalette.ById(AppPreferences.Instance.Theme));
        ThemeController.Decorate(this);

        // 状态栏右下角放版本号:用户确认装的是哪个包,不用去翻 exe 属性。
        StatusVersion.Text = "v" + AppInfo.Version;

        // 隧道事件,比焦点控件先到 —— 窗口级快捷键总能抢在前面。
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        ApplyShortcuts();
        BuildMenuBar();
        BuildToolBar();
        InitTools();
        InitRemote();
        UpdateWindowStateVisual();
        ShowView(AppViewKind.Terminal);
        ApplyLeftLayout();
        InitSessions();
        InitAgent();
        InitChrome();

        // 语言切换后菜单/工具栏等代码构筑的入口重新按新语言生成(其余文本由 LocWalker 原地刷)。
        Loc.Changed += OnLocaleChanged;

        // 默认允许被连接:软件启动即初始化协助页并开始共享,不强制弹出标签页,也不改动默认首页。
        Opened += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            try { await EnsureTalosLinkView().InitializeAsync(); }
            catch (Exception ex) { AppLog.Write($"启动 TalosLink 自动协助失败: {ex.Message}"); }
        }, DispatcherPriority.ApplicationIdle);

        Closed += async (_, _) =>
        {
            Loc.Changed -= OnLocaleChanged;
            var talosLink = _talosLinkView;
            CancelAllSftpProbes();
            _sftpView?.Dispose();
            CloseAgentOnExit();
            CloseAllTabs();
            ForwardRunner.Instance.StopAll();
            ShutdownRemote();
            _shellBridge?.Dispose();
            _shellBridge = null;
            if (talosLink is not null)
                try { await talosLink.DisposeAsync(); } catch (Exception ex) { AppLog.Write($"停止局域网共享失败: {ex.Message}"); }
        };

        if (App.OpenSettings)
        {
            Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    OpenSettingsDialog();
                }
                catch (Exception ex)
                {
                    AppLog.Write($"打开设置窗口失败: {ex}");
                }
            }, DispatcherPriority.ApplicationIdle);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == WindowStateProperty)
            UpdateWindowStateVisual();
    }

    // ---- 顶栏拖动与窗口按钮 ----

    private void OnTopBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (IsInsideButton(e.Source))
            return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (WindowState == WindowState.Normal)
            BeginMoveDrag(e);
    }

    private void OnMinimizeWindow(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnToggleMaximize(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindow(object? sender, RoutedEventArgs e) => Close();

    /// <summary>真的退出:放行关闭流程(不再问那一句),后面照旧走 Closed 里的收尾。</summary>
    private void Quit()
    {
        _exiting = true;
        Close();
    }

    /// <summary>最大化/还原的图标跟着状态换,提示文字一起改。</summary>
    private void UpdateWindowStateVisual()
    {
        if (MaximizeGlyph is null)
            return;

        var maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = (Geometry)this.FindResource(maximized ? "IconWinRestore" : "IconWinMax")!;
        ToolTip.SetTip(MaximizeButton, maximized ? Loc.T("还原") : Loc.T("最大化"));
    }

    private static bool IsInsideButton(object? source)
    {
        var visual = source as Visual;
        while (visual is not null)
        {
            if (visual is Button)
                return true;

            visual = visual.GetVisualParent();
        }

        return false;
    }

    // ---- 内容区切换 ----

    /// <summary>单壳:中间那列只有一个内容区,工作区/会话/文件传输叠在一起。</summary>
    private void ShowView(AppViewKind kind)
    {
        _view = kind;

        VaultViewHost.IsVisible = kind == AppViewKind.Vault;
        TerminalViewHost.IsVisible = kind == AppViewKind.Terminal;
        SftpViewHost.IsVisible = kind == AppViewKind.Sftp;

        var terminal = kind == AppViewKind.Terminal;

        // 会话视图里一个会话都没有时,把新建入口露出来。
        PaneEmpty.IsVisible = terminal && _active is null;

        // 工具高亮必须跟右边显示的页面对得上。
        _tool = kind switch
        {
            AppViewKind.Sftp => ToolKind.Sftp,
            AppViewKind.Vault => _vaultView is not null ? ToolCatalog.ToToolKind(_vaultView.CurrentSection) : ToolKind.Monitor,
            _ => null,
        };
        _toolsPanel?.SetActive(_tool);

        UpdateStatus();
        RefreshToolBarState();
        RebuildTree();
    }

    /// <summary>打开/激活 TalosLink 标签页(与 SSH/RDP 一样作为一个会话标签)。</summary>
    private void OpenTalosLinkSession()
    {
        if (_talosLinkTab is { } existing && _tabs.Contains(existing))
        {
            if (_detached.TryGetValue(existing, out var window))
                window.Activate();
            else
                ActivateTab(existing);
            return;
        }

        var link = EnsureTalosLinkView();
        var tab = new SessionTab(Loc.T("远程协助"), link);
        _talosLinkTab = tab;
        ShowLeftPane(LeftPane.Sessions);
        AddTab(tab);
    }

    private TalosLinkView EnsureTalosLinkView()
    {
        if (_talosLinkView is { IsDisposed: false } current)
            return current;

        var link = new TalosLinkView();
        link.SharingChanged += sharing =>
        {
            if (!ReferenceEquals(_talosLinkView, link)) return;
            ApplyTalosLinkSharing(sharing);
        };
        link.ConnectRequested += OpenTalosLinkConnectSession;
        _talosLinkView = link;
        return link;
    }

    /// <summary>协助页的「远控伙伴设备」区:直接新开一个连接会话标签。</summary>
    private void OpenTalosLinkConnectSession(string code, string verifyCode, string address, TalosMode mode)
    {
        var title = address.Length > 0 ? address : TalosAssistCode.Format(code);
        var view = new TalosLinkSessionView(code, verifyCode, address, mode);
        var tab = new SessionTab(title, view);
        view.CloseRequested += () => { if (_tabs.Contains(tab)) CloseTab(tab); };
        view.StatusUpdated += () => { if (ReferenceEquals(_active, tab)) UpdateStatus(); };
        AddTab(tab);
    }

    /// <summary>共享状态反映到标题与状态栏版本号。</summary>
    private void ApplyTalosLinkSharing(bool sharing)
    {
        StatusVersion.Text = "v" + AppInfo.Version + (sharing ? " · " + Loc.T("协助已开启") : "");
        Title = sharing ? "Talos Desk · " + Loc.T("协助已开启") : "Talos Desk";
    }

    private IBrush BrushOf(string key)
    {
        if (ThemeController.Current?.ColorOf(key) is { } color)
            return new SolidColorBrush(color);

        return (IBrush)(this.FindResource(key) ?? Brushes.Transparent);
    }

    // ---- 左栏分段标签 ----

    private void OnPaneSessions(object? sender, RoutedEventArgs e) => ShowLeftPane(LeftPane.Sessions);

    private void OnPaneTools(object? sender, RoutedEventArgs e) => ShowLeftPane(LeftPane.Tools);

    private void OnPaneTransfers(object? sender, RoutedEventArgs e) => ShowLeftPane(LeftPane.Transfers);

    private void OnCollapseLeftColumn(object? sender, RoutedEventArgs e) => ToggleLeftColumn();

    private void ToggleLeftColumn()
    {
        _leftCollapsed = !_leftCollapsed;
        ApplyLeftLayout();
    }

    private void ShowLeftPane(LeftPane pane)
    {
        _leftPane = pane;
        _leftCollapsed = false;
        ApplyLeftLayout();
    }

    private void ApplyLeftLayout()
    {
        SessionsPaneHost.IsVisible = _leftPane == LeftPane.Sessions && !_leftCollapsed;
        ToolsPaneHost.IsVisible = _leftPane == LeftPane.Tools && !_leftCollapsed;
        TransfersPaneHost.IsVisible = _leftPane == LeftPane.Transfers && !_leftCollapsed;

        WorkArea.ColumnDefinitions[0].Width = new GridLength(_leftCollapsed ? 0 : LeftColumnWidth);

        PaneSessionsButton.Tag = _leftPane == LeftPane.Sessions && !_leftCollapsed ? "active" : null;
        PaneToolsButton.Tag = _leftPane == LeftPane.Tools && !_leftCollapsed ? "active" : null;
        PaneTransfersButton.Tag = _leftPane == LeftPane.Transfers && !_leftCollapsed ? "active" : null;

        if (_leftPaneToggle is not null)
            _leftPaneToggle.Tag = _leftCollapsed ? null : "active";

        // 换到工具清单时顺手把当前正在看的那一项点亮。
        if (_leftPane == LeftPane.Tools && !_leftCollapsed)
            _toolsPanel?.SetActive(_tool);
    }

    // ---- 顶部动作 ----

    private void OnLocalPowerShell(object? sender, RoutedEventArgs e) => NewTab("powershell");

    private void OnOpenSettings(object? sender, RoutedEventArgs e) => OpenSettingsDialog();

    /// <summary>切换主题。菜单里的主题项各调一次。</summary>
    private void SwitchTheme(string id)
    {
        if (!ThemePalette.IsKnown(id))
            return;

        id = ThemeCatalog.Normalize(id) ?? ThemeCatalog.Default;
        AppPreferences.Instance.Theme = id;
        AppPreferences.Instance.Save();

        ThemeController.Apply(ThemePalette.ById(id));
        ApplyAppearanceToTerminals();
        UpdateStatus();

        BuildMenuBar();
    }

    /// <summary>
    /// 打开设置窗口。外观与快捷键在那边改完当场回调,关窗后再让助手对齐一遍
    /// —— 审批模式与模型名也可能在设置页改过。
    /// </summary>
    private void OpenSettingsDialog() => OpenSettingsDialog(0);

    /// <param name="startTab">落在第几页:0 外观、1 快捷键、2 模型(助手里的「模型设置」直接到这里)。</param>
    private async void OpenSettingsDialog(int startTab)
    {
        try
        {
            AppLog.Write("打开设置窗口");

            // 模型配置用助手面板那一份:设置页存的就是助手正读的那本账。
            // 助手脱离成独立窗口且正有焦点时,设置窗压在它上面,不藏到主窗口后面。
            Window owner = _agentWindow is { IsActive: true } ? _agentWindow : this;
            var window = new SettingsWindow(
                _agentPanel?.ModelSettings ?? Settings.Load(),
                AppPreferences.Instance,
                startTab)
            {
                AppearanceChanged = ApplyAppearanceToTerminals,
                ShortcutsChanged = ApplyShortcuts,
            };
            await window.ShowDialog(owner);

            _agentPanel?.ReloadModelSettings();
        }
        catch (Exception ex)
        {
            AppLog.Write($"打开设置窗口失败: {ex}");
        }
    }

    /// <summary>把外观偏好套到所有开着的终端上,并刷新按主题快照着色的小件。</summary>
    private void ApplyAppearanceToTerminals()
    {
        ThemeController.Decorate(this);

        foreach (var tab in _tabs)
        {
            foreach (var pane in tab.Panes)
                pane.ApplyAppearance();

            // 文件面板也是按主题快照构筑的,一并重建。
            if (tab.FilePane is SessionFilePane filePane)
                filePane.RefreshTheme();
        }

        _workspace.ApplyTheme();
        RebuildTabStrip();
        RefreshToolsTheme();
        _agentPanel?.RefreshTheme();
        UpdateStatus();
    }

    /// <summary>语言切换:菜单标题、主题项、工具项等建好的入口重新生成。</summary>
    private void OnLocaleChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnLocaleChanged);
            return;
        }

        BuildMenuBar();
        UpdateWindowStateVisual();
        RebuildTabStrip();
        UpdateStatus();
        RebuildTree();
        RefreshToolsTheme();
    }

    /// <summary>快捷键一览。</summary>
    private void ShowShortcutsDialog()
    {
        var text = string.Join(Environment.NewLine, ShortcutCatalog.All
            .OrderBy(a => Loc.T(a.Category), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => Loc.T(a.Name), StringComparer.CurrentCultureIgnoreCase)
            .Select(a => $"{Loc.T(a.Category)} · {Loc.T(a.Name)}    {a.DefaultGesture}"));

        _ = MessageDialog.ShowAsync(this, Loc.T("快捷键一览"), text);
    }

    /// <summary>关于对话框。</summary>
    private void ShowAboutDialog()
    {
        var text = "TalosDesk\n\n"
            + Loc.T("版本") + ": " + AppInfo.Version + "\n"
            + Loc.T("运行时") + ": " + AppInfo.Runtime + "\n"
            + Loc.T("系统") + ": " + AppInfo.Platform + "\n\n"
            + Loc.T("SSH / Telnet / 串口 / RDP / VNC 多协议运维终端。")
            + "\n\nGitHub: https://github.com/0x01ax/TalosDesk\nGitee: https://gitee.com/zhq0201/talos-desk\n"
            + Loc.T("合作邮箱: ") + "zhqaqaqq@163.com";
        _ = MessageDialog.ShowAsync(this, Loc.T("关于 TalosDesk"), text);
    }

    // ---- 快捷键 ----

    /// <summary>按当前偏好重新绑定快捷键。</summary>
    private void ApplyShortcuts()
    {
        var prefs = AppPreferences.Instance;
        var map = new Dictionary<Key, List<(KeyModifiers Mods, Action Action)>>();

        Bind("tab.new", () => NewTab("powershell"));
        Bind("tab.close", CloseCurrent);
        Bind("tab.next", () => CycleTab(1));
        Bind("tab.prev", () => CycleTab(-1));
        Bind("tab.detach", ToggleDetachActive);
        Bind("pane.split", () => SplitWorkspace(GroupDirection.Horizontal));
        Bind("pane.splitv", OnSplitVertical);
        Bind("pane.unsplit", CloseActiveGroup);
        Bind("session.reconnect", ReconnectActivePane);
        Bind("connect.quick", ConnectManual);
        Bind("view.vault", () => ShowTool(ToolKind.Monitor));
        Bind("view.terminal", () => ShowView(AppViewKind.Terminal));
        Bind("view.sftp", () => ShowTool(ToolKind.Sftp));
        Bind("app.agent", ToggleAgent);
        Bind("app.settings", OpenSettingsDialog);

        _shortcutMap = map;

        // 终端的几个:把用户改过的键位交给终端自己。
        var terminalShortcuts = BuildTerminalShortcuts(prefs);
        foreach (var tab in _tabs)
        {
            foreach (var pane in tab.Panes)
                pane.Terminal.SetCustomShortcuts(terminalShortcuts);
        }

        void Bind(string actionId, Action action)
        {
            var catalog = ShortcutCatalog.Find(actionId);
            if (catalog is null)
                return;

            var gesture = AppPreferencesAvalonia.Parse(prefs.GetShortcut(actionId, catalog.DefaultGesture));
            if (gesture is null)
                return;

            if (!map.TryGetValue(gesture.Key, out var list))
            {
                list = new List<(KeyModifiers, Action)>();
                map[gesture.Key] = list;
            }

            list.Add((gesture.KeyModifiers, action));
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_shortcutMap is null || e.Handled)
            return;

        // 【远端优先】焦点在远程桌面上时键归远端,本应用快捷键一律不触发。
        // 钩子活着且闸门成立时这些键本来就到不了这里;钩子失效/闸门不成立走框架
        // 兜底时,这里再抢一次就会把 Ctrl+T 之类留在本地、远端一个字节都收不到。
        if (KeyboardGrab.AnyAttached)
            return;

        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return;

        // 远程窗格被键盘托管时物理修饰键按下被钩子吞了,KeyModifiers 看不到,
        // 拿钩子记的补上(未接管时它返回 None,不影响原逻辑)。
        var heldMods = e.KeyModifiers | KeyboardGrab.HeldModifiers;

        // Ctrl+Shift+C / Ctrl+Shift+V:全局复制/粘贴。焦点在文本框里时交给它自己处理。
        if (heldMods == (KeyModifiers.Control | KeyModifiers.Shift)
            && FocusManager?.GetFocusedElement() is not TextBox)
        {
            if (e.Key == Key.C)
            {
                CopyFromTerminal();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.V)
            {
                PasteToTerminal();
                e.Handled = true;
                return;
            }
        }

        if (!_shortcutMap.TryGetValue(e.Key, out var list))
            return;

        // 修饰键要**完全一致**:Ctrl+1 在 Shift 也按着的时候不该触发。
        foreach (var (mods, action) in list)
        {
            if (mods != heldMods)
                continue;

            action();
            e.Handled = true;
            return;
        }
    }

    private enum LeftPane
    {
        Sessions,
        Tools,
        Transfers,
    }
}

/// <summary>内容区页面。</summary>
public enum AppViewKind
{
    Vault,
    Terminal,
    Sftp,
}
