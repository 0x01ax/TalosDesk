using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Platform;
using TalosDesk.TalosLink;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// TalosLink 远程协助页:首页并排两张卡——本机协助(协助码、验证码短期/长期、出口 IP、允许外网与 DDNS 摘要、共享状态)
/// 与连接他人主机(协助码、验证码、可选地址、权限、连接)。协助码由设备身份派生、常驻展示;验证码是真正的连接凭据。
/// 点「连接」后宿主新开会话标签,连上后直接显示远程画面。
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

    private readonly WrapPanel _homeRoot = new()
    {
        Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(16, 24, 16, 8),
    };
    private const string CodePlaceholder = "…";
    private readonly StackPanel _shareDetails = new() { IsVisible = false };
    private readonly StackPanel _peerBar = new() { IsVisible = false, Spacing = 8 };
    private readonly Grid _peerActions = new() { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };

    private readonly TextBox _shareCode = new() { Classes = { "codeValue" }, IsReadOnly = true, Text = CodePlaceholder };
    private readonly TextBox _verifyCode = new() { Classes = { "codeValue" }, IsReadOnly = true, Text = "—" };
    private readonly Button _verifyShort = new() { Content = Loc.T("短期"), Classes = { "paneTab" }, Height = 22, FontSize = 10.5, Padding = new Thickness(10, 0), Margin = new Thickness(0, 0, 1, 0) };
    private readonly Button _verifyLong = new() { Content = Loc.T("长期"), Classes = { "paneTab" }, Height = 22, FontSize = 10.5, Padding = new Thickness(10, 0), Margin = new Thickness(0) };
    private readonly Button _verifyRefresh = new() { Content = Loc.T("换一个"), Classes = { "outline" }, Width = 76, Height = 46, Padding = new Thickness(0), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _exitIp = new() { Height = 34, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 7, 0, 0) };
    private readonly StackPanel _ddnsSummary = new() { IsVisible = false, Margin = new Thickness(0, 10, 0, 0) };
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
    private readonly CheckBox _allowPublic = new()
    {
        Content = Loc.T("允许外网连接"),
        Classes = { "checkItem" },
        Margin = new Thickness(0, 12, 0, 0),
    };
    private readonly TextBlock _shareStatus = new()
    {
        IsVisible = false,
        TextWrapping = TextWrapping.Wrap,
        Classes = { "caption" },
        Margin = new Thickness(0, 10, 0, 0),
    };
    private readonly CheckBox _hostClipboard = new() { Content = Loc.T("文本剪贴板"), IsEnabled = false, IsVisible = false, Classes = { "checkItem" } };
    private readonly Button _share = new() { Content = Loc.T("开始协助"), Classes = { "primary" }, Height = 40, FontSize = 11.5, Margin = new Thickness(0, 20, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _copyShare = new() { Content = Loc.T("复制"), IsEnabled = false, Classes = { "outline" }, Width = 76, Height = 46, Padding = new Thickness(0), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _downgrade = new() { Content = Loc.T("降为仅观看"), IsEnabled = false, IsVisible = false, Height = 32, Classes = { "outline" } };
    private readonly Button _disconnectPeer = new() { Content = Loc.T("断开对方"), IsEnabled = false, IsVisible = false, Height = 32, Classes = { "outline" } };

    private readonly TextBox _connectCode = new() { Name = "ConnectCode", Classes = { "codeValue" }, Text = "" };
    private readonly TextBox _connectVerify = new() { Name = "ConnectVerify", Classes = { "codeValue" }, Text = "" };
    private readonly TextBox _connectAddress = new()
    {
        Name = "ConnectAddress",
        Classes = { "field" },
        Height = 34,
        Text = "",
        PlaceholderText = Loc.T("例如 home.example.com:36971"),
    };
    private readonly Button _connectControl = new() { Content = Loc.T("远程操作"), Classes = { "paneTab" }, Height = 22, FontSize = 10.5, Padding = new Thickness(10, 0), Margin = new Thickness(0, 0, 1, 0), Tag = "active" };
    private readonly Button _connectView = new() { Content = Loc.T("仅观看"), Classes = { "paneTab" }, Height = 22, FontSize = 10.5, Padding = new Thickness(10, 0), Margin = new Thickness(0) };
    private readonly Button _connect = new() { Content = Loc.T("连接"), Classes = { "primary" }, Height = 40, FontSize = 11.5, Margin = new Thickness(0, 20, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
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
    private TalosDiscovery? _discovery;
    private ITalosDesktop? _desktop;
    private TalosDdnsUpdater? _ddns;
    private bool _loaded, _disposed, _changingShare, _loadingDdns;
    private readonly DispatcherTimer _clipboardTimer;
    private bool _clipboardBusy;
    private string? _lastClipboard, _hostClipboardText;
    private int _copyShareVersion;
    private Task? _disposeTask;
    private string _assistCode = "", _longTermCode = "", _shortCode = TalosVerifyCode.Generate();
    private bool _verifyLongTerm, _syncingVerify, _splittingConnect, _connectViewOnly;

    public bool Sharing => _server is not null;
    public event Action<bool>? SharingChanged;

    /// <summary>用户点了「连接」并通过校验:协助码与验证码已归一,地址可为空(走局域网发现)。</summary>
    public event Action<string, string, string, TalosMode>? ConnectRequested;

    internal bool HomeVisible => _homeRoot.IsVisible;
    internal bool ShareDetailsVisible => _shareDetails.IsVisible;
    internal string ShareCodeDisplay => _shareCode.Text ?? "";
    internal string VerifyCodeDisplay => _verifyCode.Text ?? "";
    internal bool VerifyLongTerm => _verifyLongTerm;
    internal bool CopyShareEnabled => _copyShare.IsEnabled;
    internal string ShareButtonText => _share.Content as string ?? "";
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
    internal (string Code, string Verify, string Address) ConnectInputs => (_connectCode.Text ?? "", _connectVerify.Text ?? "", _connectAddress.Text ?? "");

    public TalosLinkView()
    {
        _exitIp.Classes.Add("fieldCombo");
        _exitIp.ItemsSource = LanAddresses();
        _exitIp.SelectedIndex = 0;

        var codeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        codeRow.Children.Add(Well(_shareCode));
        Grid.SetColumn(_copyShare, 1);
        codeRow.Children.Add(_copyShare);

        var verifyHead = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        verifyHead.Children.Add(Label(Loc.T("验证码")));
        var verifyModes = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        verifyModes.Children.Add(_verifyShort);
        verifyModes.Children.Add(_verifyLong);
        var verifySwitch = new Border { Classes = { "segTrack" }, Child = verifyModes };
        Grid.SetColumn(verifySwitch, 1);
        verifyHead.Children.Add(verifySwitch);

        var verifyWell = Well(_verifyCode);
        var verifyRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 8, 0, 0) };
        verifyRow.Children.Add(verifyWell);
        Grid.SetColumn(_verifyRefresh, 1);
        verifyRow.Children.Add(_verifyRefresh);

        var codeLabel = Label(Loc.T("本机协助码"));
        codeLabel.Margin = new Thickness(0, 0, 0, 7);
        var ddnsRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        ddnsRow.Children.Add(_ddnsEndpoint);
        Grid.SetColumn(_ddnsState, 1);
        ddnsRow.Children.Add(_ddnsState);
        Grid.SetColumn(_ddnsConfig, 2);
        ddnsRow.Children.Add(_ddnsConfig);
        _ddnsSummary.Children.Add(ddnsRow);

        var shareBody = new StackPanel();
        shareBody.Children.Add(CardTitle(Loc.T("本机协助")));
        shareBody.Children.Add(codeLabel);
        shareBody.Children.Add(codeRow);
        shareBody.Children.Add(Divider(new Thickness(0, 18, 0, 16)));
        shareBody.Children.Add(verifyHead);
        shareBody.Children.Add(verifyRow);
        shareBody.Children.Add(Divider(new Thickness(0, 18, 0, 16)));
        shareBody.Children.Add(Label(Loc.T("出口 IP")));
        shareBody.Children.Add(_exitIp);
        shareBody.Children.Add(_allowPublic);
        shareBody.Children.Add(_ddnsSummary);
        shareBody.Children.Add(_share);
        shareBody.Children.Add(_shareStatus);
        _peerActions.Children.Add(_downgrade);
        _peerActions.Children.Add(_disconnectPeer);
        Grid.SetColumn(_disconnectPeer, 1);
        _peerBar.Children.Add(_peerActions);
        _peerBar.Children.Add(_hostClipboard);
        _peerBar.Margin = new Thickness(0, 12, 0, 0);
        _shareDetails.Children.Add(_peerBar);
        shareBody.Children.Add(_shareDetails);

        var connectCodeLabel = Label(Loc.T("协助码"));
        connectCodeLabel.Margin = new Thickness(0, 0, 0, 7);
        var connectVerifyLabel = Label(Loc.T("验证码"));
        connectVerifyLabel.Margin = new Thickness(0, 0, 0, 7);
        var connectAddressLabel = Label(Loc.T("地址（可选：IP / 域名）"));
        connectAddressLabel.Margin = new Thickness(0, 0, 0, 7);
        var connectPermLabel = Label(Loc.T("权限"));
        connectPermLabel.Margin = new Thickness(0, 16, 0, 7);
        var connectModes = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        connectModes.Children.Add(_connectControl);
        connectModes.Children.Add(_connectView);
        var connectBody = new StackPanel();
        connectBody.Children.Add(CardTitle(Loc.T("连接他人主机")));
        connectBody.Children.Add(connectCodeLabel);
        connectBody.Children.Add(Well(_connectCode));
        connectBody.Children.Add(Divider(new Thickness(0, 18, 0, 16)));
        connectBody.Children.Add(connectVerifyLabel);
        connectBody.Children.Add(Well(_connectVerify));
        connectBody.Children.Add(Divider(new Thickness(0, 18, 0, 16)));
        connectBody.Children.Add(connectAddressLabel);
        connectBody.Children.Add(_connectAddress);
        connectBody.Children.Add(connectPermLabel);
        connectBody.Children.Add(new Border { Classes = { "segTrack" }, HorizontalAlignment = HorizontalAlignment.Left, Child = connectModes });
        connectBody.Children.Add(_connect);
        connectBody.Children.Add(_connectStatus);

        _homeRoot.Children.Add(Card(shareBody));
        _homeRoot.Children.Add(Card(connectBody));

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
            if (_server is not null && _allowPublic.IsEnabled)
                _server.AllowPublic = _allowPublic.IsChecked == true;
            OnAllowPublicToggled();
            RefreshDdnsUi();
            ApplySettingsLock(_server is not null);
        };
        _ddnsConfig.Click += async (_, _) => await OpenDdnsDialogAsync();
        _share.Click += async (_, _) => await OnShareButtonAsync();
        _copyShare.Click += async (_, _) => await CopyShareAsync();
        _verifyShort.Click += (_, _) => SwitchVerifyMode(false);
        _verifyLong.Click += (_, _) => SwitchVerifyMode(true);
        _verifyRefresh.Click += (_, _) => RegenerateVerifyCode();
        _verifyCode.TextChanged += (_, _) => OnVerifyInputChanged();
        _verifyCode.LostFocus += (_, _) => { if (_verifyLongTerm) CommitLongTermCode(); };
        _connectControl.Click += (_, _) => SetConnectMode(false);
        _connectView.Click += (_, _) => SetConnectMode(true);
        _connect.Click += (_, _) => TryConnect();
        _connectCode.TextChanged += (_, _) => OnConnectInputChanged(_connectCode);
        _connectVerify.TextChanged += (_, _) => OnConnectInputChanged(_connectVerify);
        _connectAddress.TextChanged += (_, _) => OnConnectInputChanged(_connectAddress);
        _connectCode.KeyDown += OnConnectKeyDown;
        _connectVerify.KeyDown += OnConnectKeyDown;
        _connectAddress.KeyDown += OnConnectKeyDown;
        RefreshVerifyUi();
        if (TalosIdentity.CachedAssistCode is { Length: > 0 } cached)
        {
            _assistCode = cached;
            _shareCode.Text = TalosAssistCode.Format(cached);
        }
        ApplySettingsLock(false);
        _downgrade.Click += (_, _) => _server?.Downgrade();
        _disconnectPeer.Click += (_, _) => _server?.Disconnect();
        _hostClipboard.IsCheckedChanged += (_, _) =>
        {
            _lastClipboard = null; Volatile.Write(ref _hostClipboardText, null);
            _server?.SetClipboardEnabled(_hostClipboard.IsChecked == true);
        };
        AttachedToVisualTree += async (_, _) =>
        {
            if (_loaded || _disposed) return;
            _loaded = true;
            await Task.WhenAll(LoadDesktop(), LoadIdentityAsync(), LoadVerifySettingsAsync(), LoadDdnsSettingsAsync());
        };
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _clipboardTimer.Tick += async (_, _) => await PollClipboard();
    }

    private static TextBlock Label(string text) =>
        new() { Text = text, Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center };

    private static Border Well(Control content) => new() { Classes = { "codeWell" }, Child = content };

    private static Border Card(Control content) => new()
    {
        Classes = { "card" },
        Width = 420,
        Padding = new Thickness(24, 22),
        CornerRadius = new CornerRadius(14),
        Margin = new Thickness(8),
        Child = content,
    };

    private static TextBlock CardTitle(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        FontWeight = FontWeight.SemiBold,
        Foreground = ThemeLookup.Brush("TextBrush"),
        Margin = new Thickness(0, 0, 0, 14),
    };

    private static Border Divider(Thickness margin) =>
        new() { Height = 1, Background = ThemeLookup.Brush("LineBrush"), Margin = margin };

    private void SetShareStatus(string text) { if (!_disposed) { _shareStatus.Text = Loc.T(text); _shareStatus.IsVisible = true; } }
    private void ClearShareStatus() { if (_disposed) return; _shareStatus.Text = ""; _shareStatus.IsVisible = false; }

    private void SetShareButton(bool sharing)
    {
        _share.Content = Loc.T(sharing ? "停止协助" : "开始协助");
        var add = sharing ? "danger" : "primary";
        var remove = sharing ? "primary" : "danger";
        if (_share.Classes.Contains(remove)) _share.Classes.Remove(remove);
        if (!_share.Classes.Contains(add)) _share.Classes.Add(add);
    }

    /// <summary>共享中锁定出口、外网开关与 DDNS 配置入口:中途改动不影响已建立的连接;DDNS 摘要仅在允许外网连接时显示。</summary>
    internal void ApplySettingsLock(bool sharing)
    {
        var allowPublic = _allowPublic.IsChecked == true;
        _exitIp.IsEnabled = !sharing;
        _allowPublic.IsEnabled = !sharing;
        _ddnsSummary.IsVisible = allowPublic;
        _ddnsConfig.IsEnabled = !sharing;
    }

    private void SetCopyText(bool copied) => _copyShare.Content = Loc.T(copied ? "已复制" : "复制");

    private async Task LoadDesktop()
    {
        try
        {
            var desktop = await Task.Run(() => (PlatformServices.TalosDesktop ?? throw new PlatformNotSupportedException("此平台暂不支持协助"))());
            if (_disposed) { desktop.Dispose(); return; }
            _desktop?.Dispose(); _desktop = desktop;
            _share.IsEnabled = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        { if (!_disposed) { _share.IsEnabled = false; SetShareStatus(ex.Message); } }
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
            ApplySettingsLock(_server is not null);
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
        if (TopLevel.GetTopLevel(this) is not Window owner) return false;
        var dialog = new DdnsDialog(ddns);
        await dialog.ShowDialog(owner);
        if (_disposed) return false;
        RefreshDdnsUi();
        return dialog.Saved;
    }

    private async Task OnShareButtonAsync()
    {
        // 勾选外网但尚未配置域名:点「开始协助」直接打开 DDNS 配置弹窗,保存后继续开启。
        if (_server is null && _allowPublic.IsChecked == true && (_ddns is null || !_ddns.Config.Configured))
        {
            if (!await OpenDdnsDialogAsync()) return;
            if (_disposed || _server is not null) return;
        }
        await RunShareChangeAsync(_server is null ? StartSharing : StopSharing);
    }

    private void SetVerifyText(string text)
    {
        _syncingVerify = true;
        try { if (!string.Equals(_verifyCode.Text, text, StringComparison.Ordinal)) _verifyCode.Text = text; }
        finally { _syncingVerify = false; }
    }

    private void SaveVerifySettings()
    {
        if (!TalosVerifyCode.IsValid(_longTermCode)) return;
        try { TalosVerifyStore.Save(_verifyLongTerm, _longTermCode); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        { AppLog.Write("保存 TalosLink 验证码设置失败: " + ex.Message); }
    }

    private void SwitchVerifyMode(bool longTerm)
    {
        if (_disposed || _verifyLongTerm == longTerm) return;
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
        _server?.SetVerifyCode(typed);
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
        _server?.SetVerifyCode(normalized);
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

    /// <summary>整段粘贴共享信息时自动拆成地址、协助码与验证码。</summary>
    private void OnConnectInputChanged(TextBox source)
    {
        if (_disposed || _splittingConnect) return;
        ClearConnectStatus();
        var text = source.Text;
        if (string.IsNullOrEmpty(text) || !TryParseSharedInfo(text, out var address, out var code, out var verifyCode)) return;
        _splittingConnect = true;
        try
        {
            if (!string.Equals(_connectAddress.Text, address)) _connectAddress.Text = address;
            var formatted = TalosAssistCode.Format(code);
            if (!string.Equals(_connectCode.Text, formatted)) _connectCode.Text = formatted;
            if (verifyCode.Length > 0 && !string.Equals(_connectVerify.Text, verifyCode)) _connectVerify.Text = verifyCode;
        }
        finally { _splittingConnect = false; }
    }

    private void OnConnectKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        TryConnect();
    }

    private void TryConnect()
    {
        if (_disposed) return;
        var code = ReadCode(_connectCode.Text);
        if (code.Length == 0)
        {
            SetConnectStatus(Loc.T("请输入协助码"));
            _connectCode.Focus();
            return;
        }
        var verifyCode = ReadVerify(_connectVerify.Text);
        if (verifyCode.Length == 0)
        {
            SetConnectStatus(Loc.T(string.IsNullOrWhiteSpace(_connectVerify.Text) ? "请输入验证码" : "验证码需要是 6 位字母或数字"));
            _connectVerify.Focus();
            return;
        }
        var address = (_connectAddress.Text ?? "").Trim();
        if (address.Length > 0 && !TalosAddress.TryParse(address, out _, out _))
        {
            SetConnectStatus(Loc.T("请输入有效的地址"));
            _connectAddress.Focus();
            return;
        }

        ClearConnectStatus();
        _splittingConnect = true;
        try
        {
            _connectCode.Text = TalosAssistCode.Format(code);
            _connectVerify.Text = verifyCode;
            if (!string.Equals(_connectAddress.Text, address, StringComparison.Ordinal)) _connectAddress.Text = address;
        }
        finally { _splittingConnect = false; }
        ConnectRequested?.Invoke(code, verifyCode, address, _connectViewOnly ? TalosMode.View : TalosMode.Control);
    }

    private async Task<bool> Ask(string title, string body, CancellationToken token)
    {
        if (_disposed) return false;
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_disposed || TopLevel.GetTopLevel(this) is not Window owner) return false;
            return await ConfirmDialog.AskAsync(owner, Loc.T(title), body, token);
        });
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
        _share.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        { if (!_disposed) SetShareStatus(ex.Message); }
        finally
        {
            _changingShare = false;
            if (!_disposed) _share.IsEnabled = _server is not null || _desktop is not null;
        }
    }

    private async Task StartSharing()
    {
        if (_disposed || _server is not null) return;
        ClearShareStatus();
        // 开启协助前补一次检测/更新(不阻塞启动;失败也不影响局域网与认证)。
        if (_allowPublic.IsChecked == true && _ddns is { } ddns && ddns.Config.Configured)
            _ = ddns.RefreshAsync();
        try
        {
            if (_desktop is null) await LoadDesktop();
            if (_desktop is null) return;
            var monitor = _desktop.Monitors.FirstOrDefault();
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
            var server = new TalosServer(identity, _desktop, monitor.Id, (request, token) => Ask("协助请求",
                Loc.T($"来自 {request.Address}") + "\n" + Loc.T(request.Mode == TalosMode.View ? "仅观看" : "远程操作"), token),
                quality: TalosQuality.Auto, allowPublic: _allowPublic.IsChecked == true, verifyCode: verifyCode, rotateVerifyOnUse: !_verifyLongTerm);
            _desktop = null; _server = server;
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
                if (_disposed || !ReferenceEquals(_server, server) || !server.IsClipboardAuthorized(epoch) || _hostClipboard.IsChecked != true || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
                _lastClipboard = text;
                try { await clipboard.SetTextAsync(text); } catch (Exception ex) { AppLog.Write("TalosLink 剪贴板写入失败: " + ex.Message); }
            });
            server.GetClipboardText = () => Volatile.Read(ref _hostClipboardText);
            _discovery = null;
            try { _discovery = new TalosDiscovery(server.Port, Environment.MachineName, server.AssistCode, SelectedExitIp()); }
            catch (SocketException) { }
            _assistCode = server.AssistCode;
            _shareCode.Text = TalosAssistCode.Format(server.AssistCode);
            RefreshVerifyUi();
            _copyShareVersion++;
            SetCopyText(false);
            _copyShare.IsEnabled = true;
            _shareDetails.IsVisible = true;
            SetShareButton(true);
            ApplySettingsLock(true);
            UpdateShareUi();
            UpdateClipboardTimer();
            SetShareStatus("协助已开启");
            SharingChanged?.Invoke(true);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        { if (!_disposed) SetShareStatus(ex.Message); }
    }

    private async Task StopSharing()
    {
        var server = _server;
        _server = null;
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
                    _downgrade.IsVisible = false; _disconnectPeer.IsVisible = false; _hostClipboard.IsVisible = false;
                    _hostClipboard.IsChecked = false; _hostClipboard.IsEnabled = false;
                    _downgrade.IsEnabled = _disconnectPeer.IsEnabled = false;
                    Volatile.Write(ref _hostClipboardText, null);
                    SetShareButton(false);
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
        var server = _server;
        var active = server is not null && server.HasPeer;
        var connected = server is not null && active && server.Connected;
        var control = connected && server!.Mode == TalosMode.Control;
        _peerBar.IsVisible = active;
        _downgrade.IsVisible = control;
        _downgrade.IsEnabled = control;
        _disconnectPeer.IsVisible = active;
        _disconnectPeer.IsEnabled = active;
        Grid.SetColumn(_disconnectPeer, control ? 1 : 0);
        Grid.SetColumnSpan(_disconnectPeer, control ? 1 : 2);
        _hostClipboard.IsVisible = control;
        _hostClipboard.IsEnabled = control;
        if (!control) _hostClipboard.IsChecked = false;
        // 权限可被共享方降级、也可被对端申请升级,状态文字随实际权限同步。
        if (connected) SetShareStatus(server!.Mode == TalosMode.Control ? "已连接：远程操作" : "已连接：仅观看");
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
        "TalosLink\n" + endpoint + "\n" + Loc.T("协助码") + ": " + TalosAssistCode.Format(assistCode)
        + "\n" + Loc.T("验证码") + ": " + verifyCode;

    private async Task CopyShareAsync()
    {
        var server = _server;
        if (server is null || _disposed) return;
        var endpoint = ResolveShareEndpoint(server.Port);
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        var text = FormatShareCardText(endpoint, server.AssistCode, server.VerifyCode);
        _lastClipboard = text;
        try { await clipboard.SetTextAsync(text); }
        catch (Exception ex) { SetShareStatus(ex.Message); return; }
        if (_disposed || !ReferenceEquals(_server, server)) return;
        SetCopyText(true);
        var version = ++_copyShareVersion;
        await Task.Delay(1200);
        if (_disposed || version != _copyShareVersion || _server is null) return;
        SetCopyText(false);
    }

    private void UpdateClipboardTimer()
    {
        if (_disposed) { _clipboardTimer.Stop(); return; }
        if (_server is not null)
        {
            if (!_clipboardTimer.IsEnabled) _clipboardTimer.Start();
        }
        else _clipboardTimer.Stop();
    }

    private async Task PollClipboard()
    {
        if (_clipboardBusy || _disposed || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        if (_hostClipboard.IsChecked != true) return;
        _clipboardBusy = true;
        var server = _server;
        try
        {
            var text = await clipboard.TryGetTextAsync();
            if (_disposed || text is null || text == _lastClipboard) return;
            _lastClipboard = text;
            if (server is not null && ReferenceEquals(_server, server) && _hostClipboard.IsChecked == true) Volatile.Write(ref _hostClipboardText, text);
        }
        catch (Exception ex) { AppLog.Write("TalosLink 剪贴板同步失败: " + ex.Message); }
        finally { _clipboardBusy = false; }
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
        _clipboardTimer.Stop();
        await StopSharing();
        if (_ddns is { } ddns) { _ddns = null; ddns.StatusChanged -= OnDdnsStatusChanged; ddns.Dispose(); }
        _desktop?.Dispose(); _desktop = null;
        if (_identity.IsValueCreated) (await _identity.Value).Dispose();
    }
}
