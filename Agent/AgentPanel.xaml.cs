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
        - disconnect_session:关闭/断开一个开着的会话(session 参数填 id 或标题),同样支持全部协议,关前先跟用户确认目标
        - 操作分工:终端类会话(SSH/Telnet/串口/本机)用 run_command/read_terminal;画面类会话(RDP/VNC)用 remote_screenshot/remote_click/remote_type/remote_key
        - list_sessions:看当前开着哪些会话(id/协议/连接状态)
        - read_terminal:读某个终端会话屏幕的最后若干行,不执行命令
        - run_command:在指定终端会话里执行一条命令,返回执行后新增的输出
        - sftp_list / sftp_read:查看 SSH 主机上的目录与文件内容
        - sftp_write / sftp_upload / sftp_download:写文件与传输文件
        - sftp_mkdir / sftp_delete / sftp_rename:远端建目录/删除/重命名
        - list_hosts / get_host:左树保存的主机清单(id/分组/协议/地址/账号/是否存密码)。连接前先查它,存过的凭据与代理会被自动复用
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
        - 命令必须能在目标 shell 里直接执行,保持单行,不要用需要交互确认的参数。
        - 屏幕上已经有的信息,不要重复执行命令去取。
        - 只做用户明确要求的事。删除、改配置、重启服务、装软件这类操作,先说明后果。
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
    private const string NotConfiguredHint = "先在左下选择模型;没启用厂商的话,到「模型」里启用并填写 API Key。";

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
                AddNotice("尚未配置模型。点左下模型选择器或右上角「模型」,启用厂商并填写 API Key。");
        };
    }

    /// <summary>
    /// 单一形态按钮:空闲=发送;运行中+输入框有字=加入排队;
    /// 运行中+没字=停止(取消本轮并清空队列)。
    /// </summary>
    private async void OnAction(object sender, RoutedEventArgs e)
    {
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
                    ToolTip = "修改上下文窗口 / 最大输出",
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
            ModelPickList.Children.Add(new TextBlock
            {
                Text = "还没有启用的厂商。",
                FontSize = 12,
                Margin = new Thickness(8, 6, 8, 4),
                Foreground = (System.Windows.Media.Brush)FindResource("TextDimBrush"),
            });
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
        ToolTip = "视觉:能读图片输入",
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

    // ---- 对话循环 ----

    private async Task SendAsync()
    {
        var text = Input.Text.Trim();
        if (text.Length == 0 && _attachments.Count == 0)
            return;

        if (!_settings.IsConfigured)
        {
            AddNotice(NotConfiguredHint);
            return;
        }

        // 运行中再发:排到队尾,本轮结束后自动依次发。
        // 带附件的不进排队:附件内容那时已并进消息体,退回输入框时还原不回去。
        if (_busy)
        {
            if (_attachments.Count > 0)
            {
                AddNotice("带附件的消息要等本轮结束再发。");
                return;
            }

            Input.Clear();
            _queue.Add(text);
            RefreshQueueUi();
            UpdateActionButton();
            return;
        }

        // 附件先落成文字(图片要过一遍视觉模型),这步没完成前不能重复发。
        string? wire;
        string? display;
        _composing = true;
        UpdateActionButton();
        try
        {
            (wire, display) = await ComposeAsync(text);
        }
        finally
        {
            _composing = false;
            UpdateActionButton();
        }

        if (wire is null)
            return; // 附件没读成:已提示原因,文字与附件都留着

        Input.Clear();
        _attachments.Clear();
        RefreshAttachUi();
        await RunLoopAsync(wire, display);
    }

    // ---- 附件 ----

    private readonly List<ChatAttachment> _attachments = new();

    /// <summary>正在把附件落成文字(读文件 / 视觉模型看图):期间发送键置灰。</summary>
    private bool _composing;

    private const string AttachImagePrompt =
        "这是用户附在运维对话里的一张图片(可能是截图、报错窗口或拓扑图)。"
        + "用中文客观描述:画面里所有可读文字原样拄出,以及界面元素、关键状态和报错信息;不要猜没显示的内容。";

    private void OnAttachClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Filter = AttachmentReader.FileDialogFilter,
            Title = "添加附件",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        foreach (var path in dialog.FileNames)
        {
            if (_attachments.Count >= 6)
            {
                AddNotice("一次最多带 6 个附件。");
                break;
            }

            var isImage = AttachmentReader.IsImage(path);
            if (!isImage && !AttachmentReader.IsText(path))
            {
                AddNotice($"「{System.IO.Path.GetFileName(path)}」不是日志/文本/图片,没有添加。");
                continue;
            }

            if (isImage && !_settings.IsVisionAvailable)
            {
                AddNotice("图片要配视觉模型才能读:在「模型」里填视觉端点,或换到自带视觉的模型。");
                continue;
            }

            _attachments.Add(new ChatAttachment(path, isImage));
        }

        RefreshAttachUi();
    }

    /// <summary>附件条:每项一个淡框胶囊,右侧 × 摘掉。</summary>
    private void RefreshAttachUi()
    {
        AttachPanel.Children.Clear();
        if (_attachments.Count == 0)
        {
            AttachPanel.Visibility = Visibility.Collapsed;
            return;
        }

        AttachPanel.Visibility = Visibility.Visible;
        for (var i = 0; i < _attachments.Count; i++)
        {
            var attachment = _attachments[i];
            var label = new TextBlock
            {
                Text = (attachment.IsImage ? "▧ " : "▤ ") + attachment.Name,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 180,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

            var close = new Button
            {
                Content = "\uE711",
                FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                FontSize = 9,
                Padding = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Tag = i,
                Cursor = Cursors.Hand,
            };
            close.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
            close.SetResourceReference(Control.ForegroundProperty, "TextFaintBrush");
            close.Click += OnRemoveAttachment;

            var chip = new StackPanel { Orientation = Orientation.Horizontal };
            chip.Children.Add(label);
            chip.Children.Add(close);

            var border = new Border
            {
                Child = chip,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 1, 2, 1),
                Margin = new Thickness(0, 0, 4, 4),
            };
            border.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            AttachPanel.Children.Add(border);
        }
    }

    private void OnRemoveAttachment(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } || index < 0 || index >= _attachments.Count)
            return;

        _attachments.RemoveAt(index);
        RefreshAttachUi();
    }

    /// <summary>
    /// 把输入文字与附件并成一条消息:正文给模型看(附件内容全在里面),摘要给气泡看。
    /// 任一附件读不出来就整条不发,并提示是哪个、为什么。
    /// </summary>
    private async Task<(string? Wire, string? Display)> ComposeAsync(string text)
    {
        if (_attachments.Count == 0)
            return (text, null);

        var body = new StringBuilder(text);
        var names = new List<string>();
        foreach (var attachment in _attachments)
        {
            string section;
            try
            {
                section = attachment.IsImage
                    ? await DescribeImageAsync(attachment)
                    : "\n\n--- 附件 " + attachment.Name + " ---\n```\n"
                      + AttachmentReader.ReadText(attachment.Path) + "\n```";
            }
            catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                AddNotice($"附件「{attachment.Name}」没读成: {ex.Message}");
                return (null, null);
            }

            if (body.Length > 0 && body[^1] != '\n')
                body.Append('\n');
            body.Append(section);
            names.Add(attachment.Name);
        }

        var display = names.Count == 0
            ? text
            : (text.Length == 0 ? "" : text + "\n\n") + "[附件] " + string.Join(" · ", names);
        return (body.ToString().Trim(), display);
    }

    /// <summary>图片附件转文字:独立视觉端点优先,没配就用当前模型自带的视觉。</summary>
    private async Task<string> DescribeImageAsync(ChatAttachment attachment)
    {
        if (!_settings.IsVisionAvailable)
            throw new InvalidOperationException("图片要配视觉模型才能读");

        var png = AttachmentReader.PrepareImage(attachment.Path);
        var client = ChatClients.Create(_settings.EffectiveVisionEndpoint());
        var description = await client.VisionAsync(png, AttachImagePrompt, CancellationToken.None);
        return "\n\n--- 图片 " + attachment.Name + " ---\n" + description;
    }

    /// <summary>
    /// 一轮到底的驱动:先跑首条,跑完只要队列里还有就接着跑,直到队列空或被停止。
    /// busy / 形态按钮 / 运行中引导提示的生命周期都在这里管。
    /// </summary>
    private async Task RunLoopAsync(string first, string? firstDisplay = null, bool echoFirst = true)
    {
        _busy = true;
        UpdateActionButton();

        _cts = new CancellationTokenSource();
        var client = ChatClients.Create(_settings.ActiveEndpoint());
        var tools = BuildTools();
        var context = new ToolContext
        {
            Sessions = () => HostSessionProvider?.Invoke() ?? Array.Empty<HostSession>(),
            ActivePane = () => PaneProvider?.Invoke(),
            Settings = _settings,
            Connect = ConnectProvider,
            Disconnect = DisconnectProvider,
            Focus = FocusProvider,
        };
        var mode = ApprovalPolicy.ParseMode(_settings.ApprovalMode);

        try
        {
            var current = first;
            var currentDisplay = firstDisplay;
            var echo = echoFirst;
            while (current is not null)
            {
                // 重新生成时历史里已经有这条提问,不再重叠上屏与入历史。
                if (echo)
                {
                    var userMessage = new ChatMessage
                    {
                        Role = "user",
                        Content = current,
                        Display = currentDisplay,
                    };
                    AddBubble(currentDisplay ?? current, mine: true);
                    _history.Add(userMessage);
                    AddMessageActions(userMessage, allowRegenerate: false);
                }
                echo = true;
                currentDisplay = null;

                // 自动压缩上下文:超过阈值时把旧消息摘要,保留近期上下文。
                await TryCompactAsync(client, _cts.Token);

                var ok = await RunOneTurnAsync(client, tools, context, mode, _cts.Token);
                SaveChat();

                // 取消或出错就停,不再自动续发队列里的。
                if (!ok || _cts.IsCancellationRequested)
                    break;

                if (_queue.Count > 0)
                {
                    current = _queue[0];
                    _queue.RemoveAt(0);
                    RefreshQueueUi();
                    UpdateActionButton();
                }
                else
                {
                    current = null;
                }
            }
        }
        finally
        {
            SaveChat();
            _busy = false;
            // 正常跑完队列会抽干、主动停止会清空,剩下的就是异常中止没人会发的那几条。
            RestoreQueueToInput();
            UpdateActionButton();
            RefreshQueueUi();
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>
    /// 本轮异常中止的收尾:排队没发出去的消息退回输入框(输入框已有草稿就接在后面)。
    /// 队列留着不动就成了「显示着但永远不发送」的僵尸条目。
    /// </summary>
    private void RestoreQueueToInput()
    {
        if (_queue.Count == 0)
            return;

        var count = _queue.Count;
        var pending = string.Join("\n\n", _queue);
        _queue.Clear();

        var draft = Input.Text.Trim();
        Input.Text = draft.Length == 0 ? pending : pending + "\n\n" + draft;
        Input.CaretIndex = Input.Text.Length;
        AddNotice($"本轮中止,{count} 条排队已退回输入框。");
    }

    /// <summary>自动压缩:当历史 token 超阈值时,把旧消息摘要为一条「[上下文摘要]」,保留近期消息。</summary>
    private async Task TryCompactAsync(IChatClient client, CancellationToken ct)
    {
        var ep = _settings.ActiveEndpoint();
        if (!ContextCompactor.ShouldCompact(_history, SystemPrompt, ep.ContextWindow, ep.MaxOutputTokens))
            return;

        var (old, recent) = ContextCompactor.Split(_history, ep.ContextWindow, ep.MaxOutputTokens);
        if (old.Count == 0)
            return;

        AddNotice("正在压缩上下文…");
        var summary = await ContextCompactor.SummarizeAsync(client, old, ct);
        if (summary is null)
        {
            if (!ct.IsCancellationRequested)
                AddNotice("压缩失败:模型没返回摘要,本轮按窗口裁剪兜底。");
            return;
        }

        _history.Clear();
        _history.Add(new ChatMessage { Role = "user", Content = "[上下文摘要]\n" + summary });
        _history.AddRange(recent);
        // 历史已被替换:不重画的话 _drawnStart 还是旧值,点「加载更早」会白屏。
        RedrawDialog();
        SaveChat();
        AddNotice("上下文已压缩。");
    }

    /// <summary>单条消息的一次完整往返(含多步工具循环)。返回 false 表示被取消或出错,驱动据此停。</summary>
    private async Task<bool> RunOneTurnAsync(
        IChatClient client, List<ToolSpec> tools, ToolContext context, ApprovalMode mode, CancellationToken ct)
    {
        LiveReply? live = null;
        ChatUsage? lastUsage = null;

        try
        {
            for (var step = 0; step < _settings.MaxSteps; step++)
            {
                live = new LiveReply(this);
                ChatMessage reply;
                try
                {
                    reply = await ChatWithRetryAsync(client, tools, live, ct);
                }
                finally
                {
                    live.Complete();
                }

                lastUsage = client.LastUsage;
                _history.Add(reply);
                live.RenderFinal(reply);

                if (reply.ToolCalls is not { Count: > 0 })
                    break;

                // 步数耗尽模型还想调工具:不执行了,让它拿已有结果收尾 ——
                // 用户看到的是结论与下一步建议,不是戛然而止。
                if (step == _settings.MaxSteps - 1)
                {
                    _history.Add(new ChatMessage
                    {
                        Role = "user",
                        Content = "[系统] 已达单轮步数上限。请基于以上工具结果总结已完成进度与未完成事项,给出下一步建议;不要再调用工具。",
                    });
                    var wrap = new LiveReply(this);
                    ChatMessage closing;
                    try
                    {
                        closing = await ChatWithRetryAsync(client, Array.Empty<ToolSpec>(), wrap, ct);
                    }
                    finally
                    {
                        wrap.Complete();
                    }
                    _history.Add(closing);
                    wrap.RenderFinal(closing);
                    lastUsage = client.LastUsage;
                    AddNotice("已达单轮步数上限,模型已总结进度。");
                    break;
                }

                // 同一步多个只读且并发安全的调用:并行跑省墙钟,行与历史仍按原序。
                if (reply.ToolCalls.Count > 1
                    && reply.ToolCalls.All(c => ApprovalPolicy.IsParallelSafeTool(c.Function.Name)))
                {
                    await RunParallelToolsAsync(reply.ToolCalls, context, ct);
                    SaveChatSoon();
                    continue;
                }

                // ---- 审批先一次问完:同一步多条命令合成一张卡,不让人连点三张「允许」 ----
                var plans = new List<ToolPlan>(reply.ToolCalls.Count);
                foreach (var call in reply.ToolCalls)
                {
                    SftpToolIntent? sftpIntent = null;
                    string? invalid = null;
                    if (SftpTools.IsSftpTool(call.Function.Name))
                    {
                        try
                        {
                            sftpIntent = SftpToolIntent.Parse(call.Function.Name, call.Function.Arguments);
                        }
                        catch (InvalidOperationException ex)
                        {
                            // 损坏 JSON/未知字段在审批前就失败关闭,不能靠用户点允许来绕过。
                            invalid = $"SFTP 参数无效,操作未执行: {ex.Message}";
                        }
                    }

                    var payload = sftpIntent?.Summary ?? ApprovalPayload(call);
                    var title = call.Function.Name == "run_command" ? "命令执行确认"
                        : SftpTools.IsSftpTool(call.Function.Name) ? "文件操作确认" : "操作确认";
                    var plan = new ToolPlan(call, payload ?? "", title) { Invalid = invalid };

                    if (invalid is null && ApprovalPolicy.NeedsApproval(mode, call.Function.Name, payload))
                    {
                        // 智能档 + 命令 + 无硬写信号:问一次模型裁判。
                        // 判只读就放行(名单只是快路径,语义交给模型);
                        // 写/危险/裁判失败都回落人工确认,理由附在卡上。
                        if (mode == ApprovalMode.Smart && call.Function.Name == "run_command"
                            && !ApprovalPolicy.HasHardWriteSignal(payload ?? ""))
                        {
                            var verdict = await JudgeCachedAsync(payload ?? "", client, ct);
                            if (verdict is { IsReadOnly: true })
                                plan.JudgeNote = verdict.Reason.Length > 0 ? "只读: " + verdict.Reason : "只读";
                            else
                            {
                                plan.NeedsHuman = true;
                                plan.JudgeReason = verdict?.Reason;
                            }
                        }
                        else
                        {
                            plan.NeedsHuman = true;
                        }
                    }

                    plans.Add(plan);
                }

                var humans = plans.Where(p => p.NeedsHuman).ToList();
                if (humans.Count == 1)
                {
                    var one = humans[0];
                    one.Approved = await AskApprovalAsync(
                        one.Title, one.Call.Function.Name, one.Payload, ct, one.JudgeReason);
                }
                else if (humans.Count > 1)
                {
                    // 一批操作一次决定:要么全做,要么全不做。
                    var all = await AskApprovalManyAsync(
                        humans.Select(p => (p.Title, p.Payload)).ToList(), ct);
                    foreach (var plan in humans)
                        plan.Approved = all;
                }

                // ---- 按原序执行 ----
                foreach (var plan in plans)
                {
                    var call = plan.Call;
                    if (plan.Invalid is not null)
                    {
                        AddToolLine("› " + call.Function.Name + " · 参数无效").Attach(plan.Invalid);
                        _history.Add(new ChatMessage
                        {
                            Role = "tool",
                            ToolCallId = call.Id,
                            Content = plan.Invalid,
                        });
                        continue;
                    }

                    ToolRow? toolLine = null;
                    if (!plan.NeedsHuman)
                        toolLine = AddToolLine("› " + call.Function.Name
                            + (plan.JudgeNote is null ? "" : " · " + plan.JudgeNote));

                    var toolSw = System.Diagnostics.Stopwatch.StartNew();
                    var result = plan.NeedsHuman && !plan.Approved
                        ? "用户拒绝了这次操作"
                        : await RouteAsync(call, context, ct);

                    // 操作行直接报耗时;结果挂同一行(默认收起),不另开一块。
                    if (toolLine is not null)
                    {
                        toolLine.AppendSuffix(" · " + Elapsed.Describe(toolSw.Elapsed));
                        toolLine.Attach(result);
                    }

                    _history.Add(new ChatMessage
                    {
                        Role = "tool",
                        ToolCallId = call.Id,
                        // 大结果(读文件/长日志)入历史前先限长:tool 消息裁剪器丢不得,
                        // 不截就会一直占着窗口反复触发压缩。
                        Content = ToolResultCap.Apply(result),
                    });
                }

                SaveChatSoon();
            }

            if (lastUsage is { } usage)
                AddNotice($"本次用量:输入 {usage.PromptTokens} · 输出 {usage.CompletionTokens} tokens");

            return true;
        }
        catch (OperationCanceledException)
        {
            // 停止时把已收到的半截回答留在历史里,续聊时模型知道自己说过什么。
            if (live is not null && live.HasText)
            {
                _history.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = live.Text,
                    Reasoning = live.Thinking,
                });
            }
            AddNotice("已停止。");
            return false;
        }
        catch (Exception ex)
        {
            AddNotice("出错: " + ex.Message);
            AppLog.Write($"智能体失败: {ex}");
            return false;
        }
    }

    /// <summary>
    /// 并行跑同一步里的只读工具(白名单见 ApprovalPolicy.IsParallelSafeTool,都不需要审批)。
    /// 操作行先按原序建好,结果数组按下标回填,历史顺序不乱;并发体里不碰 UI。
    /// </summary>
    private async Task RunParallelToolsAsync(IReadOnlyList<ToolCall> calls, ToolContext context, CancellationToken ct)
    {
        var lines = calls.Select(c => AddToolLine("› " + c.Function.Name)).ToArray();
        var results = new string[calls.Count];
        var elapsed = new TimeSpan[calls.Count];

        await Task.WhenAll(Enumerable.Range(0, calls.Count).Select(async i =>
        {
            await _toolGate.WaitAsync(ct);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                results[i] = await RouteAsync(calls[i], context, ct);
            }
            catch (OperationCanceledException)
            {
                results[i] = "已取消";
            }
            catch (Exception ex)
            {
                results[i] = $"工具执行失败: {ex.Message}";
            }
            finally
            {
                elapsed[i] = sw.Elapsed;
                _toolGate.Release();
            }
        }));

        for (var i = 0; i < calls.Count; i++)
        {
            lines[i].AppendSuffix(" · " + Elapsed.Describe(elapsed[i]));
            lines[i].Attach(results[i]);
            _history.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = calls[i].Id,
                Content = ToolResultCap.Apply(results[i]),
            });
        }
    }

    /// <summary>
    /// 瞬时错误重试:429/5xx/网络层异常退避 1s/3s 再试(有 Retry-After 听它的)。
    /// 只在还没收到任何流式增量时才能重 —— 半截回答已上屏,重发会接出两份。
    /// 配置类错误(401/400)不重,重试也没用。
    /// </summary>
    private async Task<ChatMessage> ChatWithRetryAsync(
        IChatClient client, IReadOnlyList<ToolSpec> tools, LiveReply live, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await client.ChatAsync(WireHistory(), tools, live.OnDelta, ct);
            }
            catch (Exception ex) when (attempt < ChatRetry.MaxAttempts
                && !live.HasText && !live.HasThinking
                && ChatRetry.IsTransient(ex) && !ct.IsCancellationRequested)
            {
                var delay = ChatRetry.DelayFor(attempt, (ex as ChatHttpException)?.RetryAfterSeconds);
                AddNotice($"模型接口瞬时错误,{delay.TotalSeconds:0} 秒后重试({attempt}/{ChatRetry.MaxAttempts - 1})…");
                await Task.Delay(delay, ct);
            }
        }
    }

    /// <summary>单一形态按钮:发送(↑) / 加入排队(↪) / 停止(■)。纯图标,排队数在清单里看。</summary>
    private void UpdateActionButton()
    {
        // 新对话会清空输入与当前会话,跑的时候只能在当前会话里排队,所以直接置灰。
        NewChatButton.IsEnabled = !_busy && !_optimizing;
        // 附件正在读/看图:结果没成形前一律不能发,免得同一条发两遍。
        ActionButton.IsEnabled = !_composing;
        if (_composing)
            return;
        if (_optimizing)
        {
            ActionButton.Content = "■";
            ActionButton.ToolTip = "取消优化";
            ActionButton.SetResourceReference(Control.BackgroundProperty, "LineStrongBrush");
            return;
        }
        if (!_busy)
        {
            ActionButton.Content = "↑";
            ActionButton.ToolTip = "发送";
            ActionButton.SetResourceReference(Control.BackgroundProperty, "AccentFillBrush");
            return;
        }

        // 运行中且已经敲了字:这颗键变成「加入排队」,
        // 点完入队输入框清空,自然变回停止。
        if (Input.Text.Trim().Length > 0)
        {
            ActionButton.Content = "↪";
            ActionButton.ToolTip = "加入排队:本轮结束后自动发送";
            ActionButton.SetResourceReference(Control.BackgroundProperty, "AccentFillBrush");
            return;
        }

        ActionButton.Content = "■";
        ActionButton.SetResourceReference(Control.BackgroundProperty, "LineStrongBrush");
        ActionButton.ToolTip = _queue.Count > 0
            ? $"停止 · 排队 {_queue.Count}"
            : "停止";
    }

    // ---- 排队清单 ----

    /// <summary>重画排队清单:空就收起来;否则每条一行,带上移/删除,点条目回填输入框编辑。</summary>
    private void RefreshQueueUi()
    {
        QueuePanel.Children.Clear();
        if (_queue.Count == 0)
        {
            QueuePanel.Visibility = Visibility.Collapsed;
            return;
        }

        QueuePanel.Visibility = Visibility.Visible;
        for (var i = 0; i < _queue.Count; i++)
            QueuePanel.Children.Add(BuildQueueRow(i));
    }

    private Border BuildQueueRow(int index)
    {
        var summary = new TextBlock
        {
            Text = $"{index + 1}. {OneLine(_queue[index])}",
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(summary, 0);
        grid.Children.Add(summary);

        // 编辑/插队/删除三个引导按钮:插队是排到队首,等当前这轮跑完第一个发。
        var edit = MakeQueueButton("\uE70F", "编辑:回填到输入框", OnQueueEditClick, index);
        Grid.SetColumn(edit, 1);
        grid.Children.Add(edit);

        var send = MakeQueueButton("\uE74A",
            index == 0 ? "队首:当前轮结束后第一个发送" : "插队:提到队首,当前轮结束后第一个发送",
            OnQueueSendFirst, index);
        Grid.SetColumn(send, 2);
        grid.Children.Add(send);

        var del = MakeQueueButton("\uE74D", "移除", OnQueueRemove, index);
        Grid.SetColumn(del, 3);
        grid.Children.Add(del);

        var row = new Border
        {
            Child = grid,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 4),
            Cursor = Cursors.Hand,
            Tag = index,
            ToolTip = "点击回填到输入框编辑",
        };
        row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        row.MouseLeftButtonUp += OnQueueEdit;
        return row;
    }

    private Button MakeQueueButton(string glyph, string tooltip, RoutedEventHandler onClick, int index)
    {
        var button = new Button
        {
            Content = glyph,
            FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
            FontSize = 10,
            Padding = new Thickness(4, 2, 4, 2),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Tag = index,
            ToolTip = tooltip,
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        button.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        button.Click += onClick;
        return button;
    }

    private void OnQueueRemove(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: int i } && i >= 0 && i < _queue.Count)
        {
            _queue.RemoveAt(i);
            RefreshQueueUi();
            UpdateActionButton();
        }
    }

    /// <summary>排队条目的编辑按钮:和点条目同一套回填逻辑。</summary>
    private void OnQueueEditClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: int i })
            EditQueueItem(i);
    }

    /// <summary>排队条目的插队按钮:提到队首,等当前这轮跑完第一个发(不打断正在跑的轮)。</summary>
    private void OnQueueSendFirst(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: int i } && i > 0 && i < _queue.Count)
        {
            var item = _queue[i];
            _queue.RemoveAt(i);
            _queue.Insert(0, item);
            RefreshQueueUi();
        }
    }

    /// <summary>点排队条目:拿出来回填输入框编辑;输入框原有的内容不丢,排到队尾。</summary>
    private void OnQueueEdit(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border { Tag: int i })
            EditQueueItem(i);
    }

    private void EditQueueItem(int i)
    {
        if (i < 0 || i >= _queue.Count)
            return;

        var picked = _queue[i];
        _queue.RemoveAt(i);

        var current = Input.Text.Trim();
        if (current.Length > 0)
            _queue.Add(current);

        Input.Text = picked;
        Input.CaretIndex = Input.Text.Length;
        Input.Focus();
        RefreshQueueUi();
        UpdateActionButton();
    }

    /// <summary>排队摘要用:压成单行,过长截断。</summary>
    private static string OneLine(string text)
    {
        var s = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= 60 ? s : s[..60] + "…";
    }

    private List<ToolSpec> BuildTools()
    {
        var tools = new List<ToolSpec>(TerminalTools.Specs);
        tools.AddRange(ConnectTools.Specs);
        tools.AddRange(HostTools.Specs);
        tools.AddRange(ForwardTools.Specs);
        tools.AddRange(ClipboardTools.Specs);
        tools.AddRange(DiagTools.Specs);
        tools.AddRange(SftpTools.Specs);
        if (_settings.IsVisionAvailable)
            tools.AddRange(RemoteTools.Specs);
        if (KnowledgeStore.HasDocuments())
        {
            tools.Add(KnowledgeTool.Spec);
            tools.Add(KnowledgeTool.ListSpec);
        }
        // 自我升级的写入端始终可用:哪怕库还是空的,也能存下第一条经验。
        tools.Add(KnowledgeWriter.SaveKnowledgeSpec);
        tools.Add(KnowledgeWriter.SaveLessonSpec);
        return tools;
    }

    private static async Task<string> RouteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        var name = call.Function.Name;
        if (name == "search_knowledge")
            return await KnowledgeTool.ExecuteAsync(call, context.Settings, ct);
        if (name == "list_knowledge")
            return KnowledgeTool.ListDocuments();
        if (name == "save_knowledge")
            return await KnowledgeWriter.SaveKnowledgeAsync(call, context.Settings, ct);
        if (name == "save_lesson")
            return KnowledgeWriter.SaveLesson(call);
        if (name is "list_hosts" or "get_host" or "save_host" or "delete_host")
            return await HostTools.ExecuteAsync(call, context, ct);
        if (name is "list_forwards" or "add_forward" or "start_forward" or "stop_forward" or "remove_forward")
            return await ForwardTools.ExecuteAsync(call, context, ct);
        // remote_set_clipboard 归剪贴板模块:必须在 remote_ 前缀分流之前认掉。
        if (name is "get_clipboard" or "set_clipboard" or "remote_set_clipboard")
            return await ClipboardTools.ExecuteAsync(call, context, ct);
        if (name is "read_app_log" or "app_info" or "probe_connection")
            return await DiagTools.ExecuteAsync(call, context, ct);
        if (name.StartsWith("sftp_", StringComparison.Ordinal))
            return await SftpTools.ExecuteAsync(call, context, ct);
        if (name is "connect_session" or "focus_session")
            return await ConnectTools.ExecuteAsync(call, context, ct);
        if (name == "disconnect_session")
            return ConnectTools.DisconnectSession(call, context);
        if (name.StartsWith("remote_", StringComparison.Ordinal))
            return await RemoteTools.ExecuteAsync(call, context, ct);
        return await TerminalTools.ExecuteAsync(call, context, ct);
    }

    private List<ChatMessage> WireHistory()
    {
        var prompt = SystemPrompt;
        if (_settings.IsVisionAvailable)
            prompt += VisionPromptSection;
        if (KnowledgeStore.HasDocuments())
            prompt += KnowledgePromptSection;
        // 自我升级的行为层:有启用的习得守则就注入,直接改变后续行为。
        prompt += LessonStore.Load().BuildPromptSection();

        var list = new List<ChatMessage>(_history.Count + 1)
        {
            new() { Role = "system", Content = prompt },
        };
        // 按当前模型的上下文窗口裁剪历史,免得长对话超限被接口拒。
        var ep = _settings.ActiveEndpoint();
        list.AddRange(ContextTrimmer.Apply(_history, prompt, ep.ContextWindow, ep.MaxOutputTokens));
        return list;
    }

    /// <summary>审批卡片:命令给原文,SFTP 给结构化摘要,其余工具保留参数 JSON。</summary>
    private static string ApprovalPayload(ToolCall call)
    {
        if (call.Function.Name == "run_command")
            return ReadCommand(call.Function.Arguments);
        if (SftpTools.IsSftpTool(call.Function.Name))
        {
            try { return SftpToolIntent.Parse(call.Function.Name, call.Function.Arguments).Summary; }
            catch (InvalidOperationException ex) { return $"参数无效,操作不会执行: {ex.Message}"; }
        }
        return call.Function.Arguments;
    }

    // ---- 会话存档 ----

    private void SaveChat()
    {
        _saveTimer?.Stop();
        if (_history.Count == 0)
            return;

        // 消息入列后不再改:UI 线程只取浅快照,序列化与写盘挪后台,
        // 长对话不再在回合结尾顿 UI。链式串行保证后一次快照不被前一次盖掉。
        var session = new ChatSession
        {
            Id = _sessionId,
            Title = ChatStore.TitleFrom(_history),
            CreatedUtc = _createdUtc,
            Messages = _history.ToList(),
        };
        _saveChain = _saveChain.ContinueWith(_ => ChatStore.Save(session), TaskScheduler.Default);
        RefreshUsageLabel();
    }

    /// <summary>工具步之间的存档防抖:500ms 内的连续步只写一次盘;回合结束/切换/新建走 SaveChat 强制落。</summary>
    private void SaveChatSoon()
    {
        if (_saveTimer is null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _saveTimer.Tick += (_, _) =>
            {
                _saveTimer!.Stop();
                SaveChat();
            };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void OnNewChat(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        SaveChat();
        _history.Clear();
        _toolResultIndex = null;
        Dialog.Children.Clear();
        ClearTurns();
        _sessionId = ChatStore.NewId();
        _createdUtc = DateTime.UtcNow;
        HistoryDrawer.Visibility = Visibility.Collapsed;
        _followBottom = true;
        // 附件属于上一条对话,换会话就丢掉,不再跟着新对话发出去。
        _attachments.Clear();
        RefreshAttachUi();
        AddNotice("已开始新对话。");
        RefreshUsageLabel();
    }

    // ---- 上下文用量 ----

    /// <summary>
    /// 当前会话的上下文占用:只算对话历史,对照当前模型的窗口。
    /// 系统提示是固定开销,不计进「已用」—— 新会话就该是零。
    /// </summary>
    private (int Used, int Window) ContextUsage()
    {
        var window = _settings.ActiveEndpoint().ContextWindow ?? Settings.DefaultContextWindow;
        var used = _history.Sum(ContextTrimmer.MessageTokens);
        return (used, window);
    }

    private static string FmtK(int tokens) =>
        tokens >= 1000
            ? (tokens / 1000.0).ToString(tokens >= 100_000 ? "F0" : "F1") + "k"
            : tokens.ToString();

    /// <summary>发送按钮旁的小芯片:百分比 + 占用/窗口。存档时顺手刷。</summary>
    private void RefreshUsageLabel()
    {
        var (used, window) = ContextUsage();
        var pct = window > 0 ? used * 100 / window : 0;
        UsageLabel.Text = $"{pct}% {FmtK(used)}/{FmtK(window)}";
    }

    private void OnUsageClick(object sender, RoutedEventArgs e)
    {
        var (used, window) = ContextUsage();
        var pct = window > 0 ? used * 100 / window : 0;
        UsageDetail.Text = $"{pct}%  {FmtK(used)} / {FmtK(window)} 已用上下文";
        UsagePopup.IsOpen = true;

        // 弹层右缘对齐用量芯片/发送键这一组的右缘,贴着芯片上方弹,不盖对话区。
        UsagePopup.UpdateLayout();
        if (UsagePopup.Child is FrameworkElement content)
            UsagePopup.HorizontalOffset = BarRightHost.ActualWidth - content.ActualWidth;
    }

    private async void OnCompactNow(object sender, RoutedEventArgs e)
    {
        UsagePopup.IsOpen = false;
        await CompactNowAsync();
    }

    /// <summary>手动压缩:不等阈值,直接把旧消息摘要掉。运行中不插手,免得和轮内读写撞车。</summary>
    private async Task CompactNowAsync()
    {
        if (_busy)
        {
            AddNotice("本轮运行中:每轮发送前会按阈值自动压缩,也可等本轮结束后再压。");
            return;
        }

        if (_history.Count < 4)
        {
            AddNotice("当前会话还很短,不需要压缩。");
            return;
        }

        var ep = _settings.ActiveEndpoint();
        var (old, recent) = ContextCompactor.Split(_history, ep.ContextWindow, ep.MaxOutputTokens);
        if (old.Count == 0)
        {
            AddNotice("当前会话足够短,不需要压缩。");
            return;
        }

        AddNotice("正在压缩上下文…");
        var summary = await ContextCompactor.SummarizeAsync(ChatClients.Create(ep), old, CancellationToken.None);
        if (summary is null)
        {
            AddNotice("压缩失败:模型没返回摘要。");
            return;
        }

        _history.Clear();
        _history.Add(new ChatMessage { Role = "user", Content = "[上下文摘要]\n" + summary });
        _history.AddRange(recent);
        RedrawDialog();
        SaveChat();
        AddNotice("上下文已压缩。");
    }

    private void OnNewSessionFromPopup(object sender, RoutedEventArgs e)
    {
        UsagePopup.IsOpen = false;
        OnNewChat(this, new RoutedEventArgs());
    }

    private async void OnOptimizePrompt(object sender, RoutedEventArgs e)
    {
        UsagePopup.IsOpen = false;
        await OptimizePromptAsync();
    }

    private const string OptimizeSystemPrompt = """
        你是提示词优化助手。把用户粗糙的输入改写成一条清晰、完整、可直接执行的指令:
        保留原始意图,补全目标、范围与期望输出,必要时加上约束;
        不要回答输入里的问题本身,只输出优化后的提示词,一段话。
        """;

    /// <summary>优化提示词:用对话框当前选的模型,把输入框里的粗糙想法改写成清晰指令。</summary>
    private async Task OptimizePromptAsync()
    {
        var text = Input.Text.Trim();
        if (text.Length == 0)
        {
            AddNotice("先在输入框写个大概想法,再点优化。");
            return;
        }

        if (!_settings.IsConfigured)
        {
            AddNotice(NotConfiguredHint);
            return;
        }

        if (_optimizing)
            return;
        if (_busy)
        {
            AddNotice("本轮结束后再优化。");
            return;
        }
        _optimizing = true;
        _optimizeCts = new CancellationTokenSource();
        OptimizeButton.IsEnabled = false;
        UpdateActionButton();
        var original = text;
        try
        {
            var client = ChatClients.Create(_settings.ActiveEndpoint());
            var messages = new List<ChatMessage>
            {
                new() { Role = "system", Content = OptimizeSystemPrompt },
                new() { Role = "user", Content = text },
            };
            var reply = await client.ChatAsync(messages, Array.Empty<ToolSpec>(), null, _optimizeCts.Token);
            var improved = reply.Content?.Trim();
            if (string.IsNullOrEmpty(improved))
            {
                AddNotice("优化失败:模型返回空内容。");
                return;
            }

            // 等待期间用户改过输入就不覆盖,免得吞掉人家刚敲的字。
            if (Input.Text.Trim() != original)
            {
                AddNotice("输入已修改,优化结果未覆盖。");
                return;
            }
            Input.Text = improved;
            Input.CaretIndex = Input.Text.Length;
            Input.Focus();
        }
        catch (OperationCanceledException)
        {
            AddNotice("已取消优化。");
        }
        catch (Exception ex)
        {
            AddNotice($"优化提示词失败: {ex.Message}");
        }
        finally
        {
            _optimizing = false;
            _optimizeCts?.Dispose();
            _optimizeCts = null;
            OptimizeButton.IsEnabled = true;
            UpdateActionButton();
        }
    }

    // ---- 历史抽屉 ----

    private void OnToggleHistory(object sender, RoutedEventArgs e)
    {
        if (HistoryDrawer.Visibility == Visibility.Visible)
        {
            HistoryDrawer.Visibility = Visibility.Collapsed;
            return;
        }

        HistorySearch.Clear();
        RefreshHistoryList("");
        HistoryDrawer.Visibility = Visibility.Visible;
        HistorySearch.Focus();
    }

    private void OnCloseHistory(object sender, RoutedEventArgs e) =>
        HistoryDrawer.Visibility = Visibility.Collapsed;

    private void OnHistorySearch(object sender, TextChangedEventArgs e)
    {
        HistorySearchHint.Visibility = HistorySearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 防抖:每敲一个字都全量搜一遍存档太贵,停手 300ms 再搜。
        if (_searchTimer is null)
        {
            _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _searchTimer.Tick += (_, _) =>
            {
                _searchTimer!.Stop();
                RefreshHistoryList(HistorySearch.Text.Trim());
            };
        }
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void RefreshHistoryList(string query)
    {
        var items = ChatStore.List();
        // 防御性再排一次:历史列表必须严格按更新时间倒序(最近活跃在最上),
        // 不依赖 ChatStore.List 的实现细节。
        items = items.OrderByDescending(s => s.UpdatedUtc).ToList();
        if (query.Length == 0)
        {
            BuildHistoryRows(items);
            return;
        }

        // 全文搜索要读每个存档的消息体:挪后台线程,回来时查询词变了就丢弃。
        _ = Task.Run(() =>
        {
            var matches = items.Where(s =>
                s.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (ChatStore.Load(s.Id)?.Messages.Any(m =>
                    m.Content?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ?? false)).ToList();
            if (Dispatcher.HasShutdownStarted)
                return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (HistorySearch.Text.Trim() == query)
                    BuildHistoryRows(matches);
            }));
        });
    }

    private void BuildHistoryRows(IReadOnlyList<ChatSummary> items)
    {
        HistoryList.Children.Clear();
        // 刚删的那条先留一份在内存,列表顶上给一次「撤销」。
        if (_lastDeleted is { } deleted)
            HistoryList.Children.Add(BuildUndoRow(deleted));

        if (items.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = HistorySearch.Text.Trim().Length > 0 ? "没有匹配的对话。" : "还没有历史对话。",
                FontSize = 11.5,
                Margin = new Thickness(0, 4, 0, 0),
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            HistoryList.Children.Add(empty);
            return;
        }

        foreach (var item in items)
            HistoryList.Children.Add(BuildHistoryRow(item));
    }

    private Border BuildHistoryRow(ChatSummary summary)
    {
        var title = new TextBlock
        {
            Text = summary.Title,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var meta = new TextBlock
        {
            Text = $"{summary.UpdatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {summary.MessageCount} 条消息",
            FontSize = 10.5,
            Margin = new Thickness(0, 2, 0, 0),
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var info = new StackPanel();
        info.Children.Add(title);
        info.Children.Add(meta);

        var remove = new Button
        {
            Content = "删除",
            FontSize = 11,
            Tag = summary.Id,
            VerticalAlignment = VerticalAlignment.Center,
        };
        remove.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        remove.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        remove.Click += OnDeleteChat;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 0);
        Grid.SetColumn(remove, 1);
        grid.Children.Add(info);
        grid.Children.Add(remove);

        var row = new Border
        {
            Child = grid,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand,
            Tag = summary.Id,
        };
        row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        row.SetResourceReference(Border.BackgroundProperty, "BgInsetBrush");
        // 运行中不让切会话:删档也可能断掉正在写的那份,整行置灰。
        if (_busy || _optimizing)
        {
            row.IsEnabled = false;
            row.Opacity = 0.45;
        }
        row.MouseLeftButtonUp += OnLoadChat;
        return row;
    }

    private ChatSession? _lastDeleted;
    private DispatcherTimer? _undoTimer;

    /// <summary>删除后的撤销条:淡字一行,点「撤销」原样写回。</summary>
    private Border BuildUndoRow(ChatSession session)
    {
        var text = new TextBlock
        {
            Text = $"已删除「{session.Title}」",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var undo = new Button
        {
            Content = "撤销",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };
        undo.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        undo.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        undo.Click += OnUndoDelete;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 0);
        Grid.SetColumn(undo, 1);
        grid.Children.Add(text);
        grid.Children.Add(undo);

        var row = new Border
        {
            Child = grid,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
        };
        row.SetResourceReference(Border.BorderBrushProperty, "LineStrongBrush");
        row.SetResourceReference(Border.BackgroundProperty, "BgInsetBrush");
        return row;
    }

    private void OnDeleteChat(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        var session = ChatStore.Load(id);
        // 存档读不出来也得能删掉,只是没法撤销。
        ChatStore.Delete(id);
        if (session is null)
        {
            RefreshHistoryList(HistorySearch.Text.Trim());
            return;
        }

        _lastDeleted = session;
        RefreshHistoryList(HistorySearch.Text.Trim());

        // 撤销只在手边留一会儿:8 秒后自己消失,列表回到干净状态。
        _undoTimer?.Stop();
        _undoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        var timer = _undoTimer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_undoTimer, timer))
                _undoTimer = null;
            _lastDeleted = null;
            RefreshHistoryList(HistorySearch.Text.Trim());
        };
        timer.Start();
    }

    private void OnUndoDelete(object sender, RoutedEventArgs e)
    {
        if (_lastDeleted is not { } session)
            return;

        _lastDeleted = null;
        _undoTimer?.Stop();
        _undoTimer = null;
        // 期间又聊着把它存回来了(当前会话被删后又继续问):以磁盘上的新版为准,不拿旧快照覆盖。
        if (ChatStore.Load(session.Id) is null)
            ChatStore.Save(session);
        RefreshHistoryList(HistorySearch.Text.Trim());
    }

    private void OnLoadChat(object sender, MouseButtonEventArgs e)
    {
        if (_busy || sender is not Border { Tag: string id })
            return;

        var session = ChatStore.Load(id);
        if (session is null)
            return;

        SaveChat();
        _history.Clear();
        _history.AddRange(session.Messages);
        _sessionId = session.Id;
        _createdUtc = session.CreatedUtc;
        RedrawDialog();
        HistoryDrawer.Visibility = Visibility.Collapsed;

        // 从搜索结果点进来的:直接把命中的那条摆到眼前。
        var query = HistorySearch.Text.Trim();
        if (query.Length > 0)
            LocateInDialog(query);
    }

    /// <summary>
    /// 搜索进入的会话:把第一处命中的消息滚到眼前并闪一下。
    /// 命中在没画出来的更早分块里时,以它为中心重画 —— 否则用户看到的是无关的一段。
    /// </summary>
    private void LocateInDialog(string query)
    {
        var index = _history.FindIndex(m =>
            m.Content?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
        if (index < 0)
            return;

        if (index < _drawnStart)
            RedrawFrom(Math.Max(0, index - DrawChunk / 2));

        Dispatcher.InvokeAsync(() =>
        {
            var target = Dialog.Children.OfType<FrameworkElement>()
                .FirstOrDefault(e => e.Tag is int i && i == index);
            if (target is null)
                return;

            // 这是用户自己要求的定位,不恢复「跟随底部」,让他停在这一条上。
            _followBottom = false;
            target.BringIntoView();
            target.BeginAnimation(UIElement.OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(700)));
        }, DispatcherPriority.Loaded);
    }

    /// <summary>加载存档后重画对话:只画最近一块,长存档不再全量同步渲染冻 UI。</summary>
    private void RedrawDialog() => RedrawFrom(Math.Max(0, _history.Count - DrawChunk));

    private const int DrawChunk = 80;
    private int _drawnStart;
    private bool _suppressScroll;
    private int? _insertAt;
    private int? _turnInsertAt;

    /// <summary>
    /// 从 start 起画到末尾;顶部「加载更早」按块往前扩(头部插入,不重建已画部分)。
    /// 重画期间抑制逐条 ScrollToEnd,画完统一滚一次。
    /// </summary>
    private void RedrawFrom(int start)
    {
        start = Math.Clamp(start, 0, _history.Count);
        _suppressScroll = true;
        try
        {
            Dialog.Children.Clear();
            ClearTurns();
            _drawnStart = start;
            // 历史整体重画:结果索引跟着重建。
            _toolResultIndex = null;

            if (start > 0)
                Dialog.Children.Add(MakeEarlierButton(start));

            for (var i = start; i < _history.Count; i++)
                DrawMessage(_history[i], i);
        }
        finally
        {
            _suppressScroll = false;
        }
        ScrollToEnd(force: true);
    }

    private Button MakeEarlierButton(int count)
    {
        var earlier = new Button
        {
            Content = $"加载更早({count} 条)",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6),
        };
        earlier.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        earlier.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        earlier.Click += (_, _) => LoadEarlier();
        return earlier;
    }

    /// <summary>
    /// 加载更早:头部插入一块,已画元素不动;锚回原先第一条可见消息视线不跳,
    /// 轮次轨同步头部插入并重编号。
    /// </summary>
    private void LoadEarlier()
    {
        var newStart = Math.Max(0, _drawnStart - DrawChunk);
        if (newStart == _drawnStart)
            return;

        // 锚点:当前第一个带消息下标的元素(跳过按钮)。
        var anchor = Dialog.Children.Cast<UIElement>()
            .FirstOrDefault(el => (el as FrameworkElement)?.Tag is int) as FrameworkElement;

        if (_drawnStart > 0 && Dialog.Children.Count > 0 && Dialog.Children[0] is Button old)
            Dialog.Children.Remove(old);

        var insertIndex = 0;
        if (newStart > 0)
        {
            Dialog.Children.Insert(0, MakeEarlierButton(newStart));
            insertIndex = 1;
        }

        _insertAt = insertIndex;
        _turnInsertAt = 0;
        _suppressScroll = true;
        try
        {
            for (var i = newStart; i < _drawnStart; i++)
                DrawMessage(_history[i], i);
        }
        finally
        {
            _insertAt = null;
            _turnInsertAt = null;
            _suppressScroll = false;
        }
        _drawnStart = newStart;
        RenumberTurns();
        if (anchor is not null)
            Dispatcher.BeginInvoke(() => anchor.BringIntoView());
    }

    private void RenumberTurns()
    {
        for (var i = 0; i < _turns.Count; i++)
            _turns[i].Dot.ToolTip = $"轮次 {i + 1} · {_turns[i].Preview}";
    }

    /// <summary>对话元素入口:平时追加到末尾;加载更早时按 _insertAt 头部插入。</summary>
    private void AddDialogChild(UIElement child)
    {
        if (_insertAt is int i)
        {
            Dialog.Children.Insert(i, child);
            _insertAt = i + 1;
        }
        else
        {
            Dialog.Children.Add(child);
        }
    }

    /// <summary>画一条历史消息:用户/助手气泡 + 思考折叠块 + 工具行;Tag 记下标供锚定。</summary>
    private void DrawMessage(ChatMessage message, int index)
    {
        switch (message.Role)
        {
            case "user" when !string.IsNullOrWhiteSpace(message.Content):
                AddBubble(message.Display ?? message.Content!, mine: true).Tag = index;
                AddMessageActions(message, allowRegenerate: false);
                break;
            case "assistant":
                if (!string.IsNullOrWhiteSpace(message.Reasoning))
                    AddThinkingCard(message.Reasoning!).Tag = index;
                if (!string.IsNullOrWhiteSpace(message.Content))
                {
                    AddMarkdownBubble(message.Content!).Tag = index;
                    AddMessageActions(message, CanRegenerate(index));
                }
                if (message.ToolCalls is { Count: > 0 })
                {
                    foreach (var call in message.ToolCalls)
                    {
                        var row = AddToolLine("› " + call.Function.Name);
                        row.Root.Tag = index;
                        // 重画时把当时的结果挂回去,回看能展开核对。
                        if (ToolResultIndex().TryGetValue(call.Id, out var result))
                            row.Attach(result);
                    }
                }
                break;
        }
    }

    // ---- 对话渲染 ----

    private Border AddBubble(string text, bool mine)
    {
        var block = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            LineHeight = 19,
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var bubble = AddBubbleCore(block, mine);
        if (mine)
            AddTurnDot(bubble, text);
        return bubble;
    }

    private Border AddMarkdownBubble(string text) =>
        AddBubbleCore(MarkdownLite.Render(text), mine: false);

    private Border AddBubbleCore(UIElement child, bool mine)
    {
        var bubble = new Border
        {
            Child = child,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = mine ? new Thickness(24, 0, 0, 6) : new Thickness(0, 0, 6, 6),
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        bubble.SetResourceReference(Border.BackgroundProperty, mine ? "AccentFillBrush" : "BgInsetBrush");

        AddDialogChild(bubble);
        // 自己发的话必看;别人的回答跟随阅读位置。
        ScrollToEnd(force: mine);
        return bubble;
    }

    /// <summary>
    /// 消息下方的一行动作:每条可「复制」;用户消息可「重发」;只有最后一轮的回答可「重新生成」。
    /// 淡字、无底、单击即执行,不另弹提示。
    /// </summary>
    private void AddMessageActions(ChatMessage message, bool allowRegenerate)
    {
        if (string.IsNullOrWhiteSpace(message.Content))
            return;

        var mine = message.Role == "user";
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Margin = mine ? new Thickness(0, 0, 30, 4) : new Thickness(0, 0, 8, 4),
        };

        Button? copy = null;
        copy = MakeAction("复制", () => CopyWithEcho(copy!, message.Content!));
        row.Children.Add(copy);

        if (mine)
            row.Children.Add(MakeAction("重发", async () => await ResendAsync(message)));
        else if (allowRegenerate)
            row.Children.Add(MakeAction("重新生成", async () => await RegenerateAsync()));

        AddDialogChild(row);
        // 自己发的话下面这行也要完整露出来;历史重画时 _suppressScroll 会拦住乱滚。
        if (mine)
            ScrollToEnd(force: true);
    }

    private Button MakeAction(string text, Func<Task> action)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 10.5,
            Padding = new Thickness(4, 0, 4, 0),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand,
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        button.SetResourceReference(Control.ForegroundProperty, "TextFaintBrush");
        button.Click += async (_, _) => await action();
        return button;
    }

    /// <summary>复制到剪贴板,按钮短暂改字作回显;剪贴板被占就不叮扰。</summary>
    private Task CopyWithEcho(Button button, string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            return Task.CompletedTask;
        }

        var original = button.Content;
        button.Content = "已复制";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            button.Content = original;
        };
        timer.Start();
        return Task.CompletedTask;
    }

    /// <summary>后面还有用户提问就说明不是最后一轮,不给「重新生成」。</summary>
    private bool CanRegenerate(int index)
    {
        for (var i = index + 1; i < _history.Count; i++)
            if (_history[i].Role == "user")
                return false;
        return true;
    }

    /// <summary>重发一条用户消息:当成新的一轮再问一次;忙时进排队。</summary>
    private async Task ResendAsync(ChatMessage message)
    {
        var text = message.Content?.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return;

        if (_busy || _optimizing)
        {
            _queue.Add(text);
            RefreshQueueUi();
            UpdateActionButton();
            return;
        }

        if (!_settings.IsConfigured)
        {
            AddNotice(NotConfiguredHint);
            return;
        }

        await RunLoopAsync(text);
    }

    /// <summary>重新生成最后一轮:砍掉上次的回答与它的工具步骤,不发重复的用户气泡重跑同一问。</summary>
    private async Task RegenerateAsync()
    {
        if (_busy || _optimizing)
            return;

        if (!_settings.IsConfigured)
        {
            AddNotice(NotConfiguredHint);
            return;
        }

        var lastUser = _history.FindLastIndex(m => m.Role == "user");
        if (lastUser < 0 || string.IsNullOrWhiteSpace(_history[lastUser].Content))
            return;

        var text = _history[lastUser].Content!;
        _history.RemoveRange(lastUser + 1, _history.Count - lastUser - 1);
        _toolResultIndex = null;
        RedrawDialog();
        await RunLoopAsync(text, echoFirst: false);
    }

    // ---- 轮次导航轨 ----

    private readonly List<(Border Anchor, Border Dot, string Preview)> _turns = new();
    private int _activeTurn = -1;

    /// <summary>会话级裁判缓存:同一条命令不重复问;失败不缓存,网络恢复后还能再判。</summary>
    private readonly JudgeCache _judgeCache = new();

    private async Task<CommandVerdict?> JudgeCachedAsync(string command, IChatClient client, CancellationToken ct)
    {
        if (_judgeCache.TryGet(command, out var cached))
            return cached;
        var verdict = await CommandJudge.JudgeAsync(client, command, ct);
        if (verdict is not null)
            _judgeCache.Add(command, verdict);
        return verdict;
    }

    /// <summary>每个用户轮次一颗引导点:悬停预览问题,点击跳回当时那轮 QA。</summary>
    private void AddTurnDot(Border anchor, string text)
    {
        var preview = text.ReplaceLineEndings(" ");
        if (preview.Length > 80)
            preview = preview[..80] + "…";
        var dot = new Border
        {
            Width = 9,
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = $"轮次 {_turns.Count + 1} · {preview}",
        };
        dot.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        dot.MouseLeftButtonUp += (_, _) => JumpToTurn(anchor);
        // 加载更早时轨也头部插入,点序与消息序一致;插完统一重编号。
        if (_turnInsertAt is int ti)
        {
            _turns.Insert(ti, (anchor, dot, preview));
            TurnRail.Children.Insert(ti, dot);
            _turnInsertAt = ti + 1;
        }
        else
        {
            _turns.Add((anchor, dot, preview));
            TurnRail.Children.Add(dot);
        }
    }

    private void ClearTurns()
    {
        _turns.Clear();
        _activeTurn = -1;
        TurnRail.Children.Clear();
    }

    private void JumpToTurn(Border anchor)
    {
        var y = anchor.TranslatePoint(new Point(0, 0), Dialog).Y;
        DialogScroll.ScrollToVerticalOffset(Math.Max(0, y - 8));
    }

    /// <summary>滚动时点亮视口所在轮次的引导点:只动状态变化的两颗,不每帧全量刷。</summary>
    private void OnDialogScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 跟着内容走的判定:自己在底部就恢复跟随;只有纵向位移才可能改变它 ——
        // 内容长高(ExtentHeight 变)不算用户翻页,不能把跟随关掉。
        var atBottom = DialogScroll.VerticalOffset + DialogScroll.ViewportHeight
            >= DialogScroll.ExtentHeight - 8;
        if (atBottom)
            _followBottom = true;
        else if (e.VerticalChange != 0)
            _followBottom = false;

        if (_turns.Count == 0)
            return;
        var offset = DialogScroll.VerticalOffset;
        var active = -1;
        for (var i = 0; i < _turns.Count; i++)
        {
            if (_turns[i].Anchor.TranslatePoint(new Point(0, 0), Dialog).Y <= offset + 24)
                active = i;
            else
                break;
        }
        if (active == _activeTurn)
            return;
        if (_activeTurn >= 0 && _activeTurn < _turns.Count)
            _turns[_activeTurn].Dot.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        if (active >= 0)
            _turns[active].Dot.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");
        _activeTurn = active;
    }

    /// <summary>思考内容的灰色折叠块:默认收起,点标题展开。</summary>
    private Border AddThinkingCard(string thinking)
    {
        var card = new ThinkingCard(thinking);
        AddDialogChild(card.Root);
        ScrollToEnd();
        return card.Root;
    }

    /// <summary>一次工具调用的一行:表头常显,结果正文默认收起,点表头展开。</summary>
    private ToolRow AddToolLine(string text)
    {
        var row = new ToolRow(text);
        AddDialogChild(row.Root);
        ScrollToEnd();
        return row;
    }

    /// <summary>tool_call_id → 结果正文的重画索引;RedrawFrom / 新对话时失效重建。</summary>
    private Dictionary<string, string>? _toolResultIndex;

    private Dictionary<string, string> ToolResultIndex()
    {
        if (_toolResultIndex is not null)
            return _toolResultIndex;

        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in _history)
        {
            if (message.Role == "tool" && !string.IsNullOrEmpty(message.ToolCallId) && message.Content is not null)
                index[message.ToolCallId] = message.Content;
        }
        _toolResultIndex = index;
        return index;
    }

    /// <summary>
    /// 工具调用行:表头是「› 工具名 · 耗时」,结果正文挂在下面默认收起;
    /// 有结果时表头带 ▸/▾,点一下展开 —— 用户能核对模型到底看到了什么。
    /// </summary>
    private sealed class ToolRow
    {
        /// <summary>界面展示上限:结果入历史时已限长,这里再收一道,免得一次展开重排几万字符。</summary>
        private const int MaxShownChars = 4000;

        private readonly TextBlock _header;
        private readonly TextBlock _body;
        private readonly ScrollViewer _viewport;
        private string _caption;
        private string _text = "";
        private bool _expanded;

        public StackPanel Root { get; }

        public ToolRow(string caption)
        {
            _caption = caption;

            _header = new TextBlock
            {
                Text = caption,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
            };
            _header.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            _header.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");

            _body = new TextBlock
            {
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            };
            _body.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
            _body.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");

            _viewport = new ScrollViewer
            {
                Content = _body,
                MaxHeight = 240,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 0, 0, 6),
            };

            Root = new StackPanel();
            Root.Children.Add(_header);
            Root.Children.Add(_viewport);
        }

        /// <summary>往表头续一段(耗时之类),与结果分开挂,顺序不乱。</summary>
        public void AppendSuffix(string suffix)
        {
            _caption += suffix;
            RenderHeader();
        }

        /// <summary>挂上结果正文;带截屏存档的结果顺带把画面缩略图挂出来,不用用户自己去找图。</summary>
        public void Attach(string? result)
        {
            if (string.IsNullOrWhiteSpace(result))
                return;

            var (text, shot) = SplitShot(result);
            _text = text.Length <= MaxShownChars
                ? text
                : text[..MaxShownChars] + $"\n…(共 {text.Length} 字符,界面只显示前 {MaxShownChars} 字符)…";
            _body.Text = _text;
            _header.Cursor = Cursors.Hand;
            _header.MouseLeftButtonUp += (_, _) => Toggle();
            RenderHeader();

            if (shot is not null && BuildShot(shot) is { } preview)
                Root.Children.Add(preview);
        }

        /// <summary>结果尾部的「[截屏] 路径」抽出来:文字照旧进正文,图片单独挂缩略图。</summary>
        private static (string Text, string? Shot) SplitShot(string result)
        {
            const string marker = "\n[截屏] ";
            var at = result.LastIndexOf(marker, StringComparison.Ordinal);
            if (at < 0)
                return (result, null);

            var path = result[(at + marker.Length)..].Trim();
            return path.Length > 0 && System.IO.File.Exists(path)
                ? (result[..at], path)
                : (result, null);
        }

        /// <summary>截屏缩略图:缩到 640 宽解码,点一下交给系统看图程序开原图。</summary>
        private static FrameworkElement? BuildShot(string path)
        {
            BitmapImage bitmap;
            try
            {
                bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 640;
                bitmap.UriSource = new Uri(path);
                bitmap.EndInit();
                bitmap.Freeze();
            }
            catch
            {
                // 图读不出来就只留文字结果,不因一张缩略图打断整轮
                return null;
            }

            var image = new Image
            {
                Source = bitmap,
                Stretch = Stretch.Uniform,
                MaxHeight = 220,
                HorizontalAlignment = HorizontalAlignment.Left,
            };

            var frame = new Border
            {
                Child = image,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            frame.SetResourceReference(Border.BorderBrushProperty, "LineStrongBrush");
            frame.MouseLeftButtonUp += (_, _) =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                    {
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // 没有默认看图程序就算了,不弹框打断对话
                }
            };
            return frame;
        }

        private void Toggle()
        {
            _expanded = !_expanded;
            _viewport.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
            RenderHeader();
        }

        private void RenderHeader() =>
            _header.Text = (_text.Length == 0 ? "" : _expanded ? "▾ " : "▸ ") + _caption;
    }

    /// <summary>一步里单个工具调用的审批与执行计划:审批先一次问完,执行再按原序走。</summary>
    private sealed class ToolPlan(ToolCall call, string payload, string title)
    {
        public ToolCall Call { get; } = call;
        public string Payload { get; } = payload;
        public string Title { get; } = title;

        /// <summary>参数损坏等硬失败:不进审批,直接回失败结果。</summary>
        public string? Invalid { get; init; }

        public bool NeedsHuman { get; set; }
        public bool Approved { get; set; }
        public string? JudgeNote { get; set; }
        public string? JudgeReason { get; set; }
    }

    private void AddNotice(string text)
    {
        var line = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        line.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        Dialog.Children.Add(line);
        ScrollToEnd();
    }

    /// <summary>
    /// 一步里多条需要人确认的操作:合成一张卡,一次决定全批。
    /// 拒绝就是全不做 —— 分批做要留给用户重新下指令,不该在这里替他想。
    /// </summary>
    private Task<bool> AskApprovalManyAsync(IReadOnlyList<(string Title, string Detail)> items, CancellationToken ct)
    {
        var body = new StringBuilder();
        for (var i = 0; i < items.Count; i++)
        {
            body.Append(i + 1).Append('.');
            if (items[i].Title != "命令执行确认")
                body.Append(' ').Append(items[i].Title);
            body.Append('\n').Append(items[i].Detail.Trim()).Append("\n\n");
        }

        return ShowApprovalCard($"本步 {items.Count} 项操作确认", body.ToString().TrimEnd(), null, ct);
    }

    /// <summary>
    /// 审批卡片。文案正式简洁:「命令执行确认」/「允许」/「拒绝」。
    /// 停止(ct 取消)时按拒绝处理,不让循环卡在等人上。
    /// </summary>
    private Task<bool> AskApprovalAsync(string title, string toolName, string detail, CancellationToken ct, string? reason = null)
    {
        var body = toolName == "run_command" || SftpTools.IsSftpTool(toolName)
            ? detail
            : $"{toolName}\n{detail}";
        return ShowApprovalCard(title, body, reason, ct);
    }

    /// <summary>卡片本体:标题 + 可滚动的明细 + 允许/拒绝;单条与多批共用。</summary>
    private async Task<bool> ShowApprovalCard(string title, string detail, string? reason, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6),
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var detailText = new TextBlock
        {
            Text = detail,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        detailText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        detailText.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");

        // 长命令/长参数要能全看完再决定:限高交给滚动视口,不把文字直接裁掉。
        var detailViewport = new ScrollViewer
        {
            Content = detailText,
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        var approve = MakeButton("允许", "AccentFillBrush");
        var reject = MakeButton("拒绝", null);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
        };
        buttons.Children.Add(reject);
        buttons.Children.Add(approve);

        var stack = new StackPanel();
        stack.Children.Add(titleText);
        stack.Children.Add(detailViewport);
        if (!string.IsNullOrWhiteSpace(reason))
        {
            var reasonText = new TextBlock
            {
                Text = "助手判定: " + reason,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            };
            reasonText.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
            stack.Children.Add(reasonText);
        }
        stack.Children.Add(buttons);

        var card = new Border
        {
            Child = stack,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 8, 8),
        };
        card.SetResourceReference(Border.BorderBrushProperty, "LineStrongBrush");
        card.SetResourceReference(Border.BackgroundProperty, "BgInsetBrush");

        void Finish(bool ok)
        {
            if (completion.Task.IsCompleted)
                return;

            buttons.Visibility = Visibility.Collapsed;

            var verdict = new TextBlock
            {
                Text = ok ? "已允许" : "已拒绝",
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 6, 0, 0),
            };
            verdict.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            stack.Children.Add(verdict);

            ScrollToEnd();
            completion.TrySetResult(ok);
        }

        approve.Click += (_, _) => Finish(true);
        reject.Click += (_, _) => Finish(false);
        using var registration = ct.Register(() => Dispatcher.Invoke(() => Finish(false)));

        Dialog.Children.Add(card);
        // 审批是要人动手的,必须拉到眼前,不看阅读位置。
        ScrollToEnd(force: true);
        return await completion.Task;
    }

    private Button MakeButton(string text, string? backgroundKey)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 12,
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(6, 0, 0, 0),
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        button.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        if (backgroundKey is not null)
            button.SetResourceReference(Control.BackgroundProperty, backgroundKey);
        return button;
    }

    /// <summary>用户是否在跟随最新内容:自己滚到过底部就恢复跟随,往上翻看历史时暂停。</summary>
    private bool _followBottom = true;

    /// <summary>
    /// 滚到底。默认尊重用户的阅读位置(上翻时不拽);force 用于用户自己触发的动作
    /// (发消息、审批卡这类必须看见的内容)。
    /// </summary>
    private void ScrollToEnd(bool force = false)
    {
        if (_suppressScroll || (!force && !_followBottom))
            return;
        Dispatcher.InvokeAsync(() =>
        {
            DialogScroll.ScrollToEnd();
            _followBottom = true;
        }, DispatcherPriority.Background);
    }

    private static string ReadCommand(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.TryGetProperty("command", out var command)
                ? command.GetString() ?? "(空命令)"
                : "(空命令)";
        }
        catch
        {
            return json;
        }
    }

    // ---- 流式回答的活气泡 ----

    /// <summary>
    /// 一轮流式回答的 UI 状态:思考进灰色折叠块,正文进左侧气泡,边收边追加。
    /// 回调来自 ChatAsync 的 await 续体,发起在 UI 线程,所以续体也在 UI 线程。
    /// </summary>
    private sealed class LiveReply
    {
        private readonly AgentPanel _panel;
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _thinking = new();
        private readonly StringBuilder _pendingThink = new();
        private readonly StringBuilder _pendingText = new();
        private ThinkingCard? _thinkCard;
        private Border? _bubble;
        private TextBlock? _block;
        private DispatcherTimer? _flush;

        public LiveReply(AgentPanel panel) => _panel = panel;

        public bool HasText => _text.Length > 0;
        public bool HasThinking => _thinking.Length > 0;
        public string Text => _text.ToString();
        public string? Thinking => _thinking.Length > 0 ? _thinking.ToString() : null;

        public void OnDelta(ChatDelta delta)
        {
            // 增量只进缓冲,上屏交给 50ms 批刷:长回答几千个碎片,
            // 逐片全量重赋 Text 是 O(n²) 拷贝加布局,体感无差 CPU 大降。
            if (!string.IsNullOrEmpty(delta.Thinking))
            {
                _thinking.Append(delta.Thinking);
                if (_thinkCard is null)
                {
                    _thinkCard = new ThinkingCard("");
                    _panel.Dialog.Children.Add(_thinkCard.Root);
                }
                _pendingThink.Append(delta.Thinking);
                EnsureFlush();
            }

            if (!string.IsNullOrEmpty(delta.Text))
            {
                _text.Append(delta.Text);
                if (_bubble is null)
                {
                    _block = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 12.5,
                        LineHeight = 19,
                    };
                    _block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                    _bubble = _panel.AddBubbleCore(_block, mine: false);
                }
                _pendingText.Append(delta.Text);
                EnsureFlush();
            }
        }

        private void EnsureFlush()
        {
            if (_flush is not null)
                return;
            _flush = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _flush.Tick += (_, _) => Flush();
            _flush.Start();
        }

        private void Flush()
        {
            if (_pendingThink.Length == 0 && _pendingText.Length == 0)
                return;
            if (_pendingThink.Length > 0)
            {
                _thinkCard!.Append(_pendingThink.ToString());
                _pendingThink.Clear();
            }
            if (_pendingText.Length > 0)
            {
                // Inlines 增量追加:只布局新增的 Run,不再全量重赋 Text 重排整段。
                AppendRun(_block!, _pendingText.ToString());
                _pendingText.Clear();
            }
            _panel.ScrollToEnd();
        }

        /// <summary>流结束:停批刷把剩余增量上屏,思考块收起。取消时也走这里,半截内容留在屏上。</summary>
        public void Complete()
        {
            _flush?.Stop();
            _flush = null;
            Flush();
            _thinkCard?.Collapse();
        }

        /// <summary>整轮拿到后:正文换成轻量 Markdown 渲染(代码块/加粗/行内代码)。</summary>
        public void RenderFinal(ChatMessage reply)
        {
            if (string.IsNullOrWhiteSpace(reply.Content))
                return;

            if (_bubble is not null)
                _bubble.Child = MarkdownLite.Render(reply.Content!);
            else
                _panel.AddMarkdownBubble(reply.Content!);
            // 带工具调用的中间回答不给「重新生成」:那会把整轮倒回去,语义不直觉。
            _panel.AddMessageActions(reply, allowRegenerate: reply.ToolCalls is not { Count: > 0 });
            _panel.ScrollToEnd();
        }
    }

    /// <summary>
    /// 思考内容折叠块:流式时展开跟着长,结束后收起并报耗时(「思考了 8.3s」,Qoder 式);
    /// 点标题仍能展开看内容,但话术只报时间,不写「点击展开」这类动词。
    /// 历史重画没有计时数据,话术退化为「思考过程」。
    /// </summary>
    private sealed class ThinkingCard
    {
        private readonly TextBlock _header;
        private readonly TextBlock _body;
        private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private bool _expanded = true;
        private string _label = "思考中…";

        public Border Root { get; }

        public ThinkingCard(string text)
        {
            _header = new TextBlock
            {
                Text = RenderHeader(),
                FontSize = 11,
                Cursor = Cursors.Hand,
            };
            _header.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            _header.MouseLeftButtonUp += (_, _) => Toggle();

            _body = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            };
            _body.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

            var stack = new StackPanel();
            stack.Children.Add(_header);
            stack.Children.Add(_body);

            Root = new Border
            {
                Child = stack,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 8, 8),
            };
            Root.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            Root.SetResourceReference(Border.BackgroundProperty, "BgInsetBrush");

            if (text.Length > 0)
            {
                // 历史重画:拿不到当初的耗时,只报「思考过程」。
                _label = "思考过程";
                Collapse();
            }
        }

        public void Append(string piece) => AppendRun(_body, piece);

        public void Collapse()
        {
            _expanded = false;
            _body.Visibility = Visibility.Collapsed;
            if (_label == "思考中…")
                _label = $"思考了 {Elapsed.Describe(_sw.Elapsed)}";
            _header.Text = RenderHeader();
        }

        private void Toggle()
        {
            _expanded = !_expanded;
            _body.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
            _header.Text = RenderHeader();
        }

        private string RenderHeader() => (_expanded ? "▾ " : "▸ ") + _label;
    }

    /// <summary>
    /// 流式追加一颗 Run;攒到 128 颗合并成一颗 —— 增量优势不变,
    /// 长回答的排版树不会随字数一直膨胀。
    /// </summary>
    internal static void AppendRun(TextBlock block, string piece)
    {
        block.Inlines.Add(new Run(piece));
        if (block.Inlines.Count < 128)
            return;
        var merged = block.Text;
        block.Inlines.Clear();
        block.Inlines.Add(new Run(merged));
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