using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Platform;
using TalosDesk.TalosLink;

namespace TalosDesk.Views;

/// <summary>
/// TalosLink 共享本机页:一页只有一张共享卡(本机协助码、验证码短期/长期、出口 IP、公网地址、允许外网、共享状态)。
/// 协助码由设备身份派生、常驻展示;验证码是真正的连接凭据,连接方需同时填写两者。
/// 连接侧已平铺在设备对话框与快速连接里,连上后直接进会话标签显示远程画面。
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
        @"(?:验证码|Verification code|Verify code)\s*[:：]?\s*([0-9][0-9 -]{4,12}[0-9])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly StackPanel _homeRoot = new()
    {
        Spacing = 12,
        MaxWidth = 640,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
    };
    private readonly StackPanel _shareDetails = new() { Spacing = 10, IsVisible = false };
    private readonly WrapPanel _peerBar = new() { Orientation = Orientation.Horizontal, IsVisible = false };

    private readonly TextBox _shareCode = ShareBox();
    private readonly TextBox _verifyCode = ShareBox();
    private readonly Button _verifyShort = new() { Content = Loc.T("短期"), Classes = { "viewTab" } };
    private readonly Button _verifyLong = new() { Content = Loc.T("长期"), Classes = { "viewTab" } };
    private readonly ComboBox _exitIp = new() { MinWidth = 160, Height = 28 };
    private readonly TextBox _publicAddress = new()
    {
        PlaceholderText = Loc.T("例如 home.example.com:36971"),
        MinWidth = 200,
        Classes = { "field" },
    };
    private readonly CheckBox _allowPublic = new()
    {
        Content = Loc.T("允许外网连接"),
        Classes = { "checkItem" },
        Margin = new Thickness(76, 0, 0, 0),
    };
    private readonly TextBlock _shareStatus = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(76, 0, 0, 0) };
    private readonly CheckBox _hostClipboard = new() { Content = Loc.T("文本剪贴板"), IsEnabled = false, IsVisible = false, Classes = { "checkItem" } };
    private readonly Button _share = new() { Content = Loc.T("开启共享"), Classes = { "primary" } };
    private readonly Button _copyShare = new() { Content = Loc.T("复制"), IsEnabled = false, Classes = { "outline" } };
    private readonly Button _downgrade = new() { Content = Loc.T("降为仅观看"), IsEnabled = false, IsVisible = false, Classes = { "outline" } };
    private readonly Button _disconnectPeer = new() { Content = Loc.T("断开对方"), IsEnabled = false, IsVisible = false, Classes = { "outline" } };

    private readonly Lazy<Task<TalosIdentity>> _identity = new(() => Task.Run(TalosIdentity.Load));
    private TalosServer? _server;
    private TalosDiscovery? _discovery;
    private ITalosDesktop? _desktop;
    private bool _loaded, _disposed, _changingShare;
    private readonly DispatcherTimer _clipboardTimer;
    private bool _clipboardBusy;
    private string? _lastClipboard, _hostClipboardText;
    private int _copyShareVersion;
    private Task? _disposeTask;
    private string _assistCode = "", _longTermCode = "";
    private bool _verifyLongTerm, _syncingVerify;

    public bool Sharing => _server is not null;
    public event Action<bool>? SharingChanged;

    internal bool HomeVisible => _homeRoot.IsVisible;
    internal bool ShareDetailsVisible => _shareDetails.IsVisible;
    internal string ShareCodeDisplay => _shareCode.Text ?? "";
    internal string VerifyCodeDisplay => _verifyCode.Text ?? "";
    internal bool VerifyLongTerm => _verifyLongTerm;
    internal bool CopyShareEnabled => _copyShare.IsEnabled;
    internal string ShareButtonText => _share.Content as string ?? "";

    public TalosLinkView()
    {
        _exitIp.Classes.Add("fieldCombo");
        _shareCode.FontSize = 13.5; _shareCode.FontWeight = FontWeight.SemiBold;
        _shareCode.VerticalAlignment = VerticalAlignment.Center;
        _shareCode.VerticalContentAlignment = VerticalAlignment.Center;
        _shareCode.Text = "—";
        _shareCode.IsReadOnly = true;
        _verifyCode.FontSize = 13.5; _verifyCode.FontWeight = FontWeight.SemiBold;
        _verifyCode.VerticalAlignment = VerticalAlignment.Center;
        _verifyCode.VerticalContentAlignment = VerticalAlignment.Center;
        _verifyCode.Text = "—";
        _verifyShort.VerticalAlignment = VerticalAlignment.Center;
        _verifyLong.VerticalAlignment = VerticalAlignment.Center;
        _exitIp.ItemsSource = LanAddresses();
        _exitIp.SelectedIndex = 0;

        var root = new Grid { Margin = new Thickness(16) };

        var verifyContent = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        verifyContent.Children.Add(_verifyCode);
        _verifyShort.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_verifyShort, 1);
        verifyContent.Children.Add(_verifyShort);
        _verifyLong.Margin = new Thickness(4, 0, 0, 0);
        Grid.SetColumn(_verifyLong, 2);
        verifyContent.Children.Add(_verifyLong);

        var shareBody = new StackPanel { Spacing = 10 };
        shareBody.Children.Add(FieldRow(Loc.T("本机协助码"), _shareCode, _copyShare));
        shareBody.Children.Add(FieldRow(Loc.T("验证码"), verifyContent));
        shareBody.Children.Add(FieldRow(Loc.T("出口 IP"), _exitIp, _share));
        shareBody.Children.Add(FieldRow(Loc.T("公网地址（可选）"), _publicAddress));
        shareBody.Children.Add(_allowPublic);
        AddTo(_peerBar, _downgrade, _disconnectPeer, _hostClipboard);
        _peerBar.Margin = new Thickness(76, 0, 0, 0);
        _shareDetails.Children.Add(_peerBar);
        _shareDetails.Children.Add(_shareStatus);
        shareBody.Children.Add(_shareDetails);
        _homeRoot.Children.Add(new Border { Classes = { "card" }, Child = shareBody });

        Add(root, _homeRoot, 0);
        Content = root;

        _exitIp.SelectionChanged += (_, _) => UpdateAdvertise();
        _allowPublic.IsCheckedChanged += (_, _) =>
        {
            if (_server is not null)
                _server.AllowPublic = _allowPublic.IsChecked == true;
        };
        _share.Click += async (_, _) => await RunShareChangeAsync(_server is null ? StartSharing : StopSharing);
        _copyShare.Click += async (_, _) => await CopyShareAsync();
        _verifyShort.Click += (_, _) => SwitchVerifyMode(false);
        _verifyLong.Click += (_, _) => SwitchVerifyMode(true);
        _verifyCode.TextChanged += (_, _) => OnVerifyInputChanged();
        _verifyCode.LostFocus += (_, _) => { if (_verifyLongTerm) CommitLongTermCode(); };
        RefreshVerifyUi();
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
            await Task.WhenAll(LoadDesktop(), LoadIdentityAsync(), LoadVerifySettingsAsync());
        };
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _clipboardTimer.Tick += async (_, _) => await PollClipboard();
    }

    private static void AddTo(WrapPanel row, params Control[] controls)
    {
        foreach (var control in controls) { control.Margin = new Thickness(0, 0, 8, 8); row.Children.Add(control); }
    }

    private static void Add(Grid grid, Control child, int row) { Grid.SetRow(child, row); grid.Children.Add(child); }

    private static TextBox ShareBox() => new() { Classes = { "selectable" }, VerticalAlignment = VerticalAlignment.Center };

    private static Grid FieldRow(string label, Control content, Control? action = null)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(action is null ? "76,*" : "76,*,Auto") };
        var text = new TextBlock { Text = label, Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        grid.Children.Add(text);
        content.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        if (action is not null)
        {
            action.VerticalAlignment = VerticalAlignment.Center;
            action.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(action, 2);
            grid.Children.Add(action);
        }
        return grid;
    }

    private void SetShareStatus(string text) { if (!_disposed) { _shareStatus.Text = Loc.T(text); _shareStatus.IsVisible = true; } }
    private void ClearShareStatus() { if (_disposed) return; _shareStatus.Text = ""; _shareStatus.IsVisible = false; }

    private void SetShareButton(bool sharing)
    {
        _share.Content = Loc.T(sharing ? "停止共享" : "开启共享");
        var add = sharing ? "outline" : "primary";
        var remove = sharing ? "primary" : "outline";
        if (_share.Classes.Contains(remove)) _share.Classes.Remove(remove);
        if (!_share.Classes.Contains(add)) _share.Classes.Add(add);
    }

    private void SetCopyText(bool copied) => _copyShare.Content = Loc.T(copied ? "已复制" : "复制");

    private async Task LoadDesktop()
    {
        try
        {
            var desktop = await Task.Run(() => (PlatformServices.TalosDesktop ?? throw new PlatformNotSupportedException("此平台暂不支持共享"))());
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
            : (_server?.VerifyCode ?? "—");
        SetVerifyText(text);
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
        SaveVerifySettings();
        if (_server is { } server)
        {
            // 共享中切换模式:长期用保存的码,短期重新生成一个新码(已连会话不受影响)。
            server.SetVerifyCode(longTerm ? _longTermCode : TalosVerifyCode.Generate());
        }
        RefreshVerifyUi();
    }

    private void OnVerifyInputChanged()
    {
        if (_syncingVerify || !_verifyLongTerm || _disposed) return;
        var raw = _verifyCode.Text ?? "";
        var digits = new string(raw.Where(char.IsAsciiDigit).Take(TalosVerifyCode.Length).ToArray());
        if (!string.Equals(raw, digits, StringComparison.Ordinal)) SetVerifyText(digits);
        if (digits.Length != TalosVerifyCode.Length || string.Equals(digits, _longTermCode, StringComparison.Ordinal)) return;
        _longTermCode = digits;
        SaveVerifySettings();
        _server?.SetVerifyCode(digits);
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

    /// <summary>读取 6 位验证码:可从整段粘贴里提取,也接受空格/连字符分隔;非法输入返回空串。</summary>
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
                if (!TalosVerifyCode.IsValid(_longTermCode)) { SetShareStatus("验证码需要是 6 位数字"); return; }
                verifyCode = _longTermCode;
            }
            else verifyCode = TalosVerifyCode.Generate();
            var server = new TalosServer(identity, _desktop, monitor.Id, (request, token) => Ask("共享请求",
                Loc.T($"来自 {request.Address}") + "\n" + Loc.T(request.Mode == TalosMode.View ? "仅观看" : "远程操作"), token),
                quality: TalosQuality.Auto, allowPublic: _allowPublic.IsChecked == true, verifyCode: verifyCode);
            _desktop = null; _server = server;
            server.Status += text => Dispatcher.UIThread.Post(() => { if (_disposed || !ReferenceEquals(_server, server)) return; SetShareStatus(text); });
            server.ModeChanged += mode => Dispatcher.UIThread.Post(() => { if (_disposed || !ReferenceEquals(_server, server)) return; UpdateShareUi(); });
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
            UpdateShareUi();
            UpdateClipboardTimer();
            SetShareStatus("共享已开启");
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
                    _copyShareVersion++;
                    _shareCode.Text = _assistCode.Length > 0 ? TalosAssistCode.Format(_assistCode) : "—";
                    RefreshVerifyUi();
                    _shareDetails.IsVisible = false;
                    _peerBar.IsVisible = false;
                    _downgrade.IsVisible = false; _disconnectPeer.IsVisible = false; _hostClipboard.IsVisible = false;
                    _hostClipboard.IsChecked = false; _hostClipboard.IsEnabled = false;
                    _downgrade.IsEnabled = _disconnectPeer.IsEnabled = false;
                    Volatile.Write(ref _hostClipboardText, null);
                    SetShareButton(false);
                    _copyShare.IsEnabled = false;
                    SetCopyText(false);
                    UpdateClipboardTimer();
                    SetShareStatus("共享已停止");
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
        _hostClipboard.IsVisible = control;
        _hostClipboard.IsEnabled = control;
        if (!control) _hostClipboard.IsChecked = false;
        // 权限可被共享方降级、也可被对端申请升级,状态文字随实际权限同步。
        if (connected) SetShareStatus(server!.Mode == TalosMode.Control ? "已连接：远程操作" : "已连接：仅观看");
    }

    private async Task CopyShareAsync()
    {
        var server = _server;
        if (server is null || _disposed) return;
        var endpoint = string.Empty;
        if (_allowPublic.IsChecked == true && !string.IsNullOrWhiteSpace(_publicAddress.Text))
        {
            if (!TalosAddress.TryParse(_publicAddress.Text, out var host, out var port))
            {
                SetShareStatus("请输入有效的地址");
                return;
            }
            endpoint = TalosAddress.FormatHost(host, port);
        }
        else
        {
            endpoint = FormatEndpoint(SelectedExitIp(), server.Port);
        }
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        var text = "TalosLink\n" + endpoint + "\n" + Loc.T("协助码") + ": " + TalosAssistCode.Format(server.AssistCode)
            + "\n" + Loc.T("验证码") + ": " + server.VerifyCode;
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
        _desktop?.Dispose(); _desktop = null;
        if (_identity.IsValueCreated) (await _identity.Value).Dispose();
    }
}
