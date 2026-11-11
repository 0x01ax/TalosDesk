using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TalosDesk.Hosts;
using TalosDesk.Rdp;
using TalosDesk.Remote;
using TalosDesk.Sessions;
using TalosDesk.Theming;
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
    private SessionTab? _active;
    private AppViewKind _view = AppViewKind.Vault;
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

        InitializeComponent();

        // 状态栏右下角放版本号:用户确认装的是哪个包,不用去翻 exe 属性。
        StatusVersion.Text = "v" + AppVersion();

        // 智能体只认当前活动的窗格:切标签、分屏之后不用再通知它。
        AgentHost.PaneProvider = () => _active?.ActivePane;
        AgentHost.SessionProvider = () => _tabs
            .Select(t => t.IsSplit ? $"{t.Title} (分屏)" : t.Title)
            .ToList();

        // 视图自己不建会话:要连接、要新建、要设置,都交回窗口。
        VaultViewHost.ConnectRequested += ConnectDevice;
        VaultViewHost.EditHostRequested += EditDevice;
        VaultViewHost.LocalShellRequested += NewTab;
        VaultViewHost.SettingsRequested += () => AgentHost.ShowSettingsDialog();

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

    // ---- 视图切换 ----

    private void OnShowVault(object sender, RoutedEventArgs e) => ShowView(AppViewKind.Vault);

    private void OnShowTerminal(object sender, RoutedEventArgs e) => ShowView(AppViewKind.Terminal);

    private void OnShowSftp(object sender, RoutedEventArgs e) => ShowView(AppViewKind.Sftp);

    private void ShowView(AppViewKind kind)
    {
        _view = kind;

        VaultViewHost.Visibility = Vis(kind == AppViewKind.Vault);
        TerminalViewHost.Visibility = Vis(kind == AppViewKind.Terminal);
        SftpViewHost.Visibility = Vis(kind == AppViewKind.Sftp);

        ViewVaultButton.Tag = kind == AppViewKind.Vault ? "active" : null;
        ViewTerminalButton.Tag = kind == AppViewKind.Terminal ? "active" : null;
        ViewSftpButton.Tag = kind == AppViewKind.Sftp ? "active" : null;

        // 标签条/分屏只在终端视图里有意义;其它视图这一栏留空,顶栏按钮自己就是当前视图的标识。
        var terminal = kind == AppViewKind.Terminal;
        TabScroll.Visibility = Vis(terminal);

        // 分屏绑在当前窗格上,出了终端视图就没对象可绑;助手是全局的,一直都在。
        SplitButton.Visibility = Vis(terminal);
        ApplyAgentWidth();

        // 终端视图里一个会话都没有时,把新建入口露出来。
        PaneEmpty.Visibility = Vis(terminal && _active is null);

        UpdateStatus();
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

    private void OnOpenSettings(object sender, RoutedEventArgs e) => AgentHost.ShowSettingsDialog();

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
            VaultViewHost.ReloadHosts();
            return;
        }

        if (device.Protocol == HostProtocol.Telnet)
        {
            AddTab(new SessionTab(title,
                () => TerminalPane.Telnet(device.Host, device.Port, title, ProxyStore.Instance.Find(device.ProxyId))));
            DeviceStore.Instance.Touch(device);
            VaultViewHost.ReloadHosts();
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
            VaultViewHost.ReloadHosts();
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
            VaultViewHost.ReloadHosts();
            return;
        }

        var password = DeviceStore.ReadPassword(device);
        if (string.IsNullOrEmpty(password) && !PasswordPrompt.TryAsk(this, device, out password))
            return;

        var captured = password;
        AddTab(new SessionTab(title, () => TerminalPane.Ssh(device, title, captured)));

        DeviceStore.Instance.Touch(device);
        VaultViewHost.ReloadHosts();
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
        VaultViewHost.ReloadHosts();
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
        VaultViewHost.ReloadHosts();
    }

    private void ActivateTab(SessionTab tab)
    {
        _active = tab;
        PaneHost.Children.Clear();
        PaneHost.Children.Add(tab.Root);
        PaneEmpty.Visibility = Visibility.Collapsed;

        UpdateStatus();
        RebuildTabStrip();
        Dispatcher.InvokeAsync(tab.FocusActive, DispatcherPriority.Input);
    }

    private void CloseTab(SessionTab tab)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0)
            return;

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
        if (_tabs.Count > 0)
        {
            ActivateTab(_tabs[Math.Min(index, _tabs.Count - 1)]);
            return;
        }

        PaneEmpty.Visibility = Visibility.Visible;
        ShowView(AppViewKind.Vault);
    }

    private void CloseAllTabs()
    {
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
        foreach (var tab in _tabs)
            TabStrip.Children.Add(BuildTabChip(tab));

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
        chip.MouseLeftButtonDown += (_, _) => ActivateTab(tab);
        return chip;
    }

    private void UpdateStatus()
    {
        SplitButton.IsEnabled = false;

        // 状态点默认是灰的(就绪)。有会话断了就转红 —— 颜色是这条提示的一部分。
        StatusDot.SetResourceReference(Shape.FillProperty, "TextFaintBrush");
        StatusSession.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        if (_view != AppViewKind.Terminal)
        {
            StatusSession.Text = _view == AppViewKind.Vault ? "工作区" : "SFTP";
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
