using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Remote;
using TalosDesk.TalosLink;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// TalosLink 连接会话页:进入即按「协助码 + 验证码」(+可选地址)建连,连上后画面零边距铺满整个标签;
/// 不设顶栏、不做降级仅观看,仅在建连失败时于画面区居中给出原因与重试。关闭标签统一释放。
/// </summary>
public sealed class TalosLinkSessionView : UserControl, IAsyncDisposable
{
    private readonly string _code, _address;
    private string _verify;
    private readonly TalosMode _mode;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lazy<Task<TalosIdentity>> _identity = new(() => Task.Run(TalosIdentity.Load));
    private readonly Grid _remoteHost = new();
    private readonly Border _preOverlay;
    private readonly TextBlock _status = new();
    private readonly Button _retry = new() { Content = Loc.T("重试"), IsVisible = false, Classes = { "primary" } };
    private readonly Button _exit = new() { Content = Loc.T("断开"), Classes = { "outline" } };

    private readonly DispatcherTimer _clipboardTimer;
    private readonly SemaphoreSlim _clipboardGate = new(1, 1);
    private CancellationTokenSource? _connecting;
    private RemotePane? _pane;
    private TalosClient? _client;
    private bool _started, _disposed, _lastFailureIsVerify, _askingVerify;
    private string? _lastClipboard;
    private readonly object _sessionGate = new();
    private string? _sessionFingerprint;
    private TalosRelaySettings? _relay;
    private string _sessionVerifyCode = "";
    private string _sessionResumeKey = "";
    private TalosMode _sessionMode = TalosMode.View;
    private Task? _disposeTask;

    /// <summary>用户点了「断开 / 关闭」:宿主关掉对应标签,生命周期随标签统一释放。</summary>
    public event Action? CloseRequested;
    /// <summary>画面尺寸、首帧上屏或连接状态变化时通知宿主刷新状态栏。</summary>
    public event Action? StatusUpdated;

    internal RemotePane? Pane => _pane;
    internal string RouteDisplay => _client is { } client
        ? TalosLinkView.RouteName(client.Route) + (client.VideoOverUdp ? " · UDP" : " · TLS") : "";
    internal string StatusDisplay => _status.Text ?? "";
    internal bool RetryVisible => _retry.IsVisible;
    internal string ExitText => _exit.Content as string ?? "";

    public TalosLinkSessionView(string code, string verifyCode, string address, TalosMode mode)
    {
        _code = code;
        _verify = verifyCode;
        _address = address;
        _mode = mode;
        _status.FontSize = 12;
        _status.TextAlignment = TextAlignment.Center;
        _status.TextWrapping = TextWrapping.Wrap;
        _status.MaxWidth = 520;
        SetStatus(Loc.T("正在连接…"));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        foreach (var button in new[] { _retry, _exit })
        {
            button.Height = 28;
            actions.Children.Add(button);
        }
        var statusPanel = new StackPanel
        {
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        statusPanel.Children.Add(_status);
        statusPanel.Children.Add(actions);
        _preOverlay = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(22, 16),
            CornerRadius = new CornerRadius(12),
            Background = ThemeLookup.Brush("BgElevBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            Child = statusPanel,
        };

        _remoteHost.Background = ThemeLookup.Brush("BgInsetBrush");
        _remoteHost.Children.Add(_preOverlay);
        Content = _remoteHost;

        _retry.Click += async (_, _) =>
        {
            if (_connecting is not null || _pane is not null || _disposed) return;
            if (_lastFailureIsVerify) await PromptVerifyAndReconnectAsync();
            else await ConnectAsync();
        };
        _exit.Click += (_, _) => Close();
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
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
        StatusUpdated?.Invoke();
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
            _preOverlay.IsVisible = true;
            _retry.IsVisible = false;
            _exit.Content = Loc.T("断开");

            var address = _address.Trim();
            var key = address.Length == 0 ? TalosAssistCode.Format(_code) : address;
            _relay = _code.Length == 0 ? null : (await Task.Run(TalosDdnsStore.Load, connecting.Token)).Relay;
            var identity = await _identity.Value;
            var client = await TalosConnector.Connect(_code, address, _verify, _mode, identity, _relay,
                ConfirmPeer, connecting.Token);
            AppLog.Write($"TalosLink 已建立连接（{client.Route}，协议 v{client.ProtocolVersion}）");
            _lastFailureIsVerify = false;
            if (_disposed || connecting.IsCancellationRequested || !ReferenceEquals(_connecting, connecting))
            {
                client.Dispose();
                return;
            }
            var historyCode = TalosAssistCode.FromFingerprint(client.Fingerprint);
            var historyVerify = _verify;
            _ = Task.Run(() => TalosHistoryStore.Record(historyCode, historyVerify, address, _code.Length == 0));
            lock (_sessionGate)
            {
                _sessionFingerprint = client.Fingerprint; _sessionVerifyCode = _verify; _sessionResumeKey = client.ResumeKey; _sessionMode = _mode;
            }
            var slot = new SessionSlot(client);
            var pane = new RemotePane("TalosLink", key, (_, _, token) => OpenSession(slot, token)) { Protocol = "taloslink" };
            _pane = pane;
            _remoteHost.Children.Add(pane);
            _preOverlay.IsVisible = false;
            pane.Closed += (_, _) => Dispatcher.UIThread.Post(() => OnPaneClosed(pane));
            pane.GridChanged += _ => StatusUpdated?.Invoke();
            pane.Restored += _ => StatusUpdated?.Invoke();
            BindClient(client);
        }
        catch (OperationCanceledException) when (connecting is { IsCancellationRequested: true } || _disposed)
        {
            if (!_disposed) SetStatus(Loc.T("已断开"));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or ArgumentException or OperationCanceledException or InvalidOperationException or System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException)
        {
            AppLog.Write($"TalosLink 连接失败：{ex.GetType().Name} {ex.Message}");
            _lastFailureIsVerify = ex is System.Security.Authentication.AuthenticationException { Message: "验证码错误" };
            promptVerify = _lastFailureIsVerify && allowVerifyPrompt;
            if (!_disposed)
            {
                _preOverlay.IsVisible = true;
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

    private async Task<bool> ConfirmPeer(string fingerprint, CancellationToken token)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_disposed || OwnerWindow is not { } owner) return false;
            var code = TalosAssistCode.Format(TalosAssistCode.FromFingerprint(fingerprint));
            return await ConfirmDialog.AskAsync(owner, Loc.T("确认对方设备"),
                _address + "\n" + Loc.T("请与对方核对协助码，一致后再继续。") + "\n\n" + code, token);
        });
    }

    /// <summary>把底层网络/认证异常映射成可读中文提示;原始异常文本只进日志。</summary>
    private static string DescribeConnectError(Exception ex) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => Loc.T("对方未开启协助或端口未开放"),
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => Loc.T("找不到对方地址，请检查地址是否正确"),
        SocketException { SocketErrorCode: SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown or SocketError.TimedOut } => Loc.T("网络不可达或超时，请检查双方网络"),
        SocketException => Loc.T("网络连接失败，请检查地址与网络"),
        OperationCanceledException => Loc.T("连接超时，请检查双方网络或地址"),
        InvalidDataException => Loc.T("连接数据异常，会话已中断"),
        System.Security.Authentication.AuthenticationException { Message: "验证码错误" } => Loc.T("验证码错误"),
        System.Security.Authentication.AuthenticationException { Message: "设备指纹未确认" } => Loc.T("设备身份未确认，请核对协助码或地址"),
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
        string fingerprint, verifyCode, resumeKey; TalosMode mode;
        lock (_sessionGate)
        {
            if (_disposed || _sessionFingerprint is null || (_sessionVerifyCode.Length == 0 && _sessionResumeKey.Length == 0)) throw new InvalidOperationException("会话已结束");
            fingerprint = _sessionFingerprint; verifyCode = _sessionVerifyCode; resumeKey = _sessionResumeKey; mode = _sessionMode;
        }
        var identity = _identity.Value.GetAwaiter().GetResult();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        TalosClient client;
        try
        {
            // 优先用会话续期凭据重连:短期验证码首次连接后已轮换,旧短码重发必被服务端拒绝。
            client = TalosConnector.Connect(_code, _address, verifyCode, mode, identity, _relay,
                ConfirmPeer, linked.Token, fingerprint, resumeKey).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or InvalidOperationException or OperationCanceledException or System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException)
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
        client.TransportChanged += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && ReferenceEquals(_client, client)) StatusUpdated?.Invoke();
        });
        client.ModeChanged += next => Dispatcher.UIThread.Post(() => RefreshClientMode(client, next));
        client.ClipboardFromRemote += (text, epoch) => Dispatcher.UIThread.Post(async () =>
        {
            if (!ReferenceEquals(_client, client) || client.Mode != TalosMode.Control || client.PermissionVersion != epoch || !client.ClipboardEnabled) return;
            await _clipboardGate.WaitAsync();
            try
            {
                if (_disposed || !ReferenceEquals(_client, client) || client.Mode != TalosMode.Control || client.PermissionVersion != epoch || !client.ClipboardEnabled || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
                if (_lastClipboard is not null && string.Equals(TalosServer.NormalizeClipboard(text), TalosServer.NormalizeClipboard(_lastClipboard), StringComparison.Ordinal)) return;
                _lastClipboard = text;
                await clipboard.SetTextAsync(text);
            }
            catch (Exception ex) { AppLog.Write("TalosLink 剪贴板写入失败: " + ex.Message); }
            finally { _clipboardGate.Release(); }
        });
        RefreshClientMode(client, client.Mode);
        UpdateClipboardTimer();
    }

    private void RefreshClientMode(TalosClient client, TalosMode mode)
    {
        if (_disposed || !ReferenceEquals(_client, client)) return;
        mode = client.Mode;
        lock (_sessionGate) _sessionMode = mode;
        _retry.IsVisible = false;
        _exit.Content = Loc.T("断开");
        SetStatus(Loc.T(mode == TalosMode.View ? "已连接：仅观看" : "已连接：远程操作"));
        if (mode == TalosMode.View && _pane is { } pane) KeyboardGrab.Detach(pane);
    }

    private void OnPaneClosed(RemotePane pane)
    {
        if (_disposed || !ReferenceEquals(_pane, pane)) return;
        _client = null;
        SetStatus(Loc.T("已断开"));
        UpdateClipboardTimer();
    }

    private void DisconnectClient()
    {
        _connecting?.Cancel();
        var pane = _pane; _pane = null; _client = null;
        lock (_sessionGate)
        {
            _sessionFingerprint = null; _sessionVerifyCode = ""; _sessionResumeKey = ""; _sessionMode = TalosMode.View;
        }
        if (pane is not null) _remoteHost.Children.Remove(pane);
        pane?.Dispose();
        UpdateClipboardTimer();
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
        if (_disposed || _client is not { Mode: TalosMode.Control, ClipboardEnabled: true } client) return;
        await _clipboardGate.WaitAsync();
        try
        {
            if (_disposed || !ReferenceEquals(_client, client) || client.Mode != TalosMode.Control || !client.ClipboardEnabled || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            var epoch = client.PermissionVersion;
            var text = await clipboard.TryGetTextAsync();
            if (_disposed || text is null) return;
            if (_lastClipboard is not null && string.Equals(TalosServer.NormalizeClipboard(text), TalosServer.NormalizeClipboard(_lastClipboard), StringComparison.Ordinal)) return;
            if (!ReferenceEquals(_client, client) || client.PermissionVersion != epoch) return;
            _lastClipboard = text;
            client.OfferClipboardText(text);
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
        _lifetime.Cancel();
        _clipboardTimer.Stop();
        DisconnectClient();
        if (_identity.IsValueCreated) (await _identity.Value).Dispose();
        _lifetime.Dispose();
    }
}
