using Avalonia.Controls;
using TalosDesk.Controls;
using TalosDesk.Hosts;
using TalosDesk.Ssh;

namespace TalosDesk.Views;

/// <summary>
/// SFTP 页面:连接这一篇 —— 选主机、连、断、取消。
/// 对齐 WPF 壳 Views/SftpView.xaml.cs 的同名区段。
/// </summary>
public sealed partial class SftpView
{
    // ---- 主机选择 ----

    /// <summary>
    /// 主机选择器:列出手里全部设备。
    ///
    /// 非 SSH 的设备也列出来但点不了,后面写清楚原因 ——
    /// 用户看到「为什么它不在可用列表里」比连上去再报错有用得多。
    /// </summary>
    private void OnPickHost()
    {
        var entries = new List<(string Text, Action? Action, bool Enabled)>();

        foreach (var device in DeviceStore.Instance.Devices)
        {
            var unsupported = device.Protocol != HostProtocol.Ssh;
            var text = unsupported
                ? Loc.T($"{DisplayName(device)}  ({device.ProtocolName},不支持 SFTP)")
                : $"{DisplayName(device)}  ({device.Target}:{device.Port})";
            var pick = device;
            entries.Add((text, unsupported ? null : () => SelectDevice(pick), !unsupported));
        }

        if (entries.Count > 0)
            entries.Add(("", null, true)); // 分隔线

        entries.Add((Loc.T("快速连接…"), () => _ = AskManualAsync(), true));

        PopupMenu.Show(_popupHost, _hostPicker, entries);
    }

    /// <summary>
    /// 快速连接:左边点一台已保存的主机就直接选中;右边现填的一台先落盘,
    /// 再按常规设备去连 —— 这里和终端那边共用同一张单子,不再有「只连一次」的参数。
    /// </summary>
    private async Task AskManualAsync()
    {
        if (Owner is not { } owner)
            return;

        if (await ManualConnectDialog.TryAskAsync(owner, HostProtocol.Ssh) is not { } dialog)
            return;

        var device = dialog.SelectedDevice;
        if (device is null)
        {
            if (dialog.Protocol != HostProtocol.Ssh)
            {
                SetStatus(Loc.T("SFTP 只能连 SSH —— Telnet 和串口没有文件服务"));
                return;
            }

            device = dialog.Save();
        }
        else if (device.Protocol != HostProtocol.Ssh)
        {
            SetStatus(Loc.T("SFTP 只能连 SSH —— Telnet 和串口没有文件服务"));
            return;
        }

        SelectDevice(device);
    }

    private void SelectDevice(DeviceRecord device)
    {
        _device = device;
        if (_hostPickerText is not null)
            _hostPickerText.Text = DisplayName(device);

        if (_client is not null || _connectionCts is not null)
            Disconnect();

        SetStatus(Loc.T("可以连接了"));
    }

    // ---- 连接 ----

    private async void OnConnect()
    {
        if (_disposed || _client is not null || _connectionCts is not null)
            return;

        var device = _device;
        if (device is null)
        {
            SetStatus(Loc.T("先选一台主机,或者快速连接一台"));
            return;
        }

        if (Owner is not { } owner)
            return;

        var hasKey = !string.IsNullOrWhiteSpace(device.KeyPath);
        var password = DeviceStore.ReadPassword(device);
        if (string.IsNullOrWhiteSpace(device.User) || (!hasKey && string.IsNullOrEmpty(password)))
        {
            var typed = await PasswordPrompt.TryAskAsync(owner, device);
            if (typed is null)
                return;
            password = typed;
        }

        var keyPassphrase = DeviceStore.ReadKeyPassphrase(device);
        if (hasKey && string.IsNullOrEmpty(keyPassphrase))
        {
            var typed = await PasswordPrompt.TryAskKeyPassphraseAsync(owner, device);
            if (typed is null)
                return;
            keyPassphrase = typed;
        }

        if (_disposed)
            return;

        var options = new SshConnectOptions
        {
            Host = device.Host,
            Port = device.Port,
            User = device.User,
            Password = password ?? "",
            KeyPath = string.IsNullOrWhiteSpace(device.KeyPath) ? null : device.KeyPath,
            KeyPassphrase = keyPassphrase,
            HostKeyAcceptor = HostKeyPrompt.Confirm,
            VerifyHostKey = device.VerifyHostKey,
            KnownFingerprint = KnownHosts.Get(device.Host, device.Port),
            Proxy = ProxyStore.Instance.Find(device.ProxyId),
        };
        var label = DisplayName(device);

        var token = BeginConnection();
        var source = _connectionCts;
        var generation = _connectionGeneration;
        var contextPublished = false;
        UpdateButtons();
        SetStatus(Loc.T("正在连接…"));

        try
        {
            var client = await Task.Run(
                () => SftpClient.Open(options, line => AppLog.Write($"[sftp] {line}"), token), token);

            if (_disposed || generation != _connectionGeneration || token.IsCancellationRequested)
            {
                _ = Task.Run(client.Dispose);
                return;
            }

            var context = new SftpClientContext(client, generation, token);
            _client = client;
            _clientContext = context;
            contextPublished = true;
            _remotePath = client.Home;
            SetRemoteTitle(Loc.T($"远端 · {label}"));
            SetStatus(Loc.T($"已连接 {options.Host}:{options.Port}"));
            UpdateButtons();
            await ReloadRemoteAsync(context);
        }
        catch (OperationCanceledException) when (generation != _connectionGeneration || _disposed)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write($"[sftp] 连接失败: {ex.Message}");
            if (generation == _connectionGeneration && !_disposed)
            {
                InvalidateConnection();
                SetStatus(ex is OperationCanceledException ? Loc.T("连接已取消") : Loc.T($"连接失败: {ex.Message}"));
            }
        }
        finally
        {
            // 已发布的 client 由 InvalidateConnection 排在 client.Dispose 之后释放 CTS;
            // 尚在 Open 的旧尝试则在这里收尾,避免令牌源被提前释放。
            if (!contextPublished && source is not null && !ReferenceEquals(source, _connectionCts))
                source.Dispose();

            if (generation == _connectionGeneration && !_disposed)
                UpdateButtons();
        }
    }

    private CancellationToken BeginConnection()
    {
        InvalidateConnection();
        _connectionGeneration++;
        _remoteGen++;
        _connectionCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime!.Token);
        return _connectionCts.Token;
    }

    private void InvalidateConnection()
    {
        var context = _clientContext;
        var source = _connectionCts;
        _client = null;
        _clientContext = null;
        _connectionCts = null;
        _connectionGeneration++;
        _remoteGen++;
        source?.Cancel();
        if (context is not null)
            _ = Task.Run(() =>
            {
                context.Client.Dispose();
                source?.Dispose();
            });
    }

    private bool IsCurrent(SftpClientContext context) =>
        !_disposed && ReferenceEquals(_clientContext, context) && ReferenceEquals(_client, context.Client);

    private SftpClientContext? CurrentContext =>
        _clientContext is { } context && IsCurrent(context) ? context : null;

    private bool DisconnectIfCurrent(SftpClientContext context)
    {
        if (!IsCurrent(context))
            return false;
        Disconnect();
        return true;
    }

    private void OnCancel()
    {
        Disconnect();
        SetStatus(Loc.T("已取消,当前连接已作废"));
    }

    private void Disconnect()
    {
        InvalidateConnection();
        _remoteItems.Clear();
        _remoteSelection.Clear();
        _remoteAnchor = -1;
        SetRemoteTitle(Loc.T("远端"));
        _remotePath = "/";
        SetRemotePathText("/");
        RenderRemotePlaceholder(Loc.T("已经断开。"));
        UpdateButtons();
        SetStatus(Loc.T("未连接"));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        InvalidateConnection();
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
    }

    // ---- 远端栏文案(重建后也要还原) ----

    private void SetRemoteTitle(string text)
    {
        _remoteTitle = text;
        if (_remoteTitleText is not null)
            _remoteTitleText.Text = text;
    }

    private void SetRemotePathText(string text)
    {
        _remotePathText = text;
        if (_remotePathBox is not null)
            _remotePathBox.Text = text;
    }
}
