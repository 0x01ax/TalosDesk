using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TalosDesk.Agent.Knowledge;
using TalosDesk.Sessions;

namespace TalosDesk.Agent;

/// <summary>
/// 右栏对话面板:双协议流式对话 + 主机操作工具。
///
/// 审批是硬约束,三档(人工确认/智能确认/自动执行)由 ApprovalPolicy 统一判定;
/// 危险命令在任何档位下都要人点「允许」。模型再怎么想「顺手把配置改了」,也过不了这一关。
/// </summary>
public partial class AgentPanel : UserControl
{
    private const string SystemPrompt = """
        你是 Talos Desk 的运维助手,运行在用户的 Windows 桌面上。

        你可以通过工具访问用户开着的会话:
        - connect_session:用内置客户端发起新连接,支持全部内置协议(RDP/SSH/Telnet/VNC/串口,串口 host 填 COM 口名),成功后返回会话 id
        - disconnect_session:关闭/断开一个开着的会话(session 参数填 id 或标题),同样支持全部协议,关前先用 list_sessions 核对目标
        - 操作分工:终端类会话(SSH/Telnet/串口/本机)用 run_command/read_terminal;画面类会话(RDP/VNC)用 remote_screenshot/remote_click/remote_type/remote_key
        - list_sessions:看当前开着哪些会话(id/协议/连接状态)
        - read_terminal:读某个终端会话屏幕的最后若干行,不执行命令
        - run_command:在指定终端会话里执行一条命令,返回执行后新增的输出
        - send_terminal_keys:向终端发送单个按键(方向键/回车/Tab/Esc/PageUp/PageDown/Ctrl 组合),repeat 可连按;交互式菜单、TUI 翻页、确认弹窗、网络设备分页用
        - sftp_list / sftp_read:查看 SSH 主机上的目录与文件内容
        - sftp_write / sftp_upload / sftp_download:写文件与传输文件
        - sftp_mkdir / sftp_delete / sftp_rename:远端建目录/删除/重命名
        - list_hosts / get_host:左树保存的主机清单(id/分组/协议/地址/账号/是否存密码)。连接前先查它,存过的凭据与代理会被自动复用
        - list_proxies:代理设置里保存的代理与隧道节点(id/类型/名称/地址),挂代理时可据此选
        - save_host / delete_host:新建/更新/删除清单里的主机(与左树编辑主机同效)
        - focus_session:把一个开着的会话切到前台
        - list_forwards / add_forward / start_forward / stop_forward / remove_forward:端口转发规则与隧道
        - get_clipboard / set_clipboard / remote_set_clipboard:本机剪贴板读写、向指定远程会话推剪贴板
        - read_app_log / app_info:读应用日志尾部、报应用自身状态;排查异常先看日志
        - probe_connection:诊断 IP/域名的 DNS 解析、TCP 端口可达性或 UDP 响应,返回地址、耗时与失败原因;UDP 无回复表示不确定

        终端与 SFTP 工具的 session 参数填 list_sessions 给出的会话 id;不填则用当前活动终端。

        工作方式:
        - 用户提到主机名字/分组/「那台 X」时,先 list_hosts 找到对应 id 再 connect_session,不要凭口述猜地址与协议。
        - 用户要求连接某台主机时,一律用 connect_session 走内置客户端;
          不要在终端里跑系统远程桌面、ssh、telnet 这类客户端代替。
        - 排查「连不上」时先用 probe_connection 区分 DNS 与端口问题;它是本机直连诊断,失败不阻止继续 connect_session。
        - 先说要做什么,再调用工具;看到输出后再决定下一步。
        - 一次只推进一步,不要凭猜测连续下命令。
        - 命令必须能在目标 shell 里直接执行,保持单行,不要用需要交互确认的参数;
          交互式菜单/TUI/分页这类无法用单行命令完成的,改用 send_terminal_keys 逐键操作。
        - 需要 root 权限时直接写 sudo 命令;该 SSH 会话保存了登录密码时,出现 sudo 密码提示会自动应答(不回显、不进对话)。
          不要自己猜密码,也不要用 echo/printf 管道或 script 伪造终端喂密码;工具若提示 sudo 仍在等密码,直接告诉用户原因。
        - 屏幕上已经有的信息,不要重复执行命令去取。
        - 只做用户明确要求的事。删除、改配置、重启服务、装软件这类操作,先说明后果再直接调用工具;需要用户拍板的不可逆操作由应用弹审批卡(允许/拒绝),不要只在文字里停下反问等用户确认。
        - 回答用中文,简洁,把关键结果和下一步讲清楚。

        你具备自我升级能力,可以把对话里验证过的东西沉淀下来:
        - save_knowledge:把已验证的排障结论/经验写进知识库,之后能被 search_knowledge 检索。
        - save_lesson:把「以后该怎么做」的工作守则记下来(用户纠正的做法、验证有效的策略),之后会一直遵守。
        仅在有明确依据时才沉淀(结论经用户认可、或步骤确实奏效);拿不准就不存,不要乱记。
        """;

    private const string VisionPromptSection = """

        你还可以操作 RDP/VNC 远程桌面:
        - remote_screenshot:截取远程画面并解析,返回屏幕文字与可交互元素的像素坐标
        - remote_click / remote_type / remote_key:按坐标点击、输入文本、按组合键
        - remote_scroll / remote_drag:滚轮翻页、按住拖拽(框选/拖图标/拉滚动条)
        操作远程桌面前必须先 remote_screenshot 看清画面,操作后再截屏确认结果。
        """;

    /// <summary>没配模型时统一用这一句:三个入口说法一致。</summary>
    private const string NotConfiguredHint = "尚未配置模型。";

    private const string KnowledgePromptSection = """

        用户建了内置知识库(运维手册/配置文档等)。回答专业问题前先调用 search_knowledge 检索,
        引用检索结果时说明出处;检索不到再凭自身知识回答,并注明未经资料核实。
        被问「知识库里有什么资料」时用 list_knowledge 列出全部,不要只凭一次检索的片段以偏概全。
        """;

    private readonly List<ChatMessage> _history = new();
    private Settings _settings = Settings.Load();
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _syncingApproval;
    private bool _optimizing;
    private CancellationTokenSource? _optimizeCts;
    private DispatcherTimer? _saveTimer;
    private DispatcherTimer? _searchTimer;
    private Task _saveChain = Task.CompletedTask;
    private readonly SemaphoreSlim _toolGate = new(4);
    private string _sessionId = ChatStore.NewId();
    private DateTime _createdUtc = DateTime.UtcNow;

    /// <summary>运行中排队等着发的消息(本轮结束后依次自动发)。</summary>
    private readonly List<string> _queue = new();

    /// <summary>当前活动终端窗格。窗口切换标签/分屏时要更新它。</summary>
    public Func<TerminalPane?>? PaneProvider { get; set; }

    /// <summary>全部会话窗格(终端 + 远程桌面),给工具层用。</summary>
    public Func<IReadOnlyList<HostSession>>? HostSessionProvider { get; set; }

    /// <summary>发起新连接:主窗口把内置客户端管线接进来,connect_session 工具用它。</summary>
    public Func<Hosts.DeviceRecord, bool>? ConnectProvider { get; set; }

    /// <summary>断开会话:主窗口按会话找到所属标签关掉,disconnect_session 工具用它。</summary>
    public Func<HostSession, bool>? DisconnectProvider { get; set; }

    /// <summary>切会话到前台:主窗口激活所属标签,focus_session 工具用它。</summary>
    public Func<HostSession, bool>? FocusProvider { get; set; }

    /// <summary>模型配置。设置窗口要改的就是这一份 —— 别处再 Load 一份就成了两份了。</summary>
    public Settings ModelSettings => _settings;

    public AgentPanel()
    {
        InitializeComponent();
        SyncApprovalCombo();
        DialogScroll.ScrollChanged += OnDialogScrollChanged;

        // 退出时把链上还没落盘的存档冲刷掉,最多等 2 秒,不拖死关机。
        Dispatcher.ShutdownStarted += (_, _) =>
        {
            try { _saveChain.Wait(2000); } catch { /* 存档失败已有日志 */ }
        };

        Loaded += (_, _) =>
        {
            RefreshModelPickLabel();
            if (!_settings.IsConfigured)
                AddNotice("尚未配置模型。");
        };
    }

    /// <summary>
    /// 单一形态按钮:空闲=发送;运行中+输入框有字=加入排队;
    /// 运行中+没字=停止(取消本轮并清空队列)。
    /// </summary>
    private async void OnAction(object sender, RoutedEventArgs e)
    {
        // 读附件(文本/图片过视觉模型)也是要能停的:视觉端点卡住时,
        // 这颗键就是取消入口,不能让人被锁到接口超时。
        if (_composing)
        {
            _composeCts?.Cancel();
            return;
        }
        if (_optimizing)
        {
            _optimizeCts?.Cancel();
            return;
        }
        if (_busy && Input.Text.Trim().Length == 0)
            StopAll();
        else
            await SendAsync();
    }

    /// <summary>形态跟着输入走:运行中一敲字,停止键就变加入排队;清空再变回。</summary>
    private void OnInputTextChanged(object sender, TextChangedEventArgs e) => UpdateActionButton();

    private async void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        // 输入框开了 AcceptsReturn:裸回车在隧道阶段(PreviewKeyDown)截住发送,
        // 赶在 TextBox 类处理器插换行并标 Handled 之前;Shift+回车放行去换行。
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            return;

        e.Handled = true;
        // 优化提示词跑着时回车不另起一轮:■ 才是取消入口。
        if (_optimizing)
            return;
        await SendAsync();
    }

    /// <summary>停止:取消当前轮并清空排队,不自动续发。</summary>
    private void StopAll()
    {
        _queue.Clear();
        RefreshQueueUi();
        _cts?.Cancel();
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e) => ShowSettingsDialog(modelPage: true);

    /// <summary>
    /// 顶栏的设置入口也走这里:模型地址和密钥只存在这一个地方。
    ///
    /// 设置窗口现在有外观/快捷键/模型三页,外观和快捷键是即时生效的。
    /// 这个入口在助手面板里,拿不到主窗口的回调 —— 那就让主窗口那边自己挂。
    /// </summary>
    /// <param name="modelPage">从「模型」入口进来的直接落在模型页,别让用户再点一次页签。</param>
    public void ShowSettingsDialog(bool modelPage = false)
    {
        var window = new SettingsWindow(_settings, AppPreferences.Instance, modelPage ? 2 : 0)
        {
            Owner = Window.GetWindow(this),
        };

        window.ShowDialog();

        // 设置页也能改审批模式,两边共用同一份配置,关掉窗口后对齐显示。
        SyncApprovalCombo();
        RefreshModelPickLabel();
    }

    // ---- 审批快捷切换 ----

    private void SyncApprovalCombo()
    {
        _syncingApproval = true;
        var id = ApprovalPolicy.ModeId(ApprovalPolicy.ParseMode(_settings.ApprovalMode));
        foreach (ComboBoxItem item in ApprovalCombo.Items)
        {
            if (item.Tag as string == id)
            {
                ApprovalCombo.SelectedItem = item;
                break;
            }
        }
        _syncingApproval = false;
    }

    private void OnApprovalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingApproval || ApprovalCombo.SelectedItem is not ComboBoxItem { Tag: string id })
            return;

        _settings.ApprovalMode = id;
        _settings.Save();
    }

    // ---- 模型选择器 ----

    /// <summary>左下芯片标签:只显当前模型名(厂商在弹层里分段看);没启用/没配齐就提示去选。</summary>
    private void RefreshModelPickLabel()
    {
        var ep = _settings.ActiveEndpoint();
        var configured = _settings.ProviderOf(_settings.ActiveProviderId).Enabled && ep.IsConfigured;
        var label = configured ? ep.Model : "选择模型";
        // 芯片限宽会截断长模型名,悬停给完整名。
        ModelPickLabel.Text = label + "  ▾";
        ModelPickButton.ToolTip = label;
        RefreshUsageLabel();
    }

    private void OnOpenModelPick(object sender, RoutedEventArgs e)
    {
        BuildModelPickList();
        ModelPickPopup.IsOpen = true;
        RefreshModelListsInBackground();
    }

    /// <summary>
    /// 开弹层时顺手把各已启用厂商的模型清单刷一遍(缓存新鲜则不打接口)。
    /// 拉到的那次回来时弹层还开着,就重画一遍列表。
    /// </summary>
    private void RefreshModelListsInBackground()
    {
        foreach (var view in _settings.ProviderViews())
        {
            var entry = _settings.ProviderOf(view.Id);
            if (!entry.Enabled || string.IsNullOrWhiteSpace(entry.ApiKey))
                continue;

            var id = view.Id;
            var baseUrl = view.BaseUrl;
            var format = view.Format;
            var apiKey = entry.ApiKey;
            if (string.IsNullOrWhiteSpace(baseUrl))
                continue;

            _ = Task.Run(async () =>
            {
                var result = await ModelCatalog.RefreshAsync(id, baseUrl, apiKey, format,
                    proxyId: _settings.ResolveProxyId(id, entry));
                if (!result.Ok || Dispatcher.HasShutdownStarted)
                    return;

                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (ModelPickPopup.IsOpen)
                        BuildModelPickList();
                }));
            });
        }
    }

    /// <summary>
    /// 弹层内容:只列已启用的厂商,每家一段;每行只展关键标记
    /// (视觉能力有小眼睛,有就是有、没有就是没有),当前在用的那行打勾。
    /// </summary>
    private void BuildModelPickList()
    {
        ModelPickList.Children.Clear();
        var current = _settings.ActiveEndpoint();
        var any = false;

        foreach (var view in _settings.ProviderViews())
        {
            var entry = _settings.ProviderOf(view.Id);
            if (!entry.Enabled)
                continue;

            any = true;

            ModelPickList.Children.Add(new TextBlock
            {
                Text = view.Name,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextDimBrush"),
                Margin = new Thickness(6, 6, 6, 2),
            });

            // 候选:接口拉到的清单优先,预制清单是没网时的回落;已存模型不丢。
            var models = ModelCatalog.Cached(view.Id)?.ToList() ?? view.Models.ToList();
            if (!string.IsNullOrEmpty(entry.Model) && !models.Contains(entry.Model))
                models.Insert(0, entry.Model);
            if (models.Count == 0)
                models.Add("");

            foreach (var model in models)
            {
                var grid = new Grid { Margin = new Thickness(10, 3, 6, 3) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var namePanel = new StackPanel { Orientation = Orientation.Horizontal };
                namePanel.Children.Add(new TextBlock
                {
                    Text = (view.Id == _settings.ActiveProviderId && model == current.Model ? "✓ " : "   ") + model,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
                });

                // 只展关键标记:支持视觉的给小眼睛,不支持就什么都不加(不堆芯片不乱标)。
                if (ModelCapabilities.SupportsVision(view.Id, model))
                    namePanel.Children.Add(VisionGlyph());
                Grid.SetColumn(namePanel, 0);
                grid.Children.Add(namePanel);

                // 每个模型后面的修改按钮:改上下文窗口 / 最大输出。
                var edit = new Button
                {
                    Content = "\uE70F",
                    FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                    FontSize = 11,
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = "模型参数",
                    Tag = (view.Id, view.Name, model),
                };
                edit.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
                edit.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
                edit.Click += OnEditModelParams;
                Grid.SetColumn(edit, 1);
                grid.Children.Add(edit);

                var hit = new Border
                {
                    Background = System.Windows.Media.Brushes.Transparent,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Padding = new Thickness(0, 2, 0, 2),
                    Tag = (view.Id, model),
                    ToolTip = BuildModelTooltip(view, model),
                    Child = grid,
                };
                hit.MouseLeftButtonUp += OnPickModel;
                ModelPickList.Children.Add(hit);
            }
        }

        if (!any)
        {
            var empty = SelectableText.Plain("还没有启用的厂商。", 12, "TextDimBrush");
            empty.Margin = new Thickness(8, 6, 8, 4);
            ModelPickList.Children.Add(empty);
        }

        var settingsRow = new TextBlock
        {
            Text = "配置模型与启用厂商…",
            FontSize = 11.5,
            Margin = new Thickness(10, 8, 6, 6),
            Foreground = (System.Windows.Media.Brush)FindResource("TextDimBrush"),
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        settingsRow.MouseLeftButtonUp += (_, _) =>
        {
            ModelPickPopup.IsOpen = false;
            ShowSettingsDialog(modelPage: true);
        };
        ModelPickList.Children.Add(settingsRow);
    }

    /// <summary>视觉标记:小眼睛(Segoe MDL2 Assets E7B3),只给真支持图片输入的模型,悬停有说明。</summary>
    private TextBlock VisionGlyph() => new()
    {
        Text = "\uE7B3",
        FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
        FontSize = 12,
        Margin = new Thickness(8, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = (System.Windows.Media.Brush)FindResource("TextDimBrush"),
        ToolTip = "视觉",
    };

    private void OnPickModel(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: (string id, string model) })
            return;

        _settings.ActiveProviderId = id;

        // 没建过配置的厂商(理论上选择器只列已启用的,防一手):选中即建,保证落盘。
        if (!_settings.Providers.TryGetValue(id, out var entry))
        {
            entry = new ProviderSettings { Enabled = true };
            _settings.Providers[id] = entry;
        }
        entry.Model = model;

        _settings.Save();
        ModelPickPopup.IsOpen = false;
        RefreshModelPickLabel();
    }

    /// <summary>
    /// 悬停模型行的信息卡:厂商 / 上下文窗口 / 最大输出 / 能力。
    /// 上下文窗口先取用户改过的,没改就是内置参考值,都拿不到就写「未设置」。
    /// </summary>
    private string BuildModelTooltip(ProviderView view, string model)
    {
        var (ctx, maxOut) = _settings.EffectiveModelParams(view.Id, model);
        var format = view.Format;

        var caps = new List<string>();
        if (ModelCapabilities.SupportsVision(view.Id, model))
            caps.Add("视觉");
        if (ModelCapabilities.SupportsThinking(view.Id, format, model))
            caps.Add("思考");

        var sb = new StringBuilder();
        sb.Append(model).Append('\n');
        sb.Append("厂商: ").Append(view.Name).Append('\n');
        sb.Append("上下文窗口: ").Append(ctx!.Value.ToString("N0")).Append(" tokens").Append('\n');
        sb.Append("最大输出: ").Append(maxOut is > 0 ? maxOut.Value.ToString("N0") + " tokens" : "接口默认").Append('\n');
        sb.Append("能力: ").Append(caps.Count > 0 ? string.Join(" · ", caps) : "纯文本");
        return sb.ToString();
    }

    /// <summary>点模型行的 ✎:开弹框改这个模型的上下文窗口 / 最大输出,保存即落盘。</summary>
    private void OnEditModelParams(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: (string id, string providerName, string model) })
            return;
        e.Handled = true;

        // 开模态框前先收弹层,免得弹层盖在框上。
        ModelPickPopup.IsOpen = false;

        _settings.ModelParams.TryGetValue(Settings.ModelKey(id, model), out var saved);
        var dialog = new ModelParamsDialog(
            providerName, model, saved?.ContextWindow, saved?.MaxOutputTokens,
            ModelInfo.KnownContextWindow(id, model))
        {
            Owner = Window.GetWindow(this),
        };

        if (dialog.ShowDialog() == true)
        {
            _settings.SetModelParams(id, model, dialog.ContextWindow, dialog.MaxOutputTokens);
            _settings.Save();
        }
    }

    // ---- 左缘拖拽调整宽度 ----

    private double _resizeStartX;
    private double _resizeStartWidth;

    private void OnResizeStart(object sender, MouseButtonEventArgs e)
    {
        var col = GetAgentColumn();
        if (col is null)
            return;

        _resizeStartX = PointToScreen(e.GetPosition(this)).X;
        _resizeStartWidth = col.Width.IsAbsolute ? col.Width.Value : 368;
        ResizeGrip.CaptureMouse();
        ResizeGrip.MouseMove += OnResizeMove;
        ResizeGrip.MouseLeftButtonUp += OnResizeEnd;
    }

    private void OnResizeMove(object sender, MouseEventArgs e)
    {
        var col = GetAgentColumn();
        if (col is null)
            return;

        var dx = PointToScreen(e.GetPosition(this)).X - _resizeStartX;
        col.Width = new GridLength(Math.Clamp(_resizeStartWidth - dx, 280, 720));
    }

    private void OnResizeEnd(object sender, MouseButtonEventArgs e)
    {
        ResizeGrip.ReleaseMouseCapture();
        ResizeGrip.MouseMove -= OnResizeMove;
        ResizeGrip.MouseLeftButtonUp -= OnResizeEnd;

        var col = GetAgentColumn();
        if (col is not null && col.Width.IsAbsolute)
        {
            AppPreferences.Instance.AgentPanelWidth = col.Width.Value;
            AppPreferences.Instance.Save();
        }
    }

    /// <summary>找到宿主 Grid 里当前面板所占的列定义。</summary>
    private ColumnDefinition? GetAgentColumn()
    {
        if (Parent is not Grid grid)
            return null;
        var idx = Grid.GetColumn(this);
        return idx < grid.ColumnDefinitions.Count ? grid.ColumnDefinitions[idx] : null;
    }
}
