using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Remote;
using TalosDesk.TalosLink;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// TalosLink 连接会话页:进入即按「协助码 + 验证码」(+可选地址)建连,连上后直接显示远程画面;
/// 顶栏保留状态、申请操作/仅观看、文本剪贴板、实际像素与断开。关闭标签统一释放。
/// </summary>
public sealed class TalosLinkSessionView : UserControl, IAsyncDisposable
{
    private readonly string _code, _address;
    private string _verify;
    private readonly TalosMode _mode;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lazy<Task<TalosIdentity>> _identity = new(() => Task.Run(TalosIdentity.Load));
    private readonly Grid _remoteHost = new();
    private readonly TextBlock _status = new();
    private readonly Button _switchMode = new() { Content = Loc.T("申请操作"), IsEnabled = false, IsVisible = false, Classes = { "outline" } };
    private readonly CheckBox _clientClipboard = new() { Content = Loc.T("文本剪贴板"), IsEnabled = false, IsVisible = false, Classes = { "checkItem" } };
    private readonly CheckBox _actualPixels = new() { Content = Loc.T("实际像素"), IsVisible = false, Classes = { "checkItem" } };
    private readonly Button _retry = new() { Content = Loc.T("重试"), IsVisible = false, Classes = { "primary" } };
    private readonly Button _exit = new() { Content = Loc.T("断开"), Classes = { "outline" } };

    private readonly DispatcherTimer _clipboardTimer;
    private CancellationTokenSource? _connecting;
    private RemotePane? _pane;
    private TalosClient? _client;
    private bool _started, _disposed, _clipboardBusy, _syncingActualPixels, _lastFailureIsVerify, _askingVerify;
    private string? _lastClipboard;
    private readonly object _sessionGate = new();
    private IPEndPoint? _sessionEndpoint;
    private string _sessionVerifyCode = "";
    private string _sessionResumeKey = "";
    private TalosMode _sessionMode = TalosMode.View;
    private Task? _disposeTask;

    /// <summary>用户点了「断开 / 关闭」:宿主关掉对应标签,生命周期随标签统一释放。</summary>
    public event Action? CloseRequested;

    internal string StatusDisplay => _status.Text ?? "";
    internal bool RetryVisible => _retry.IsVisible;
    internal string ExitText => _exit.Content as string ?? "";

    public TalosLinkSessionView(string code, string verifyCode, string address, TalosMode mode)
    {
        _code = code;
        _verify = verifyCode;
        _address = address;
        _mode = mode;
        _status.VerticalAlignment = VerticalAlignment.Center;
        _status.FontSize = 11.5;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        SetStatus(Loc.T("正在连接…"));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var control in new Control[] { _switchMode, _clientClipboard, _actualPixels, _retry, _exit })
        {
            if (control is Button button) button.Height = 28;
            actions.Children.Add(control);
        }
        var barGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        barGrid.Children.Add(_status);
        Grid.SetColumn(actions, 1);
        barGrid.Children.Add(actions);
        var bar = new Border { Classes = { "card" }, Padding = new Thickness(12, 8), Margin = new Thickness(0, 0, 0, 10), Child = barGrid };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(16) };
        Grid.SetRow(bar, 0);
        root.Children.Add(bar);
        Grid.SetRow(_remoteHost, 1);
        root.Children.Add(_remoteHost);
        Content = root;

        _switchMode.Click += (_, _) => _client?.RequestMode(_client.Mode == TalosMode.View ? TalosMode.Control : TalosMode.View);
        _clientClipboard.IsCheckedChanged += (_, _) => _lastClipboard = null;
        _actualPixels.IsCheckedChanged += (_, _) =>
        {
            if (_syncingActualPixels) return;
            _pane?.SetActualPixels(_actualPixels.IsChecked == true);
        };
        _retry.Click += async (_, _) =>
        {
            if (_connecting is not null || _pane is not null || _disposed) return;
            if (_lastFailureIsVerify) await PromptVerifyAndReconnectAsync();
            else await ConnectAsync();
        };
        _exit.Click += (_, _) => Close();
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _clipboardTimer.Tick += async (_, _) => await PollClipboard();
        AttachedToVisualTree += async (_, _) =>
        {
            if (_started || _disposed) return;
            _started = true;
            await ConnectAsync();
        };
    }

    private void SetStatus(string text, bool error = false)
    {
        _status.Text = text;
        _status.Foreground = ThemeLookup.Brush(error ? "DangerBrush" : "TextDimBrush");
    }

    private void Close()
    {
        if (_disposed) return;
        _connecting?.Cancel();
        _lifetime.Cancel();
        DisconnectClient();
        CloseRequested?.Invoke();
    }

    private Window? OwnerWindow =>
        TopLevel.GetTopLevel(this) as Window
        ?? (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    private async Task PromptVerifyAndReconnectAsync()
    {
        if (_disposed || _askingVerify) return;
        _askingVerify = true;
        string next;
        try
        {
            next = OwnerWindow is { } owner ? await TalosLinkView.PromptVerifyCodeAsync(owner) : "";
        }
        finally { _askingVerify = false; }
        if (_disposed || next.Length == 0) return;
        _verify = next;
        await ConnectAsync(allowVerifyPrompt: false);
    }

    private async Task ConnectAsync(bool allowVerifyPrompt = true)
    {
        if (_disposed || _connecting is not null || _pane is not null) return;
        var promptVerify = false;
        CancellationTokenSource? connecting = null;
        try
        {
            connecting = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _connecting = connecting;
            SetStatus(Loc.T("正在连接…"));
            _retry.IsVisible = false;
            _exit.Content = Loc.T("断开");

            IPEndPoint endpoint;
            var address = _address.Trim();
            if (address.Length > 0)
            {
                endpoint = await TalosAddress.ResolveAsync(address, connecting.Token);
            }
            else
            {
                // 只填协助码:局域网发现按协助码哈希找到共享方公布的出口地址,仅作地址提示。
                var peer = await TalosDiscovery.Resolve(_code, connecting.Token);
                if (peer is null)
                {
                    if (connecting.IsCancellationRequested) throw new OperationCanceledException(connecting.Token);
                    AppLog.Write("TalosLink 局域网发现未找到协助码对应的设备");
                    throw new InvalidOperationException("未找到该协助码对应的设备");
                }
                endpoint = new IPEndPoint(peer.Address, peer.Port);
            }
            var key = TalosLinkView.FormatEndpoint(endpoint.Address, endpoint.Port);
            AppLog.Write($"TalosLink 开始连接 {key}（{(address.Length > 0 ? "指定地址" : "局域网发现")}，{(_mode == TalosMode.View ? "仅观看" : "远程操作")}）");
            var identity = await _identity.Value;
            var client = await TalosClient.Connect(endpoint.Address, endpoint.Port, _verify, _mode, identity,
                (_, _) => Task.FromResult(true), connecting.Token);
            AppLog.Write($"TalosLink 已建立连接 {key}（协议 v{client.ProtocolVersion}）");
            _lastFailureIsVerify = false;
            var historyVerify = _verify;
            var historyAddress = key;
            _ = Task.Run(() => TalosHistoryStore.Record(TalosAssistCode.Normalize(_code), historyVerify, historyAddress));
            if (_disposed || connecting.IsCancellationRequested || !ReferenceEquals(_connecting, connecting))
            {
                client.Dispose();
                return;
            }
            lock (_sessionGate)
            {
                _sessionEndpoint = endpoint; _sessionVerifyCode = _verify; _sessionResumeKey = client.ResumeKey; _sessionMode = _mode;
            }
            var slot = new SessionSlot(client);
            var pane = new RemotePane("TalosLink", key, (_, _, token) => OpenSession(slot, token)) { Protocol = "taloslink" };
            _pane = pane;
            _remoteHost.Children.Add(pane);
            pane.Closed += (_, _) => Dispatcher.UIThread.Post(() => OnPaneClosed(pane));
            pane.ScaleModeChanged += _ => { if (!_disposed && ReferenceEquals(_pane, pane)) SyncActualPixels(); };
            BindClient(client);
        }
        catch (OperationCanceledException) when (connecting is { IsCancellationRequested: true } || _disposed)
        {
            if (!_disposed) SetStatus(Loc.T("已断开"));
        }
        catch (Exception ex) when (ex is IOException or SocketException or ArgumentException or OperationCanceledException or InvalidOperationException or System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException)
        {
            AppLog.Write($"TalosLink 连接失败：{ex.GetType().Name} {ex.Message}");
            _lastFailureIsVerify = ex is System.Security.Authentication.AuthenticationException { Message: "验证码错误" };
            promptVerify = _lastFailureIsVerify && allowVerifyPrompt;
            if (!_disposed)
            {
                SetStatus(DescribeConnectError(ex), error: true);
                _retry.IsVisible = true;
                _exit.Content = Loc.T("关闭");
            }
        }
        finally
        {
            if (ReferenceEquals(_connecting, connecting))
                _connecting = null;
            connecting?.Dispose();
        }
        if (promptVerify && !_disposed) await PromptVerifyAndReconnectAsync();
    }

    /// <summary>把底层网络/认证异常映射成可读中文提示;原始异常文本只进日志。</summary>
    private static string DescribeConnectError(Exception ex) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => Loc.T("对方未开启协助或端口未开放"),
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => Loc.T("找不到对方地址，请检查地址是否正确"),
        SocketException { SocketErrorCode: SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown or SocketError.TimedOut } => Loc.T("网络不可达或超时，请检查双方网络"),
        SocketException => Loc.T("网络连接失败，请检查地址与网络"),
        OperationCanceledException => Loc.T("连接超时，请检查双方网络或地址"),
        System.Security.Authentication.AuthenticationException { Message: "验证码错误" } => Loc.T("验证码错误"),
        System.Security.Authentication.AuthenticationException { Message: "协助方未授权" or "协助方没有设备身份" } auth => Loc.T(auth.Message),
        System.Security.Authentication.AuthenticationException => Loc.T("加密握手失败，对方可能不是 TalosDesk 或版本不兼容"),
        IOException => Loc.T("连接被对方拒绝或中断，请核对验证码并确认对方已同意"),
        InvalidOperationException or ArgumentException when HasCjk(ex.Message) => Loc.T(ex.Message),
        System.Security.Cryptography.CryptographicException => Loc.T("本机设备身份读取失败，请重试"),
        _ => Loc.T("连接失败，请稍后重试"),
    };

    private static bool HasCjk(string? text) => !string.IsNullOrEmpty(text) && text.Any(c => c is >= '\u4e00' and <= '\u9fff');

    private IRemoteSession OpenSession(SessionSlot slot, CancellationToken token)
    {
        if (slot.Take() is { } connected) return connected;
        IPEndPoint endpoint; string verifyCode, resumeKey; TalosMode mode;
        lock (_sessionGate)
        {
            if (_disposed || _sessionEndpoint is null || (_sessionVerifyCode.Length == 0 && _sessionResumeKey.Length == 0)) throw new InvalidOperationException("会话已结束");
            endpoint = _sessionEndpoint; verifyCode = _sessionVerifyCode; resumeKey = _sessionResumeKey; mode = _sessionMode;
        }
        var identity = _identity.Value.GetAwaiter().GetResult();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        TalosClient client;
        try
        {
            // 优先用会话续期凭据重连:短期验证码首次连接后已轮换,旧短码重发必被服务端拒绝。
            client = TalosClient.Connect(endpoint.Address, endpoint.Port, verifyCode, mode, identity,
                (_, _) => Task.FromResult(true), linked.Token, resumeKey.Length > 0 ? resumeKey : null).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException or System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException)
        {
            AppLog.Write($"TalosLink 重连失败：{ex.GetType().Name} {ex.Message}");
            throw new InvalidOperationException(DescribeConnectError(ex), ex);
        }
        if (_disposed || !client.IsAlive) { client.Dispose(); throw new OperationCanceledException(); }
        lock (_sessionGate) _sessionResumeKey = client.ResumeKey;
        Dispatcher.UIThread.Post(() => BindClient(client));
        return client;
    }

    private sealed class SessionSlot(IRemoteSession session)
    {
        private IRemoteSession? _session = session;
        public IRemoteSession? Take() => Interlocked.Exchange(ref _session, null);
    }

    private void BindClient(TalosClient client)
    {
        if (_disposed || _pane is null || !client.IsAlive) { client.Dispose(); return; }
        _client = client;
        client.ModeChanged += next => Dispatcher.UIThread.Post(() => RefreshClientMode(client, next));
        client.ClipboardFromRemote += (text, epoch) => Dispatcher.UIThread.Post(async () =>
        {
            if (!ReferenceEquals(_client, client) || client.Mode != TalosMode.Control || client.PermissionVersion != epoch || !client.ClipboardEnabled || _clientClipboard.IsChecked != true || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            _lastClipboard = text;
            try { await clipboard.SetTextAsync(text); } catch (Exception ex) { AppLog.Write("TalosLink 剪贴板写入失败: " + ex.Message); }
        });
        RefreshClientMode(client, client.Mode);
        UpdateClipboardTimer();
    }

    private void RefreshClientMode(TalosClient client, TalosMode mode)
    {
        if (_disposed || !ReferenceEquals(_client, client)) return;
        mode = client.Mode;
        lock (_sessionGate) _sessionMode = mode;
        var control = mode == TalosMode.Control;
        var clipboard = control && client.ClipboardEnabled;
        _switchMode.IsVisible = true; _switchMode.IsEnabled = true;
        _switchMode.Content = Loc.T(mode == TalosMode.View ? "申请操作" : "仅观看");
        _clientClipboard.IsVisible = clipboard; _clientClipboard.IsEnabled = clipboard;
        if (!clipboard) _clientClipboard.IsChecked = false;
        _actualPixels.IsVisible = true;
        SyncActualPixels();
        _retry.IsVisible = false;
        _exit.Content = Loc.T("断开");
        if (mode == TalosMode.View && _pane is { } pane) KeyboardGrab.Detach(pane);
        SetStatus(Loc.T(mode == TalosMode.View ? "已连接：仅观看" : "已连接：远程操作"));
    }

    private void SyncActualPixels()
    {
        if (_syncingActualPixels) return;
        _syncingActualPixels = true;
        try { _actualPixels.IsChecked = _pane?.ActualPixels == true; }
        finally { _syncingActualPixels = false; }
    }

    private void OnPaneClosed(RemotePane pane)
    {
        if (_disposed || !ReferenceEquals(_pane, pane)) return;
        _client = null;
        _switchMode.IsVisible = false;
        _clientClipboard.IsVisible = false;
        _clientClipboard.IsChecked = false;
        _actualPixels.IsVisible = false;
        SetStatus(Loc.T("已断开"));
        _exit.Content = Loc.T("关闭");
        UpdateClipboardTimer();
    }

    private void DisconnectClient()
    {
        _connecting?.Cancel();
        var pane = _pane; _pane = null; _client = null;
        lock (_sessionGate)
        {
            _sessionEndpoint = null; _sessionVerifyCode = ""; _sessionResumeKey = ""; _sessionMode = TalosMode.View;
        }
        _remoteHost.Children.Clear();
        pane?.Dispose();
        UpdateClipboardTimer();
        if (_disposed) return;
        _switchMode.IsVisible = false;
        _clientClipboard.IsVisible = false;
        _clientClipboard.IsChecked = false;
        _actualPixels.IsVisible = false;
    }

    private void UpdateClipboardTimer()
    {
        if (_disposed) { _clipboardTimer.Stop(); return; }
        if (_client is not null)
        {
            if (!_clipboardTimer.IsEnabled) _clipboardTimer.Start();
        }
        else _clipboardTimer.Stop();
    }

    private async Task PollClipboard()
    {
        if (_clipboardBusy || _disposed || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        if (_clientClipboard.IsChecked != true) return;
        _clipboardBusy = true;
        var client = _client;
        var epoch = client?.PermissionVersion;
        try
        {
            var text = await clipboard.TryGetTextAsync();
            if (_disposed || text is null || text == _lastClipboard) return;
            _lastClipboard = text;
            if (client is not null && ReferenceEquals(_client, client) && _clientClipboard.IsChecked == true && client is { Mode: TalosMode.Control } && client.PermissionVersion == epoch) client.OfferClipboardText(text);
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
        _lifetime.Cancel();
        _clipboardTimer.Stop();
        DisconnectClient();
        if (_identity.IsValueCreated) (await _identity.Value).Dispose();
        _lifetime.Dispose();
    }
}
