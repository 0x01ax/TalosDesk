using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TalosDesk.Agent;
using TalosDesk.Hosts;
using TalosDesk.Chrome;
using TalosDesk.Net;
using TalosDesk.Rdp;
using TalosDesk.Remote;
using TalosDesk.Sessions;
using TalosDesk.Sys;
using TalosDesk.Terminal;
using TalosDesk.Theming;
using TalosDesk.Tunnel;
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

    /// <summary>每个标签正在进行的 SFTP 能力探测;断开或换世代时立即取消。</summary>
    private readonly Dictionary<SessionTab, CancellationTokenSource> _sftpProbes = new();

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

    /// <summary>左栏顶部分段标签现在选的是哪一格。</summary>
    private LeftPane _leftPane = LeftPane.Sessions;

    /// <summary>左栏是不是整个收起来了(点亮着的标签或 « 收起,工具栏「左栏」按钮再展开)。</summary>
    private bool _leftCollapsed;

    /// <summary>工具栏常驻的「左栏」开关:整栏收起后唯一的展开入口。</summary>
    private Button? _leftPaneToggle;

    /// <summary>
    /// 远程桌面专用的「远程按键」下拉。有活远程会话时才露出来,
    /// 点开可以选目标会话再发组合键(CAD、Alt+Tab 等)。
    /// </summary>
    private Button? _remoteKeysButton;

    /// <summary>工具栏「远程按键」当前选中的目标会话。没选中时回落到当前标签/第一个在线远程。</summary>
    private SessionTab? _remoteKeyTarget;

    /// <summary>本机剪贴板 ↔ 远端会话的桥。整个应用一个,挂在主窗口句柄上。</summary>
    private HostClipboard? _clipboard;

    /// <summary>状态栏图标:主窗口收起来之后,点它把窗口叫回来。</summary>
    private TrayIcon? _tray;

    /// <summary>
    /// 这次关闭是真的要退出。
    ///
    /// 点 × / Alt+F4 / 任务栏关闭都会走 Closing,可它们的意思是「我想关这个窗」,
    /// 不一定是「我要拆掉所有会话」。只有这里为 true(菜单里的退出、
    /// 关机注销)才放行真正的关闭流程,其余一律先问一句。
    /// </summary>
    private bool _exiting;

    /// <summary>关闭确认框正开着:反复按 Alt+F4 不该叠出第二个框。</summary>
    private bool _askingClose;

    /// <summary>最近一次拿到键盘焦点的远程窗格(独立窗口里的也算)。本机剪贴板变了优先给它。</summary>
    private RemotePane? _lastRemoteFocus;

    /// <summary>本机 shell 的命令桥:shell 里装的 telnet 把命令送回这里开标签。</summary>
    private ShellBridge? _shellBridge;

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
        SubscriptionStore.Instance.Load();

        // 订阅巡检每分钟后按各源自定的间隔与退避时间判断要不要拉。
        // 起在这里而不是 App.OnStartup:巡检本身不改界面,但入库后要重画订阅卡片。
        SubscriptionSync.Start();

        // 界面偏好要早于界面创建:主题决定颜色,字号决定终端格子大小。
        AppPreferences.Load();

        // 界面字号全局缩放:先装钩子再建界面,主窗口自己也直接挂上扫描。
        WpfFontScale.Install();
        WpfFontScale.Apply(AppPreferences.Instance.UiFontSize);
        WpfFontScale.Attach(this);

        // 自定义远程组合键(内置之外的那些)从 remote-keys.json 读回来。
        RemoteKeys.Load();

        InitializeComponent();

        // 远程窗格的键盘托管:低层钩子装在当前 UI 线程的消息循环上。
        KeyboardGrab.Install();

        // 主题字典挂在**窗口级**,不是应用级 —— 实测挂应用级时换主题不会生效
        // (见 ThemeProbeTests)。每个独立窗口都要各自挂一份。
        ThemeController.Attach(this);
        ThemeController.Apply(ThemePalette.ById(AppPreferences.Instance.Theme), pump: false);

        // 状态栏右下角放版本号:用户确认装的是哪个包,不用去翻 exe 属性。
        StatusVersion.Text = "v" + AppVersion();

        // 智能体只认当前活动的窗格:切标签、分屏之后不用再通知它。
        AgentHost.PaneProvider = () => _active?.ActivePane;

        // 助手发起新连接(connect_session 工具)也走这条管线:
        // 存过的密码/私钥/代理原样复用,没存的弹应用自己的密码框。
        AgentHost.ConnectProvider = record => ConnectDevice(record);

        // 助手断开会话(disconnect_session 工具)也交回窗口关标签:
        // 一个标签一格画面,关标签就是断会话。
        AgentHost.DisconnectProvider = session => CloseAgentSession(session);

        // 助手切会话到前台(focus_session 工具):激活所属标签,
        // 与用户点标签条同一条路,分离出去的会话碰不到。
        AgentHost.FocusProvider = session => FocusAgentSession(session);

        // 会话清单也只列还在主窗口里的:分离出去的会话在独立窗口上,
        // 主窗口这边碰不到它,列出来只会让用户以为助手能管它。
        // 每个窗格一个 id(s1/s2…),模型按 id 或标题指定目标主机。
        AgentHost.HostSessionProvider = () =>
        {
            var list = new List<HostSession>();
            var n = 0;
            foreach (var tab in _tabs.Where(t => !_detached.ContainsKey(t)))
            {
                foreach (var pane in tab.Panes)
                {
                    n++;
                    list.Add(new HostSession($"s{n}", pane.Title, pane.Kind, pane.IsAlive, pane, null, pane.SshOptions));
                }

                if (tab.Remote is { } remote)
                {
                    n++;
                    list.Add(new HostSession($"s{n}", remote.Title, remote.Protocol, remote.IsAlive, null, remote, null));
                }
            }
            return list;
        };

        // 视图自己不建会话:要连接、要新建、要设置,都交回窗口。
        //
        // 【主机页整页拿掉之后】
        // VaultView 只剩监控/密钥/端口转发这些工具页,不再碰主机的生死。
        // 主机的连接、新建、编辑、删除全部由左树发起(见下面 Tree.Host* 的接线)。
        VaultViewHost.HostsChanged += RebuildTree;

        // 工具页右上角的「关闭」:退回去会话画面。
        // 页眉上的 × 与 Ctrl+W 走同一条(见 CloseCurrent)。
        VaultViewHost.CloseRequested += ClosePage;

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

        // 左栏顶部分段标签在 XAML 里直接接线(OnPaneSessions/Tools/Transfers)——
        // 旧的 32px 竖条整列撤了,切换器升级成栏头顶的横向标签。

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
        // 启动脚本先落盘 —— 给 shell 装上 telnet 这类系统没有的命令。
        ShellBridge.EnsureProfile();
        NewTab("powershell");

        // 顶栏自己当标题栏(见 MainWindow.xaml 的 WindowChrome):窗口状态变了要换图标 ——
        // 最大化之后那个方块得变成"还原"的样子,否则用户没有任何地方能看出当前是哪种状态。
        StateChanged += (_, _) => UpdateWindowStateVisual();
        UpdateWindowStateVisual();

        // 左栏分段标签/工具栏开关的初始选中态同步一遍。
        ApplyLeftLayout();

        Closed += (_, _) =>
        {
            CancelAllSftpProbes();
            CloseAllTabs();
            SftpViewHost.Dispose();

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

        // 剪贴板桥要窗口句柄,只能在这之后建。它只把内容交给「正在用的那一格远程会话」,
        // 终端标签、SFTP 标签一概不碰远端剪贴板。
        _clipboard = new HostClipboard(this);
        _clipboard.LocalChanged += snap => ClipboardTarget()?.SendLocalClipboard(snap);
        Closed += (_, _) => _clipboard?.Dispose();

        // shell 命令桥。handler 在管道线程上被调,marshal 回 UI 线程再碰标签。
        _shellBridge = new ShellBridge(line => (string)Dispatcher.Invoke(() => OnShellCommand(line)));
        Closed += (_, _) => _shellBridge?.Dispose();
        Closed += (_, _) => KeyboardGrab.Uninstall();

        // 状态栏图标:图标登记在主窗口句柄上,所以只能等句柄建好再挂。
        // 平时不显示,只有「收起到托盘」之后才挂出来(见 HideToTray)。
        _tray = new TrayIcon(this, RestoreFromTray);

        // 图标挂在 Closed 上摘:Closing 会被下面的关闭确认拦下来,
        // 在这里摘的话「取消」之后窗口还在、图标却没了。
        Closed += (_, _) => _tray?.Dispose();
        Closing += OnClosing;

        // 关机、注销是系统来收摊,不是用户在想关窗 —— 别拿对话框卡住它。
        if (Application.Current is { } app)
            app.SessionEnding += (_, _) => _exiting = true;
    }

    // ---- 窗口按钮 ----

    // 顶栏就是标题栏,所以这三个按钮自己做 —— 系统那一栏已经去掉了(不用 WindowStyle=None 的话
    // 它们会和顶栏叠在一起,白占一行)。

    private void OnMinimizeWindow(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnToggleMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 关窗前的分岔口:退出,还是收进状态栏图标?
    ///
    /// 【为什么拦在 Closing 里,不写在 × 按钮上】
    /// 点 ×、Alt+F4、任务栏右键「关闭窗口」最后都走到 Closing。
    /// 拦在这里,三种关法得到同一个问题;写在按钮上,另外两种就会
    /// 一声不响地把会话全关了。
    ///
    /// 【为什么先取消这次关闭,再弹框】
    /// 关窗流程里直接开模态框等于嵌两层消息循环,分离窗口、
    /// SFTP 探活、隧道回调都可能在这期间钻进来。先把这次关闭撤掉,
    /// 等消息走完再问,顺序清楚。
    /// </summary>
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // 菜单里的退出、关机注销已经明确表态了,不再问第二遍。
        if (_exiting)
            return;

        e.Cancel = true;
        Dispatcher.BeginInvoke(AskCloseChoice);
    }

    /// <summary>弹一次「退出 / 收起到状态栏图标」,然后照选择去做。</summary>
    private void AskCloseChoice()
    {
        if (_askingClose)
            return;

        _askingClose = true;
        try
        {
            switch (ClosePrompt.Ask(this))
            {
                case CloseChoice.Exit:
                    Quit();
                    break;

                case CloseChoice.Tray:
                    HideToTray();
                    break;
            }
        }
        finally
        {
            _askingClose = false;
        }
    }

    /// <summary>真的退出:放行关闭流程,后面照旧走 Closed 里的收尾。</summary>
    private void Quit()
    {
        _exiting = true;
        Close();
    }

    /// <summary>
    /// 把主窗口收进状态栏图标。
    ///
    /// 【为什么要收】
    /// 会话分离到独立窗口之后,主窗口往往只是「留着后面还要用」——
    /// 让它继续占着任务栏和桌面,反而把独立出来的那个窗口压得分不清。
    /// 收起来之后桌面上只剩独立窗口,主窗口在托盘里等着。
    ///
    /// 【不是退出】
    /// 隐藏的是窗口,不是进程:SSH 会话、隧道、终端缓冲全都还在跑。
    ///
    /// 唯一的入口是点 × 之后那个确认框 —— 收起是这个问题的答案,
    /// 不该再在菜单里摆第二遍。
    /// </summary>
    private void HideToTray()
    {
        _tray?.Show();
        Hide();
    }

    /// <summary>从状态栏图标把主窗口叫回来:摘掉图标、显示、带到前面。</summary>
    private void RestoreFromTray()
    {
        _tray?.Hide();

        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Activate();
    }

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
    private static SessionTree.ToolKind ToToolKind(VaultSection section) => ToolCatalog.ToToolKind(section);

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

        // 左栏跟着内容走:看工具页 → 工具清单,看传输 → 传输清单。
        // 竖条撤了之后「命令」和「位置」统一:菜单/工具栏点工具,
        // 左栏也摆到对应清单,选中项看得见。
        _leftPane = kind == SessionTree.ToolKind.Sftp ? LeftPane.Transfers : LeftPane.Tools;
        _leftCollapsed = false;
        ApplyLeftLayout();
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
    private static VaultSection ToVaultSection(SessionTree.ToolKind kind) => ToolCatalog.ToVaultSection(kind);

    /// <summary>重建左树。树的规模不大,全量重建最省心。</summary>
    private void RebuildTree()
    {
        Tree.Rebuild(_tabs, _detached.Keys.ToList(), _active);
    }

    // ---- 左栏分段标签 ----

    private void OnPaneSessions(object sender, RoutedEventArgs e) => ShowLeftPane(LeftPane.Sessions);

    private void OnPaneTools(object sender, RoutedEventArgs e) => ShowLeftPane(LeftPane.Tools);

    private void OnPaneTransfers(object sender, RoutedEventArgs e) => ShowLeftPane(LeftPane.Transfers);

    /// <summary>标签行右端的 «:把左栏整个收起来,给内容区腾地方。</summary>
    private void OnCollapseLeftColumn(object sender, RoutedEventArgs e)
    {
        _leftCollapsed = true;
        ApplyLeftLayout();
    }

    /// <summary>工具栏「左栏」按钮:收起后再展开的唯一入口;没收起时点它则收起。</summary>
    private void ToggleLeftColumn()
    {
        _leftCollapsed = !_leftCollapsed;
        ApplyLeftLayout();
    }

    /// <summary>
    /// 分段标签点了某一格:换左栏显示什么。
    ///
    /// 【三栏是叠在一起的,不是换列宽】
    /// 三种内容都放在同一列里,靠 Visibility 切换。
    /// 换列宽的话,每次切换都要重新量,容易出「上一次的内容还露着一条边」。
    ///
    /// 【★ 再点当前格不再收栏】
    /// 以前点已经亮着的那一格会把整栏收起来。双击标签时第二下正好落在
    /// 同一格上 —— 用户只想切过去,栏却没了。收起只走右端的「«」。
    /// </summary>
    private void ShowLeftPane(LeftPane pane)
    {
        // 整栏收着时点标签:展开并切到那一格。
        _leftPane = pane;
        _leftCollapsed = false;
        ApplyLeftLayout();

        // 换到工具栏:顺手把当前正在看的那一项点亮。
        if (pane == LeftPane.Tools)
            ToolsPanelHost.SetActive(_tool);
    }

    /// <summary>把左栏的可见性、宽度、各开关的选中态按当前状态摆好。</summary>
    private void ApplyLeftLayout()
    {
        Tree.Visibility = _leftPane == LeftPane.Sessions && !_leftCollapsed
            ? Visibility.Visible
            : Visibility.Collapsed;
        ToolsPanelHost.Visibility = _leftPane == LeftPane.Tools && !_leftCollapsed
            ? Visibility.Visible
            : Visibility.Collapsed;
        TransfersPanelHost.Visibility = _leftPane == LeftPane.Transfers && !_leftCollapsed
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 左栏只有「开着」和「整个收起来」两档。
        // 以前还有一档 46px 的图标窄条:文字都得藏掉,只剩一列认不出的
        // 头像和箭头,还白占一列 —— 那一档撤了,收起就是宽度归零。
        TreeColumn.Width = new GridLength(_leftCollapsed ? 0 : 232);

        // 分段标签选中态。
        PaneSessionsButton.Tag = _leftPane == LeftPane.Sessions && !_leftCollapsed ? "active" : null;
        PaneToolsButton.Tag = _leftPane == LeftPane.Tools && !_leftCollapsed ? "active" : null;
        PaneTransfersButton.Tag = _leftPane == LeftPane.Transfers && !_leftCollapsed ? "active" : null;

        // 工具栏开关在左栏开着时点亮:一眼能看出是不是收起了。
        if (_leftPaneToggle is not null)
            _leftPaneToggle.Tag = _leftCollapsed ? null : "active";
    }

    // ---- 菜单与工具栏的动作 ----

    /// <summary>
    /// 新建一台主机。
    ///
    /// 主机页整页拿掉之后,新建主机只有一个入口:左树「主机」组标题旁边的「+」。
    /// 菜单和工具栏也各留一个,免得用户不知道还能从那儿建。
    /// </summary>
    private void NewHost() => EditDevice(null);

    /// <summary>
    /// 导入本机其它客户端里的会话。
    /// 导进来的主机和手填的一样:连上之后照样会被识别、归组。
    /// </summary>
    private void ImportHosts()
    {
        if (!ImportHostsDialog.TryAsk(this, out var imported) || imported == 0)
            return;

        RefreshHosts();
        AppLog.Write($"[导入] 新增 {imported} 台主机");
    }

    /// <summary>工具栏的「断开」:关掉当前会话。</summary>
    private void DisconnectActiveTab()
    {
        if (_active is not { } tab)
            return;

        CloseTab(tab);
    }

    /// <summary>
    /// 助手 disconnect_session 的出口:按会话的窗格找到所属标签关掉。
    /// 分离到独立窗口的会话不在清单里,找不到就回 false 让工具转告模型。
    /// </summary>
    private bool CloseAgentSession(HostSession session)
    {
        var tab = _tabs.FirstOrDefault(t => !_detached.ContainsKey(t)
            && (session.Terminal is TerminalPane terminal && t.Panes.Contains(terminal)
                || session.Remote is not null && ReferenceEquals(t.Remote, session.Remote)));
        if (tab is null)
            return false;

        CloseTab(tab);
        return true;
    }

    /// <summary>
    /// 助手 focus_session 的出口:按会话的窗格找到所属标签激活。
    /// 工具在后台线程跑,激活是界面操作,切回 UI 线程再做。
    /// </summary>
    private bool FocusAgentSession(HostSession session)
    {
        var tab = _tabs.FirstOrDefault(t => !_detached.ContainsKey(t)
            && (session.Terminal is TerminalPane terminal && t.Panes.Contains(terminal)
                || session.Remote is not null && ReferenceEquals(t.Remote, session.Remote)));
        if (tab is null)
            return false;

        Dispatcher.Invoke(() => ActivateTab(tab));
        return true;
    }

    /// <summary>把当前会话分离到独立窗口(已在独立窗口里则收回来)。</summary>
    private void DetachActiveTab()
    {
        if (_active is { } tab)
            DetachTab(tab);
    }

    /// <summary>把会话收回主窗口(菜单入口)。</summary>
    private void ReattachActiveTab()
    {
        // 当前会话就在独立窗口里 → 收它。
        if (_active is { } tab && _detached.ContainsKey(tab))
        {
            ReattachFromTree(tab);
            return;
        }

        // 主窗口的「当前」永远不会是已分离的会话(分离时让位了),
        // 所以这句菜单实际收的是独立窗口里的会话 ——
        // 只有一台在外头时毫无歧义,直接收;多台时不猜,入口在树上/小窗标题栏。
        if (_detached.Count == 1)
        {
            ReattachFromTree(_detached.Keys.First());
            return;
        }

        if (_detached.Count == 0 && _active is { } current)
            Notify("这个会话还在主窗口里", current.Title, ToastKind.Info);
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

    /// <summary>快捷键/菜单:关掉当前标签所在的那块分屏。</summary>
    private void CloseActiveGroup()
    {
        var group = _active is not null ? _workspace.GroupOf(_active) : _workspace.Groups.LastOrDefault();
        if (group is not null)
            CloseGroup(group);
    }

    /// <summary>
    /// 关闭一块分屏:标签并入邻组、屏幕收掉,会话一个不关。
    /// 标签条上的 × 按钮和 Alt+Shift+W 都走这里。
    /// </summary>
    private void CloseGroup(TabGroup group)
    {
        var receiver = _workspace.CloseGroup(group);
        if (receiver is null)
            return;

        if (receiver.Active is { } tab)
            ActivateTab(tab);

        RebuildTabStrip();
        UpdateStatus();
    }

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

        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            Notify("剪贴板被占用", null, ToastKind.Info);
            return;
        }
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
        var text = string.Join(Environment.NewLine, WpfShortcutCatalog.All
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
            $"TalosDesk {AppVersion()}\n\nSSH / Telnet / 串口 / RDP / VNC 多协议运维终端。\n\nGitHub: https://github.com/0x01ax/TalosDesk\nGitee: https://gitee.com/zhq0201/talos-desk\n合作邮箱: zhqaqaqq@163.com",
            "关于 TalosDesk", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---- 主流客户端式外壳:菜单栏 / 工具栏 ----

    /// <summary>
    /// 工作区页面的清单:工具种类 ↔ 页面。
    ///
    /// 菜单栏的「工具」菜单、左栏的「工具」页、状态栏页名共用同一份。
    /// 注册表已收敛到 <see cref="ToolCatalog"/>,这里只是引用它。
    /// </summary>
    private static readonly IReadOnlyList<ToolEntry> TopTools = ToolCatalog.All;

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
                    new() { Header = "新建主机…", Action = NewHost },
                    new() { Header = "导入主机…", Action = ImportHosts },
                    new() { Header = "" },
                    new() { Header = "分离当前会话到独立窗口", Action = DetachActiveTab },
                    new() { Header = "关闭当前标签", Action = CloseActiveTab },
                    new() { Header = "" },
                    new() { Header = "退出", Action = Quit },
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
                    new() { Header = "收起/展开左栏", Action = ToggleLeftColumn },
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
                    .Append(new MenuBar.Entry { Header = "知识库…", Action = OpenKnowledgeWindow })
                    .ToList(),
            },
            new()
            {
                Header = "标签页",
                Entries = new List<MenuBar.Entry>
                {
                    new() { Header = "下一个标签", Action = () => CycleTab(1), Hint = "Ctrl+Tab" },
                    new() { Header = "上一个标签", Action = () => CycleTab(-1), Hint = "Ctrl+Shift+Tab" },
                    new() { Header = "重新连接断开的会话", Action = ReconnectActivePane, Hint = "Ctrl+Shift+R" },
                    new() { Header = "" },
                    new() { Header = "左右分屏", Action = () => OnSplit(this, new RoutedEventArgs()), Hint = "Alt+Shift+D" },
                    new() { Header = "上下分屏", Action = OnSplitVertical, Hint = "Alt+Shift+V" },
                    new() { Header = "关闭分屏", Action = CloseActiveGroup, Hint = "Alt+Shift+W" },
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

        // 左栏开关常驻工具栏:整栏收起后,这是唯一的展开入口。
        _leftPaneToggle = AddToolButton("IconSidebar", "左栏", ToggleLeftColumn);
        AddToolSeparator();

        // 连接排在最前、带着下拉箭头:日常最多的动作是「连一台已经有的」,
        // 攒新主机是偶尔一次。按下去弹的是那张可打字过滤的选择框。
        AddToolButton("IconLink", "连接", ConnectManual, dropdown: true);
        AddToolButton("IconPlus", "新建主机", NewHost);

        AddToolSeparator();

        AddToolButton("IconUnlink", "断开", DisconnectActiveTab);
        AddToolButton("IconSplitH", "左右分屏", () => OnSplit(this, new RoutedEventArgs()));
        AddToolButton("IconSplitV", "上下分屏", OnSplitVertical);

        // 远程按键是「发给远端的组合键」的统一下拉 —— CAD 只是其中一条。
        // 本机的 Ctrl+Alt+Del / Alt+Tab 会被系统先截走、根本到不了远程,只能走这里。
        // 一个入口就能选目标会话 + 选组合键,比原来单摆一个 CAD 好找。
        _remoteKeysButton = AddRemoteKeysButton();
        RefreshRemoteKeysButton();

        AddToolSeparator();

        AddToolButton("IconSftp", "文件传输", () => ShowTool(SessionTree.ToolKind.Sftp));
        AddToolButton("IconFolder", "会话文件面板", ToggleActiveFilePane);
        AddToolButton("IconBolt", "大模型助手", ToggleAgent);
        AddToolButton("IconSliders", "设置", () => OnOpenSettings(this, new RoutedEventArgs()));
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

            CancelSftpProbe(tab);
            _ = ReopenFilePane(tab, pane);
            return;
        }

        if (tab.Ssh is not { } options)
        {
            Notify("这个会话没有文件服务", "只有 SSH 会话才有文件面板", ToastKind.Info);
            return;
        }

        // 手动试之前,把这个 host:port 下全部用户/主机密钥身份的旧结论抹掉。
        if (AppPreferences.Instance.ClearSftpUnsupported(options.Host, options.Port))
            AppPreferences.Instance.Save();

        CancelSftpProbe(tab);
        _ = ReopenFilePane(tab, CreateFilePane(tab), options);
    }

    /// <summary>
    /// 新建一个文件面板,顺手把它跟终端的「反向联动」接上。
    ///
    /// 【为什么只在新建时订阅】
    /// 面板会被 ReopenFilePane 反复复用(收起再展开、断开再连)。
    /// 复用的时候再订一次,右键「在终端中打开」就会一次打两遍 cd。
    /// </summary>
    private Views.SessionFilePane CreateFilePane(SessionTab tab)
    {
        var pane = new Views.SessionFilePane();
        pane.RevealInShell += path => RevealRemoteDirectory(tab, path);
        return pane;
    }

    /// <summary>
    /// shell 换了目录(OSC 7):让文件面板跟过去。
    ///
    /// 【面板收着也跟】
    /// 用户下次展开时看到的就是当前目录,省掉一次手动点。
    /// 代价只是一次列目录 —— 不跟的代价是每次都多点几下。
    /// </summary>
    private void OnShellDirectoryChanged(SessionTab tab, string path)
    {
        if (tab.FilePane is Views.SessionFilePane pane)
            pane.FollowRemote(path);
    }

    /// <summary>
    /// 面板右键「在终端中打开此目录」:把 cd 打进这个会话。
    ///
    /// 【这一条会不会打扰用户】
    /// 不会 —— 是用户点的,命令当然会显示在屏幕上,这正是他要的。
    /// 和「偷偷往用户 shell 里注入 PROMPT_COMMAND」是两回事。
    /// </summary>
    private static void RevealRemoteDirectory(SessionTab tab, string path)
    {
        if (tab.ActivePane is not { IsConnected: true } pane)
            return;

        pane.Send($"cd {QuoteShellPath(path)}\r");
    }

    /// <summary>单引号最省事:远端 shell 里出现单引号就拆开再转义。</summary>
    private static string QuoteShellPath(string path) => "'" + path.Replace("'", "'\\''") + "'";

    private async Task ReopenFilePane(SessionTab tab, Views.SessionFilePane pane, SshOptions? options = null)
    {
        options ??= tab.Ssh;
        if (options is null)
        {
            pane.Dispose();
            return;
        }

        var generation = tab.ConnectionGeneration;
        if (!IsCurrentSshConnection(tab, generation))
        {
            pane.Dispose();
            return;
        }

        if (pane.Parent is null)
        {
            tab.AttachFilePane(pane, new GridLength(220));
            if (!ReferenceEquals(tab.FilePane, pane))
            {
                pane.Dispose();
                return;
            }
        }

        var ok = await pane.ConnectAsync(options);
        if (!IsCurrentSshConnection(tab, generation))
        {
            if (ReferenceEquals(tab.FilePane, pane))
                tab.DetachFilePane();
            else
                pane.Dispose();
            return;
        }

        if (!ReferenceEquals(tab.FilePane, pane))
        {
            pane.Dispose();
            return;
        }

        if (!ok)
        {
            // 同世代已有更新的连接尝试时,旧尝试失败不能把正在重连的面板撤掉。
            if (pane.HasActiveConnection)
                return;
            tab.DetachFilePane();
            Notify("这台设备不提供文件服务", $"{options.Host} 没有 SFTP 子系统", ToastKind.Warn);
            return;
        }

        // shell 早就报过它在哪了(OSC 7)。面板一上来就对齐,
        // 不用先停在 SFTP 家目录、干等用户下一次回车。
        pane.FollowRemote(tab.LastWorkingDirectory);
        tab.ExpandFilePane();
    }

    /// <summary>
    /// 加一个工具栏图标按钮。
    ///
    /// dropdown 为真时右侧带一个小下箭头、按钮加宽 —— 让「点了会弹出清单」看得出来,
    /// 不然只有一个链环图标,谁知道按下去是一张主机列表。
    /// </summary>
    private Button AddToolButton(string iconKey, string label, Action action, bool dropdown = false)
    {
        var button = new Button
        {
            Style = (Style)FindResource("ToolbarIcon"),
            ToolTip = label,
        };
        if (dropdown)
            button.Width = 40;

        var icon = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 17,
            Height = 17,
            // 【必须显式置空 Fill】Path 的 Fill 默认是黑色,
            // 封闭几何不置空就会被填成黑块(之前踩过这个坑)。
            Fill = Brushes.Transparent,
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, iconKey);
        icon.SetBinding(Shape.StrokeProperty,
            new Binding(nameof(Control.Foreground)) { Source = button });

        if (!dropdown)
        {
            button.Content = icon;
        }
        else
        {
            var chevron = new System.Windows.Shapes.Path
            {
                Style = (Style)FindResource("GlyphFit"),
                Width = 10,
                Height = 10,
                Margin = new Thickness(1, 2, 0, 0),
                Fill = Brushes.Transparent,
            };
            chevron.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "IconChevronDown");
            chevron.SetBinding(Shape.StrokeProperty,
                new Binding(nameof(Control.Foreground)) { Source = button });

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(icon);
            content.Children.Add(chevron);
            button.Content = content;
        }

        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => action();

        ToolBarHost.Children.Add(button);
        return button;
    }

    private void AddToolSeparator()
    {
        ToolBarHost.Children.Add(new Border
        {
            Style = (Style)FindResource("ToolDivider"),
            Margin = new Thickness(7, 0, 7, 0),
            Height = 16,
            VerticalAlignment = VerticalAlignment.Center,
        });
    }

    /// <summary>
    /// 工具栏「远程按键」下拉:键盘图标 + 一个小箭头。
    ///
    /// 【为什么带箭头】
    /// 原来单摆一个 CAD 图标,看不出它是个菜单,也不好发现。
    /// 键盘图形旁边加个下拉箭头,一眼就知道点了会弹出组合键清单。
    /// </summary>
    private Button AddRemoteKeysButton()
    {
        var button = new Button
        {
            Style = (Style)FindResource("ToolbarIcon"),
            Width = 36,
        };
        AutomationProperties.SetName(button, "远程按键");

        var keyboard = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 15,
            Height = 15,
            Fill = Brushes.Transparent,
        };
        keyboard.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "IconCad");
        keyboard.SetBinding(Shape.StrokeProperty,
            new Binding(nameof(Control.Foreground)) { Source = button });

        var chevron = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 9,
            Height = 9,
            Margin = new Thickness(1, 2, 0, 0),
            Fill = Brushes.Transparent,
        };
        chevron.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "IconChevronDown");
        chevron.SetBinding(Shape.StrokeProperty,
            new Binding(nameof(Control.Foreground)) { Source = button });

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(keyboard);
        content.Children.Add(chevron);
        button.Content = content;

        button.Click += (_, _) => ShowRemoteKeysMenu(button);

        ToolBarHost.Children.Add(button);
        return button;
    }

    /// <summary>
    /// 工具栏「远程按键」下拉:先选目标会话,再点要发的组合键。
    ///
    /// 【为什么工具栏要选目标而不是直接发当前标签】
    /// 工具栏是全局的 —— 可能同时开着好几个远程标签、甚至分了屏。
    /// 先把在线远程列出来让用户选(默认当前标签/上次选的),选完再发;
    /// 只开着一个远程时省掉这一步,直接就是它。
    /// </summary>
    private void ShowRemoteKeysMenu(FrameworkElement anchor)
    {
        var targets = _tabs.Where(t => t.Remote is { IsAlive: true }).ToList();

        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = anchor };

        if (targets.Count == 0)
        {
            menu.Items.Add(BuildSectionHeader("没有在线的远程桌面会话"));
            menu.Items.Add(new Separator());
            // 没会话也该能先把组合键配好,不用等连上再回来。
            menu.Items.Add(BuildMenuEntry("自定义…", () => RemoteKeyDialog.Edit(this)));
            menu.IsOpen = true;
            return;
        }

        // 解析当前目标:上次选的 > 当前标签 > 第一个在线远程。
        var target = targets.FirstOrDefault(t => ReferenceEquals(t, _remoteKeyTarget))
            ?? targets.FirstOrDefault(t => ReferenceEquals(t, _active))
            ?? targets[0];
        _remoteKeyTarget = target;

        if (targets.Count > 1)
        {
            menu.Items.Add(BuildSectionHeader("发送到"));
            var targetItems = new List<(SessionTab Tab, MenuItem Item)>();
            foreach (var t in targets)
            {
                var item = new MenuItem
                {
                    Header = TargetMark(ReferenceEquals(t, target)) + t.Title,
                    // 选中目标后菜单留着开,好让用户紧接着点组合键。
                    StaysOpenOnClick = true,
                };
                item.Style = (Style)FindResource("MenuItemDark");
                targetItems.Add((t, item));
                item.Click += (_, _) =>
                {
                    _remoteKeyTarget = t;
                    foreach (var (tab, it) in targetItems)
                        it.Header = TargetMark(ReferenceEquals(tab, t)) + tab.Title;
                };
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
        }
        else
        {
            // 只有一个远程时不用选,但把目标标在顶上,心里有数。
            menu.Items.Add(BuildSectionHeader($"发送到：{target.Title}"));
            menu.Items.Add(new Separator());
        }

        foreach (var command in RemoteKeys.All)
        {
            var captured = command;
            menu.Items.Add(BuildMenuEntry(command.Label,
                () => ResolveRemoteKeyTarget()?.Remote?.SendKeyCombo(captured)));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(BuildMenuEntry("自定义…", () => RemoteKeyDialog.Edit(this)));

        menu.IsOpen = true;
    }

    /// <summary>目标会话前面那个选中/未选中的圆点。</summary>
    private static string TargetMark(bool selected) => selected ? "●  " : "○  ";

    /// <summary>解析工具栏「远程按键」此刻该发给哪个会话(会话可能已经关掉)。</summary>
    private SessionTab? ResolveRemoteKeyTarget()
    {
        var targets = _tabs.Where(t => t.Remote is { IsAlive: true }).ToList();
        return targets.FirstOrDefault(t => ReferenceEquals(t, _remoteKeyTarget))
            ?? targets.FirstOrDefault(t => ReferenceEquals(t, _active))
            ?? targets.FirstOrDefault();
    }

    /// <summary>下拉菜单里的一行说明文字:不可点、不强强调。</summary>
    private MenuItem BuildSectionHeader(string text)
    {
        var item = new MenuItem
        {
            Header = text,
            Style = (Style)FindResource("MenuItemDark"),
            IsHitTestVisible = false,
            Focusable = false,
        };
        item.SetResourceReference(Control.ForegroundProperty, "TextFaintBrush");
        return item;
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

    /// <summary>助手面板在所有视图里都能开:开着就占右列(宽度由用户拖拽决定),不跟着视图切换收起来。</summary>
    private void ApplyAgentWidth()
    {
        AgentColumn.Width = _agentOpen
            ? new GridLength(AppPreferences.Instance.AgentPanelWidth)
            : new GridLength(0);
        AgentHost.Visibility = Vis(_agentOpen);
        AgentToggleButton.Tag = _agentOpen ? "active" : null;
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e) => OpenSettingsDialog();

    /// <summary>知识库管理窗口。模型配置拿助手面板那一份,别处再 Load 就成了两份。</summary>
    private void OpenKnowledgeWindow()
    {
        var window = new Agent.Knowledge.KnowledgeWindow(AgentHost.ModelSettings) { Owner = this };
        window.ShowDialog();
    }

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
    ///   · 焦点在终端里时,Ctrl+1/2/3 切视图完全没反应。
    ///
    /// <c>PreviewKeyDown</c> 是**隧道**事件,从窗口往焦点元素走,
    /// 比终端的 OnKeyDown 先到 —— 窗口级快捷键总能抢在终端前面。
    ///
    /// 【★ 也正因为抢在前面,窗口级键位不能占终端控制键】
    /// Ctrl+D 曾经是分屏,结果 shell 里敲不出 EOF;现在分屏走 Alt+Shift+D,
    /// Ctrl+C/Z/D 这些留给终端自己翻译成控制字节。
    ///
    /// 终端自己的那几个(复制/粘贴/查找/清屏)不走这里,它们由 TerminalControl 处理。
    /// </summary>
    private void ApplyShortcuts()
    {
        var prefs = AppPreferences.Instance;

        // 键盘托管的直通集合吃同一份键位:用户改键之后钩子那边也要认新键。
        KeyboardGrab.RefreshPassthrough();

        _shortcutMap = new Dictionary<Key, List<(ModifierKeys Mods, Action Action)>>();

        Bind("tab.new", () => NewTab("powershell"));
        Bind("tab.close", CloseCurrent);
        Bind("tab.next", () => CycleTab(1));
        Bind("tab.prev", () => CycleTab(-1));
        Bind("tab.detach", ToggleDetachActive);
        Bind("pane.split", () => OnSplit(this, new RoutedEventArgs()));
        Bind("pane.splitv", OnSplitVertical);
        Bind("pane.unsplit", CloseActiveGroup);
        Bind("session.reconnect", ReconnectActivePane);
        Bind("view.vault", () => ShowTool(SessionTree.ToolKind.Monitor));
        Bind("view.terminal", () => ShowView(AppViewKind.Terminal));
        Bind("view.sftp", () => ShowTool(SessionTree.ToolKind.Sftp));
        Bind("app.agent", () => OnToggleAgent(this, new RoutedEventArgs()));
        Bind("app.settings", OpenSettingsDialog);
        Bind("connect.quick", ConnectManual);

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
            var catalog = WpfShortcutCatalog.Find(actionId);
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
    /// 隧道事件,比终端的 OnKeyDown 先到 —— 所以窗口级键位避开终端控制键
    /// (Ctrl+C/Z/D 等),否则 shell 里就敲不出中断/挂起/EOF。
    /// </summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        if (_shortcutMap is null || e.Handled)
            return;

        // 【远端优先】焦点在远程桌面上时键归远端,本应用快捷键一律不触发。
        // 钩子活着且闸门成立时这些键本来就到不了这里;钩子失效/闸门不成立走 WPF 兜底时,
        // 这里再抢一次就会把 Ctrl+T 之类留在本地、远端一个字节都收不到。
        if (KeyboardGrab.AnyAttached)
            return;

        // 只按修饰键不算(用户可能只是按着 Ctrl 想按字母)。
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return;

        // Ctrl+Shift+C / Ctrl+Shift+V:全局复制/粘贴。焦点在文本框里时交给它自己处理,
        // 否则走当前终端 —— 菜单「编辑」里标的提示就是这两个键。
        var heldMods = Keyboard.Modifiers | KeyboardGrab.HeldModifiers;
        if (heldMods == (ModifierKeys.Control | ModifierKeys.Shift)
            && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase
            && Keyboard.FocusedElement is not System.Windows.Controls.PasswordBox)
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
        // 远程窗格被键盘托管时物理修饰键按下被钩子吞了,Keyboard.Modifiers 看不到,
        // 拿钩子记的 HeldModifiers 补(未接管时它返回 None,不影响原逻辑)。
        var held = heldMods;
        foreach (var (mods, action) in list)
        {
            if (mods != held)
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
                     ("pane.search", TerminalControl.TerminalShortcut.Search),
                     ("term.clear", TerminalControl.TerminalShortcut.Clear),
                 })
        {
            var catalog = WpfShortcutCatalog.Find(actionId);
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

    /// <summary>
    /// 「关闭」这一个动作:关的是眼前这一页。
    ///
    /// 【为什么先关页】
    /// 工具页(日志/密钥/…)盖满内容区时,当前标签在屏幕上是看不见的。
    /// 这时候拿 Ctrl+W 去关那个看不见的会话,是替用户做了一个他没看见的决定 ——
    /// 关掉的应该是眼前这一页。
    /// </summary>
    private void CloseCurrent()
    {
        if (_view != AppViewKind.Terminal)
            ClosePage();
        else
            CloseActiveTab();
    }

    /// <summary>
    /// 关掉工具页 / 文件传输页:退回会话画面。
    ///
    /// 【退到哪一面】
    /// 回到刚才那个会话 —— 标签一直还在,只是被盖住了;一个会话都没有时
    /// 才落到空画面,那里有新建入口。
    /// </summary>
    private void ClosePage()
    {
        var tab = _active is { } active && !_detached.ContainsKey(active)
            ? active
            : _tabs.FirstOrDefault(t => !_detached.ContainsKey(t));

        if (tab is not null)
        {
            // ActivateTab 自己会切视图,顺带把键盘焦点还给终端 ——
            // 否则关掉页之后敲字没地方去。
            ActivateTab(tab);
            return;
        }

        ShowView(AppViewKind.Terminal);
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

    /// <summary>
    /// 本机 shell 送回来的命令:ssh / telnet / rdp / vnc / com 各开一种会话标签,
    /// 全部复用应用自己的协议栈 —— 一个 CLI 操作所有协议,不依赖系统有没有装客户端。
    /// 密码弹窗/记住那套跟快速连接同一条路(ConnectDevice)。
    /// </summary>
    private string OnShellCommand(string line)
    {
        var device = ShellBridge.ParseCommand(line, out var error);
        if (device is null)
        {
            // 裸命令(只敲 ssh/telnet/rdp/vnc/com):空 error 是弹窗暗号 ——
            // 开快速连接对话框并预置协议,地址/账号/密码在弹窗里填。
            if (error.Length == 0 && ShellBridge.BareProtocol(line) is { } preset)
            {
                var opened = _tabs.Count;
                ConnectManual(preset);
                return _tabs.Count > opened ? "ok" : "err 连接未建立(已取消或参数不足)";
            }

            return "err " + error;
        }

        var before = _tabs.Count;
        ConnectDevice(device);

        // 取消密码弹窗/认证前置校验不过时不会开标签:给 shell 一句回执,
        // 不然用户敲完命令看着没反应,以为命令丢了。
        return _tabs.Count > before ? "ok" : "err 连接未建立(已取消或参数不足)";
    }

    /// <summary>
    /// 本机剪贴板变了该交给哪个远程窗格。
    ///
    /// 【为什么不能只看 _active】分离到独立窗口的会话永远不是主窗口的「当前标签」
    /// (DetachTab 会把 _active 让位给还留在主窗口的那个),照 _active 派发就等于
    /// 独立窗口里的远程会话一个字节都收不到 —— 用户主诉的「单独窗口里剪贴板直接不可用」。
    /// 所以先看键盘焦点落在哪个远程窗格上,都没有再退到最近一次拿过焦点的那个。
    /// </summary>
    private RemotePane? ClipboardTarget()
    {
        foreach (var tab in _tabs)
        {
            if (tab.Remote is { } remote && remote.IsVisible && remote.IsKeyboardFocusWithin)
                return remote;
        }

        if (_lastRemoteFocus is { IsAlive: true } last)
            return last;

        return _active?.Remote;
    }

    /// <summary>
    /// 远程窗格拿到键盘焦点时,把本机剪贴板现成的内容报给它一次。
    ///
    /// 剪贴板监听只报「变更」:用户先在别处复制、再点进远程窗格时,那次复制发生在
    /// 窗格还没焦点的时候,远端那边就一直停在旧内容上(独立窗口尤其明显)。
    /// 内容和已经报过的一样时协议层自己会认掉,不会重复发格式表。
    /// </summary>
    private void PushLocalClipboard(RemotePane pane)
    {
        if (_clipboard is not { } bridge || !pane.IsAlive)
            return;

        pane.SendLocalClipboard(bridge.CurrentSnapshot());
    }

    private void AddTab(SessionTab tab)
    {
        tab.PaneExited += OnPaneExited;
        tab.PaneRevived += (t, _) =>
        {
            // 原地重连成功:状态栏的「已断开」撤掉,标签条红点恢复。
            UpdateStatus();
            RebuildTabStrip();
        };

        // 远端复制的文本/文件落到本机剪贴板。回环由 HostClipboard 挡(它认得刚写进去的那一份)。
        if (tab.Remote is { } remote)
        {
            remote.ClipboardFromRemote += (_, text) => _clipboard?.WriteFromRemote(text);
            remote.ClipboardFilesFromRemote += (_, files) => _clipboard?.WriteFromRemoteFiles(files);
            // 点进这个远程窗格:它就是本机剪贴板的目标(独立窗口里的也算),
            // 顺手把本机现成的内容报给它一次。
            remote.Activated += pane =>
            {
                _lastRemoteFocus = pane;
                PushLocalClipboard(pane);
            };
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
            // 断开不弹右上角提示(用户嫌吵):窗格中央的断开遮罩 + 状态栏红点
            // 已经足够表达「断了、可重连」,重连入口也在那两处。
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
        tab.SshDisconnected += OnSshDisconnected;

        // shell 报目录(OSC 7)→ 文件面板跟着 cd 走。
        tab.WorkingDirectoryChanged += OnShellDirectoryChanged;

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

        var generation = tab.ConnectionGeneration;
        CancelSftpProbe(tab);

        // 探测是网络操作,不能占着 UI 线程。断开或换世代时立即 abort,旧结果一律丢弃。
        Dispatcher.InvokeAsync(async () =>
        {
            if (!IsCurrentSshConnection(tab, generation))
                return;

            CancelSftpProbe(tab);
            var cancellation = new CancellationTokenSource();
            _sftpProbes[tab] = cancellation;
            try
            {
                var support = await SftpCapability.ProbeAsync(options, AppLog.Write, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (!IsCurrentSshConnection(tab, generation))
                    return;

                switch (support)
                {
                    case SftpSupport.Supported:
                        await AttachFilePane(tab, options, generation);
                        break;

                    case SftpSupport.Unsupported:
                        // ProbeAsync 已按真实 endpoint 写入缓存;这里只负责持久化与安静记账。
                        AppPreferences.Instance.Save();
                        AppLog.Write($"[{options.Host}:{options.Port}] 此用户/主机密钥身份不支持 SFTP,已记下");
                        break;

                    default:
                        // 别的错(网络抖动之类):不算「不支持」,下次还得再试。
                        AppLog.Write($"[{options.Host}:{options.Port}] SFTP 探测未成功,下次仍会重试");
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // 标签已断开或换世代:取消是正常收尾,不留下自动挂载结果。
            }
            finally
            {
                if (_sftpProbes.TryGetValue(tab, out var current) && ReferenceEquals(current, cancellation))
                    _sftpProbes.Remove(tab);
                cancellation.Dispose();
            }
        }, DispatcherPriority.ApplicationIdle);
    }

    private void OnSshDisconnected(SessionTab tab)
    {
        CancelSftpProbe(tab);
        tab.DetachFilePane();
    }

    private void CancelSftpProbe(SessionTab tab)
    {
        if (_sftpProbes.Remove(tab, out var probe))
            probe.Cancel();
    }

    private void CancelAllSftpProbes()
    {
        var probes = _sftpProbes.Values.ToArray();
        _sftpProbes.Clear();
        foreach (var probe in probes)
            probe.Cancel();
    }

    private static bool IsCurrentSshConnection(SessionTab tab, int generation) =>
        generation > 0 &&
        tab.ConnectionGeneration == generation &&
        tab.ActivePane is { IsConnected: true, ConnectionGeneration: var paneGeneration } &&
        paneGeneration == generation;

    /// <summary>把文件面板挂到这个会话的下面。</summary>
    private async Task AttachFilePane(SessionTab tab, SshOptions options, int generation)
    {
        if (!IsCurrentSshConnection(tab, generation))
            return;

        // 同一世代已有面板就复用;断开时旧面板已经释放,重连会走新建分支。
        if (tab.FilePane is Views.SessionFilePane existing)
        {
            var reopened = await existing.ConnectAsync(options);
            if (!IsCurrentSshConnection(tab, generation))
            {
                if (ReferenceEquals(tab.FilePane, existing))
                    tab.DetachFilePane();
                else
                    existing.Dispose();
                return;
            }
            if (!ReferenceEquals(tab.FilePane, existing))
            {
                existing.Dispose();
                return;
            }
            if (reopened)
                tab.ExpandFilePane();
            else if (!existing.HasActiveConnection)
                tab.DetachFilePane();
            return;
        }

        var pane = CreateFilePane(tab);
        tab.AttachFilePane(pane, new GridLength(220));
        if (!ReferenceEquals(tab.FilePane, pane))
        {
            pane.Dispose();
            return;
        }

        var ok = await pane.ConnectAsync(options);
        if (!IsCurrentSshConnection(tab, generation))
        {
            if (ReferenceEquals(tab.FilePane, pane))
                tab.DetachFilePane();
            else
                pane.Dispose();
            return;
        }
        if (!ReferenceEquals(tab.FilePane, pane))
        {
            pane.Dispose();
            return;
        }
        if (!ok)
        {
            // 同世代已有更新的连接尝试时,旧尝试失败不能把正在重连的面板撤掉。
            if (pane.HasActiveConnection)
                return;
            // 连不上就把面板撤掉,不留一条空白的窄条在屏幕下面。
            tab.DetachFilePane();
            return;
        }

        pane.FollowRemote(tab.LastWorkingDirectory);
        tab.ExpandFilePane();
    }

    // ---- 设备 ----

    /// <summary>
    /// 连接中枢。返回 true = 标签已开(连接在窗格里异步进行);
    /// false = 没发起(密码框被取消),助手那边好知道该收手。
    /// </summary>
    private bool ConnectDevice(DeviceRecord device, string? passwordOverride = null, string? keyPassphraseOverride = null)
    {
        var title = string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

        // 串口和 Telnet 没有认证环节,也不碰密码存储,拿参数直接开。
        if (device.Protocol == HostProtocol.Serial)
        {
            var serial = new SessionTab(title, () => TerminalPane.Serial(device.Host, device.BaudRate, title));
            AddTab(serial);
            WatchFingerprint(serial, device);
            DeviceStore.Instance.Touch(device);
            RefreshHosts();
            return true;
        }

        if (device.Protocol == HostProtocol.Telnet)
        {
            var telnet = new SessionTab(title,
                () => TerminalPane.Telnet(device.Host, device.Port, title, ProxyStore.Instance.Find(device.ProxyId)));
            AddTab(telnet);
            WatchFingerprint(telnet, device);
            DeviceStore.Instance.Touch(device);
            RefreshHosts();
            return true;
        }

        // VNC 只有密码。设备里存过就直接用,没存就当场问一次。
        if (device.Protocol == HostProtocol.Vnc)
        {
            var vncPassword = FirstNonEmpty(passwordOverride, DeviceStore.ReadPassword(device));
            if (string.IsNullOrEmpty(vncPassword) && !AskPassword(device, out vncPassword))
                return false;

            AddTab(new SessionTab(title, MakeVncPane(title, $"{device.Host}:{device.Port}", device.Host, device.Port, vncPassword,
                ProxyStore.Instance.Find(device.ProxyId))));
            DeviceStore.Instance.Touch(device);
            RefreshHosts();
            return true;
        }

        // RDP 要「账号 + 密码」,没有只给密码就能进的情况。
        if (device.Protocol == HostProtocol.Rdp)
        {
            var rdpPassword = FirstNonEmpty(passwordOverride, DeviceStore.ReadPassword(device));
            if ((string.IsNullOrEmpty(rdpPassword) || string.IsNullOrWhiteSpace(device.User))
                && !AskPassword(device, out rdpPassword))
                return false;

            AddTab(new SessionTab(title, MakeRdpPane(title, $"{device.Host}:{device.Port}",
                device.Host, device.Port, device.User, rdpPassword, ProxyStore.Instance.Find(device.ProxyId))));
            DeviceStore.Instance.Touch(device);
            RefreshHosts();
            return true;
        }

        var hasKey = !string.IsNullOrWhiteSpace(device.KeyPath);
        var password = FirstNonEmpty(passwordOverride, DeviceStore.ReadPassword(device));
        // 纯私钥登录不强制账户密码;但用户名仍然必须明确。
        if ((string.IsNullOrWhiteSpace(device.User) || (!hasKey && string.IsNullOrEmpty(password)))
            && !AskPassword(device, out password))
            return false;

        var keyPassphrase = keyPassphraseOverride ?? DeviceStore.ReadKeyPassphrase(device);
        if (hasKey && keyPassphraseOverride is null && string.IsNullOrEmpty(keyPassphrase)
            && !PasswordPrompt.TryAskKeyPassphrase(this, device, out keyPassphrase))
            return false;

        var sshTab = new SessionTab(title, () => TerminalPane.Ssh(device, title, password ?? "", keyPassphrase));
        AddTab(sshTab);
        WatchFingerprint(sshTab, device);

        DeviceStore.Instance.Touch(device);
        RefreshHosts();
        return true;
    }

    private static string? FirstNonEmpty(string? first, string? second) =>
        !string.IsNullOrEmpty(first) ? first : second;

    // ---- 设备识别(对用户无感) ----

    /// <summary>
    /// 连上之后静默认一次这台是什么设备,认出来就归进对应分组。
    ///
    /// 【两条线索,各有各的用】
    /// 会话前段输出(横幅/提示符):Telnet、串口、SSH 都有,但只认得出厂商;
    /// exec 探测(仅 SSH):一次拿到发行版与版本,但网络设备根本不开 exec。
    /// 两条都试,先认出来的算数;exec 的结论更细,后到也会覆盖。
    ///
    /// 【什么时候不做】
    /// 临时设备(不在清单里)没有可整理的东西;已经认过的也不再认 ——
    /// 类型不会因为再连一次而改变,反复扫只会多开一条连接。
    ///
    /// 【认错的风险怎么控】
    /// 结论只写进自动归属的字段,用户自己拖过的分组一律不动(见 <see cref="DeviceFingerprint.Apply"/>);
    /// 认不出来就什么都不写,不猜。
    /// </summary>
    private void WatchFingerprint(SessionTab tab, DeviceRecord device)
    {
        if (!DeviceStore.Instance.Devices.Any(d => d.Id == device.Id))
            return;

        if (device.Kind != DeviceKind.Unknown && device.KindHint.Length > 0)
            return;

        foreach (var pane in tab.Panes)
        {
            pane.Observed += (_, text) =>
            {
                // 已经认出来了就不拿横幅去推翻 exec 的结论。
                if (device.Kind != DeviceKind.Unknown)
                    return;
                OfferFingerprint(device, DeviceFingerprint.FromText(text));
            };
        }

        if (tab.Ssh is not { } ssh)
            return;

        _ = Task.Run(() =>
        {
            var guess = DeviceProbe.Run(ssh);
            if (guess.IsEmpty)
                return;
            Dispatcher.InvokeAsync(() => OfferFingerprint(device, guess));
        });
    }

    /// <summary>识别结论落到清单:真变了才存盘、才重画树 —— 老机器连一次不会动界面。</summary>
    private void OfferFingerprint(DeviceRecord device, DeviceGuess guess)
    {
        if (guess.IsEmpty || !DeviceFingerprint.Apply(device, guess))
            return;

        DeviceStore.Instance.Upsert(device);
        RefreshHosts();
        AppLog.Write($"[识别] {device.Target}:{device.Port} → {device.DetectedLabel}(分组 {device.Group})");
    }

    /// <summary>
    /// 当场问密码。勾了「记住」且设备在清单里,就加密落盘 ——
    /// 下次连接不再问。临时设备(shell 里 ssh 一条直连、不在清单里)不落盘,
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
        if (prompt.NeedsUser)
            device.User = prompt.User;

        if (prompt.Remember && DeviceStore.Instance.Devices.Any(d => d.Id == device.Id))
        {
            device.RememberPassword = true;
            DeviceStore.WritePassword(device, password);
            DeviceStore.Instance.Upsert(device);
        }

        return true;
    }

    /// <summary>
    /// 快速连接:一页两个通道 —— 左边点一台已保存的直接连;
    /// 右边现填一台,敲地址回车或按连接都行 —— 都自动进主机清单,不再有临时设备。
    /// </summary>
    private void ConnectManual() => ConnectManual(HostProtocol.Ssh);

    private void ConnectManual(HostProtocol preset)
    {
        if (!ManualConnectDialog.TryAsk(this, preset, out var dialog))
            return;

        // 两点都走同一个连接中枢:已保存的那台原样去连(清单里那一条不动),
        // 新填的这台先落盘再连,下次就能在清单里点一下直接进。
        var device = dialog.SelectedDevice ?? dialog.Save();
        ConnectDevice(device);
    }

    /// <summary>
    /// 建一块远程画面窗格。握手是同步的,失败由窗格自己把原因画在画面中间 ——
    /// 这里不再 try/catch,免得同一个错误既弹框又画画。
    /// VNC 的尺寸由服务端定,窗格给的两个参数它用不上。
    /// </summary>
    private static RemotePane MakeVncPane(string title, string subtitle, string host, int port, string password,
        ProxyRecord? proxy = null) =>
        new(title, subtitle, (_, _) => VncClient.Connect(host, port, password, AppLog.Write, proxy))
        { Protocol = "vnc" };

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
        })
        { Protocol = "rdp" };

    private void EditDevice(DeviceRecord? device)
    {
        var dialog = new DeviceDialog(device) { Owner = this };
        RunDeviceDialog(dialog);
    }

    /// <summary>
    /// 预填一台新设备进对话框(树上「在此分组新建」:把分组带上)。
    /// asNew 让标题保持「新建设备」—— 预填不是编辑。
    /// </summary>
    private void NewDeviceFrom(DeviceRecord prefill)
    {
        var dialog = new DeviceDialog(prefill, asNew: true) { Owner = this };
        RunDeviceDialog(dialog);
    }

    /// <summary>
    /// 设备对话框的公共后半段:落盘、刷树。
    /// 点了「保存并连接」就紧接着连 —— 刚填的密码直接传过去,
    /// 不再问第二次(主流客户端式一步到位)。
    /// </summary>
    private void RunDeviceDialog(DeviceDialog dialog)
    {
        if (dialog.ShowDialog() != true)
            return;

        DeviceStore.Instance.Upsert(dialog.Record);
        RefreshHosts();

        if (dialog.ConnectAfterSave)
            ConnectDevice(dialog.Record, dialog.EnteredPassword, dialog.EnteredKeyPassphrase);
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

        // 标题栏「收回主窗口」按钮:不关会话,搬回主窗口(和树上收回同一条路)。
        window.ReattachRequested += () => ReattachFromTree(tab);

        // 【关独立窗口 = 连会话一起关】
        //
        // 独立窗口就是一个正常的会话窗口:点 × 就是结束这个会话,
        // 不再自动收回主窗口(用户明确要的语义)。
        // 登记还在 = 用户自己关的窗;收回/关会话/退出这些主动路径
        // 都是先摘登记再关窗,回调里看到没登记就什么也不做,不会重复关。
        window.Closed += (_, _) =>
        {
            if (_detached.Remove(tab, out var closed))
            {
                closed.DetachContent();
                CloseSession(tab);
            }
        };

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

    /// <summary>把独立窗口里的会话收回主窗口的标签栏(主动收回:快捷键/树上入口)。</summary>
    private void ReattachTab(SessionTab tab)    {
        // 找不到登记 = 这个会话已经被彻底关掉了,不能再把画面塞回主窗口。
        if (!_detached.Remove(tab, out var window))
            return;

        window.DetachContent();

        // 会话已经被主窗口关掉了的话,就别往回捞。
        if (!_tabs.Contains(tab))
            return;

        // 收回来的会话直接切过去 —— 分离期间它不在标签条上,
        // 收回时是新出现的标签,不切过去就是「标签多了一个但画面没变」。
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
    /// 先摘登记再关窗 —— 关窗回调看到没登记,就不会走「关窗=关会话」那条路。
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

        // 主窗口可能正收在托盘里(用户是从独立窗口点的「收回主窗口」)——
        // 小窗一关、画面搬回来,主窗口不露出来的话用户等于什么都没看见。
        if (!IsVisible)
            RestoreFromTray();

        ActivateTab(tab);

        // 用户往往是从独立窗口点的收回:小窗没了,主窗口可能还压在别的窗口后面 ——
        // 带到前面,让收回来的会话直接落在眼前(不弹提示,窗口本身就是反馈)。
        Activate();
    }

    private void CloseTab(SessionTab tab)
    {
        // 已分离到独立窗口的会话:先把那个小窗关掉。
        // 先摘登记再关窗 —— 关窗回调看到没登记,就不会再关一遍会话。
        if (_detached.Remove(tab, out var window))
        {
            window.DetachContent();
            window.Close();
        }

        CloseSession(tab);
    }

    /// <summary>关会话本身:断开、摘组、落到相邻标签。不碰独立窗口(调用方负责)。</summary>
    private void CloseSession(SessionTab tab)
    {
        CancelSftpProbe(tab);
        var group = _workspace.GroupOf(tab);
        if (group is null)
            return;

        var index = _tabs.IndexOf(tab);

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
        CancelAllSftpProbes();

        // 独立窗口也得关 —— 它们属于这个会话,主窗口退出时不能留在后台。
        //
        // 先把登记清掉再关窗:关窗回调看到没登记,就不会走「关窗=关会话」,
        // 下面统一 Close 才是唯一的关会话路径。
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
        // 断开不弹右上角提示:终端窗格自己会进可重连态(回车/Ctrl+Shift+R),
        // 状态栏也有红点,不需要再叠一条 toast。
    }

    /// <summary>快捷键/菜单:当前标签的终端断开了就原地重连(历史保留);还连着就什么都不做。</summary>
    private void ReconnectActivePane()
    {
        if (_active?.ActivePane is { CanReconnect: true } pane)
            pane.Reconnect();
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
    /// <summary>左栏的三种内容(旧 Rail.Pane,竖条撤掉后枚举搬进主窗口)。</summary>
    private enum LeftPane
    {
        Sessions,
        Tools,
        Transfers,
    }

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

            // 分了屏才给关闭入口:每块屏的标签条右端一个 ×,
            // 点了这块屏收掉、标签并入邻组 —— 不用先把标签一个个关完。
            if (_workspace.Groups.Count > 1)
                group.StripHost.Children.Add(BuildCloseGroupButton(group));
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

    /// <summary>
    /// 标签条末尾那个「+」:点一下开一个本机 PowerShell,只有这一件事。
    ///
    /// 以前这里弹菜单让人选 PowerShell / 命令提示符,而本机会话本来就只有 PowerShell 一种
    /// (启动时开的也是它)—— 多一次点击,只是为了让用户确认一件没有第二种答案的事。
    /// 现在也不挂右键菜单:想连机器走工具栏「连接」,它一按就把快速连接弹出来。
    /// </summary>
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

        add.Click += (_, _) => NewTab("powershell");

        return add;
    }

    private MenuItem BuildMenuEntry(string header, Action action)
    {
        var item = new MenuItem { Header = header, Style = (Style)FindResource("MenuItemDark") };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>
    /// 标签条右端的「关闭分屏」:收掉这块屏,标签并入邻组,会话不关。
    /// 只在多于一组时出现(见 RebuildTabStrip)。
    /// </summary>
    private Button BuildCloseGroupButton(TabGroup group)
    {
        var glyph = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M4.5,4.5 L11.5,11.5 M11.5,4.5 L4.5,11.5"),
            StrokeThickness = 1.3,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 12,
            Height = 12,
        };
        glyph.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, "TextDimBrush");

        var button = new Button
        {
            Style = (Style)FindResource("ChromeButton"),
            Content = glyph,
            Margin = new Thickness(2, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Height = 24,
            ToolTip = "关闭分屏",
        };
        button.Click += (_, _) => CloseGroup(group);
        return button;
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
            // 主流客户端式直角标签:选中的那个用内容区底色 + 三边描边,
            // 像从标签条里「凸」出来接住下面的画面;没选中的平躺透明。
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(10, 0, 6, 0),
            Margin = new Thickness(0, 0, 2, 0),
            BorderThickness = new Thickness(1, 1, 1, 0),
            Child = row,
            Cursor = Cursors.Hand,

            // 【固定高度、垂直居中】
            //
            // 标签条只有 28px。不写高度的话,Border 会按内容的 DesiredSize 撑,
            // 加上标签条自身的对齐方式,标签会贴着上沿或者溢出。
            // 定成 26px 再居中,视觉上就是一条正常的标签带。
            Height = 26,
            VerticalAlignment = VerticalAlignment.Center,
        };
        chip.SetResourceReference(Border.BorderBrushProperty, active ? "LineStrongBrush" : "Transparent");
        chip.SetResourceReference(Border.BackgroundProperty, active ? "BgBrush" : "Transparent");

        // 单击切换在 StripHost 的 MouseLeftButtonUp 里做(见 AttachTabGesture):
        // Preview 按下时抓了鼠标捕获,同一次按下的冒泡半程会被重定向到捕获元素,
        // chip 自己的 MouseLeftButtonDown 根本收不到 —— 挂在这里是死代码。
        chip.Tag = tab;

        chip.ToolTip = tab.Title;

        // 右键菜单:分离到独立窗口,和拖出来的效果一样。
        chip.MouseRightButtonUp += (_, _) => ShowTabMenu(chip, tab);

        return chip;
    }

    /// <summary>拖拽标签时带的数据:哪个标签、从哪一组拖出来的。</summary>
    private sealed record TabDragPayload(SessionTab Tab, TabGroup Source);

    /// <summary>
    /// 让一组能接住拖过来的标签。
    ///
    /// 落点在标签条上就换组;落在显示区上就换组并切过去 ——
    /// 后者是主流客户端的习惯:把标签甩到某块屏幕中央,那块屏就显示它。
    /// </summary>
    private void AttachGroupDrop(TabGroup group)
    {
        group.StripHost.AllowDrop = true;
        group.ContentHost.AllowDrop = true;

        // 拖拽手势也按组装一次(StripHost 是稳定元素,重建标签条不换它)。
        AttachTabGesture(group);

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
        if (tab.ActivePane is { } logPane)
        {
            if (logPane.IsRecording)
            {
                menu.Items.Add(BuildMenuEntry("停止会话日志录制",
                    () => { logPane.ToggleRecording(); UpdateStatus(); }));
            }
            else
            {
                // 默认路径默认名一键开录,不打扰;想录到别处走另一条,才弹保存对话框。
                menu.Items.Add(BuildMenuEntry("录制会话日志",
                    () => { logPane.ToggleRecording(); UpdateStatus(); }));
                menu.Items.Add(BuildMenuEntry("录制到指定文件…",
                    () =>
                    {
                        var path = PromptRecordingPath(logPane.Title);
                        if (path is null)
                            return;
                        logPane.ToggleRecording(path);
                        UpdateStatus();
                    }));
            }
        }
        menu.Items.Add(new Separator());

        // 远程会话:组合键直接绑到这个标签自己的远端,点哪条就发给这个会话 ——
        // 不用先回工具栏选目标,右键哪个标签就是发给哪个。
        if (tab.Remote is { IsAlive: true } remote)
        {
            menu.Items.Add(BuildSectionHeader("远程按键"));
            foreach (var command in RemoteKeys.All)
            {
                var captured = command;
                menu.Items.Add(BuildMenuEntry(command.Label,
                    () => remote.SendKeyCombo(captured)));
            }
            menu.Items.Add(BuildMenuEntry("自定义…", () => RemoteKeyDialog.Edit(this)));
            menu.Items.Add(new Separator());
        }

        menu.Items.Add(BuildMenuEntry("关闭会话", () => CloseTab(tab)));

        menu.IsOpen = true;
    }

    /// <summary>
    /// 「录制到指定文件…」才走这里:默认目录 session-logs、预填默认名「标题-时间.log」,
    /// 改路径改名都行;点取消返回 null,就不录。
    /// 已存在的文件是追加不是覆盖,所以关掉覆盖警告。
    /// </summary>
    private string? PromptRecordingPath(string title)
    {
        var dir = SessionRecorder.DefaultDirectory;
        Directory.CreateDirectory(dir);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "录制会话日志到",
            InitialDirectory = dir,
            FileName = SessionRecorder.DefaultFileName(title),
            Filter = "会话日志|*.log|所有文件|*.*",
            DefaultExt = ".log",
            AddExtension = true,
            OverwritePrompt = false,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    /// <summary>
    /// 标签的拖拽手势,挂在组的 StripHost 上一套逻辑判到底:
    /// 单击 = 切换;按住拖过阈值后,还在本组标签条内 = 换序/跨组(WPF DragDrop),
    /// 拖出了标签条 = 撕下来单独开窗(会话不重建,连接不断)。
    ///
    /// 【★ 为什么挂在 StripHost 而不是 chip 上】
    /// 单击会触发 ActivateTab → RebuildTabStrip,标签条的子 chip 全部换新 ——
    /// 按下的那个 chip 当场变成孤儿,手势状态(按下原点/捕获)记在它上面就全丢了:
    /// 旧实现里新 chip 没收到过按下却收到 MouseMove,原点还是默认 (0,0),
    /// 位移随便就超阈值,一点标签就飞出一个独立窗口。
    /// StripHost 本身不被重建(只清 Children),Preview 隧道又先于 chip 的激活处理,
    /// 所以在它上面记原点/抓捕获,整个手势期间都稳。
    ///
    /// 【★ 为什么不能用 IsMouseDirectlyOver / IsMouseOver 判「在不在条里」】
    /// 前者只看元素自己不含子元素,鼠标停在 chip 上时永远是 false;
    /// 后者跟着鼠标捕获走不跟真实位置走。直接拿鼠标坐标和标签条矩形比。
    ///
    /// 【★ 阈值必须量「位移」不是「坐标」】
    /// 旧实现拿 e.GetPosition(chip) 的绝对坐标当阈值,按在标签中间时
    /// 坐标本来就大于 4px,第一下 MouseMove 就起拖 —— 点一下也闪拖影。
    /// </summary>
    private void AttachTabGesture(TabGroup group)
    {
        Point? origin = null;
        SessionTab? pressed = null;

        // Preview 隧道:先于 chip 的 ActivateTab(它会重建标签条)执行,
        // 这时视觉树还是完整的,能从事件源上溯找到按的是哪个 chip。
        group.StripHost.PreviewMouseLeftButtonDown += (_, e) =>
        {
            origin = null;
            pressed = null;

            var node = e.OriginalSource as DependencyObject;
            while (node is not null and not Border)
            {
                // 先碰到按钮(标签上的×)就不是拖标签,别把关闭点击当成手势。
                if (node is System.Windows.Controls.Primitives.ButtonBase)
                    return;
                node = VisualTreeHelper.GetParent(node);
            }

            if (node is Border { Tag: SessionTab tab })
            {
                pressed = tab;
                origin = e.GetPosition(null);
                group.StripHost.CaptureMouse();
            }
        };

        group.StripHost.MouseMove += (_, e) =>
        {
            if (origin is not { } start || pressed is not { } tab || e.LeftButton != MouseButtonState.Pressed)
                return;

            var now = e.GetPosition(null);
            if (Math.Abs(now.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(now.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            origin = null;
            pressed = null;
            group.StripHost.ReleaseMouseCapture();

            // 还在本组标签条的矩形里 → 换序/跨组,交给 WPF DragDrop(自带拖影和落点提示)。
            var p = e.GetPosition(group.StripHost);
            if (p.X >= 0 && p.Y >= 0 && p.X <= group.StripHost.ActualWidth && p.Y <= group.StripHost.ActualHeight)
            {
                DragDrop.DoDragDrop(group.StripHost, new TabDragPayload(tab, group), DragDropEffects.Move);
                return;
            }

            // 拖出了标签条 → 撕下来单独开窗。
            DetachTab(tab);
        };

        group.StripHost.MouseLeftButtonUp += (_, _) =>
        {
            var clicked = pressed;
            origin = null;
            pressed = null;
            if (group.StripHost.IsMouseCaptureWithin)
                group.StripHost.ReleaseMouseCapture();

            // 按下到抬起之间没起拖 = 单击:切换会话。
            // 切换必须落在这里而不是 chip 的 MouseLeftButtonDown:Preview 里抓了捕获后,
            // 同一次按下的冒泡事件被重定向到 StripHost,chip 收不到。
            if (clicked is not null)
                ActivateTab(clicked);
        };
    }

    /// <summary>
    /// 状态栏左侧显示当前页面的名字。
    ///
    /// 单壳之后内容区里有好几页,状态栏得告诉用户「我现在看的是哪一页」——
    /// 顶栏没有视图切换按钮了,这个位置就是那个信息。
    /// </summary>
    private string CurrentPageName() => ToolCatalog.PageName(_tool);

    private void UpdateStatus()
    {
        RefreshRemoteKeysButton();
        SplitButton.IsEnabled = false;

        // 状态点默认是灰的(就绪)。有会话断了就转红 —— 颜色是这条提示的一部分。
        StatusDot.SetResourceReference(Shape.FillProperty, "TextFaintBrush");
        StatusSession.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        StatusSession.ToolTip = null;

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

        // 录制中要有明示:状态栏跟一句录到哪个文件,悬停看全路径。
        if (pane.IsRecording)
        {
            var recPath = pane.RecordingPath;
            StatusSession.Text += $" · 录制中 → {System.IO.Path.GetFileName(recPath)}";
            StatusSession.ToolTip = recPath;
        }

        // 远程图形会话不分屏。
        SplitButton.IsEnabled = !_active.IsSplit && _active.Remote is null;
    }

    /// <summary>「远程按键」只服务于远程桌面:一个在线远程会话都没有时藏起来,免得工具栏摆个死键。</summary>
    private void RefreshRemoteKeysButton()
    {
        if (_remoteKeysButton is null)
            return;
        _remoteKeysButton.Visibility = _tabs.Any(t => t.Remote is { IsAlive: true })
            ? Visibility.Visible
            : Visibility.Collapsed;
    }
}
