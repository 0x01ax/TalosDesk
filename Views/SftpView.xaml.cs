using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Path = System.Windows.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>
/// SFTP 视图:本机 / 远端双栏,底部是传输记录。
///
/// 远端连接是独立的一条 SSH 连接(见 SftpClient),和终端里那条会话互不影响 ——
/// 关了终端不会把文件传到一半掐掉。
/// </summary>
public partial class SftpView : UserControl, IDisposable
{
    /// <summary>
    /// 远端条目在拖拽时用的自定义格式。
    ///
    /// 【为什么不用文件路径】
    /// 远端的东西在本机并不存在,给不出一个能直接读的本地路径。
    /// 所以拖的时候把「远端路径 + 名字 + 大小」打包带走,
    /// 落到本机那一栏时再照着这个信息去远端取。
    /// </summary>
    public const string RemoteDragFormat = "TalosDesk.RemoteEntry";

    /// <summary>多选拖拽:一次带走好几个远端条目。</summary>
    public const string RemoteMultiDragFormat = "TalosDesk.RemoteEntries";

    /// <summary>拖拽里带的那份远端信息。</summary>
    private sealed record RemoteDragPayload(string FullPath, string Name, bool IsDirectory, long Size);

    private DeviceRecord? _device;
    private SshConnectOptions? _manual;
    private string _manualLabel = "";
    private SftpClient? _client;
    private SftpClientContext? _clientContext;
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _connectionCts;
    private int _connectionGeneration;
    private bool _disposed;
    private string _localPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private string _remotePath = "/";

    // 选中模型:两栏各自一份「行清单 + 选中集合」。Ctrl 逐个加减,Shift 选一段,
    // 单击只留当前行 —— 上传/下载按钮和拖拽都作用于整个选区。
    private readonly List<(Border Row, string Path, bool IsDirectory)> _localItems = new();
    private readonly HashSet<Border> _localSelection = new();
    private int _localAnchor = -1;
    private readonly List<(Border Row, SftpEntry Entry)> _remoteItems = new();
    private readonly HashSet<Border> _remoteSelection = new();
    private int _remoteAnchor = -1;

    // 分块渲染:万文件目录一次性建几万颗视觉树会把 UI 冻住几秒。
    // 首块同步上屏,其余用 15ms 定时器续块:两块之间调度队列空,
    // 消息泵(输入/UIA 都走泵)必然能插进来 —— 连排 BeginInvoke
    // 不管挂 Background 还是 ApplicationIdle 都会饿死泵消息。
    // 世代号:切目录后旧块不能再往新清单里追加行。
    private const int RowChunk = 200;
    private int _localGen;
    private int _remoteGen;

    public SftpView()
    {
        InitializeComponent();
        _lifetime = new CancellationTokenSource();
        LoadLocal();
        RenderRemotePlaceholder("还没有连接。点上面的主机选择器:选一台已保存的,或者手动输入一台。");
    }

    private Window? Owner => Window.GetWindow(this);

    // ---- 主机选择 ----

    private void OnPickHost(object sender, RoutedEventArgs e)
    {
        var devices = DeviceStore.Instance.Devices;

        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = HostPickerButton };
        foreach (var device in devices)
        {
            // SFTP 是 SSH 的子系统,Telnet/串口设备摆在菜单里但点不了,
            // 并在后面写清楚原因 —— 比连上去再报错好。
            var unsupported = device.Protocol != HostProtocol.Ssh;
            var item = new MenuItem
            {
                Header = unsupported
                    ? $"{DisplayName(device)}  ({device.ProtocolName},不支持 SFTP)"
                    : $"{DisplayName(device)}  ({device.Target}:{device.Port})",
                Style = (Style)FindResource("MenuItemDark"),
                IsEnabled = !unsupported,
            };
            item.Click += (_, _) => SelectDevice(device);
            menu.Items.Add(item);
        }

        if (devices.Count > 0)
            menu.Items.Add(new Separator());

        // 最后一贯是「手动输入」:清单里没有、不想存、只想马上拿个文件,都走这条路。
        var manual = new MenuItem
        {
            Header = "手动输入主机…",
            Style = (Style)FindResource("MenuItemDark"),
        };
        manual.Click += (_, _) => AskManual();
        menu.Items.Add(manual);

        menu.IsOpen = true;
    }

    /// <summary>填一份不落盘的连接参数。勾了保存才写进主机清单。</summary>
    private void AskManual()
    {
        if (Owner is null || !ManualConnectDialog.TryAsk(Owner, out var dialog))
            return;

        if (dialog.Protocol != HostProtocol.Ssh)
        {
            SetStatus("SFTP 只能连 SSH —— Telnet 和串口没有文件服务");
            return;
        }

        _device = null;
        _manualLabel = $"{dialog.User}@{dialog.Host}:{dialog.Port}";
        _manual = new SshConnectOptions
        {
            Host = dialog.Host,
            Port = dialog.Port,
            User = dialog.User,
            Password = dialog.Password,
            KeyPath = string.IsNullOrWhiteSpace(dialog.KeyPath) ? null : dialog.KeyPath,
            KeyPassphrase = dialog.KeyPassphrase,
            HostKeyAcceptor = HostKeyPrompt.Confirm,
            VerifyHostKey = true,
            KnownFingerprint = KnownHosts.Get(dialog.Host, dialog.Port),
        };

        if (_client is not null || _connectionCts is not null)
            Disconnect();

        HostPickerText.Text = _manualLabel;
        SetStatus("可以连接了");

        dialog.SaveIfRequested();
    }

    private void SelectDevice(DeviceRecord device)
    {
        _device = device;
        _manual = null;
        _manualLabel = "";
        HostPickerText.Text = DisplayName(device);
        if (_client is not null || _connectionCts is not null)
            Disconnect();
        SetStatus("可以连接了");
    }

    private static string DisplayName(DeviceRecord device) =>
        string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

    // ---- 连接 ----

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        if (_disposed || _client is not null || _connectionCts is not null)
            return;

        SshConnectOptions options;
        string label;

        if (_manual is not null)
        {
            options = _manual;
            label = _manualLabel;
        }
        else if (_device is not null)
        {
            var device = _device;
            var hasKey = !string.IsNullOrWhiteSpace(device.KeyPath);
            var password = DeviceStore.ReadPassword(device);
            if ((string.IsNullOrWhiteSpace(device.User) || (!hasKey && string.IsNullOrEmpty(password)))
                && !PasswordPrompt.TryAsk(Owner!, device, out password))
                return;

            var keyPassphrase = DeviceStore.ReadKeyPassphrase(device);
            if (hasKey && string.IsNullOrEmpty(keyPassphrase)
                && !PasswordPrompt.TryAskKeyPassphrase(Owner!, device, out keyPassphrase))
                return;

            options = new SshConnectOptions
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
            label = DisplayName(device);
        }
        else
        {
            SetStatus("先选一台主机,或者手动输入一台");
            return;
        }

        var token = BeginConnection();
        var source = _connectionCts;
        var generation = _connectionGeneration;
        var contextPublished = false;
        ConnectButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        SetStatus("正在连接…");

        try
        {
            var client = await Task.Run(() =>
                SftpClient.Open(options, line => AppLog.Write($"[sftp] {line}"), token), token);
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
            RemoteTitle.Text = $"远端 · {label}";
            DisconnectButton.IsEnabled = true;
            SetStatus($"已连接 {options.Host}:{options.Port}");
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
                SetStatus(ex is OperationCanceledException ? "连接已取消" : $"连接失败: {ex.Message}");
            }
        }
        finally
        {
            // 已发布的 client 由 InvalidateConnection 排在 client.Dispose 之后释放 CTS;
            // 尚在 Open 的旧尝试则在这里收尾,避免令牌源被提前释放。
            if (!contextPublished && source is not null && !ReferenceEquals(source, _connectionCts))
                source.Dispose();
            if (generation == _connectionGeneration && !_disposed)
                ConnectButton.IsEnabled = _client is null;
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
            _ = Task.Run(() => { context.Client.Dispose(); source?.Dispose(); });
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

    private void OnDisconnect(object sender, RoutedEventArgs e) => Disconnect();

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        Disconnect();
        SetStatus("已取消,当前连接已作废");
    }

    private void Disconnect()
    {
        InvalidateConnection();
        _remoteItems.Clear();
        _remoteSelection.Clear();
        _remoteAnchor = -1;
        DisconnectButton.IsEnabled = false;
        ConnectButton.IsEnabled = !_disposed;
        CancelButton.IsEnabled = false;
        RemoteTitle.Text = "远端";
        _remotePath = "/";
        RemotePathText.Text = "/";
        RenderRemotePlaceholder("已经断开。");
        SetStatus("未连接");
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

    // ---- 本机 ----

    private void LoadLocal()
    {
        LocalPathBox.Text = _localPath;
        LocalList.Children.Clear();
        _localItems.Clear();
        _localSelection.Clear();
        _localAnchor = -1;
        var gen = ++_localGen;

        DirectoryInfo info;
        try
        {
            info = new DirectoryInfo(_localPath);
            if (!info.Exists)
            {
                AddEmptyRow(LocalList, "这个目录已经不在了");
                return;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            AddEmptyRow(LocalList, $"打不开: {ex.Message}");
            return;
        }

        if (info.Parent is not null)
            LocalList.Children.Add(BuildLocalRow("..", true, "", info.Parent.FullName));

        var specs = new List<(string Name, bool Dir, string Detail, string Path)>();
        try
        {
            foreach (var directory in info.GetDirectories().OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
                specs.Add((directory.Name, true, "", directory.FullName));

            foreach (var file in info.GetFiles().OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
                specs.Add((file.Name, false, HumanSize(file.Length), file.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddEmptyRow(LocalList, $"读不下去: {ex.Message}");
        }

        AddLocalChunk(specs, 0, gen, System.Diagnostics.Stopwatch.StartNew());
    }

    private void AddLocalChunk(List<(string Name, bool Dir, string Detail, string Path)> specs, int start, int gen,
        System.Diagnostics.Stopwatch sw)
    {
        if (gen != _localGen)
            return;

        var end = Math.Min(start + RowChunk, specs.Count);
        for (var i = start; i < end; i++)
        {
            var s = specs[i];
            var row = BuildLocalRow(s.Name, s.Dir, s.Detail, s.Path);
            LocalList.Children.Add(row);
            _localItems.Add((row, s.Path, s.Dir));
        }

        if (end < specs.Count)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background)
            { Interval = TimeSpan.FromMilliseconds(15) };
            timer.Tick += (_, _) => { timer.Stop(); AddLocalChunk(specs, end, gen, sw); };
            timer.Start();
            return;
        }

        if (specs.Count > RowChunk)
            AppLog.Write($"SFTP 本机列表 {specs.Count} 行分块渲染完成 {sw.ElapsedMilliseconds}ms");
    }

    private Border BuildLocalRow(string name, bool isDirectory, string detail, string fullPath)
    {
        var up = name == "..";
        var row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, up);

        // 【★ 用 Preview(隧道)而不是 MouseLeftButtonUp(冒泡)】
        //
        // 冒泡事件在「按下的控件不是行本身」时会断链:
        // 行里套着 Path/TextBlock,它们不可聚焦,焦点会被挪到别的祖先,
        // 鼠标捕获随之易主,抬起事件根本不再经过这一行 ——
        // 表现就是「双击文件夹毫无反应」。
        // Preview 是从根往下传的,必经这一行,孩子标 Handled 也拦不住。
        WireRow(row,
            onClick: mods => SelectLocal(row, mods),
            onDoubleClick: () =>
            {
                if (isDirectory)
                    NavigateLocal(fullPath);
            },
            dragFactory: () =>
            {
                if (up)
                    return null;

                // 拖的是选中行之一就把整个选区带走;否则只带这一行。
                // 目录也能拖 —— 对面接收时走递归上传。
                var paths = _localSelection.Contains(row) && _localSelection.Count > 1
                    ? _localItems.Where(t => _localSelection.Contains(t.Row)).Select(t => t.Path).ToArray()
                    : new[] { fullPath };
                return new DataObject(DataFormats.FileDrop, paths);
            });

        // ".." 是导航项,不是文件,没有可重命名的东西。
        if (!up)
        {
            var menu = new ContextMenu { Style = (Style)FindResource("MenuDark") };
            var rename = new MenuItem { Header = "重命名", Style = (Style)FindResource("MenuItemDark") };
            rename.Click += (_, _) => RenameLocal(fullPath, isDirectory);
            menu.Items.Add(rename);
            row.ContextMenu = menu;
        }

        return row;
    }

    /// <summary>
    /// 给一行装上「单击选中 / 双击打开 / 按住拖走」。
    ///
    /// 【拖拽的启动条件】按下后移动超过系统的最小拖动距离才起拖,
    /// 否则双击时手抖一下就变成拖拽,双击打开目录就废了。
    /// </summary>
    private void WireRow(Border row, Action<ModifierKeys> onClick, Action onDoubleClick, Func<DataObject?>? dragFactory)
    {
        Point downPoint = default;
        var dragging = false;

        row.PreviewMouseLeftButtonDown += (_, e) =>
        {
            downPoint = e.GetPosition(this);
            dragging = false;

            if (e.ClickCount >= 2)
                Dispatcher.BeginInvoke(() => onDoubleClick(), DispatcherPriority.Input);
            else
                onClick(Keyboard.Modifiers);

            // 【★ 按下就抓住鼠标】
            //
            // 不抓的话,鼠标一旦移出这一行,Move 事件就不再送到这一行,
            // 拖拽根本起不来 —— 用户必须「按住不动地移出」才行,那不叫拖拽。
            if (dragFactory is not null && e.ClickCount == 1)
                row.CaptureMouse();
        };

        row.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (!dragging && row.IsMouseCaptured)
                row.ReleaseMouseCapture();
        };

        row.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || dragging || dragFactory is null)
                return;

            var moved = e.GetPosition(this) - downPoint;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            var data = dragFactory();
            if (data is null)
                return;

            dragging = true;

            // DoDragDrop 要自己管鼠标,先把捕获交出去。
            if (row.IsMouseCaptured)
                row.ReleaseMouseCapture();

            try
            {
                DragDrop.DoDragDrop(row, data, DragDropEffects.Copy);
            }
            catch (Exception ex)
            {
                AppLog.Write($"拖拽失败: {ex.Message}");
            }
        };
    }

    private void SelectLocal(Border row, ModifierKeys mods)
    {
        var index = _localItems.FindIndex(t => ReferenceEquals(t.Row, row));
        ApplyClick(_localItems.Select(t => t.Row).ToList(), _localSelection, ref _localAnchor, index, mods);
        PaintSelection(_localItems.Select(t => t.Row), _localSelection);
    }

    /// <summary>
    /// 通用的单击选中逻辑:Ctrl 加减、Shift 从锚点选一段、裸击只留当前行。
    /// index 为 -1 表示点的是「..」这类导航行 —— 清空选区。
    /// </summary>
    private static void ApplyClick(IReadOnlyList<Border> rows, HashSet<Border> selection, ref int anchor, int index, ModifierKeys mods)
    {
        if (index < 0)
        {
            selection.Clear();
            anchor = -1;
            return;
        }

        if ((mods & ModifierKeys.Shift) != 0 && anchor >= 0)
        {
            selection.Clear();
            var (lo, hi) = anchor <= index ? (anchor, index) : (index, anchor);
            for (var i = lo; i <= hi; i++)
                selection.Add(rows[i]);
        }
        else if ((mods & ModifierKeys.Control) != 0)
        {
            if (!selection.Remove(rows[index]))
                selection.Add(rows[index]);
            anchor = index;
        }
        else
        {
            selection.Clear();
            selection.Add(rows[index]);
            anchor = index;
        }
    }

    private static void PaintSelection(IEnumerable<Border> rows, HashSet<Border> selection)
    {
        foreach (var row in rows)
        {
            if (selection.Contains(row))
                row.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");
            else
                row.Background = Brushes.Transparent;
        }
    }

    private void NavigateLocal(string path)
    {
        _localPath = path;
        LoadLocal();
    }

    private void OnLocalUp(object sender, RoutedEventArgs e)
    {
        var parent = Directory.GetParent(_localPath);
        if (parent is not null)
            NavigateLocal(parent.FullName);
    }

    private void OnLocalPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        var typed = LocalPathBox.Text.Trim();
        if (Directory.Exists(typed))
            NavigateLocal(typed);
        else
            SetStatus($"本机没有这个目录: {typed}");
    }

    private void OnNewLocalFolder(object sender, RoutedEventArgs e)
    {
        var name = PromptDialog.Ask(Owner, "新建文件夹", $"在 {_localPath} 下新建文件夹:", "", "创建");
        if (name is null)
            return;

        try
        {
            SafePath.ValidateEntryName(name);
            var target = SafePath.CombineLocal(_localPath, name);
            SafePath.EnsureLocalDirectoryTarget(target, _localPath);
            LoadLocal();
            SetStatus($"已创建 {target}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus($"新建文件夹失败: {ex.Message}");
        }
    }

    private void RenameLocal(string fullPath, bool isDirectory)
    {
        var current = System.IO.Path.GetFileName(fullPath);
        var name = PromptDialog.Ask(Owner, "重命名", $"重命名「{current}」为:", current, "重命名");
        if (name is null || name == current)
            return;

        try
        {
            SafePath.ValidateEntryName(name);
            SafePath.RejectReparsePoint(fullPath);
            var directory = System.IO.Path.GetDirectoryName(fullPath)!;
            var target = SafePath.CombineLocal(directory, name);
            SafePath.RejectReparsePoint(target);
            if (isDirectory)
                Directory.Move(fullPath, target);
            else
                File.Move(fullPath, target);

            LoadLocal();
            SetStatus($"已重命名为 {name}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus($"重命名失败: {ex.Message}");
        }
    }

    // ---- 远端 ----

    private async Task ReloadRemoteAsync(SftpClientContext? requested = null)
    {
        var context = requested ?? CurrentContext;
        if (context is null || !IsCurrent(context))
            return;

        var path = _remotePath;
        RemotePathText.Text = path;
        RemoteList.Children.Clear();
        _remoteItems.Clear();
        _remoteSelection.Clear();
        _remoteAnchor = -1;
        var gen = ++_remoteGen;

        IReadOnlyList<SftpEntry> entries;
        try
        {
            entries = await Task.Run(() => context.Client.ListDirectory(path, context.Token), context.Token);
        }
        catch (Exception ex)
        {
            if (!IsCurrent(context) || gen != _remoteGen)
                return;
            if (ex is OperationCanceledException)
            {
                DisconnectIfCurrent(context);
                SetStatus("已取消,当前连接已作废");
                return;
            }
            AddEmptyRow(RemoteList, $"列目录失败: {ex.Message}");
            SetStatus($"列目录失败: {ex.Message}");
            return;
        }

        if (!IsCurrent(context) || gen != _remoteGen)
            return;

        if (path != "/")
        {
            var parent = RemoteParent(path);
            RemoteList.Children.Add(BuildRemoteRow("..", true, "", parent, isParent: true));
        }

        AddRemoteChunk(entries, 0, gen, System.Diagnostics.Stopwatch.StartNew());
        SetStatus($"{path} · {entries.Count} 项");
    }

    private void AddRemoteChunk(IReadOnlyList<SftpEntry> entries, int start, int gen,
        System.Diagnostics.Stopwatch sw)
    {
        if (gen != _remoteGen)
            return;

        var end = Math.Min(start + RowChunk, entries.Count);
        for (var i = start; i < end; i++)
        {
            var entry = entries[i];
            var row = BuildRemoteRow(entry.Name, entry.IsDirectory, entry.SizeText, entry.FullPath, entry);
            RemoteList.Children.Add(row);
            _remoteItems.Add((row, entry));
        }

        if (end < entries.Count)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background)
            { Interval = TimeSpan.FromMilliseconds(15) };
            timer.Tick += (_, _) => { timer.Stop(); AddRemoteChunk(entries, end, gen, sw); };
            timer.Start();
            return;
        }

        if (entries.Count > RowChunk)
            AppLog.Write($"SFTP 远端列表 {entries.Count} 行分块渲染完成 {sw.ElapsedMilliseconds}ms");
    }

    private Border BuildRemoteRow(string name, bool isDirectory, string detail, string fullPath, SftpEntry? entry = null,
        bool isParent = false)
    {
        var row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, isParent);

        // 双击用 Preview(隧道)事件,理由见 BuildLocalRow 的说明。
        WireRow(row,
            onClick: mods => SelectRemote(row, mods),
            onDoubleClick: () =>
            {
                if (isDirectory)
                    _ = NavigateRemoteAsync(fullPath);
                else if (entry is not null)
                    _ = DownloadEntryAsync(entry);
            },
            dragFactory: () =>
            {
                if (entry is null)
                    return null;

                // 远端条目 → 拖到本机那一栏 = 下载。选中行之一被拖时整个选区一起走。
                var data = new DataObject();
                if (_remoteSelection.Contains(row) && _remoteSelection.Count > 1)
                {
                    var payloads = _remoteItems
                        .Where(t => _remoteSelection.Contains(t.Row))
                        .Select(t => new RemoteDragPayload(t.Entry.FullPath, t.Entry.Name, t.Entry.IsDirectory, t.Entry.Size))
                        .ToArray();
                    data.SetData(RemoteMultiDragFormat, payloads);
                }
                else
                {
                    data.SetData(RemoteDragFormat, new RemoteDragPayload(entry.FullPath, entry.Name, entry.IsDirectory, entry.Size));
                }
                data.SetData("Text", entry.FullPath);
                return data;
            });

        if (entry is not null && _client is not null)
        {
            var menu = new ContextMenu { Style = (Style)FindResource("MenuDark") };

            var rename = new MenuItem { Header = "重命名", Style = (Style)FindResource("MenuItemDark") };
            rename.Click += (_, _) => _ = RenameRemoteAsync(entry);
            menu.Items.Add(rename);

            // 建在当前目录里,不是建在选中项里面 —— 选中的是文件时后者根本说不通。
            var folder = new MenuItem { Header = "在此新建目录", Style = (Style)FindResource("MenuItemDark") };
            folder.Click += (_, _) => _ = NewRemoteFolderAsync();
            menu.Items.Add(folder);

            var download = new MenuItem { Header = "下载到本机", Style = (Style)FindResource("MenuItemDark") };
            download.Click += (_, _) => _ = DownloadRemoteAsync(new RemoteDragPayload(entry.FullPath, entry.Name, entry.IsDirectory, entry.Size));
            menu.Items.Add(download);

            var delete = new MenuItem { Header = "删除", Style = (Style)FindResource("MenuItemDark") };
            delete.Click += (_, _) => _ = DeleteEntryAsync(entry);
            menu.Items.Add(delete);
            row.ContextMenu = menu;
        }

        return row;
    }

    private void SelectRemote(Border row, ModifierKeys mods)
    {
        var index = _remoteItems.FindIndex(t => ReferenceEquals(t.Row, row));
        ApplyClick(_remoteItems.Select(t => t.Row).ToList(), _remoteSelection, ref _remoteAnchor, index, mods);
        PaintSelection(_remoteItems.Select(t => t.Row), _remoteSelection);
    }

    private async Task NavigateRemoteAsync(string path)
    {
        _remotePath = path;
        await ReloadRemoteAsync();
    }

    private async void OnRemoteUp(object sender, RoutedEventArgs e)
    {
        if (CurrentContext is null)
            return;
        await NavigateRemoteAsync(RemoteParent(_remotePath));
    }

    private async void OnRemoteRefresh(object sender, RoutedEventArgs e) => await ReloadRemoteAsync();

    private async void OnNewRemoteFolder(object sender, RoutedEventArgs e) => await NewRemoteFolderAsync();

    private async Task NewRemoteFolderAsync()
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus("先连一台主机");
            return;
        }

        var name = PromptDialog.Ask(Owner, "新建目录", $"在 {_remotePath} 下新建目录:", "", "创建");
        if (name is null)
            return;

        string target;
        try
        {
            target = RemoteJoin(_remotePath, name);
        }
        catch (ArgumentException ex)
        {
            SetStatus($"目录名不合法: {ex.Message}");
            return;
        }
        try
        {
            // SFTP 是一次往返一条请求的同步 API,别在 UI 线程上调,网络一慢窗口就白。
            await Task.Run(() => context.Client.CreateDirectory(target, context.Token), context.Token);
            if (!IsCurrent(context))
                return;
            SetStatus($"已创建目录 {target}");
            await ReloadRemoteAsync(context);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"新建目录失败: {ex.Message}");
        }
    }

    private async Task RenameRemoteAsync(SftpEntry entry)
    {
        var context = CurrentContext;
        if (context is null)
            return;

        var name = PromptDialog.Ask(Owner, "重命名", $"重命名「{entry.Name}」为:", entry.Name, "重命名");
        if (name is null || name == entry.Name)
            return;

        string target;
        try
        {
            target = RemoteJoin(RemoteParent(entry.FullPath), name);
        }
        catch (ArgumentException ex)
        {
            SetStatus($"名称不合法: {ex.Message}");
            return;
        }
        try
        {
            await Task.Run(() => context.Client.Rename(entry.FullPath, target, context.Token), context.Token);
            if (!IsCurrent(context))
                return;
            SetStatus($"已重命名为 {target}");
            await ReloadRemoteAsync(context);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"重命名失败: {ex.Message}");
        }
    }

    private void RenderRemotePlaceholder(string message)
    {
        RemoteList.Children.Clear();
        AddEmptyRow(RemoteList, message);
    }

    private static string RemoteParent(string path)
    {
        if (path is "" or "/")
            return "/";
        var trimmed = path.TrimEnd('/');
        var index = trimmed.LastIndexOf('/');
        return index <= 0 ? "/" : trimmed[..index];
    }

    private static string RemoteJoin(string directory, string name) =>
        SafePath.CombineRemote(directory, name);

    // ---- 拖放 ----

    /// <summary>远端那一栏接收本机文件 → 上传。</summary>
    private async void OnRemoteDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
            return;

        e.Handled = true;

        foreach (var path in paths)
            await UploadLocalAsync(path);
    }

    /// <summary>本机那一栏接收远端条目 → 下载。单个和多选两种拖拽格式都认。</summary>
    private async void OnLocalDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(RemoteMultiDragFormat) &&
            e.Data.GetData(RemoteMultiDragFormat) is RemoteDragPayload[] payloads && payloads.Length > 0)
        {
            e.Handled = true;
            foreach (var pick in payloads)
                await DownloadRemoteAsync(pick);
            return;
        }

        if (!e.Data.GetDataPresent(RemoteDragFormat))
            return;

        if (e.Data.GetData(RemoteDragFormat) is not RemoteDragPayload payload)
            return;

        e.Handled = true;

        await DownloadRemoteAsync(payload);
    }

    /// <summary>远端那一栏:本机文件可以放上来 → 上传。</summary>
    private void OnRemoteDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    /// <summary>本机那一栏:远端条目可以放下来 → 下载。</summary>
    private void OnLocalDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(RemoteDragFormat) || e.Data.GetDataPresent(RemoteMultiDragFormat))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    /// <summary>把本机的一个文件(或整棵目录树)传到当前远端目录。</summary>
    private async Task UploadLocalAsync(string localPath)
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus("先连一台主机");
            return;
        }

        bool uploaded;
        try
        {
            SafePath.RejectReparsePoint(localPath);
            if (Directory.Exists(localPath))
            {
                var name = System.IO.Path.GetFileName(localPath.TrimEnd(System.IO.Path.DirectorySeparatorChar));
                uploaded = await UploadDirectoryAsync(context, localPath, RemoteJoin(_remotePath, name));
            }
            else if (File.Exists(localPath))
            {
                var fileName = System.IO.Path.GetFileName(localPath);
                uploaded = await UploadFileAsync(context, localPath, RemoteJoin(_remotePath, fileName));
            }
            else
            {
                return;
            }
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"上传失败:{ex.Message}");
            return;
        }

        if (uploaded && IsCurrent(context))
            await ReloadRemoteAsync(context);
    }

    private async Task<bool> UploadDirectoryAsync(SftpClientContext context, string localDir, string remoteDir)
    {
        if (!IsCurrent(context))
            return false;
        SetStatus($"正在上传目录 {System.IO.Path.GetFileName(localDir)}…");

        try
        {
            SafePath.EnsureLocalSourceDirectory(localDir);
            SafePath.ValidateRemotePath(remoteDir);
            if (!context.Client.Extensions.Contains("lstat@openssh.com"))
                throw new NotSupportedException("服务端未声明 lstat@openssh.com,拒绝递归上传");

            var existing = await Task.Run(() => context.Client.LStat(remoteDir, context.Token), context.Token);
            if (existing is null)
                await Task.Run(() => context.Client.CreateDirectory(remoteDir, context.Token), context.Token);
            else if (existing.IsSymbolicLink || !existing.IsDirectory)
                throw new IOException($"远端目录目标不安全: {remoteDir}");
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            else
                AppLog.Write($"建远端目录失败: {remoteDir} {ex.Message}");
            if (IsCurrent(context))
                SetStatus($"上传目录失败:{ex.Message}");
            return false;
        }

        try
        {
            foreach (var dir in SafePath.EnumerateDirectories(localDir))
            {
                if (!IsCurrent(context) ||
                    !await UploadDirectoryAsync(context, dir, RemoteJoin(remoteDir, System.IO.Path.GetFileName(dir))))
                    return false;
            }
            foreach (var file in SafePath.EnumerateFiles(localDir))
            {
                if (!IsCurrent(context) ||
                    !await UploadFileAsync(context, file, RemoteJoin(remoteDir, System.IO.Path.GetFileName(file))))
                    return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            else
                AppLog.Write($"递归上传失败: {localDir} {ex.Message}");
            if (IsCurrent(context))
                SetStatus($"递归上传失败:{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 报进度。进度回调是「锦上添花」,它出问题不能把传输本身带崩。
    ///
    /// 【★ 为什么这里要兜一层】
    /// 进度回调是在 <c>client.Download</c> 的后台线程里被调用的,
    /// 它一抛异常,整个下载就被当成「失败」——
    /// 用户看到的是「下载失败:某个跟下载毫无关系的异常」。
    /// 所以这里吞掉异常,只记日志。
    /// </summary>
    private static void ReportJournalProgress(TransferRecord journal, long done, long total)
    {
        try
        {
            TransferJournal.Report(journal, done, total);
        }
        catch (Exception ex)
        {
            AppLog.Write($"报传输进度失败(忽略): {ex.Message}");
        }
    }

    private async Task<bool> UploadFileAsync(SftpClientContext context, string localPath, string remotePath)
    {
        if (!IsCurrent(context))
            return false;
        try
        {
            SafePath.EnsureLocalSourceFile(localPath);
            var size = new FileInfo(localPath).Length;
            return await RunTransferAsync(context, upload: true, localPath, remotePath, size, resume: false);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"上传失败:{ex.Message}");
            return false;
        }
    }

    private async Task<bool> DownloadFileAsync(SftpClientContext context, string remotePath, string localPath, long size)
        => await RunTransferAsync(context, upload: false, localPath, remotePath, size, resume: false);

    /// <summary>
    /// 一次传输的统一入口:上传/下载、首传/续传都走这里。
    /// 失败时传输行上会亮出「续传」按钮 —— 点它就从断点接着来,
    /// 而不是把已经传了一半的文件截掉重传。
    /// </summary>
    private async Task<bool> RunTransferAsync(SftpClientContext context, bool upload, string localPath, string remotePath, long size, bool resume)
    {
        if (!IsCurrent(context))
            return false;
        var name = System.IO.Path.GetFileName(upload ? localPath : remotePath);
        var title = upload ? $"↑ {name}  →  {remotePath}" : $"↓ {remotePath}  →  {localPath}";
        var view = AddTransfer(title, () =>
        {
            if (!IsCurrent(context))
            {
                SetStatus("连接已变化,请重新选择文件后续传");
                return;
            }
            _ = RunTransferAsync(context, upload, localPath, remotePath, size, resume: true);
        });
        SetStatus($"正在{(upload ? "上传" : "下载")} {name}{(resume ? "(续传)" : "")}");

        // 全局流水也记一笔 —— 左栏「传输」那一格读的是它。
        var journal = TransferJournal.Start(title, upload ? "上传" : "下载", size);

        try
        {
            await Task.Run(() =>
            {
                void Progress(long done)
                {
                    Report(view, done, size);
                    ReportJournalProgress(journal, done, size);
                }

                void Checkpoint(TransferTicket ticket) =>
                    TransferJournal.BindTicket(journal, ticket.Id);

                if (upload)
                    context.Client.Upload(localPath, remotePath, Progress, context.Token,
                        resume, overwrite: true, checkpointChanged: Checkpoint);
                else
                    context.Client.Download(remotePath, localPath, Progress, context.Token,
                        resume, overwrite: true, localRoot: _localPath, checkpointChanged: Checkpoint);
            }, context.Token);
            FinishTransfer(view, "完成", ok: true);
            TransferJournal.Finish(journal, ok: true);
            if (IsCurrent(context))
                SetStatus($"已{(upload ? "上传" : "下载")} {name}");
            return true;
        }
        catch (Exception ex)
        {
            FinishTransfer(view, ex is OperationCanceledException ? "已取消" : $"失败: {ex.Message}", ok: false);
            TransferJournal.Finish(journal, ok: false, ex.Message);
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"{(upload ? "上传" : "下载")}失败:{ex.Message}");
            return false;
        }
    }

    /// <summary>把拖过来的远端条目(文件或目录树)拉到本机当前目录。</summary>
    private async Task<bool> DownloadRemoteAsync(RemoteDragPayload payload)
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus("先连一台主机");
            return false;
        }

        try
        {
            var target = SafePath.CombineLocal(_localPath, payload.Name);
            var downloaded = payload.IsDirectory
                ? await DownloadDirectoryAsync(context, payload.FullPath, target)
                : await DownloadFileAsync(context, payload.FullPath, target, payload.Size);
            if (downloaded && IsCurrent(context))
                LoadLocal();
            return downloaded;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"下载失败:{ex.Message}");
            return false;
        }
    }

    private async Task<bool> DownloadDirectoryAsync(SftpClientContext context, string remoteDir, string localDir)
    {
        if (!IsCurrent(context))
            return false;
        SetStatus($"正在下载目录 {System.IO.Path.GetFileName(remoteDir)}…");

        try
        {
            SafePath.EnsureLocalDirectoryTarget(localDir, _localPath);
            SafePath.ValidateRemotePath(remoteDir);
            if (!context.Client.Extensions.Contains("lstat@openssh.com"))
                throw new NotSupportedException("服务端未声明 lstat@openssh.com,拒绝递归下载");
            var remoteInfo = await Task.Run(() => context.Client.LStat(remoteDir, context.Token), context.Token);
            if (remoteInfo is null || remoteInfo.IsSymbolicLink || !remoteInfo.IsDirectory)
                throw new IOException($"远端目录不安全: {remoteDir}");
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"建本机目录失败:{ex.Message}");
            return false;
        }

        IReadOnlyList<SftpEntry> entries;
        try
        {
            entries = await Task.Run(() => context.Client.ListDirectory(remoteDir, context.Token), context.Token);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"读远端目录失败:{ex.Message}");
            return false;
        }

        foreach (var entry in entries)
        {
            if (!IsCurrent(context))
                return false;
            try
            {
                SafePath.ValidateEntryName(entry.Name);
                var info = await Task.Run(() => context.Client.LStat(entry.FullPath, context.Token), context.Token)
                    ?? throw new IOException($"远端条目不存在: {entry.FullPath}");
                if (info.IsSymbolicLink)
                    throw new IOException($"拒绝下载远端符号链接: {entry.FullPath}");
                var local = SafePath.CombineLocal(localDir, entry.Name);
                if (info.IsDirectory)
                {
                    if (!await DownloadDirectoryAsync(context, entry.FullPath, local))
                        return false;
                }
                else if (!await DownloadFileAsync(context, entry.FullPath, local, info.Size))
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException)
                    DisconnectIfCurrent(context);
                if (IsCurrent(context))
                    SetStatus($"递归下载失败:{ex.Message}");
                return false;
            }
        }
        return true;
    }

    // ---- 传输 ----

    private async void OnUpload(object sender, RoutedEventArgs e)
    {
        if (CurrentContext is null)
        {
            SetStatus("先连一台主机");
            return;
        }

        var picks = _localItems.Where(t => _localSelection.Contains(t.Row)).ToList();
        if (picks.Count == 0)
        {
            SetStatus("先在左边选文件或目录(Ctrl/Shift 可多选)");
            return;
        }

        foreach (var pick in picks)
            await UploadLocalAsync(pick.Path);
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus("先连一台主机");
            return;
        }

        var picks = _remoteItems.Where(t => _remoteSelection.Contains(t.Row)).Select(t => t.Entry).ToList();
        if (picks.Count == 0)
        {
            SetStatus("先在右边选文件或目录(Ctrl/Shift 可多选)");
            return;
        }

        foreach (var entry in picks)
        {
            if (!IsCurrent(context))
                return;
            var payload = new RemoteDragPayload(entry.FullPath, entry.Name, entry.IsDirectory, entry.Size);
            if (!await DownloadRemoteAsync(payload))
                return;
        }
    }

    private async Task DownloadEntryAsync(SftpEntry entry)
    {
        var context = CurrentContext;
        if (context is null)
            return;

        try
        {
            var target = SafePath.CombineLocal(_localPath, entry.Name);
            if (await DownloadFileAsync(context, entry.FullPath, target, entry.Size) && IsCurrent(context))
                LoadLocal();
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"下载失败:{ex.Message}");
        }
    }

    private async Task DeleteEntryAsync(SftpEntry entry)
    {
        var context = CurrentContext;
        if (context is null)
            return;

        var answer = MessageBox.Show(Owner!, $"删除「{entry.Name}」?", "删除",
            MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;

        try
        {
            await Task.Run(() =>
            {
                if (entry.IsDirectory)
                    context.Client.DeleteDirectory(entry.FullPath, context.Token);
                else
                    context.Client.DeleteFile(entry.FullPath, context.Token);
            }, context.Token);
            if (!IsCurrent(context))
                return;
            SetStatus($"已删除 {entry.Name}");
            await ReloadRemoteAsync(context);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"删除失败: {ex.Message}");
        }
    }

    // ---- 传输记录 ----

    /// <summary>传输记录里的一行:名字、状态,外加一个只在失败时露面的「续传」按钮。</summary>
    private sealed class TransferView
    {
        public TransferView(Border row, TextBlock state, Button retry)
        {
            Row = row;
            State = state;
            Retry = retry;
        }

        public Border Row { get; }
        public TextBlock State { get; }
        public Button Retry { get; }
    }

    private TransferView AddTransfer(string title, Action? retry)
    {
        var name = new TextBlock
        {
            Text = title,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var state = new TextBlock
        {
            Text = "进行中",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        state.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var retryButton = new Button
        {
            Content = "续传",
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Style = (Style)FindResource("OutlineButton"),
        };
        retryButton.SetResourceReference(ForegroundProperty, "TextDimBrush");
        if (retry is not null)
        {
            retryButton.Click += (_, _) =>
            {
                retryButton.Visibility = Visibility.Collapsed;
                state.Text = "进行中";
                state.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
                retry();
            };
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(name);
        Grid.SetColumn(state, 1);
        grid.Children.Add(state);
        Grid.SetColumn(retryButton, 2);
        grid.Children.Add(retryButton);

        var row = new Border
        {
            Padding = new Thickness(0, 4, 0, 4),
            Child = grid,
        };
        TransferList.Children.Add(row);
        return new TransferView(row, state, retryButton);
    }

    private void Report(TransferView view, long done, long total)
    {
        if (_disposed || Dispatcher.HasShutdownStarted)
            return;
        Dispatcher.Invoke(() =>
        {
            view.State.Text = total > 0
                ? $"{done * 100 / total}%  {HumanSize(done)} / {HumanSize(total)}"
                : HumanSize(done);
        });
    }

    private void FinishTransfer(TransferView view, string text, bool ok)
    {
        if (_disposed || Dispatcher.HasShutdownStarted)
            return;
        Dispatcher.Invoke(() =>
        {
            view.State.Text = text;
            view.State.SetResourceReference(TextBlock.ForegroundProperty, ok ? "OkBrush" : "DangerBrush");
            // 失败才露出续传按钮;成功或没给重试入口的行保持干净。
            view.Retry.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        });
    }

    private void OnClearTransfers(object sender, RoutedEventArgs e)
    {
        var finished = TransferList.Children.OfType<Border>()
            .Where(b => b.Child is Grid)
            .ToList();

        // 只清状态已经不是“进行中”的那些,正在跑的留着。
        foreach (var row in finished)
        {
            if (row.Child is not Grid grid || grid.Children.Count < 2 || grid.Children[1] is not TextBlock state)
                continue;
            if (state.Text.StartsWith("进行中", StringComparison.Ordinal))
                continue;
            TransferList.Children.Remove(row);
        }
    }

    // ---- 行 ---- 

    private Border BuildRow(string iconKey, string name, string detail, bool dim)
    {
        var icon = new Path { Style = (Style)FindResource("Glyph"), Width = 14, Height = 14, Margin = new Thickness(0, 0, 9, 0) };
        icon.SetResourceReference(Path.DataProperty, iconKey);
        icon.SetResourceReference(Shape.StrokeProperty, dim ? "TextFaintBrush" : "TextDimBrush");

        var label = new TextBlock
        {
            Text = name,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, dim ? "TextDimBrush" : "TextBrush");

        var tail = new TextBlock
        {
            Text = detail,
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        tail.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(icon);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        Grid.SetColumn(tail, 2);
        grid.Children.Add(tail);

        var row = new Border
        {
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(6, 0, 6, 1),
            CornerRadius = new CornerRadius(0),
            Child = grid,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
        };
        row.MouseEnter += (_, _) =>
        {
            if (!_localSelection.Contains(row) && !_remoteSelection.Contains(row))
                row.SetResourceReference(Border.BackgroundProperty, "HoverFillBrush");
        };
        row.MouseLeave += (_, _) =>
        {
            if (!_localSelection.Contains(row) && !_remoteSelection.Contains(row))
                row.Background = Brushes.Transparent;
        };
        return row;
    }

    private static void AddEmptyRow(Panel host, string message)
    {
        var text = new TextBlock
        {
            Text = message,
            FontSize = 11.5,
            Margin = new Thickness(14, 10, 14, 10),
            TextWrapping = TextWrapping.Wrap,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        host.Children.Add(text);
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private static string HumanSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}
