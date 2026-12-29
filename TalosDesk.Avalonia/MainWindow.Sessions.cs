using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using TalosDesk.Hosts;
using TalosDesk.Sessions;
using TalosDesk.TalosLink;
using TalosDesk.Terminal;
using TalosDesk.Theming;
using TalosDesk.Views;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk;

/// <summary>
/// 会话区接线:工作区 / 标签条 / 分屏 / 日志录制 / 本机 shell 命令桥 / 连接中枢。
/// 逻辑对齐 WPF 壳 MainWindow.xaml.cs 的终端部分;未迁移的 SFTP 面板与远程桌面暂不接线。
/// </summary>
public partial class MainWindow
{
    private readonly Workspace _workspace = new();
    private SessionTab? _active;
    private readonly Dictionary<string, int> _kindSerial = new();
    private Net.ShellBridge? _shellBridge;
    private Popup? _tabPopup;

    private List<SessionTab> _tabs => _workspace.AllTabs.ToList();

    /// <summary>启动时初始化会话栈:存盘数据、工作区事件、shell 命令桥,然后开一个本机 PowerShell。</summary>
    private void InitSessions()
    {
        DeviceStore.Instance.Load();
        KeyStore.Instance.Load();
        ProxyStore.Instance.Load();
        ForwardStore.Instance.Load();
        TalosDesk.Notes.NotesStore.Instance.Load();
        Tunnel.SubscriptionStore.Instance.Load();
        Tunnel.SubscriptionSync.Start();

        _workspace.ApplyTheme();
        _workspace.Changed += RebuildTabStrip;
        InitTree();

        // shell 启动脚本先落盘 —— 给本机 shell 装上 telnet 这类系统没有的命令(Linux 版不注入启动脚本)。
        try
        {
#if TALOS_WINDOWS
            Net.ShellBridge.EnsureProfile();
#endif
            _shellBridge = new Net.ShellBridge(HandleShellCommand);
        }
        catch (Exception ex)
        {
            AppLog.Write($"ShellBridge 启动失败: {ex.Message}");
        }

        NewTab("powershell");
    }

    // ---- 会话动作 ----

    /// <summary>左右分屏:把当前标签所在的组劈成两块,新块空着。</summary>
    private void OnSplit(object? sender, RoutedEventArgs e) => SplitWorkspace(GroupDirection.Horizontal);

    private void OnSplitVertical() => SplitWorkspace(GroupDirection.Vertical);

    private void SplitWorkspace(GroupDirection direction)
    {
        var group = _active is not null ? _workspace.GroupOf(_active) : _workspace.Groups.FirstOrDefault();
        if (group is null)
            return;

        _workspace.Split(group, direction);
        RebuildTabStrip();
        UpdateStatus();
    }

    private void CloseActiveGroup()
    {
        var group = _active is not null ? _workspace.GroupOf(_active) : _workspace.Groups.LastOrDefault();
        if (group is not null)
            CloseGroup(group);
    }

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

    private void CloseActiveTab()
    {
        if (_active is { } tab)
            CloseTab(tab);
    }

    /// <summary>工具栏「断开」:关掉当前标签就是断开会话。</summary>
    private void DisconnectActiveTab()
    {
        if (_active is { } tab)
            CloseTab(tab);
    }

    /// <summary>「关闭」这一个动作:关的是眼前这一页;工具页被盖住时先退回会话画面。</summary>
    private void CloseCurrent()
    {
        if (_view != AppViewKind.Terminal)
            ClosePage();
        else
            CloseActiveTab();
    }

    private void ClosePage()
    {
        // 只挑还在主窗口里的会话 —— 分离出去的切过去等于「按了没反应」。
        var tab = _active is { } active && !_detached.ContainsKey(active)
            ? active
            : _tabs.FirstOrDefault(t => !_detached.ContainsKey(t));
        if (tab is not null)
        {
            ActivateTab(tab);
            return;
        }

        ShowView(AppViewKind.Terminal);
    }

    private void CycleTab(int delta)
    {
        // 只循环还在主窗口里的会话 —— 分离出去的不在屏幕上,循环到它就是「按了没反应」。
        var visible = _tabs.Where(t => !_detached.ContainsKey(t)).ToList();
        if (visible.Count == 0)
            return;

        var index = _active is null ? 0 : visible.IndexOf(_active);
        if (index < 0)
            index = 0;

        index = (index + delta + visible.Count) % visible.Count;
        ActivateTab(visible[index]);
    }

    private void NewTab(string kind)
    {
#if TALOS_WINDOWS
        var name = kind == "cmd" ? "Command Prompt" : "PowerShell";
#else
        // Linux 上的本机终端只有一个 shell 形态,不再区分 cmd / PowerShell 名称。
        var name = "Terminal";
#endif
        _kindSerial.TryGetValue(kind, out var serial);
        _kindSerial[kind] = ++serial;
        var title = serial == 1 ? name : $"{name} {serial}";

        var tab = new SessionTab(title, () => TerminalPane.Local(kind, title));
        AddTab(tab);
    }

    private void AddTab(SessionTab tab)
    {
        tab.PaneExited += OnPaneExited;

        // 远程图形标签:剪贴板、状态栏、标签条、工具栏按钮都在此接线。
        WireRemoteTab(tab);

        tab.PaneRevived += (_, _) =>
        {
            // 原地重连成功:状态栏的「已断开」撤掉,标签条红点恢复。
            UpdateStatus();
            RebuildTabStrip();
        };
        tab.PaneActivated += (_, _) =>
        {
            // 【只刷状态栏,不重铺标签条/布局】
            // 同 RemoteActivated:激活窗格不改变结构,重铺会把含焦点的窗格
            // 从可视树上摘下来 → Avalonia 清焦点 → 键盘托管释放、按键掉回本机。
            UpdateStatus();
        };
        tab.PaneGridChanged += (t, _) =>
        {
            if (ReferenceEquals(_active, t))
                UpdateStatus();
        };

        // SSH 连上 → 探测并自动展开文件面板;断开 → 收掉。
        tab.SshConnected += OnSshConnected;
        tab.SshDisconnected += OnSshDisconnected;

        // shell 报目录(OSC 7)→ 文件面板跟着 cd 走。
        tab.WorkingDirectoryChanged += OnShellDirectoryChanged;

        // 新标签落在哪:先落空的组(刚分出来的屏),再落当前组,最后落末尾组。
        var emptyGroup = _workspace.Groups.FirstOrDefault(g => g.Tabs.Count == 0);
        var group = emptyGroup
                    ?? (_active is not null ? _workspace.GroupOf(_active) : null)
                    ?? _workspace.TargetForNewTab();

        group.Add(tab);

        var shortcuts = BuildTerminalShortcuts(AppPreferences.Instance);
        foreach (var pane in tab.Panes)
            pane.Terminal.SetCustomShortcuts(shortcuts);

        ShowView(AppViewKind.Terminal);
        ActivateTab(tab);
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
            var fallback = _tabs.FirstOrDefault(t => !_detached.ContainsKey(t));
            if (fallback is not null)
            {
                ActivateTab(fallback);
                return;
            }

            _active = null;
            PaneHost.Children.Clear();
            PaneEmpty.IsVisible = true;
            UpdateStatus();
            RebuildTabStrip();
            return;
        }

        _active = tab;

        var group = _workspace.GroupOf(tab);
        if (group is not null)
        {
            group.Activate(tab);
            group.ShowContent(t => !_detached.ContainsKey(t));
        }

        PaneEmpty.IsVisible = false;

        if (_view != AppViewKind.Terminal)
            ShowView(AppViewKind.Terminal);
        else
        {
            UpdateStatus();
            RebuildTabStrip();
        }

        Dispatcher.UIThread.Post(tab.FocusActive, DispatcherPriority.Input);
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

    private void CloseSession(SessionTab tab)
    {
        var group = _workspace.GroupOf(tab);
        if (group is null)
            return;

        var index = _tabs.IndexOf(tab);

        var talosLink = ReferenceEquals(tab, _talosLinkTab);
        if (talosLink)
        {
            _talosLinkTab = null;
            _talosLinkView = null;
        }

        tab.Close();
        group.Remove(tab);

        if (talosLink)
            ApplyTalosLinkSharing(false);

        // 组里一个标签都不剩了,就把这块屏收掉;只剩一组时不能拆。
        if (group.Tabs.Count == 0 && _workspace.Groups.Count > 1)
            _workspace.Remove(group);

        if (!ReferenceEquals(_active, tab))
        {
            RebuildTabStrip();
            return;
        }

        _active = null;

        // 相邻位置的那个可能正好是分离出去的 —— 它不在主窗口显示,
        // 切过去就等于「画面空着但状态栏说有个会话」。挑离关掉位置最近的可见标签。
        var all = _tabs;
        var visible = all
            .Where(t => !_detached.ContainsKey(t))
            .OrderBy(t => Math.Abs(all.IndexOf(t) - index))
            .FirstOrDefault();

        if (visible is not null)
        {
            ActivateTab(visible);
            return;
        }

        PaneEmpty.IsVisible = true;
        ShowView(AppViewKind.Terminal);
    }

    private void CloseOtherTabs()
    {
        if (_active is null)
            return;

        foreach (var tab in _tabs.Where(t => !ReferenceEquals(t, _active)).ToList())
            CloseTab(tab);
    }

    private void CloseAllTabsInWindow()
    {
        // 只关主窗口里的会话;分离出去的留在它们自己的窗口里。
        foreach (var tab in _tabs.Where(t => !_detached.ContainsKey(t)).ToList())
            CloseTab(tab);
    }

    private void CloseAllTabs()
    {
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

        foreach (var group in _workspace.Groups.ToList())
            group.Clear();

        _active = null;
    }

    private void OnPaneExited(SessionTab tab, TerminalPane pane, int code)
    {
        AppLog.Write($"{pane.Title} 退出 code={code}");
        UpdateStatus();
        RebuildTabStrip();
    }

    private void ReconnectActivePane()
    {
        if (_active?.ActivePane is { CanReconnect: true } pane)
            pane.Reconnect();
        else if (_active?.Remote is { IsAlive: false } remote)
            remote.Reconnect();
    }

    // ---- 剪贴板与查找 ----

    private async void CopyFromTerminal()
    {
        var pane = _active?.ActivePane;
        if (pane is null)
            return;

        var text = pane.GetSelectedText();
        if (string.IsNullOrEmpty(text))
        {
            Notify(Loc.T("先在终端里选中一段文字"), null, ToastKind.Info);
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;

        try
        {
            await clipboard.SetTextAsync(text);
        }
        catch
        {
            Notify(Loc.T("剪贴板被占用"), null, ToastKind.Info);
            return;
        }

        Notify(Loc.T("已复制"), Loc.T($"{text.Length} 个字符"), ToastKind.Success);
    }

    private async void PasteToTerminal()
    {
        var pane = _active?.ActivePane;
        if (pane is null)
            return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;

        string? text;
        try
        {
            text = await clipboard.TryGetTextAsync();
        }
        catch
        {
            text = null;
        }

        if (string.IsNullOrEmpty(text))
        {
            Notify(Loc.T("剪贴板里没有文字"), null, ToastKind.Info);
            return;
        }

        pane.Send(text);
    }

    private void FindInTerminal() => _active?.ActivePane?.ShowSearch();

    /// <summary>代码片段页「发送到终端」:写进当前会话窗格,并把画面切回该标签。</summary>
    private void SendSnippetToTerminal(string input)
    {
        var pane = _active?.ActivePane;
        if (pane is null || !pane.IsAlive)
        {
            Notify(Loc.T("没有可用的终端会话"), Loc.T("先打开一个会话再发送片段"), ToastKind.Info);
            return;
        }

        pane.Send(input);
        ActivateTab(_active!);
    }

    // ---- 标签条 ----

    private void RebuildTabStrip()
    {
        foreach (var group in _workspace.Groups)
        {
            group.StripHost.Children.Clear();

            // 分离出去的会话不在这一组的标签条上 —— 它已经有了自己的独立窗口,
            // 这边再留一个标签就是「同一个会话出现两次」。
            foreach (var tab in group.Tabs)
            {
                if (_detached.ContainsKey(tab))
                    continue;

                group.StripHost.Children.Add(BuildTabChip(group, tab));
            }

            group.StripHost.Children.Add(BuildAddButton());

            // 分了屏才给关闭入口:每块屏的标签条右端一个 ×。
            if (_workspace.Groups.Count > 1)
                group.StripHost.Children.Add(BuildCloseGroupButton(group));
        }

        _workspace.LayoutInto(PaneHost);

        // 每组显示自己当前那个标签的画面。分离出去的不挂 —— 它的画面在独立窗口里。
        foreach (var group in _workspace.Groups)
            group.ShowContent(t => !_detached.ContainsKey(t));

        var multi = _workspace.Groups.Count > 1;
        foreach (var tab in _tabs)
            tab.IsSplit = multi;

        RebuildSessionTree();
    }

    private Button BuildAddButton()
    {
        var add = new Button { Classes = { "tabAdd" } };
        var icon = new Path
        {
            Classes = { "glyph", "glyphFit" },
            Width = 10,
            Height = 10,
            Fill = Brushes.Transparent,
            Data = ThemeLookup.IconGeometry("IconPlus"),
        };
        icon.Bind(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = add });
        add.Content = icon;
        ToolTip.SetTip(add, Loc.T("新建会话"));
        add.Click += (_, _) => NewTab("powershell");
        return add;
    }

    private Button BuildCloseGroupButton(TabGroup group)
    {
        var button = new Button { Classes = { "tabAdd" }, Margin = new Thickness(2, 0, 0, 0) };
        var glyph = new Path
        {
            Classes = { "glyph", "glyphFit" },
            Width = 9,
            Height = 9,
            Fill = Brushes.Transparent,
            Data = ThemeLookup.IconGeometry("IconX"),
        };
        glyph.Bind(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = button });
        button.Content = glyph;
        ToolTip.SetTip(button, Loc.T("关闭分屏"));
        button.Click += (_, _) => CloseGroup(group);
        return button;
    }

    private Border BuildTabChip(TabGroup group, SessionTab tab)
    {
        var active = ReferenceEquals(tab, group.Active);

        var dot = new Ellipse
        {
            Width = 5,
            Height = 5,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = ThemeLookup.Brush(tab.IsDisconnected ? "DangerBrush" : tab.IsAlive ? "OkBrush" : "TextFaintBrush"),
        };

        var title = new TextBlock
        {
            Text = tab.Title,
            FontSize = 10.5,
            FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeLookup.Brush(active ? "TextBrush" : "TextDimBrush"),
        };

        var close = new Button { Classes = { "tabClose" }, Focusable = false };
        var cross = new Path
        {
            Classes = { "glyph", "glyphFit" },
            Width = 9,
            Height = 9,
            Fill = Brushes.Transparent,
            Data = ThemeLookup.IconGeometry("IconX"),
        };
        cross.Bind(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = close });
        close.Content = cross;
        close.Click += (_, _) => CloseTab(tab);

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
            Classes = { "tabChip" },
            Child = row,
        };
        if (active)
        {
            chip.Classes.Add("active");
            chip.Background = ThemeLookup.Brush("TabActiveBrush");
            chip.BorderBrush = ThemeLookup.Brush("TabActiveLineBrush");
        }
        chip.Tag = tab;
        ToolTip.SetTip(chip, tab.Title);

        chip.PointerPressed += (_, e) =>
        {
            var props = e.GetCurrentPoint(chip).Properties;
            if (props.IsRightButtonPressed)
            {
                e.Handled = true;
                ShowTabMenu(chip, tab);
                return;
            }

            if (props.IsLeftButtonPressed && !IsInsideButton(e.Source))
                ActivateTab(tab);
        };

        return chip;
    }

    // ---- 标签右键菜单 ----

    private void ShowTabMenu(Control target, SessionTab tab)
    {
        CloseTabMenu();

        MenuEntry Item(string header, Action action) =>
            new(header, () =>
            {
                CloseTabMenu();
                action();
            });

        var entries = new List<MenuEntry>();
        entries.Add(Item(Loc.T("分离到独立窗口"), () => DetachTab(tab)));
        if (tab.ActivePane is { } logPane)
        {
            if (logPane.IsRecording)
            {
                entries.Add(Item(Loc.T("停止会话日志录制"), () =>
                {
                    logPane.ToggleRecording();
                    UpdateStatus();
                }));
            }
            else
            {
                entries.Add(Item(Loc.T("录制会话日志"), () =>
                {
                    logPane.ToggleRecording();
                    UpdateStatus();
                }));
                entries.Add(Item(Loc.T("录制到指定文件…"), () => PromptRecordingPath(logPane)));
            }
        }

        entries.Add(new MenuEntry(""));

        // 远程会话:组合键直接绑到这个标签自己的远端,点哪条就发给这个会话 ——
        // 不用先回工具栏选目标,右键哪个标签就是发给哪个。
        AddRemoteKeyEntries(entries, tab, (header, action) => Item(header, action));

        entries.Add(Item(Loc.T("关闭会话"), () => CloseTab(tab)));

        var popup = new Popup
        {
            Child = BuildMenuPanel(new TopMenu("", entries)),
            PlacementTarget = target,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            VerticalOffset = -5,
            HorizontalOffset = -8,
            IsLightDismissEnabled = true,
        };
        popup.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_tabPopup, popup))
                return;

            _tabPopup = null;
            MenuPopupHost.Children.Remove(popup);
        };

        _tabPopup = popup;
        MenuPopupHost.Children.Add(popup);
        popup.IsOpen = true;
    }

    private void CloseTabMenu()
    {
        var popup = _tabPopup;
        _tabPopup = null;
        if (popup is null)
            return;

        popup.IsOpen = false;
        MenuPopupHost.Children.Remove(popup);
    }

    /// <summary>「录制到指定文件…」:默认目录 session-logs、预填默认名,取消就不录。</summary>
    private async void PromptRecordingPath(TerminalPane pane)
    {
        try
        {
            var dir = SessionRecorder.DefaultDirectory;
            Directory.CreateDirectory(dir);

            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null)
                return;

            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.T("录制会话日志到"),
                SuggestedFileName = SessionRecorder.DefaultFileName(pane.Title),
                SuggestedStartLocation = await storage.TryGetFolderFromPathAsync(dir),
                DefaultExtension = "log",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType(Loc.T("会话日志")) { Patterns = new[] { "*.log" } },
                    FilePickerFileTypes.All,
                },
                ShowOverwritePrompt = false,
            });

            var path = file?.TryGetLocalPath();
            if (string.IsNullOrEmpty(path))
                return;

            pane.ToggleRecording(path);
            UpdateStatus();
        }
        catch (Exception ex)
        {
            AppLog.Write($"选择录制文件失败: {ex.Message}");
        }
    }

    // ---- 本机 shell 命令桥 / 连接中枢 ----

    /// <summary>
    /// shell 桥在管道线程上调进来。命令里有对话框(密码 / 私钥口令 / 快速连接),
    /// 必须回到 UI 线程跑;阻塞等它跑完再回给 shell,和 WPF 的同步桥同一手感。
    /// </summary>
    private string HandleShellCommand(string line)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return OnShellCommandAsync(line).GetAwaiter().GetResult();

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                tcs.TrySetResult(await OnShellCommandAsync(line));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task.GetAwaiter().GetResult();
    }

    private async Task<string> OnShellCommandAsync(string line)
    {
        var device = Net.ShellBridge.ParseCommand(line, out var error);
        if (device is null)
        {
            // 裸命令(只敲 ssh/telnet/rdp/vnc/com):空 error 是弹窗暗号 ——
            // 开快速连接对话框并预置协议,地址/账号/密码在弹窗里填。
            if (error.Length == 0 && Net.ShellBridge.BareProtocol(line) is { } preset)
            {
                var opened = _tabs.Count;
                await ConnectManualAsync(preset);
                return _tabs.Count > opened ? "ok" : Loc.T("err 连接未建立(已取消或参数不足)");
            }

            return "err " + error;
        }

        var before = _tabs.Count;
        await ConnectDeviceAsync(device);

        // 取消密码弹窗/认证前置校验不过时不会开标签:给 shell 一句回执,
        // 不然用户敲完命令看着没反应,以为命令丢了。
        return _tabs.Count > before ? "ok" : Loc.T("err 连接未建立(已取消或参数不足)");
    }

    private async Task<bool> ConnectDeviceAsync(DeviceRecord device, string? passwordOverride = null, string? keyPassphraseOverride = null)
    {
        var title = string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

        // TalosLink:协助码与验证码存在加密凭据里,有地址走地址(IP/域名),没有地址走局域网发现。
        if (device.Protocol == HostProtocol.TalosLink)
        {
            var code = TalosLinkView.ReadCode(FirstNonEmpty(passwordOverride, DeviceStore.ReadPassword(device)) ?? "");
            if (code.Length == 0 && !TalosAddress.TryParse(device.Host, out _, out _))
            {
                Notify(Loc.T("请输入协助码"), null, ToastKind.Info);
                return false;
            }
            var verifyCode = TalosLinkView.ReadVerify(DeviceStore.ReadTalosVerify(device) ?? "");
            if (verifyCode.Length == 0)
            {
                Notify(Loc.T("请输入验证码"), null, ToastKind.Info);
                return false;
            }

            var linkTitle = !string.IsNullOrWhiteSpace(device.Name) ? device.Name
                : !string.IsNullOrWhiteSpace(device.Host) ? device.Host : device.ProtocolName;
            var view = new TalosLinkSessionView(code, verifyCode, device.Host, device.TalosViewOnly ? TalosMode.View : TalosMode.Control);
            var linkTab = new SessionTab(linkTitle, view);
            view.CloseRequested += () => { if (_tabs.Contains(linkTab)) CloseTab(linkTab); };
            view.StatusUpdated += () => { if (ReferenceEquals(_active, linkTab)) UpdateStatus(); };
            AddTab(linkTab);
            DeviceStore.Instance.Touch(device);
            return true;
        }

        // 串口和 Telnet 没有认证环节,也不碰密码存储,拿参数直接开。
        if (device.Protocol == HostProtocol.Serial)
        {
            var serial = new SessionTab(title, () => TerminalPane.Serial(device.Host, device.BaudRate, title));
            AddTab(serial);
            DeviceStore.Instance.Touch(device);
            return true;
        }

        if (device.Protocol == HostProtocol.Telnet)
        {
            var telnet = new SessionTab(title,
                () => TerminalPane.Telnet(device.Host, device.Port, title, ProxyStore.Instance.Find(device.ProxyId)));
            AddTab(telnet);
            DeviceStore.Instance.Touch(device);
            return true;
        }

        // VNC 只有密码。设备里存过就直接用,没存就当场问一次。
        if (device.Protocol == HostProtocol.Vnc)
        {
            var vncPassword = FirstNonEmpty(passwordOverride, DeviceStore.ReadPassword(device));
            if (string.IsNullOrEmpty(vncPassword))
            {
                if (await AskPasswordAsync(device) is not { } typed)
                    return false;
                vncPassword = typed;
            }

            AddTab(new SessionTab(title, MakeVncPane(title, $"{device.Host}:{device.Port}", device.Host,
                device.Port, vncPassword, ProxyStore.Instance.Find(device.ProxyId))));
            DeviceStore.Instance.Touch(device);
            return true;
        }

        // RDP 要「账号 + 密码」,没有只给密码就能进的情况。
        if (device.Protocol == HostProtocol.Rdp)
        {
            var rdpPassword = FirstNonEmpty(passwordOverride, DeviceStore.ReadPassword(device));
            if (string.IsNullOrEmpty(rdpPassword) || string.IsNullOrWhiteSpace(device.User))
            {
                if (await AskPasswordAsync(device) is not { } typed)
                    return false;
                rdpPassword = typed;
            }

            AddTab(new SessionTab(title, MakeRdpPane(title, $"{device.Host}:{device.Port}", device.Host,
                device.Port, device.User, rdpPassword, ProxyStore.Instance.Find(device.ProxyId), device)));
            DeviceStore.Instance.Touch(device);
            return true;
        }

        var hasKey = !string.IsNullOrWhiteSpace(device.KeyPath);
        var password = FirstNonEmpty(passwordOverride, DeviceStore.ReadPassword(device));
        // 纯私钥登录不强制账户密码;但用户名仍然必须明确。
        if (string.IsNullOrWhiteSpace(device.User) || (!hasKey && string.IsNullOrEmpty(password)))
        {
            var typed = await AskPasswordAsync(device);
            if (typed is null)
                return false;
            password = typed;
        }

        var keyPassphrase = keyPassphraseOverride ?? DeviceStore.ReadKeyPassphrase(device);
        if (hasKey && keyPassphraseOverride is null && string.IsNullOrEmpty(keyPassphrase))
        {
            var passphrase = await PasswordPrompt.TryAskKeyPassphraseAsync(this, device);
            if (passphrase is null)
                return false;
            keyPassphrase = passphrase;
        }

        var sshKeyPassphrase = keyPassphrase ?? "";
        var sshTab = new SessionTab(title, () => TerminalPane.Ssh(device, title, password ?? "", sshKeyPassphrase));
        AddTab(sshTab);
        DeviceStore.Instance.Touch(device);
        return true;
    }

    /// <summary>问一次账户密码。null = 用户取消;空串是合法的密码输入。</summary>
    private async Task<string?> AskPasswordAsync(DeviceRecord device)
    {
        var prompt = new PasswordPrompt(device);
        if (await prompt.ShowDialog<bool>(this) != true)
            return null;

        var password = prompt.Password;
        if (prompt.NeedsUser)
            device.User = prompt.User;

        if (prompt.Remember && DeviceStore.Instance.Devices.Any(d => d.Id == device.Id))
        {
            device.RememberPassword = true;
            DeviceStore.WritePassword(device, password);
            DeviceStore.Instance.Upsert(device);
        }

        return password;
    }

    /// <summary>
    /// 快速连接:一页两个通道 —— 左边点一台已保存的直接连;
    /// 右边现填一台,敲地址回车或按连接都行 —— 都自动进主机清单,不再有临时设备。
    /// </summary>
    private void ConnectManual() => _ = ConnectManualAsync(HostProtocol.Ssh);

    private async Task ConnectManualAsync(HostProtocol preset)
    {
        if (await ManualConnectDialog.TryAskAsync(this, preset) is not { } dialog)
            return;

        // 两点都走同一个连接中枢:已保存的那台原样去连(清单里那一条不动),
        // 新填的这台先落盘再连,下次就能在清单里点一下直接进。
        var device = dialog.SelectedDevice;
        if (device is null)
        {
            device = dialog.Save();
            // 新落盘的主机要单独刷一下左树 —— 切标签只刷会话行,不再顺带重画主机清单。
            RefreshHosts();
        }

        await ConnectDeviceAsync(device);
    }

    private void NewHost() => _ = EditDeviceAsync(null);

    private async Task EditDeviceAsync(DeviceRecord? device, bool asNew = false)
    {
        var dialog = new DeviceDialog(device, asNew);
        await RunDeviceDialogAsync(dialog);
    }

    /// <summary>
    /// 设备对话框的公共后半段:落盘。
    /// 点了「保存并连接」就紧接着连 —— 刚填的密码直接传过去,
    /// 不再问第二次(主流客户端式一步到位)。
    /// </summary>
    private async Task RunDeviceDialogAsync(DeviceDialog dialog)
    {
        if (await dialog.ShowDialog<bool>(this) != true)
            return;

        DeviceStore.Instance.Upsert(dialog.Record);
        RefreshHosts();

        if (dialog.ConnectAfterSave)
            await ConnectDeviceAsync(dialog.Record, dialog.EnteredPassword, dialog.EnteredKeyPassphrase);
    }

    private static string? FirstNonEmpty(string? first, string? second) =>
        !string.IsNullOrEmpty(first) ? first : second;

    // ---- 终端快捷键 ----

    /// <summary>
    /// 收集用户改过的终端快捷键。
    /// 默认的那些在 TerminalView 里硬编码着(Ctrl+C 没选区时是中断,这约定不能被改掉)。
    /// </summary>
    private static Dictionary<KeyGesture, TerminalView.TerminalShortcut> BuildTerminalShortcuts(AppPreferences prefs)
    {
        var result = new Dictionary<KeyGesture, TerminalView.TerminalShortcut>();

        foreach (var (actionId, action) in new (string, TerminalView.TerminalShortcut)[]
                 {
                     ("term.copy", TerminalView.TerminalShortcut.Copy),
                     ("term.paste", TerminalView.TerminalShortcut.Paste),
                     ("pane.search", TerminalView.TerminalShortcut.Search),
                     ("term.clear", TerminalView.TerminalShortcut.Clear),
                 })
        {
            var catalog = ShortcutCatalog.Find(actionId);
            if (catalog is null)
                continue;

            var text = prefs.GetShortcut(actionId, catalog.DefaultGesture);

            // 用户没改过就跳过 —— 默认键位由终端自己处理,不用重复登记。
            if (text == catalog.DefaultGesture)
                continue;

            var gesture = AppPreferencesAvalonia.Parse(text);
            if (gesture is null)
                continue;

            result[gesture] = action;
        }

        return result;
    }

    // ---- 状态栏 ----

    private void UpdateStatus()
    {
        RefreshRemoteKeysButton();

        if (SplitButton is not null)
            SplitButton.IsEnabled = false;

        // 状态点默认是灰的(就绪);有会话断了就转红。
        var faint = BrushOf("TextFaintBrush");
        StatusDot.Fill = faint;
        StatusSession.Foreground = faint;
        ToolTip.SetTip(StatusSession, null);

        if (_view != AppViewKind.Terminal)
        {
            StatusSession.Text = _view switch
            {
                AppViewKind.Vault => ToolCatalog.PageName(_tool),
                _ => Loc.T("文件传输"),
            };
            StatusSize.Text = "— × —";
            return;
        }

        // 自定义整页会话(TalosLink):显示真实远端画幅与生死状态,不再写死 — × —。
        if (_active?.Content is not null)
        {
            StatusSession.Text = _active.Title;
            StatusSize.Text = "— × —";
            if (_active.Content is TalosLinkSessionView linkSession && linkSession.Pane is { } linkPane)
            {
                var (w, h) = linkPane.ScreenSize;
                if (linkPane.IsAlive && linkSession.RouteDisplay.Length != 0) StatusSession.Text += " · " + linkSession.RouteDisplay;
                StatusSize.Text = w > 0 && h > 0 ? $"{w} × {h}" : "— × —";
                if (!linkPane.IsAlive)
                {
                    var danger = BrushOf("DangerBrush");
                    StatusDot.Fill = danger;
                    StatusSession.Foreground = danger;
                    StatusSession.Text += Loc.T(" · 已断开");
                }
            }
            return;
        }

        // 远程图形会话(VNC/RDP):尺寸是远端桌面像素,状态的生死看会话。
        if (_active?.Remote is { } remote)
        {
            var (width, height) = remote.ScreenSize;
            StatusSize.Text = width > 0 && height > 0 ? $"{width} × {height}" : "— × —";
            StatusSession.Text = _active.IsSplit
                ? Loc.T($"{remote.Title} · {remote.Subtitle} · 分屏")
                : Loc.T($"{remote.Title} · {remote.Subtitle}");

            if (!remote.IsAlive)
            {
                var danger = BrushOf("DangerBrush");
                StatusDot.Fill = danger;
                StatusSession.Foreground = danger;
                StatusSession.Text += Loc.T(" · 已断开");
            }

            // 远程画面不拆屏(一个标签就是一整块桌面)。
            if (SplitButton is not null)
                SplitButton.IsEnabled = false;
            return;
        }

        var pane = _active?.ActivePane;
        if (_active is null || pane is null)
        {
            StatusSession.Text = Loc.T("没有会话");
            StatusSize.Text = "— × —";
            return;
        }

        var (cols, rows) = pane.Terminal.GridSize;
        StatusSize.Text = $"{cols} × {rows}";
        StatusSession.Text = _active.IsSplit
            ? Loc.T($"{pane.Title} · {pane.Subtitle} · 分屏")
            : Loc.T($"{pane.Title} · {pane.Subtitle}");

        // 本机 shell 退出是正常收工,不标红;远端会话断了才要标。
        if (!pane.IsLocal && !pane.IsAlive)
        {
            var danger = BrushOf("DangerBrush");
            StatusDot.Fill = danger;
            StatusSession.Foreground = danger;
            StatusSession.Text += Loc.T(" · 已断开");
        }

        // 录制中要有明示:状态栏跟一句录到哪个文件,悬停看全路径。
        if (pane.IsRecording)
        {
            var recPath = pane.RecordingPath;
            StatusSession.Text += Loc.T($" · 录制中 → {System.IO.Path.GetFileName(recPath)}");
            ToolTip.SetTip(StatusSession, recPath);
        }

        if (SplitButton is not null && _active is not null)
            SplitButton.IsEnabled = !_active.IsSplit;
    }
}
