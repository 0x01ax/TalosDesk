using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Platform;
using TalosDesk.Remote;
using TalosDesk.TalosLink;

namespace TalosDesk.Views;

/// <summary>连接与共享在同一页。切页保留共享，主窗口关闭时统一停止。</summary>
public sealed class TalosLinkView : UserControl, IAsyncDisposable
{
    private readonly TextBox _address = new() { PlaceholderText = Loc.T("IP:端口"), MinWidth = 150 };
    private readonly TextBox _password = new() { PlaceholderText = Loc.T("临时密码"), PasswordChar = '●', MinWidth = 130 };
    private readonly ComboBox _mode = new() { ItemsSource = new[] { Loc.T("仅观看"), Loc.T("远程操作") }, SelectedIndex = 0, MinWidth = 110 };
    private readonly ComboBox _peers = new() { MinWidth = 260, PlaceholderText = Loc.T("局域网设备") };
    private readonly ComboBox _monitors = new() { MinWidth = 180, PlaceholderText = Loc.T("显示器") };
    private readonly TextBlock _status = new() { Text = Loc.T("未连接"), TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBox _shareInfo = new() { IsReadOnly = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };
    private readonly CheckBox _hostClipboard = new() { Content = Loc.T("文本剪贴板"), IsEnabled = false };
    private readonly CheckBox _clientClipboard = new() { Content = Loc.T("文本剪贴板"), IsEnabled = false };
    private readonly Button _connect = new() { Content = Loc.T("连接") };
    private readonly Button _share = new() { Content = Loc.T("开启共享") };
    private readonly Button _downgrade = new() { Content = Loc.T("降为仅观看"), IsEnabled = false };
    private readonly Button _disconnectPeer = new() { Content = Loc.T("断开对方"), IsEnabled = false };
    private readonly Button _switchMode = new() { Content = Loc.T("申请操作"), IsEnabled = false };
    private readonly Grid _remoteHost = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _connecting;
    private readonly Lazy<Task<TalosIdentity>> _identity = new(() => Task.Run(TalosIdentity.Load));
    private TalosServer? _server;
    private TalosDiscovery? _discovery;
    private ITalosDesktop? _desktop;
    private RemotePane? _pane;
    private TalosClient? _client;
    private Window? _owner;
    private bool _loaded, _disposed, _changingShare;
    private readonly DispatcherTimer _clipboardTimer;
    private bool _clipboardBusy;
    private string? _lastClipboard, _hostClipboardText;
    public bool Sharing => _server is not null;
    public event Action<bool>? SharingChanged;
    public TalosLinkView()
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*"), Margin = new Thickness(16) };
        var connectRow = Row(_address, _password, _mode, _connect, _switchMode, _clientClipboard);
        var find = new Button { Content = Loc.T("刷新设备") };
        var peersRow = Row(_peers, find);
        var shareRow = Row(_monitors, _share, _downgrade, _disconnectPeer, _hostClipboard);
        var status = new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 8) };
        status.Children.Add(_status); status.Children.Add(_shareInfo);
        Add(grid, connectRow, 0); Add(grid, peersRow, 1); Add(grid, shareRow, 2); Add(grid, status, 3); Add(grid, _remoteHost, 4);
        Content = grid;
        _connect.Click += async (_, _) => { if (_pane is not null || _connecting is not null) DisconnectClient(); else await Connect(); };
        _share.Click += async (_, _) => { if (!_changingShare) await ToggleSharing(); };
        _downgrade.Click += (_, _) => _server?.Downgrade();
        _disconnectPeer.Click += (_, _) => _server?.Disconnect();
        _switchMode.Click += (_, _) => _client?.RequestMode(_client.Mode == TalosMode.View ? TalosMode.Control : TalosMode.View);
        _hostClipboard.IsCheckedChanged += (_, _) =>
        {
            _lastClipboard = null; Volatile.Write(ref _hostClipboardText, null);
            _server?.SetClipboardEnabled(_hostClipboard.IsChecked == true);
        };
        _clientClipboard.IsCheckedChanged += (_, _) => _lastClipboard = null;
        find.Click += async (_, _) => await FindPeers();
        _peers.SelectionChanged += (_, _) => { if (_peers.SelectedItem is TalosDiscoveredPeer peer) _address.Text = $"{peer.Address}:{peer.Port}"; };
        AttachedToVisualTree += async (_, _) =>
        {
            _owner ??= TopLevel.GetTopLevel(this) as Window;
            if (_loaded || _disposed) return;
            _loaded = true;
            await LoadDesktop(); await FindPeers();
        };
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _clipboardTimer.Tick += async (_, _) => await PollClipboard();
    }
    private static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 8) };
        foreach (var control in controls) row.Children.Add(control);
        return row;
    }
    private static void Add(Grid grid, Control child, int row) { Grid.SetRow(child, row); grid.Children.Add(child); }
    private void Status(string text) { if (!_disposed) _status.Text = Loc.T(text); }
    private async Task LoadDesktop()
    {
        try
        {
            var desktop = await Task.Run(() => (PlatformServices.TalosDesktop ?? throw new PlatformNotSupportedException("此平台暂不支持共享"))());
            if (_disposed) { desktop.Dispose(); return; }
            _desktop = desktop;
            _monitors.ItemsSource = desktop.Monitors.Select(m => new MonitorChoice(m)).ToArray(); _monitors.SelectedIndex = 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        { _share.IsEnabled = false; Status(ex.Message); }
    }
    private sealed record MonitorChoice(TalosMonitor Monitor) { public override string ToString() => Monitor.Name; }
    private async Task FindPeers()
    {
        try { var peers = await TalosDiscovery.Find(_lifetime.Token); if (!_disposed) _peers.ItemsSource = peers; }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { if (!_disposed) Status(ex.Message); }
    }
    private async Task<bool> Ask(string title, string body, CancellationToken token)
    {
        if (_owner is null || _disposed) return false;
        return await Dispatcher.UIThread.InvokeAsync(() => ConfirmDialog.AskAsync(_owner, Loc.T(title), body, token));
    }
    private static string FormatFingerprint(string value) => string.Join(" ", Enumerable.Range(0, value.Length / 8).Select(i => value.Substring(i * 8, 8)));
    private async Task ToggleSharing()
    {
        _changingShare = true; _share.IsEnabled = false;
        try
        {
            if (_server is not null) { await StopSharing(); return; }
            if (_desktop is null) await LoadDesktop();
            if (_desktop is null || _monitors.SelectedItem is not MonitorChoice choice) return;
            var identity = await _identity.Value;
            if (_disposed) return;
            var server = new TalosServer(identity, _desktop, choice.Monitor.Id, (request, token) => Ask("共享请求",
                Loc.T($"来自 {request.Address}") + "\n" + Loc.T(request.Mode == TalosMode.View ? "仅观看" : "远程操作") + "\nSHA-256\n" + FormatFingerprint(request.Fingerprint), token));
            _desktop = null; _server = server;
            server.Status += text => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_server, server)) Status(text); });
            server.ModeChanged += mode => Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || !ReferenceEquals(_server, server)) return;
                mode = server.Mode;
                _downgrade.IsEnabled = server.Connected && mode == TalosMode.Control;
                _disconnectPeer.IsEnabled = server.HasPeer;
                _hostClipboard.IsEnabled = server.Connected && mode == TalosMode.Control;
                if (mode == TalosMode.View) _hostClipboard.IsChecked = false;
            });
            server.SetClipboardText = (text, epoch) => Dispatcher.UIThread.Post(async () =>
            {
                if (_server != server || !server.IsClipboardAuthorized(epoch) || _hostClipboard.IsChecked != true || _owner?.Clipboard is not { } clipboard) return;
                _lastClipboard = text;
                try { await clipboard.SetTextAsync(text); } catch (Exception ex) { Status(ex.Message); }
            });
            server.GetClipboardText = () => Volatile.Read(ref _hostClipboardText);
            try { _discovery = new TalosDiscovery(server.Port, Environment.MachineName); }
            catch (SocketException) { Status("自动发现不可用，可手动连接"); }
            var addresses = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).Select(a => $"{a}:{server.Port}");
            _shareInfo.Text = string.Join(" · ", addresses) + "\n" + Loc.T("临时密码") + " " + server.Password + "\nSHA-256 " + FormatFingerprint(identity.Fingerprint);
            _shareInfo.IsVisible = true; _share.Content = Loc.T("停止共享"); _monitors.IsEnabled = false;
            _clipboardTimer.Start(); Status("共享已开启"); SharingChanged?.Invoke(true);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        { Status(ex.Message); }
        finally { _changingShare = false; if (!_disposed) _share.IsEnabled = true; }
    }
    private async Task StopSharing()
    {
        var server = _server; _server = null;
        try
        {
            if (_discovery is { } discovery) { _discovery = null; await discovery.DisposeAsync(); }
        }
        finally
        {
            if (server is not null) await server.DisposeAsync();
            SharingChanged?.Invoke(false);
            _shareInfo.Text = ""; _shareInfo.IsVisible = false;
            _share.Content = Loc.T("开启共享"); _monitors.IsEnabled = true;
            _hostClipboard.IsChecked = false; _hostClipboard.IsEnabled = false;
            _downgrade.IsEnabled = _disconnectPeer.IsEnabled = false;
            Volatile.Write(ref _hostClipboardText, null);
            Status("共享已停止");
        }
        if (!_disposed) await LoadDesktop();
    }
    private async Task Connect()
    {
        CancellationTokenSource? connecting = null;
        try
        {
            var endpoint = ParseEndpoint(_address.Text ?? ""); var password = _password.Text ?? "";
            var mode = _mode.SelectedIndex == 1 ? TalosMode.Control : TalosMode.View;
            connecting = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); _connecting = connecting;
            _connect.Content = Loc.T("取消"); Status("正在连接…");
            var identity = await _identity.Value;
            var client = await TalosClient.Connect(endpoint.Address, endpoint.Port, password, mode, identity,
                (fingerprint, token) => Ask("核验设备指纹", Loc.T("请与共享方核对 SHA-256 指纹") + "\n" + FormatFingerprint(fingerprint), token), connecting.Token);
            if (_disposed || connecting.IsCancellationRequested) { client.Dispose(); return; }
            _client = client; _password.Text = "";
            var pane = new RemotePane("TalosLink", _address.Text ?? "", (_, _, _) => client) { Protocol = "taloslink" };
            _pane = pane; _remoteHost.Children.Add(pane);
            pane.Closed += (_, _) => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_pane, pane)) DisconnectClient(); });
            client.ModeChanged += next => Dispatcher.UIThread.Post(() => RefreshClientMode(client, next));
            client.ClipboardFromRemote += (text, epoch) => Dispatcher.UIThread.Post(async () =>
            {
                if (_client != client || client.Mode != TalosMode.Control || client.PermissionVersion != epoch || !client.ClipboardEnabled || _clientClipboard.IsChecked != true || _owner?.Clipboard is not { } clipboard) return;
                _lastClipboard = text;
                try { await clipboard.SetTextAsync(text); } catch (Exception ex) { Status(ex.Message); }
            });
            RefreshClientMode(client, client.Mode); _connect.Content = Loc.T("断开"); _clipboardTimer.Start();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ArgumentException or OperationCanceledException or InvalidOperationException or System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException)
        { if (!_disposed) { Status(ex.Message); _connect.Content = Loc.T("连接"); } }
        finally { if (ReferenceEquals(_connecting, connecting)) _connecting = null; connecting?.Dispose(); }
    }
    internal static IPEndPoint ParseEndpoint(string text)
    {
        if (IPAddress.TryParse(text.Trim(), out var address)) return new(address, TalosServer.DefaultPort);
        if (IPEndPoint.TryParse(text.Trim(), out var endpoint) && endpoint.Port is > 0 and <= 65535) return endpoint;
        throw new ArgumentException("请输入有效的 IP:端口");
    }
    private void RefreshClientMode(TalosClient client, TalosMode mode)
    {
        if (_client != client || _disposed) return;
        mode = client.Mode;
        _switchMode.IsEnabled = true; _switchMode.Content = Loc.T(mode == TalosMode.View ? "申请操作" : "仅观看");
        _clientClipboard.IsEnabled = mode == TalosMode.Control && client.ClipboardEnabled;
        if (!_clientClipboard.IsEnabled) _clientClipboard.IsChecked = false;
        if (mode == TalosMode.View && _pane is { } pane) KeyboardGrab.Detach(pane);
        Status(mode == TalosMode.View ? "已连接：仅观看" : "已连接：远程操作");
    }
    private void DisconnectClient()
    {
        _connecting?.Cancel();
        _client?.Dispose(); _client = null; _pane?.Dispose(); _pane = null;
        _remoteHost.Children.Clear(); _connect.Content = Loc.T("连接"); _switchMode.IsEnabled = false;
        _clientClipboard.IsChecked = false; _clientClipboard.IsEnabled = false; Status("未连接");
    }
    private async Task PollClipboard()
    {
        if (_clipboardBusy || _disposed || _owner?.Clipboard is not { } clipboard) return;
        if (_hostClipboard.IsChecked != true && _clientClipboard.IsChecked != true) return;
        _clipboardBusy = true;
        var server = _server; var client = _client;
        var epoch = client?.PermissionVersion;
        try
        {
            var text = await clipboard.TryGetTextAsync();
            if (_disposed || text is null || text == _lastClipboard) return;
            _lastClipboard = text;
            if (ReferenceEquals(_server, server) && _hostClipboard.IsChecked == true) Volatile.Write(ref _hostClipboardText, text);
            if (ReferenceEquals(_client, client) && _clientClipboard.IsChecked == true && client is { Mode: TalosMode.Control } && client.PermissionVersion == epoch) client.OfferClipboardText(text);
        }
        catch (Exception ex) { Status(ex.Message); }
        finally { _clipboardBusy = false; }
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true; _lifetime.Cancel(); _clipboardTimer.Stop(); DisconnectClient();
        await StopSharing(); _desktop?.Dispose(); _desktop = null;
        if (_identity.IsValueCreated) (await _identity.Value).Dispose();
        _lifetime.Dispose();
    }
}
