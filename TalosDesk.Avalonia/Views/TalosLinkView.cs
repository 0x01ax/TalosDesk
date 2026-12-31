using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Platform;
using TalosDesk.TalosLink;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// TalosLink 远程协助页:单列上下两张紧凑卡——上方「本设备」(标题行右侧「允许他人协助本机」开关,打开即开始协助、关闭即停止;
/// 本机协助码与验证码并排一行,出口 IP 与「允许外网连接」开关同行,DDNS 摘要仅在开启外网时显示),
/// 下方「远控伙伴设备」(单输入框:可直接填协助码,也可整段粘贴共享信息自动拆解地址/验证码,配合权限与连接)。
/// 协助码由设备身份派生、常驻展示;验证码是真正的连接凭据。点「连接」后宿主新开会话标签,连上后直接显示远程画面。
/// </summary>
public sealed class TalosLinkView : UserControl, IAsyncDisposable
{
    private static readonly Regex SharedEndpointPattern = new(
        @"(?<![\w.-])(?:\[[0-9A-Fa-f:.]+\](?::\d{1,5})?|(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?|(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,}(?::\d{1,5})?)(?![\w.-])",
        RegexOptions.Compiled);
    private static readonly Regex SharedCodePattern = new(
        @"(?:协助码|临时密码|Assist code|Temporary password)\s*[:：]?\s*([A-Za-z0-9][A-Za-z0-9-]{5,79})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SharedVerifyPattern = new(
        @"(?:验证码|Verification code|Verify code)\s*[:：]?\s*([A-Za-z0-9][A-Za-z0-9 -]{4,12}[A-Za-z0-9])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly StackPanel _homeRoot = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(16),
        Spacing = 12,
    };
    private const string CodePlaceholder = "…";
    // 两卡共用一套网格:标题行 24、凭据槽/主操作 40、分段页签 20(+segTrack 内边距 2*2=24)。
    private const double HeadHeight = 24;
    private const double ControlHeight = 40;
    private const double ActionWidth = 64;
    private const double ModeTabHeight = 20;
    private const int HistoryDisplayLimit = 10;
    private readonly StackPanel _historyList = new() { Spacing = 4, IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
    private readonly StackPanel _shareDetails = new() { IsVisible = false };
    private readonly StackPanel _peerBar = new() { IsVisible = false, Spacing = 8 };
    private readonly Grid _peerActions = new() { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };

    private readonly TextBox _shareCode = new() { Classes = { "codeValue" }, IsReadOnly = true, Text = CodePlaceholder };
    private readonly TextBox _verifyCode = new() { Classes = { "codeValue" }, IsReadOnly = true, Text = "—" };
    private readonly Button _verifyShort = new() { Content = Loc.T("短期"), Classes = { "paneTab" }, Height = ModeTabHeight, FontSize = 10.5, Padding = new Thickness(10, 0), Margin = new Thickness(0, 0, 1, 0) };
    private readonly Button _verifyLong = new() { Content = Loc.T("长期"), Classes = { "paneTab" }, Height = ModeTabHeight, FontSize = 10.5, Padding = new Thickness(10, 0), Margin = new Thickness(0) };
    private readonly Button _verifyRefresh = new() { Content = Loc.T("换一个"), Classes = { "outline" }, Width = ActionWidth, Height = ControlHeight, FontSize = 10.5, Padding = new Thickness(0), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _exitIp = new() { Height = 32, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0) };
    private readonly StackPanel _ddnsSummary = new() { IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _ddnsEndpoint = new()
    {
        Classes = { "caption" },
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly TextBlock _ddnsState = new()
    {
        Classes = { "caption" },
        VerticalAlignment = VerticalAlignment.Center,
        IsVisible = false,
    };
    private readonly Button _ddnsConfig = new()
    {
        Content = Loc.T("配置"),
        Classes = { "outline" },
        Height = 28,
        FontSize = 10.5,
        Padding = new Thickness(12, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly CheckBox _allowAssist = new()
    {
        Content = Loc.T("允许他人协助本机"),
        Classes = { "switch" },
        VerticalAlignment = VerticalAlignment.Center,
        IsChecked = AppPreferences.Instance.AllowAssist,
    };
    private readonly CheckBox _allowPublic = new()
    {
        Content = Loc.T("允许外网连接"),
        Classes = { "switch" },
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _shareStatus = new()
    {
        IsVisible = false,
        TextWrapping = TextWrapping.Wrap,
        Classes = { "caption" },
        Margin = new Thickness(0, 10, 0, 0),
    };
    private readonly Button _copyShare = new() { Content = Loc.T("复制"), IsEnabled = false, Classes = { "outline" }, Width = ActionWidth, Height = ControlHeight, FontSize = 10.5, Padding = new Thickness(0), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _downgrade = new() { Content = Loc.T("降为仅观看"), IsEnabled = false, IsVisible = false, Height = 32, Classes = { "outline" } };
    private readonly Button _disconnectPeer = new() { Content = Loc.T("断开对方"), IsEnabled = false, IsVisible = false, Height = 32, Classes = { "outline" } };

    private readonly TextBox _connectInput = new()
    {
        Name = "ConnectInput",
        Classes = { "field" },
        Height = ControlHeight,
        Text = "",
        PlaceholderText = Loc.T("请输入协助码、IP 地址或粘贴共享信息"),
    };
    private readonly Button _connectControl = new() { Content = Loc.T("远程操作"), Classes = { "paneTab" }, Height = ModeTabHeight, FontSize = 10.5, Padding = new Thickness(10, 0), Margin = new Thickness(0, 0, 1, 0), Tag = "active" };
    private readonly Button _connectView = new() { Content = Loc.T("仅观看"), Classes = { "paneTab" }, Height = ModeTabHeight, FontSize = 10.5, Padding = new Thickness(10, 0), Margin = new Thickness(0) };
    private readonly Button _connect = new() { Content = Loc.T("连接"), Classes = { "primary" }, Width = 104, Height = ControlHeight, FontSize = 11.5, Margin = new Thickness(8, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _relayConfig = new() { Content = Loc.T("自建中继"), Classes = { "outline" }, Height = 24, FontSize = 11, Padding = new Thickness(8, 0), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _connectStatus = new()
    {
        IsVisible = false,
        TextWrapping = TextWrapping.Wrap,
        Classes = { "caption" },
        Foreground = ThemeLookup.Brush("DangerBrush"),
        Margin = new Thickness(0, 10, 0, 0),
    };

    private readonly Lazy<Task<TalosIdentity>> _identity = new(() => Task.Run(TalosIdentity.Load));
    private TalosServer? _server;
    private TalosServiceShare? _service;
    private TalosDiscovery? _discovery;
    private ITalosDesktop? _desktop;
    private TalosDdnsUpdater? _ddns;
    private bool _loaded, _disposed, _changingShare, _loadingDdns, _syncingAssist, _userToggledShare;
    private bool _serviceSharing, _syncingAllowPublic;
    private readonly DispatcherTimer _clipboardTimer;
    private readonly SemaphoreSlim _clipboardGate = new(1, 1);
    private string? _lastClipboard, _hostClipboardText;
    private int _copyShareVersion;
    private Task? _disposeTask, _initTask;
    private string _assistCode = "", _longTermCode = "", _shortCode = TalosVerifyCode.Generate();
    private bool _verifyLongTerm, _syncingVerify, _connectViewOnly;
    private string _serviceVerifySignature = "";

    private ITalosShareHost? ShareHost => _service is { } service ? service : _server;
    public bool Sharing => _service is { } service ? service.Sharing : _server is not null;
    internal bool IsDisposed => _disposed;
    internal int SharePort { get; set; } = TalosServer.DefaultPort;
    internal int ShareServerPort => _service is { } service ? service.Port : _server?.Port ?? 0;
    internal string ActiveVerifyCode => _service is { } service ? service.VerifyCode : _server?.VerifyCode ?? "";
    internal string ShareFingerprint => _service is { } service ? service.Fingerprint : _server?.Fingerprint ?? "";
    public event Action<bool>? SharingChanged;

    /// <summary>用户点了「连接」并通过校验:协助码与验证码已归一,地址可为空(走局域网发现)。</summary>
    public event Action<string, string, string, TalosMode>? ConnectRequested;

    internal bool HomeVisible => _homeRoot.IsVisible;
    internal bool ShareDetailsVisible => _shareDetails.IsVisible;
    internal string ShareCodeDisplay => _shareCode.Text ?? "";
    internal string VerifyCodeDisplay => _verifyCode.Text ?? "";
    internal bool VerifyLongTerm => _verifyLongTerm;
    internal bool CopyShareEnabled => _copyShare.IsEnabled;
    internal string AllowAssistText => _allowAssist.Content as string ?? "";
    internal bool AllowAssistChecked => _allowAssist.IsChecked == true;
    internal bool DdnsSummaryVisible => _ddnsSummary.IsVisible;
    internal bool DdnsConfigEnabled => _ddnsConfig.IsEnabled;
    internal string DdnsSummaryText => _ddnsEndpoint.Text ?? "";
    internal string DdnsStateText => _ddnsState.IsVisible ? _ddnsState.Text ?? "" : "";
    internal TalosDdnsUpdater? Ddns => _ddns;
    internal bool ExitIpEnabled => _exitIp.IsEnabled;
    internal bool AllowPublicEnabled => _allowPublic.IsEnabled;
    internal string ConnectButtonText => _connect.Content as string ?? "";
    internal bool ConnectStatusVisible => _connectStatus.IsVisible;
    internal string ConnectStatusText => _connectStatus.IsVisible ? _connectStatus.Text ?? "" : "";
    internal bool ConnectViewOnly => _connectViewOnly;
    internal string ConnectInputText => _connectInput.Text ?? "";
    internal TextBox ConnectInputBox => _connectInput;
    internal int HistoryCount => _historyList.Children.Count;
    internal bool HistoryVisible => _historyList.IsVisible;
    internal string HistoryCodeText(int index) => ((TextBlock)((Grid)((Border)_historyList.Children[index]).Child!).Children[0]).Text ?? "";
    internal string HistoryAddressText(int index) => ((TextBlock)((Grid)((Border)_historyList.Children[index]).Child!).Children[1]).Text ?? "";

    public TalosLinkView()
    {
        _exitIp.Classes.Add("fieldCombo");
        _exitIp.ItemsSource = LanAddresses();
        _exitIp.SelectedIndex = 0;

        var codeHead = new Grid { Height = HeadHeight };
        codeHead.Children.Add(Label(Loc.T("本机协助码")));
        var codeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 6, 0, 0) };
        codeRow.Children.Add(Well(_shareCode));
        Grid.SetColumn(_copyShare, 1);
        codeRow.Children.Add(_copyShare);
        var codeCol = new StackPanel();
        codeCol.Children.Add(codeHead);
        codeCol.Children.Add(codeRow);

        var verifyHead = new Grid { Height = HeadHeight, ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        verifyHead.Children.Add(Label(Loc.T("验证码")));
        var verifyModes = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        verifyModes.Children.Add(_verifyShort);
        verifyModes.Children.Add(_verifyLong);
        var verifySwitch = new Border { Classes = { "segTrack" }, Child = verifyModes };
        Grid.SetColumn(verifySwitch, 1);
        verifyHead.Children.Add(verifySwitch);

        var verifyRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 6, 0, 0) };
        verifyRow.Children.Add(Well(_verifyCode));
        Grid.SetColumn(_verifyRefresh, 1);
        verifyRow.Children.Add(_verifyRefresh);
        var verifyCol = new StackPanel();
        verifyCol.Children.Add(verifyHead);
        verifyCol.Children.Add(verifyRow);

        // 等宽两列:左右凭据槽与右侧按钮严格对齐。
        var codesRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 16 };
        codesRow.Children.Add(codeCol);
        Grid.SetColumn(verifyCol, 1);
        codesRow.Children.Add(verifyCol);

        var ddnsRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        ddnsRow.Children.Add(_ddnsEndpoint);
        Grid.SetColumn(_ddnsState, 1);
        ddnsRow.Children.Add(_ddnsState);
        Grid.SetColumn(_ddnsConfig, 2);
        ddnsRow.Children.Add(_ddnsConfig);
        _ddnsSummary.Children.Add(ddnsRow);

        var exitRow = new Grid { Height = 32, ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        exitRow.Children.Add(Label(Loc.T("出口 IP")));
        Grid.SetColumn(_exitIp, 1);
        exitRow.Children.Add(_exitIp);
        Grid.SetColumn(_allowPublic, 2);
        exitRow.Children.Add(_allowPublic);

        var shareHead = new Grid { Height = HeadHeight, ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        shareHead.Children.Add(CardTitle(Loc.T("本设备")));
        Grid.SetColumn(_allowAssist, 1);
        shareHead.Children.Add(_allowAssist);
        var shareCard = new StackPanel();
        shareCard.Children.Add(shareHead);
        shareCard.Children.Add(Divider(new Thickness(0, 8, 0, 12)));
        shareCard.Children.Add(codesRow);
        shareCard.Children.Add(Divider(new Thickness(0, 12, 0, 12)));
        shareCard.Children.Add(exitRow);
        shareCard.Children.Add(_ddnsSummary);
        shareCard.Children.Add(_shareStatus);
        _peerActions.Children.Add(_downgrade);
        _peerActions.Children.Add(_disconnectPeer);
        Grid.SetColumn(_disconnectPeer, 1);
        _peerBar.Children.Add(_peerActions);
        _peerBar.Margin = new Thickness(0, 12, 0, 0);
        _shareDetails.Children.Add(_peerBar);
        shareCard.Children.Add(_shareDetails);

        var connectModes = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        connectModes.Children.Add(_connectControl);
        connectModes.Children.Add(_connectView);
        var connectRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        connectRow.Children.Add(_connectInput);
        Grid.SetColumn(_connect, 1);
        connectRow.Children.Add(_connect);
        var connectHead = new Grid { Height = HeadHeight, ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        connectHead.Children.Add(CardTitle(Loc.T("远控伙伴设备")));
        Grid.SetColumn(_relayConfig, 1);
        connectHead.Children.Add(_relayConfig);
        var connectModesTrack = new Border { Classes = { "segTrack" }, Child = connectModes };
        Grid.SetColumn(connectModesTrack, 2);
        connectHead.Children.Add(connectModesTrack);
        var connectCard = new StackPanel();
        connectCard.Children.Add(connectHead);
        connectCard.Children.Add(Divider(new Thickness(0, 8, 0, 12)));
        _relayConfig.Click += async (_, _) => await ConfigureRelay();
        connectCard.Children.Add(connectRow);
        connectCard.Children.Add(_historyList);
        connectCard.Children.Add(_connectStatus);

        _homeRoot.Children.Add(Card(shareCard));
        _homeRoot.Children.Add(Card(connectCard));

        Content = new ScrollViewer
        {
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _homeRoot,
        };

        _ddns = new TalosDdnsUpdater();
        _ddns.StatusChanged += OnDdnsStatusChanged;
        _exitIp.SelectionChanged += (_, _) => UpdateAdvertise();
        _allowPublic.IsCheckedChanged += (_, _) =>
        {
            if (_syncingAllowPublic) return;
            var allow = _allowPublic.IsChecked == true;
            if (_service is { } service)
            {
                if (!_loadingDdns && _allowPublic.IsEnabled)
                    _ = RunServiceOpAsync(service.SetAllowPublicAsync(allow), "切换协助状态失败，请重试");
            }
            else if (_server is not null && _allowPublic.IsEnabled)
                _server.AllowPublic = allow;
            OnAllowPublicToggled();
            RefreshDdnsUi();
            ApplySettingsLock(Sharing);
        };
        _ddnsConfig.Click += async (_, _) => await OpenDdnsDialogAsync();
        _allowAssist.IsCheckedChanged += async (_, _) => await OnAllowAssistToggledAsync();
        _copyShare.Click += async (_, _) => await CopyShareAsync();
        _verifyShort.Click += (_, _) => SwitchVerifyMode(false);
        _verifyLong.Click += (_, _) => SwitchVerifyMode(true);
        _verifyRefresh.Click += (_, _) => RegenerateVerifyCode();
        _verifyCode.TextChanged += (_, _) => OnVerifyInputChanged();
        _verifyCode.LostFocus += (_, _) => { if (_verifyLongTerm) CommitLongTermCode(); };
        _connectControl.Click += (_, _) => SetConnectMode(false);
        _connectView.Click += (_, _) => SetConnectMode(true);
        _connect.Click += async (_, _) => await TryConnectAsync();
        _connectInput.TextChanged += (_, _) => ClearConnectStatus();
        _connectInput.KeyDown += OnConnectKeyDown;
        // Avalonia 12 的 PastingFromClipboardEvent 仅以 Bubble 路由派发，必须用 Bubble 才能拦到
        _connectInput.AddHandler(TextBox.PastingFromClipboardEvent, OnConnectPasting, RoutingStrategies.Bubble);
        TalosHistoryStore.Changed += OnHistoryChanged;
        RefreshVerifyUi();
        if (TalosIdentity.CachedAssistCode is { Length: > 0 } cached)
        {
            _assistCode = cached;
            _shareCode.Text = TalosAssistCode.Format(cached);
        }
        ApplySettingsLock(false);
        _downgrade.Click += (_, _) => ShareHost?.Downgrade();
        _disconnectPeer.Click += (_, _) => ShareHost?.Disconnect();
        AttachedToVisualTree += async (_, _) =>
        {
            if (_loaded || _disposed) return;
            _loaded = true;
            await InitializeAsync();
        };
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _clipboardTimer.Tick += async (_, _) => await PollClipboard();
    }

    /// <summary>幂等初始化:加载身份/验证码/桌面后,若允许协助开关为开则立即开始共享。</summary>
    internal Task InitializeAsync() => _initTask ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        // 系统服务已运行时由其持有身份、监听与连接，界面走服务代理；否则保持进程内共享。
        var serviceStatus = await TalosServiceClient.QueryAsync();
        if (_disposed) return;
        if (serviceStatus is { Running: true })
        {
            await InitializeServiceAsync(serviceStatus);
            return;
        }
        await Task.WhenAll(LoadDesktop(), LoadIdentityAsync(), LoadVerifySettingsAsync(), LoadDdnsSettingsAsync(), LoadHistoryAsync());
        if (_disposed) return;
        if (_allowAssist.IsChecked == true && _server is null)
            await RunShareChangeAsync(StartSharing);
    }

    /// <summary>系统服务已运行时接管共享区：身份/验证码/配置都以服务为准，不与进程内共享并行。</summary>
    private async Task InitializeServiceAsync(TalosServiceStatus status)
    {
        if (_disposed || _service is not null) return;
        var service = new TalosServiceShare(status);
        _service = service;
        service.SnapshotChanged += OnServiceSnapshotChanged;
        AppLog.Write($"TalosLink 界面接入系统服务：端口 {service.Port}，共享中 {service.Sharing}");
        await Task.WhenAll(LoadDdnsSettingsAsync(), LoadHistoryAsync());
        if (_disposed) return;
        SyncServiceUi();
        if (_allowAssist.IsChecked == true && !service.Sharing)
            await RunShareChangeAsync(StartSharing);
    }

    private void OnServiceSnapshotChanged() =>
        Dispatcher.UIThread.Post(() => { if (!_disposed && _service is not null) SyncServiceUi(); });

    /// <summary>把系统服务快照镜像到共享卡片：身份、验证码、开关与状态文案均以服务为准。</summary>
    private void SyncServiceUi()
    {
        if (_disposed || _service is not { } service) return;
        var status = service.Current;
        var sharing = status.Sharing;
        if (status.AssistCode.Length > 0 && !string.Equals(_assistCode, status.AssistCode, StringComparison.Ordinal))
        {
            _assistCode = status.AssistCode;
            _shareCode.Text = TalosAssistCode.Format(status.AssistCode);
        }
        var signature = status.LongTermVerify + "|" + status.VerifyCode;
        if (!string.Equals(_serviceVerifySignature, signature, StringComparison.Ordinal))
        {
            _serviceVerifySignature = signature;
            _verifyLongTerm = status.LongTermVerify;
            var code = TalosVerifyCode.Normalize(status.VerifyCode);
            if (TalosVerifyCode.IsValid(code))
            {
                if (_verifyLongTerm) _longTermCode = code; else _shortCode = code;
            }
            else if (_verifyLongTerm && !TalosVerifyCode.IsValid(_longTermCode))
            {
                _longTermCode = TalosVerifyCode.Generate();
            }
            RefreshVerifyUi();
            ClearCopyFeedback();
        }
        if (sharing && _allowPublic.IsChecked != status.AllowPublic)
        {
            _syncingAllowPublic = true;
            try { _allowPublic.IsChecked = status.AllowPublic; }
            finally { _syncingAllowPublic = false; }
        }
        RefreshDdnsUi();
        ApplySettingsLock(sharing);
        if (sharing != _serviceSharing)
        {
            _serviceSharing = sharing;
            _copyShareVersion++;
            SetCopyText(false);
            Volatile.Write(ref _hostClipboardText, null);
            _shareDetails.IsVisible = sharing;
            if (!sharing)
            {
                _peerBar.IsVisible = false;
                _downgrade.IsVisible = false; _disconnectPeer.IsVisible = false;
                _downgrade.IsEnabled = _disconnectPeer.IsEnabled = false;
                SetShareStatus("协助已停止");
            }
            _copyShare.IsEnabled = sharing;
            UpdateClipboardTimer();
            if (!_changingShare) SyncAssistSwitch(sharing);
            SharingChanged?.Invoke(sharing);
        }
        if (!_changingShare) _allowAssist.IsEnabled = true;
        if (sharing)
        {
            if (status.StatusText.Length > 0) SetShareStatus(status.StatusText);
            UpdateShareUi();
        }
    }

    /// <summary>下发服务操作并展示失败原因；服务未运行时给出回退文案。</summary>
    private async Task<TalosServiceReply> RunServiceOpAsync(Task<TalosServiceReply> operation, string fallbackError)
    {
        TalosServiceReply reply;
        try { reply = await operation; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or SocketException)
        {
            AppLog.Write($"TalosLink 服务操作失败：{ex.GetType().Name} {ex.Message}");
            if (!_disposed) SetShareStatus(fallbackError);
            return new TalosServiceReply { Ok = false, Error = fallbackError };
        }
        if (!reply.Ok && !_disposed)
            SetShareStatus(reply.Error.Length > 0 ? reply.Error : fallbackError);
        return reply;
    }

    private static TextBlock Label(string text) =>
        new() { Text = text, Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center };

    private static Border Well(Control content, double minWidth = 0) =>
        new() { Classes = { "codeWell" }, Height = ControlHeight, MinWidth = minWidth, Child = content };

    private static Border Card(Control content) => new()
    {
        Classes = { "card" },
        Width = 500,
        Padding = new Thickness(20, 16),
        CornerRadius = new CornerRadius(12),
        Margin = new Thickness(0),
        Child = content,
    };

    private static TextBlock CardTitle(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        FontWeight = FontWeight.SemiBold,
        Foreground = ThemeLookup.Brush("TextBrush"),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static Border Divider(Thickness margin) =>
        new() { Height = 1, Background = ThemeLookup.Brush("LineBrush"), Margin = margin };

    // 切换会话标签会把本页从可视树摘下(TopLevel.GetTopLevel(this) 为 null),输入弹窗与剪贴板需回退主窗口。
    private Window? OwnerWindow =>
        TopLevel.GetTopLevel(this) as Window
        ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    private void SetShareStatus(string text) { if (!_disposed) { _shareStatus.Text = Loc.T(text); _shareStatus.IsVisible = true; } }
    private void ClearShareStatus() { if (_disposed) return; _shareStatus.Text = ""; _shareStatus.IsVisible = false; }

    private void SyncAssistSwitch(bool sharing)
    {
        _syncingAssist = true;
        try { _allowAssist.IsChecked = sharing; }
        finally { _syncingAssist = false; }
    }

    /// <summary>共享中锁定出口、外网开关与 DDNS 配置入口:中途改动不影响已建立的连接;DDNS 摘要仅在允许外网连接时显示。</summary>
    internal void ApplySettingsLock(bool sharing)
    {
        var allowPublic = _allowPublic.IsChecked == true;
        _exitIp.IsEnabled = !sharing;
        _allowPublic.IsEnabled = !sharing;
        _ddnsSummary.IsVisible = allowPublic;
        _ddnsConfig.IsEnabled = !sharing;
        _relayConfig.IsEnabled = !sharing;
        RefreshRelay();
    }

    private void SetCopyText(bool copied) => _copyShare.Content = Loc.T(copied ? "已复制" : "复制");

    private async Task LoadDesktop()
    {
        try
        {
            var desktop = await Task.Run(() => (PlatformServices.TalosDesktop ?? throw new PlatformNotSupportedException("此平台暂不支持协助"))());
            if (_disposed) { desktop.Dispose(); return; }
            _desktop?.Dispose(); _desktop = desktop;
            _allowAssist.IsEnabled = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        { if (!_disposed) { _allowAssist.IsEnabled = false; SetShareStatus(ex.Message); } }
    }

    private async Task LoadIdentityAsync()
    {
        try
        {
            var identity = await _identity.Value;
            if (_disposed) return;
            _assistCode = identity.AssistCode;
            _shareCode.Text = TalosAssistCode.Format(_assistCode);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Security.Cryptography.CryptographicException)
        { AppLog.Write("TalosLink 加载本机身份失败: " + ex.Message); }
    }

    private async Task LoadVerifySettingsAsync()
    {
        try
        {
            var (longTerm, code) = await Task.Run(TalosVerifyStore.Load);
            if (_disposed) return;
            _verifyLongTerm = longTerm;
            _longTermCode = TalosVerifyCode.IsValid(code) ? TalosVerifyCode.Normalize(code) : (longTerm ? TalosVerifyCode.Generate() : "");
            RefreshVerifyUi();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        { AppLog.Write("TalosLink 加载验证码设置失败: " + ex.Message); }
    }

    private void RefreshVerifyUi()
    {
        if (_disposed) return;
        _verifyShort.Tag = _verifyLongTerm ? null : "active";
        _verifyLong.Tag = _verifyLongTerm ? "active" : null;
        _verifyCode.IsReadOnly = !_verifyLongTerm;
        var text = _verifyLongTerm
            ? (TalosVerifyCode.IsValid(_longTermCode) ? _longTermCode : "—")
            : _shortCode;
        SetVerifyText(text);
    }

    private async Task LoadDdnsSettingsAsync()
    {
        if (_ddns is not { } ddns) return;
        try
        {
            var config = await Task.Run(TalosDdnsStore.Load);
            if (_disposed) return;
            _loadingDdns = true;
            try { _allowPublic.IsChecked = config.Enabled; }
            finally { _loadingDdns = false; }
            ddns.UpdateConfig(config);
            RefreshDdnsUi();
            ApplySettingsLock(Sharing);
            ddns.StartWatch();
            if (config.Enabled && config.Configured)
                _ = ddns.RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        { AppLog.Write("TalosLink 加载 DDNS 设置失败: " + ex.Message); }
    }

    private void OnAllowPublicToggled()
    {
        if (!_loaded || _loadingDdns || _ddns is not { } ddns) return;
        var enabled = _allowPublic.IsChecked == true;
        ddns.UpdateConfig(ddns.Config with { Enabled = enabled });
        SaveDdnsConfig();
        if (enabled && ddns.Config.Configured)
            _ = ddns.RefreshAsync();
    }

    private void OnDdnsStatusChanged(TalosDdnsStatus status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            if (_loaded && status.State is TalosDdnsState.Updated or TalosDdnsState.WaitingDns or TalosDdnsState.Failed)
                SaveDdnsConfig();
            RefreshDdnsUi();
        });
    }

    private void SaveDdnsConfig()
    {
        if (_ddns is not { } ddns) return;
        _ = Task.Run(() =>
        {
            try { TalosDdnsStore.Save(ddns.Config); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
            { AppLog.Write("保存 TalosLink DDNS 设置失败: " + ex.Message); }
        });
    }

    private void RefreshDdnsUi()
    {
        if (_disposed) return;
        _ddnsSummary.IsVisible = _allowPublic.IsChecked == true;
        if (_ddns is not { } ddns) return;
        var config = ddns.Config;
        if (!config.Configured)
        {
            _ddnsEndpoint.Text = Loc.T("未配置 DDNS");
            _ddnsEndpoint.Foreground = ThemeLookup.Brush("TextDimBrush");
            _ddnsState.IsVisible = false;
            _ddnsState.Text = "";
            return;
        }

        _ddnsEndpoint.Text = TalosAddress.FormatHost(TalosDdnsConfig.NormalizeHostname(config.Hostname), config.ExternalPort);
        _ddnsEndpoint.Foreground = ThemeLookup.Brush("TextBrush");
        var (text, brushKey) = DescribeDdnsState(ddns.Status);
        _ddnsState.IsVisible = text.Length > 0;
        _ddnsState.Text = text.Length > 0 ? "● " + text : "";
        _ddnsState.Foreground = ThemeLookup.Brush(brushKey);
    }

    private static (string Text, string BrushKey) DescribeDdnsState(TalosDdnsStatus status) => status.State switch
    {
        TalosDdnsState.Updating => (Loc.T("更新中"), "AccentBrush"),
        TalosDdnsState.Updated => (FormatUpdatedState(status), "OkBrush"),
        TalosDdnsState.WaitingDns => (Loc.T("等待生效"), "WarnBrush"),
        TalosDdnsState.Failed => (Loc.T("失败"), "DangerBrush"),
        _ => ("", "TextDimBrush"),
    };

    private static string FormatUpdatedState(TalosDdnsStatus status)
    {
        var at = status.UpdatedAt ?? status.CheckedAt;
        return at is { } time ? Loc.T("已更新") + " " + time.LocalDateTime.ToString("HH:mm") : Loc.T("已更新");
    }

    private async Task<bool> OpenDdnsDialogAsync()
    {
        if (_disposed || _ddns is not { } ddns) return false;
        if (OwnerWindow is not { } owner) return false;
        var dialog = new DdnsDialog(ddns);
        await dialog.ShowDialog(owner);
        if (_disposed) return false;
        RefreshDdnsUi();
        return dialog.Saved;
    }

    private void RefreshRelay()
    {
        var host = ShareHost;
        _relayConfig.Content = _ddns?.Config.Relay is null ? Loc.T("自建中继")
            : host is null ? Loc.T("中继已配置")
            : host.RelayReady ? Loc.T("中继在线") : host.Connected ? Loc.T("中继已配置") : Loc.T("中继连接中");
    }

    private async Task ConfigureRelay()
    {
        if (_disposed || Sharing || _ddns is not { } ddns || OwnerWindow is not { } owner) return;
        var dialog = new TalosRelayDialog(ddns.Config.Relay);
        if (!await dialog.ShowDialog<bool>(owner) || _disposed || Sharing) return;
        var config = ddns.Config with { Relay = dialog.Settings };
        if (_service is { } service)
        {
            var reply = await RunServiceOpAsync(service.SetRelayAsync(dialog.Settings), "保存中继设置失败");
            if (!reply.Ok) return;
        }
        try
        {
            TalosDdnsStore.Save(config);
            ddns.UpdateConfig(config);
            RefreshRelay();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        { SetConnectStatus(Loc.T("保存中继设置失败")); }
    }

    /// <summary>外网可使用公网地址或中继，DDNS 仅为可选地址来源。</summary>
    private async Task OnAllowAssistToggledAsync()
    {
        if (_syncingAssist || _disposed) return;
        var enable = _allowAssist.IsChecked == true;
        AppPreferences.Instance.AllowAssist = enable;
        AppPreferences.Instance.Save();
        _userToggledShare = enable;
        try { await RunShareChangeAsync(enable ? StartSharing : StopSharing); }
        finally { _userToggledShare = false; }
    }

    private void SetVerifyText(string text)
    {
        _syncingVerify = true;
        try { if (!string.Equals(_verifyCode.Text, text, StringComparison.Ordinal)) _verifyCode.Text = text; }
        finally { _syncingVerify = false; }
    }

    private void SaveVerifySettings()
    {
        if (_service is not null || !TalosVerifyCode.IsValid(_longTermCode)) return;
        try { TalosVerifyStore.Save(_verifyLongTerm, _longTermCode); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        { AppLog.Write("保存 TalosLink 验证码设置失败: " + ex.Message); }
    }

    private void SetHostVerifyCode(string code)
    {
        if (_service is { } service) { _ = RunServiceOpAsync(service.SetVerifyCodeAsync(code), "切换协助状态失败，请重试"); return; }
        _server?.SetVerifyCode(code);
    }

    private void SwitchVerifyMode(bool longTerm)
    {
        if (_disposed || _verifyLongTerm == longTerm) return;
        if (_service is { } service)
        {
            _verifyLongTerm = longTerm;
            if (longTerm && !TalosVerifyCode.IsValid(_longTermCode)) _longTermCode = TalosVerifyCode.Generate();
            if (!longTerm) _shortCode = TalosVerifyCode.Generate();
            RefreshVerifyUi();
            ClearCopyFeedback();
            _ = RunServiceOpAsync(service.SetVerifyModeAsync(longTerm, longTerm ? _longTermCode : _shortCode), "切换协助状态失败，请重试");
            return;
        }
        _verifyLongTerm = longTerm;
        if (longTerm && !TalosVerifyCode.IsValid(_longTermCode)) _longTermCode = TalosVerifyCode.Generate();
        if (!longTerm) _shortCode = TalosVerifyCode.Generate();
        SaveVerifySettings();
        if (_server is { } server)
        {
            // 共享中切换模式:长期用保存的码并关闭一次作废,短期换一个新码并开启一次作废(已连会话不受影响)。
            if (longTerm) { server.RotateVerifyOnUse = false; server.SetVerifyCode(_longTermCode); }
            else { server.SetVerifyCode(_shortCode); server.RotateVerifyOnUse = true; }
        }
        RefreshVerifyUi();
    }

    private void RegenerateVerifyCode()
    {
        if (_disposed) return;
        if (_service is { } service)
        {
            var code = TalosVerifyCode.Generate();
            if (_verifyLongTerm) _longTermCode = code; else _shortCode = code;
            SetVerifyText(code);
            ClearCopyFeedback();
            _ = RunServiceOpAsync(service.SetVerifyCodeAsync(code), "切换协助状态失败，请重试");
            return;
        }
        if (_verifyLongTerm)
        {
            _longTermCode = TalosVerifyCode.Generate();
            SaveVerifySettings();
            _server?.SetVerifyCode(_longTermCode);
            SetVerifyText(_longTermCode);
        }
        else
        {
            _shortCode = TalosVerifyCode.Generate();
            _server?.SetVerifyCode(_shortCode);
            SetVerifyText(_shortCode);
        }
        ClearCopyFeedback();
    }

    private void ClearCopyFeedback()
    {
        if (_disposed) return;
        _copyShareVersion++;
        SetCopyText(false);
    }

    private void OnVerifyInputChanged()
    {
        if (_syncingVerify || !_verifyLongTerm || _disposed) return;
        var raw = _verifyCode.Text ?? "";
        var typed = new string(raw.Where(char.IsAsciiLetterOrDigit).Take(TalosVerifyCode.Length).Select(char.ToUpperInvariant).ToArray());
        if (!string.Equals(raw, typed, StringComparison.Ordinal)) SetVerifyText(typed);
        if (typed.Length != TalosVerifyCode.Length || string.Equals(typed, _longTermCode, StringComparison.Ordinal)) return;
        _longTermCode = typed;
        SaveVerifySettings();
        SetHostVerifyCode(typed);
    }

    private void CommitLongTermCode()
    {
        if (_disposed || !_verifyLongTerm) return;
        var normalized = TalosVerifyCode.Normalize(_verifyCode.Text);
        if (!TalosVerifyCode.IsValid(normalized))
        {
            SetVerifyText(TalosVerifyCode.IsValid(_longTermCode) ? _longTermCode : "—");
            return;
        }
        SetVerifyText(normalized);
        if (string.Equals(normalized, _longTermCode, StringComparison.Ordinal)) return;
        _longTermCode = normalized;
        SaveVerifySettings();
        SetHostVerifyCode(normalized);
    }

    private void SetConnectMode(bool viewOnly)
    {
        if (_disposed || _connectViewOnly == viewOnly) return;
        _connectViewOnly = viewOnly;
        _connectControl.Tag = viewOnly ? null : "active";
        _connectView.Tag = viewOnly ? "active" : null;
    }

    private void SetConnectStatus(string text)
    {
        if (_disposed) return;
        _connectStatus.Text = text;
        _connectStatus.IsVisible = true;
    }

    private void ClearConnectStatus()
    {
        if (_disposed) return;
        _connectStatus.Text = "";
        _connectStatus.IsVisible = false;
    }

    private void OnConnectKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = TryConnectAsync();
    }

    /// <summary>多行共享信息折叠为单行空白分隔,内容全保留,供单行输入框与正则拆解共同使用。</summary>
    internal static string NormalizeConnectPaste(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "" : string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private async void OnConnectPasting(object? sender, PastingFromClipboardEventArgs e)
    {
        e.Handled = true;
        try
        {
            var text = e.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
            var normalized = NormalizeConnectPaste(text);
            _connectInput.Text = normalized;
            _connectInput.CaretIndex = normalized.Length;
            _connectInput.Focus();
        }
        catch (Exception ex)
        {
            AppLog.Write("TalosLink 粘贴连接信息失败: " + ex.Message);
        }
    }

    private async Task LoadHistoryAsync()
    {
        var entries = await Task.Run(TalosHistoryStore.Load);
        if (!_disposed) RefreshHistoryList(entries);
    }

    private void OnHistoryChanged()
    {
        if (_disposed) return;
        Dispatcher.UIThread.Post(() => { if (!_disposed) RefreshHistoryList(TalosHistoryStore.Current()); });
    }

    internal void RefreshHistoryList(IReadOnlyList<TalosHistoryEntry> entries)
    {
        _historyList.Children.Clear();
        foreach (var entry in entries.Take(HistoryDisplayLimit))
        {
            var item = entry;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(12, 0) };
            var codeText = new TextBlock
            {
                Text = TalosAssistCode.Format(item.Code),
                FontFamily = ThemeLookup.Font("MonoFont"),
                FontSize = 12,
                Foreground = ThemeLookup.Brush("TextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var addressText = new TextBlock
            {
                Text = item.Address,
                IsVisible = item.Address.Length > 0,
                FontSize = 11,
                Foreground = ThemeLookup.Brush("TextDimBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            grid.Children.Add(codeText);
            Grid.SetColumn(addressText, 1);
            grid.Children.Add(addressText);
            var row = new Border
            {
                Height = 34,
                CornerRadius = new CornerRadius(8),
                Background = ThemeLookup.Brush("BgInsetBrush"),
                BorderBrush = ThemeLookup.Brush("LineBrush"),
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = grid,
            };
            row.PointerEntered += (_, _) => row.Background = ThemeLookup.Brush("BgElevBrush");
            row.PointerExited += (_, _) => row.Background = ThemeLookup.Brush("BgInsetBrush");
            row.DoubleTapped += async (_, _) => await ConnectHistoryEntryAsync(item);
            _historyList.Children.Add(row);
        }
        _historyList.IsVisible = _historyList.Children.Count > 0;
    }

    internal async Task ConnectHistoryEntryAsync(TalosHistoryEntry entry)
    {
        if (_disposed) return;
        var code = TalosAssistCode.Normalize(entry.Code);
        if (code.Length is < 6 or > 64) return;
        _connectInput.Text = entry.Direct ? entry.Address : TalosAssistCode.Format(code);
        ClearConnectStatus();
        var verify = TalosVerifyCode.Normalize(entry.VerifyCode);
        if (!TalosVerifyCode.IsValid(verify))
        {
            verify = await AskVerifyCodeAsync();
            if (_disposed || verify.Length == 0) return;
        }
        ConnectRequested?.Invoke(entry.Direct ? "" : code, verify, (entry.Address ?? "").Trim(), _connectViewOnly ? TalosMode.View : TalosMode.Control);
    }

    /// <summary>单框输入按内容自动判别:纯 IP/域名直连;共享卡片拆解地址+协助码+验证码;纯协助码走发现与优选路径。缺验证码时弹窗补输。</summary>
    private async Task TryConnectAsync()
    {
        if (_disposed) return;
        var text = NormalizeConnectPaste(_connectInput.Text);
        if (text.Length == 0)
        {
            SetConnectStatus(Loc.T("请输入协助码"));
            _connectInput.Focus();
            return;
        }
        string address, code, verifyCode;
        if (TryParseSharedInfo(text, out address, out code, out verifyCode))
        {
            // 含地址与协助码的共享信息:交给连接器在局域网/地址/中继间择优。
        }
        else if (TalosAssistCode.IsValid(text))
        {
            address = ""; code = TalosAssistCode.Normalize(text); verifyCode = "";
        }
        else if (TalosAddress.TryParse(text, out _, out _))
        {
            address = text; code = ""; verifyCode = "";
        }
        else
        {
            address = "";
            code = ReadCode(text);
            verifyCode = SharedVerifyPattern.IsMatch(text) ? ReadVerify(text) : "";
            if (code.Length == 0)
            {
                SetConnectStatus(text.Contains(':') ? Loc.T("请输入有效的地址") : Loc.T("请输入协助码"));
                _connectInput.Focus();
                return;
            }
        }
        if (code.Length > 0 && code.Length != TalosAssistCode.Length)
        {
            SetConnectStatus(Loc.T("协助码应为 12 位"));
            return;
        }
        ClearConnectStatus();
        if (verifyCode.Length == 0)
        {
            verifyCode = await AskVerifyCodeAsync();
            if (_disposed || verifyCode.Length == 0) return;
        }
        ConnectRequested?.Invoke(code, verifyCode, address, _connectViewOnly ? TalosMode.View : TalosMode.Control);
    }

    private async Task<string> AskVerifyCodeAsync()
    {
        if (_disposed || OwnerWindow is not { } owner) return "";
        return await PromptVerifyCodeAsync(owner);
    }

    /// <summary>紧凑验证码输入弹窗:窄输入框,仅输错重弹时给出格式提示。</summary>
    internal static async Task<string> PromptVerifyCodeAsync(Window owner)
    {
        var hint = "";
        while (true)
        {
            var raw = await PromptDialog.AskAsync(owner, Loc.T("输入验证码"), Loc.T("对方验证码"), hint: hint, inputWidth: 180);
            if (raw is null) return "";
            var code = ReadVerify(raw);
            if (code.Length > 0) return code;
            hint = Loc.T("验证码需要是 6 位字母或数字");
        }
    }

    internal static string FormatEndpoint(IPAddress address, int port) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]:{port}" : $"{address}:{port}";

    private static List<string> LanAddresses()
    {
        var candidates = new List<(string Address, bool Gateway)>();
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
        {
            var properties = network.GetIPProperties();
            var hasGateway = properties.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(unicast.Address)) continue;
                candidates.Add((unicast.Address.ToString(), hasGateway));
            }
        }
        var addresses = candidates.OrderByDescending(c => c.Gateway).Select(c => c.Address).Distinct().ToList();
        if (addresses.Count == 0) addresses.Add(IPAddress.Loopback.ToString());
        return addresses;
    }

    private IPAddress SelectedExitIp() =>
        IPAddress.TryParse(_exitIp.SelectedItem as string, out var ip) ? ip : IPAddress.Loopback;

    private void UpdateAdvertise()
    {
        if (_disposed || _discovery is null) return;
        if (IPAddress.TryParse(_exitIp.SelectedItem as string, out var ip)) _discovery.Advertise = ip;
    }

    /// <summary>读取协助码:忽略分组连字符与空白、统一大写;非法输入返回空串。</summary>
    internal static string ReadCode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var match = SharedCodePattern.Match(text);
        var raw = match.Success ? match.Groups[1].Value : text;
        foreach (var ch in raw)
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-' && !char.IsWhiteSpace(ch)) return "";
        var code = TalosAssistCode.Normalize(raw);
        return code.Length is >= 6 and <= 64 ? code : "";
    }

    /// <summary>读取 6 位验证码(字母数字混合,不区分大小写):可从整段粘贴里提取,也接受空格/连字符分隔;非法输入返回空串。</summary>
    internal static string ReadVerify(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var match = SharedVerifyPattern.Match(text);
        var raw = match.Success ? match.Groups[1].Value : text;
        var normalized = TalosVerifyCode.Normalize(raw);
        return TalosVerifyCode.IsValid(normalized) ? normalized : "";
    }

    /// <summary>识别从共享方复制来的连接信息(地址 + 协助码 + 可选验证码),便于一次粘贴完成填写。</summary>
    internal static bool TryParseSharedInfo(string text, out string address, out string code, out string verifyCode)
    {
        address = ""; code = ""; verifyCode = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var endpointMatch = SharedEndpointPattern.Match(text);
        var codeMatch = SharedCodePattern.Match(text);
        if (!endpointMatch.Success || !codeMatch.Success) return false;
        if (!TalosAddress.TryParse(endpointMatch.Value, out _, out _)) return false;
        var normalized = TalosAssistCode.Normalize(codeMatch.Groups[1].Value);
        if (normalized.Length is < 6 or > 64) return false;
        address = endpointMatch.Value; code = normalized; verifyCode = ReadVerify(text);
        return true;
    }

    internal static IPEndPoint ParseEndpoint(string text)
    {
        if (!TalosAddress.TryParse(text, out var host, out var port) || !IPAddress.TryParse(host, out var address))
            throw new ArgumentException("请输入有效的 IP:端口");
        return new IPEndPoint(address, port);
    }

    private async Task RunShareChangeAsync(Func<Task> action)
    {
        if (_changingShare || _disposed) return;
        _changingShare = true;
        _allowAssist.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            AppLog.Write($"TalosLink 切换共享状态失败：{ex.GetType().Name} {ex.Message}");
            if (!_disposed) SetShareStatus("切换协助状态失败，请重试");
        }
        finally
        {
            _changingShare = false;
            if (!_disposed)
            {
                SyncAssistSwitch(Sharing);
                _allowAssist.IsEnabled = _service is not null || _server is not null || _desktop is not null;
            }
        }
    }

    internal static string RouteName(TalosRoute route) => route switch
    {
        TalosRoute.Lan => Loc.T("局域网直连"),
        TalosRoute.Wan => Loc.T("外网直连"),
        _ => Loc.T("中继转发"),
    };

    private async Task StartSharing()
    {
        if (_disposed) return;
        if (_service is { } service)
        {
            await StartServiceSharingAsync(service);
            return;
        }
        if (_server is not null) return;
#if TALOS_WINDOWS
        // 手动开启协助优先交给系统服务：LocalSystem 服务在 RDP 断开后才有权限把会话切回物理控制台并拉起会话工作进程。
        // 用户取消 UAC 或服务安装失败时静默回退进程内共享（Win10 家庭版本地控制台会话本就不依赖服务/tscon）。
        if (_userToggledShare && await PlatformSupport.TalosServiceHost.EnsureInstalledAndRunningAsync(allowPrompt: true).ConfigureAwait(false) && !_disposed)
        {
            var serviceStatus = await TalosServiceClient.QueryAsync(1500).ConfigureAwait(false);
            if (serviceStatus is { Running: true })
            {
                _desktop?.Dispose();
                _desktop = null;
                await InitializeServiceAsync(serviceStatus).ConfigureAwait(false);
                if (!_disposed && _service is not null && !_service.Sharing) await StartSharing();
                return;
            }
        }
#endif
        ClearShareStatus();
        // 开启协助前补一次检测/更新(不阻塞启动;失败也不影响局域网与认证)。
        if (_allowPublic.IsChecked == true && _ddns is { } ddns && ddns.Config.Configured)
            _ = ddns.RefreshAsync();
        try
        {
            if (_desktop is null) await LoadDesktop();
            if (_desktop is null) return;
            var desktop = _desktop;
            var monitor = desktop.Monitors.FirstOrDefault();
            if (monitor is null) { SetShareStatus("共享显示器不存在"); return; }
            var identity = await _identity.Value;
            if (_disposed || _server is not null) return;
            string verifyCode;
            if (_verifyLongTerm)
            {
                CommitLongTermCode();
                if (!TalosVerifyCode.IsValid(_longTermCode)) { SetShareStatus("验证码需要是 6 位字母或数字"); return; }
                verifyCode = _longTermCode;
            }
            else
            {
                if (!TalosVerifyCode.IsValid(_shortCode)) _shortCode = TalosVerifyCode.Generate();
                verifyCode = _shortCode;
            }
            var server = new TalosServer(identity, _desktop, monitor.Id, port: SharePort,
                quality: TalosQuality.Auto, allowPublic: _allowPublic.IsChecked == true, verifyCode: verifyCode, rotateVerifyOnUse: !_verifyLongTerm,
                relay: _ddns?.Config.Relay);
            _desktop = null; _server = server;
            server.RelayAvailabilityChanged += _ => Dispatcher.UIThread.Post(() => { if (!_disposed && ReferenceEquals(_server, server)) RefreshRelay(); });
            server.Status += text => Dispatcher.UIThread.Post(() => { if (_disposed || !ReferenceEquals(_server, server)) return; SetShareStatus(text); });
            server.ModeChanged += mode => Dispatcher.UIThread.Post(() => { if (_disposed || !ReferenceEquals(_server, server)) return; UpdateShareUi(); });
            server.VerifyCodeChanged += code => Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || !ReferenceEquals(_server, server) || _verifyLongTerm) return;
                if (!string.Equals(server.VerifyCode, code, StringComparison.Ordinal)) return;
                _shortCode = code;
                SetVerifyText(code);
                ClearCopyFeedback();
            });
            server.SetClipboardText = (text, epoch) => Dispatcher.UIThread.Post(async () =>
            {
                if (_disposed || !ReferenceEquals(_server, server) || !server.IsClipboardAuthorized(epoch)) return;
                await _clipboardGate.WaitAsync();
                try
                {
                    if (_disposed || !ReferenceEquals(_server, server) || !server.IsClipboardAuthorized(epoch) || OwnerWindow?.Clipboard is not { } clipboard) return;
                    _lastClipboard = text;
                    Volatile.Write(ref _hostClipboardText, text);
                    await clipboard.SetTextAsync(text);
                }
                catch (Exception ex) { AppLog.Write("TalosLink 剪贴板写入失败: " + ex.Message); }
                finally { _clipboardGate.Release(); }
            });
            server.GetClipboardText = () => Volatile.Read(ref _hostClipboardText);
            _discovery = null;
            try { _discovery = new TalosDiscovery(server.Port, Environment.MachineName, server.AssistCode, SelectedExitIp()); }
            catch (SocketException ex) { AppLog.Write("TalosLink 局域网发现服务启动失败: " + ex.Message); }
            _assistCode = server.AssistCode;
            _shareCode.Text = TalosAssistCode.Format(server.AssistCode);
            RefreshVerifyUi();
            _copyShareVersion++;
            SetCopyText(false);
            _copyShare.IsEnabled = true;
            _shareDetails.IsVisible = true;
            ApplySettingsLock(true);
            UpdateShareUi();
            UpdateClipboardTimer();
            SetShareStatus("协助已开启");
            // 非阻塞补齐断会话切回授权：手动开启时若缺任务允许一次 UAC；自动启动/捕获期间绝不弹 UAC。
            _ = desktop.EnsureSessionRecoveryAsync(_userToggledShare);
            AppLog.Write($"TalosLink 开始协助：端口 {server.Port}，出口 {SelectedExitIp()}，允许外网 {server.AllowPublic}，长期验证码 {_verifyLongTerm}");
            SharingChanged?.Invoke(true);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            AppLog.Write($"TalosLink 开启协助失败：{ex.GetType().Name} {ex.Message}");
            if (!_disposed) SetShareStatus(ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ? "端口 36971 已被占用，请关闭占用程序后重试" : "开启协助失败，请重试");
        }
    }

    /// <summary>系统服务模式开启协助：身份/监听/捕获都在服务与工作进程，界面只下发验证码、外网开关与中继设置。</summary>
    private async Task StartServiceSharingAsync(TalosServiceShare service)
    {
        if (_disposed || !ReferenceEquals(_service, service) || service.Sharing) return;
        ClearShareStatus();
        // 开启协助前补一次检测/更新(不阻塞启动;失败也不影响局域网与认证)。
        if (_allowPublic.IsChecked == true && _ddns is { } ddns && ddns.Config.Configured)
            _ = ddns.RefreshAsync();
        string verifyCode;
        if (_verifyLongTerm)
        {
            CommitLongTermCode();
            if (!TalosVerifyCode.IsValid(_longTermCode)) { SetShareStatus("验证码需要是 6 位字母或数字"); return; }
            verifyCode = _longTermCode;
        }
        else
        {
            if (!TalosVerifyCode.IsValid(_shortCode)) _shortCode = TalosVerifyCode.Generate();
            verifyCode = _shortCode;
        }
        var allowPublic = _allowPublic.IsChecked == true;
        var reply = await RunServiceOpAsync(service.StartAsync(verifyCode, allowPublic, _verifyLongTerm, _ddns?.Config.Relay), "开启协助失败，请重试");
        if (!reply.Ok || _disposed || !ReferenceEquals(_service, service)) return;
        AppLog.Write($"TalosLink 请求系统服务开启协助：端口 {service.Port}，允许外网 {allowPublic}，长期验证码 {_verifyLongTerm}");
        SyncServiceUi();
    }

    private async Task StopSharing()
    {
        if (_service is { } service)
        {
            if (!service.Sharing) return;
            AppLog.Write("TalosLink 请求系统服务停止协助");
            var reply = await RunServiceOpAsync(service.StopAsync(), "切换协助状态失败，请重试");
            if (reply.Ok && !_disposed && ReferenceEquals(_service, service)) SyncServiceUi();
            return;
        }
        var server = _server;
        _server = null;
        if (server is not null) AppLog.Write("TalosLink 停止协助");
        try
        {
            if (_discovery is { } discovery) { _discovery = null; await discovery.DisposeAsync(); }
        }
        finally
        {
            try
            {
                if (server is not null) await server.DisposeAsync();
            }
            finally
            {
                if (server is not null) SharingChanged?.Invoke(false);
                if (!_disposed)
                {
                    if (!_verifyLongTerm) _shortCode = TalosVerifyCode.Generate();
                    _copyShareVersion++;
                    _shareCode.Text = _assistCode.Length > 0 ? TalosAssistCode.Format(_assistCode) : CodePlaceholder;
                    RefreshVerifyUi();
                    _shareDetails.IsVisible = false;
                    ApplySettingsLock(false);
                    _peerBar.IsVisible = false;
                    _downgrade.IsVisible = false; _disconnectPeer.IsVisible = false;
                    _downgrade.IsEnabled = _disconnectPeer.IsEnabled = false;
                    Volatile.Write(ref _hostClipboardText, null);
                    _copyShare.IsEnabled = false;
                    SetCopyText(false);
                    UpdateClipboardTimer();
                    SetShareStatus("协助已停止");
                }
            }
        }
        if (!_disposed) await LoadDesktop();
    }

    private void UpdateShareUi()
    {
        if (_disposed) return;
        var host = ShareHost;
        var active = host is not null && host.HasPeer;
        var connected = host is not null && active && host.Connected;
        var control = connected && host!.Mode == TalosMode.Control;
        _peerBar.IsVisible = active;
        _downgrade.IsVisible = control;
        _downgrade.IsEnabled = control;
        _disconnectPeer.IsVisible = active;
        _disconnectPeer.IsEnabled = active;
        Grid.SetColumn(_disconnectPeer, control ? 1 : 0);
        Grid.SetColumnSpan(_disconnectPeer, control ? 1 : 2);
        // 权限可被共享方降级、也可被对端申请升级,状态文字随实际权限同步。
        if (connected) SetShareStatus(host!.Mode == TalosMode.Control ? "已连接：远程操作" : "已连接：仅观看");
    }

    /// <summary>共享卡片的连接端点:外网模式输出「域名:外部端口」,局域网模式输出「出口 IP:本地端口」。</summary>
    internal string ResolveShareEndpoint(int localPort)
    {
        if (_allowPublic.IsChecked == true && _ddns is { } ddns && ddns.Config.Configured)
        {
            var config = ddns.Config;
            return TalosAddress.FormatHost(TalosDdnsConfig.NormalizeHostname(config.Hostname), config.ExternalPort);
        }
        return FormatEndpoint(SelectedExitIp(), localPort);
    }

    internal static string FormatShareCardText(string endpoint, string assistCode, string verifyCode) =>
        "TalosLink\n" + (endpoint.Length != 0 ? endpoint + "\n" : "") + Loc.T("协助码") + ": " + TalosAssistCode.Format(assistCode)
        + "\n" + Loc.T("验证码") + ": " + verifyCode;

    private async Task CopyShareAsync()
    {
        var host = ShareHost;
        if (host is null || _disposed) return;
        var endpoint = host.AllowPublic && _ddns?.Config is { Configured: false, Relay: not null }
            ? "" : ResolveShareEndpoint(host.Port);
        var clipboard = OwnerWindow?.Clipboard;
        if (clipboard is null) return;
        var text = FormatShareCardText(endpoint, host.AssistCode, host.VerifyCode);
        _lastClipboard = text;
        try { await clipboard.SetTextAsync(text); }
        catch (Exception ex) { SetShareStatus(ex.Message); return; }
        if (_disposed || !ReferenceEquals(ShareHost, host)) return;
        SetCopyText(true);
        var version = ++_copyShareVersion;
        await Task.Delay(1200);
        if (_disposed || version != _copyShareVersion || ShareHost is null) return;
        SetCopyText(false);
    }

    private void UpdateClipboardTimer()
    {
        if (_disposed) { _clipboardTimer.Stop(); return; }
        if (_service is null && _server is not null)
        {
            if (!_clipboardTimer.IsEnabled) _clipboardTimer.Start();
        }
        else _clipboardTimer.Stop();
    }

    private async Task PollClipboard()
    {
        if (_disposed || _server is not { IsClipboardEnabled: true } server) return;
        await _clipboardGate.WaitAsync();
        try
        {
            if (_disposed || !ReferenceEquals(_server, server) || !server.IsClipboardEnabled || OwnerWindow?.Clipboard is not { } clipboard) return;
            var text = await clipboard.TryGetTextAsync();
            if (_disposed || text is null) return;
            if (_lastClipboard is not null && string.Equals(TalosServer.NormalizeClipboard(text), TalosServer.NormalizeClipboard(_lastClipboard), StringComparison.Ordinal)) return;
            _lastClipboard = text;
            Volatile.Write(ref _hostClipboardText, text);
        }
        catch (Exception ex) { AppLog.Write("TalosLink 剪贴板同步失败: " + ex.Message); }
        finally { _clipboardGate.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposeTask is not null) return new ValueTask(_disposeTask);
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _disposeTask = DisposeCoreAsync();
        return new ValueTask(_disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        TalosHistoryStore.Changed -= OnHistoryChanged;
        _clipboardTimer.Stop();
        if (_service is { } service)
        {
            // 系统服务持有共享与连接：关闭界面只解除代理，不停止服务端协助。
            _service = null;
            _serviceSharing = false;
            service.SnapshotChanged -= OnServiceSnapshotChanged;
            try { await service.DisposeAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write($"TalosLink 服务代理释放失败：{ex.Message}"); }
        }
        else
        {
            await StopSharing();
        }
        if (_ddns is { } ddns) { _ddns = null; ddns.StatusChanged -= OnDdnsStatusChanged; ddns.Dispose(); }
        _desktop?.Dispose(); _desktop = null;
        if (_identity.IsValueCreated) (await _identity.Value).Dispose();
    }
}
