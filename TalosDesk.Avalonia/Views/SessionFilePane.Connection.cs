using Avalonia;
using Avalonia.Controls;
using TalosDesk.Hosts;
using TalosDesk.Ssh;

namespace TalosDesk.Views;

/// <summary>
/// 会话文件面板:连接这一篇 —— 连、断、列目录、跟随 shell 目录。
/// 对齐 WPF 壳 Views/SessionFilePane.xaml.cs 的同名区段。
/// </summary>
public sealed partial class SessionFilePane
{
    /// <summary>
    /// 用这套参数把远端连上。
    ///
    /// 失败不弹窗 —— 调用方(主窗口)已经知道结果了,会自己决定要不要提示。
    /// 这里只是安静地把面板留在「未连接」状态。
    /// </summary>
    public async Task<bool> ConnectAsync(SshOptions options)
    {
        if (_disposed || _lifetime is null)
            return false;

        _options = options;
        var token = BeginConnection();
        var source = _connectionCts;
        var generation = _connectionGeneration;
        var contextPublished = false;
        SetStatus(Loc.T("正在连接…"));
        UpdateSelectionUi();

        try
        {
            var client = await Task.Run(
                () => SftpClient.Open(options.ToConnectOptions(), line => AppLog.Write($"[sftp] {line}"), token),
                token);

            if (_disposed || generation != _connectionGeneration || token.IsCancellationRequested)
            {
                _ = Task.Run(client.Dispose);
                return false;
            }

            var context = new SftpClientContext(client, generation, token);
            _client = client;
            _clientContext = context;
            contextPublished = true;
            _remotePath = client.Home;
            _lastAnnouncedPath = "";
            SetRemoteTitle(Loc.T($"远端 · {options.User}@{options.Host}"));
            SetStatus(Loc.T($"已连接 {options.Host}:{options.Port}"));
            UpdateSelectionUi();

            await ReloadRemoteAsync(context);
            return IsCurrent(context);
        }
        catch (OperationCanceledException) when (generation != _connectionGeneration || _disposed)
        {
            return false;
        }
        catch (Exception ex)
        {
            // 记完整堆栈 —— 只报 Message 看不出是哪一层出的问题。
            AppLog.Write($"SFTP 连接失败 {options.Host}: {ex}");
            if (generation == _connectionGeneration && !_disposed)
            {
                InvalidateConnection();
                SetStatus(ex is OperationCanceledException ? Loc.T("连接已取消") : Loc.T($"未连接:{ex.Message}"));
            }
            return false;
        }
        finally
        {
            // 已发布的 client 由 InvalidateConnection 排在 client.Dispose 之后释放 CTS;
            // 尚在 Open 的旧尝试则在这里收尾,避免令牌源被提前释放。
            if (!contextPublished && source is not null && !ReferenceEquals(source, _connectionCts))
                source.Dispose();

            if (generation == _connectionGeneration && !_disposed)
                UpdateSelectionUi();
        }
    }

    private CancellationToken BeginConnection()
    {
        InvalidateConnection();
        _connectionGeneration++;
        _navigationGeneration++;
        EndQueue();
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
        _navigationGeneration++;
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

    /// <summary>当前尝试仍在连接,或已经持有可用 client;调用方据此避免撤掉更新的连接。</summary>
    internal bool HasActiveConnection => !_disposed && (_connectionCts is not null || CurrentContext is not null);

    private SftpClientContext? CurrentContext =>
        _clientContext is { } context && IsCurrent(context) ? context : null;

    private bool DisconnectIfCurrent(SftpClientContext context)
    {
        if (!IsCurrent(context))
            return false;
        Disconnect();
        return true;
    }

    /// <summary>断开,把远端那一栏清空。</summary>
    public void Disconnect()
    {
        InvalidateConnection();
        CancelQueue();
        ClearRemoteRows();
        _remoteList.Children.Clear();
        SetRemoteTitle(Loc.T("远端"));
        _remotePath = "/";
        _lastAnnouncedPath = "";
        SetRemotePathLabel("/");
        UpdateSelectionUi();
        SetStatus(Loc.T("未连接"));
    }

    private async void OnCancel()
    {
        if (_client is not null || _connectionCts is not null)
        {
            Disconnect();
            SetStatus(Loc.T("已取消,当前连接已作废"));
            return;
        }

        if (_jobCts is not null || _jobs.Count > 0)
        {
            CancelQueue();
            SetStatus(Loc.T("已取消传输"));
            return;
        }

        if (_options is { } options)
            await ConnectAsync(options);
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

    // ---- 远端目录 ----

    private async Task ReloadRemoteAsync(SftpClientContext? requested = null)
    {
        var context = requested ?? CurrentContext;
        if (context is null || !IsCurrent(context))
            return;

        var generation = ++_navigationGeneration;
        var path = _remotePath;
        SetRemotePathLabel(path);
        ClearRemoteRows();
        _remoteList.Children.Clear();

        IReadOnlyList<SftpEntry> entries;
        try
        {
            entries = await Task.Run(() => context.Client.ListDirectory(path, context.Token), context.Token);
        }
        catch (Exception ex)
        {
            if (!IsCurrent(context) || generation != _navigationGeneration)
                return;

            if (ex is OperationCanceledException)
            {
                DisconnectIfCurrent(context);
                SetStatus(Loc.T("已取消,当前连接已作废"));
                return;
            }

            AddRemoteNotice(Loc.T($"列目录失败:{ex.Message}"));
            SetStatus(Loc.T($"列目录失败:{ex.Message}"));
            return;
        }

        if (!IsCurrent(context) || generation != _navigationGeneration)
            return;

        RenderRemote(path, entries);
    }

    /// <summary>
    /// 把已经列好的一栏画上去。
    ///
    /// 手动翻目录和跟随 shell 目录最后都落到这里 —— 两条路的差别只在
    /// 「列失败了怎么办」,画的是同一栏东西,不该有两份实现各自长歪。
    /// </summary>
    private void RenderRemote(string path, IReadOnlyList<SftpEntry> entries)
    {
        SetRemotePathLabel(path);
        ClearRemoteRows();
        _remoteList.Children.Clear();

        if (path != "/" && path.Length > 0)
            _remoteList.Children.Add(BuildRemoteRow("..", true, "", ParentOf(path), isParent: true));

        foreach (var entry in entries)
            _remoteList.Children.Add(BuildRemoteRow(entry.Name, entry.IsDirectory, entry.SizeText, entry.FullPath, entry));

        UpdateSelectionUi();
        SetStatus(Loc.T($"{path} · {entries.Count} 项"));
    }

    /// <summary>远端那一栏的提示行。和本机那一栏分开,免得消息串到对面去。</summary>
    private void AddRemoteNotice(string message)
    {
        var text = ViewText.Plain(message, 11, "TextFaintBrush");
        text.Margin = new Thickness(3, 4, 0, 0);
        _remoteList.Children.Add(new Border { Child = text });
    }

    private void RenderRemotePlaceholder()
    {
        _remoteList.Children.Clear();
        AddRemoteNotice(Loc.T("未连接。SSH 会话连上后,这里会自动接上。"));
    }

    private async Task NavigateRemoteAsync(string path)
    {
        _remotePath = path;
        await ReloadRemoteAsync();
    }

    private void OnUp()
    {
        if (CurrentContext is null)
            return;

        _ = NavigateRemoteAsync(ParentOf(_remotePath));
    }

    // ---- 跟随 shell 目录 ----

    /// <summary>
    /// shell 报了它现在所在的目录(OSC 7)。真的换了目录才跟过去。
    ///
    /// 【★ 三条规矩】
    ///   1. 只认「和上次听说不一样的」目录 —— 提示符每重画一次都会重报同一个目录,
    ///      那不是换目录。不挡这一下,用户刚在面板里翻到别处,敲个回车就被拽回去。
    ///   2. 列不出来就不动:面板留在原来那一栏,不刷成一片空白,也不报错。
    ///      跟随是机器自己动的,失败就该悄悄留在原地。
    ///   3. 没连上、已释放、路径不绝对 —— 一律当没收到。
    /// </summary>
    public void FollowRemote(string path)
    {
        if (_disposed || CurrentContext is null)
            return;

        var directory = NormalizeRemotePath(path);
        if (directory.Length == 0 || directory == _lastAnnouncedPath)
            return;

        _lastAnnouncedPath = directory;
        if (directory == _remotePath)
            return;

        _ = FollowRemoteAsync(directory);
    }

    /// <summary>
    /// 先列,列成了再换栏 —— 和手动翻目录(先换路径再列)刚好相反。
    ///
    /// 手动翻是用户明确要去:列不出来也得让他看到「这里列不出来」;
    /// 跟随不是,失败了留在原地才对。
    /// </summary>
    private async Task FollowRemoteAsync(string path)
    {
        var context = CurrentContext;
        if (context is null || !IsCurrent(context))
            return;

        var generation = ++_navigationGeneration;

        IReadOnlyList<SftpEntry> entries;
        try
        {
            entries = await Task.Run(() => context.Client.ListDirectory(path, context.Token), context.Token);
        }
        catch (Exception)
        {
            // 没权限、目录刚被删、连接抖一下:都不值得打扰。
            return;
        }

        if (!IsCurrent(context) || generation != _navigationGeneration)
            return;

        _remotePath = path;
        RenderRemote(path, entries);
    }

    /// <summary>
    /// shell 报来的路径整理成面板的形状:去空白、去尾斜杠、只收绝对路径。
    ///
    /// OSC 7 那边已经校过一遍,这里再兜一次 —— 面板是最后一道关口,
    /// 进来一个半截路径就是一次「列目录失败」白闪。
    /// </summary>
    private static string NormalizeRemotePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        var trimmed = path.Trim();
        if (trimmed[0] != '/')
            return "";

        trimmed = trimmed.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    // ---- 标题文案(重建后也要还原) ----

    private void SetRemoteTitle(string text)
    {
        _remoteTitle = text;
        if (_remoteTitleText is not null)
            _remoteTitleText.Text = text;
    }

    private void SetRemotePathLabel(string text)
    {
        _remotePathLabel = text;
        if (_remotePathText is not null)
            _remotePathText.Text = text;
    }
}
