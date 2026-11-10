using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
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
public partial class SftpView : UserControl
{
    private DeviceRecord? _device;
    private SshConnectOptions? _manual;
    private string _manualLabel = "";
    private SftpClient? _client;
    private string _localPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private string _remotePath = "/";
    private string? _selectedLocalFile;
    private SftpEntry? _selectedRemoteEntry;
    private Border? _selectedLocalRow;
    private Border? _selectedRemoteRow;

    public SftpView()
    {
        InitializeComponent();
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
            KeyPassphrase = dialog.Password,
            VerifyHostKey = true,
            KnownFingerprint = KnownHosts.Get(dialog.Host, dialog.Port),
        };

        if (_client is not null)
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
        if (_client is not null)
            Disconnect();
        SetStatus("可以连接了");
    }

    private static string DisplayName(DeviceRecord device) =>
        string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

    // ---- 连接 ----

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        if (_client is not null)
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
            var password = DeviceStore.ReadPassword(device);
            if (string.IsNullOrEmpty(password) && !PasswordPrompt.TryAsk(Owner!, device, out password))
                return;

            options = new SshConnectOptions
            {
                Host = device.Host,
                Port = device.Port,
                User = device.User,
                Password = password,
                KeyPath = string.IsNullOrWhiteSpace(device.KeyPath) ? null : device.KeyPath,
                KeyPassphrase = password,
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

        ConnectButton.IsEnabled = false;
        SetStatus("正在连接…");

        try
        {
            var client = await Task.Run(() => SftpClient.Open(options, line => AppLog.Write($"[sftp] {line}")));
            _client = client;
            _remotePath = client.Home;
            RemoteTitle.Text = $"远端 · {label}";
            DisconnectButton.IsEnabled = true;
            SetStatus($"已连接 {options.Host}:{options.Port}");
            await ReloadRemoteAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write($"[sftp] 连接失败: {ex.Message}");
            SetStatus($"连接失败: {ex.Message}");
        }
        finally
        {
            ConnectButton.IsEnabled = true;
        }
    }

    private void OnDisconnect(object sender, RoutedEventArgs e) => Disconnect();

    private void Disconnect()
    {
        var client = _client;
        _client = null;

        _selectedRemoteEntry = null;
        _selectedRemoteRow = null;
        DisconnectButton.IsEnabled = false;
        ConnectButton.IsEnabled = true;
        RemoteTitle.Text = "远端";
        _remotePath = "/";
        RemotePathText.Text = "/";
        RenderRemotePlaceholder("已经断开。");
        SetStatus("未连接");

        if (client is not null)
            _ = Task.Run(client.Dispose);
    }

    // ---- 本机 ----

    private void LoadLocal()
    {
        LocalPathBox.Text = _localPath;
        LocalList.Children.Clear();
        _selectedLocalFile = null;
        _selectedLocalRow = null;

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

        try
        {
            foreach (var directory in info.GetDirectories().OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
                LocalList.Children.Add(BuildLocalRow(directory.Name, true, "", directory.FullName));

            foreach (var file in info.GetFiles().OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
                LocalList.Children.Add(BuildLocalRow(file.Name, false, HumanSize(file.Length), file.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddEmptyRow(LocalList, $"读不下去: {ex.Message}");
        }
    }

    private Border BuildLocalRow(string name, bool isDirectory, string detail, string fullPath)
    {
        var up = name == "..";
        var row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, up);
        row.MouseLeftButtonUp += (_, e) =>
        {
            if (e.ClickCount >= 2)
            {
                if (isDirectory)
                    NavigateLocal(fullPath);
                e.Handled = true;
                return;
            }

            SelectLocalRow(row, isDirectory ? null : fullPath);
        };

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

    private void SelectLocalRow(Border row, string? file)
    {
        if (_selectedLocalRow is not null)
            _selectedLocalRow.SetResourceReference(Border.BackgroundProperty, "Transparent");
        _selectedLocalRow = row;
        _selectedLocalFile = file;
        row.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");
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
            var target = System.IO.Path.Combine(_localPath, name);
            Directory.CreateDirectory(target);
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
            var directory = System.IO.Path.GetDirectoryName(fullPath)!;
            var target = System.IO.Path.Combine(directory, name);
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

    private async Task ReloadRemoteAsync()
    {
        var client = _client;
        if (client is null)
            return;

        RemotePathText.Text = _remotePath;
        RemoteList.Children.Clear();
        _selectedRemoteEntry = null;
        _selectedRemoteRow = null;

        IReadOnlyList<SftpEntry> entries;
        try
        {
            var path = _remotePath;
            entries = await Task.Run(() => client.ListDirectory(path));
        }
        catch (Exception ex)
        {
            AddEmptyRow(RemoteList, $"列目录失败: {ex.Message}");
            SetStatus($"列目录失败: {ex.Message}");
            return;
        }

        if (_remotePath != "/")
        {
            var parent = RemoteParent(_remotePath);
            RemoteList.Children.Add(BuildRemoteRow("..", true, "", parent, isParent: true));
        }

        foreach (var entry in entries)
            RemoteList.Children.Add(BuildRemoteRow(entry.Name, entry.IsDirectory, entry.SizeText, entry.FullPath, entry));

        SetStatus($"{_remotePath} · {entries.Count} 项");
    }

    private Border BuildRemoteRow(string name, bool isDirectory, string detail, string fullPath, SftpEntry? entry = null,
        bool isParent = false)
    {
        var row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, isParent);
        row.MouseLeftButtonUp += (_, e) =>
        {
            if (e.ClickCount >= 2)
            {
                if (isDirectory)
                    _ = NavigateRemoteAsync(fullPath);
                else if (entry is not null)
                    _ = DownloadEntryAsync(entry);
                e.Handled = true;
                return;
            }

            SelectRemoteRow(row, entry);
        };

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

            if (!entry.IsDirectory)
            {
                var download = new MenuItem { Header = "下载到本机", Style = (Style)FindResource("MenuItemDark") };
                download.Click += (_, _) => _ = DownloadEntryAsync(entry);
                menu.Items.Add(download);
            }

            var delete = new MenuItem { Header = "删除", Style = (Style)FindResource("MenuItemDark") };
            delete.Click += (_, _) => _ = DeleteEntryAsync(entry);
            menu.Items.Add(delete);
            row.ContextMenu = menu;
        }

        return row;
    }

    private void SelectRemoteRow(Border row, SftpEntry? entry)
    {
        if (_selectedRemoteRow is not null)
            _selectedRemoteRow.SetResourceReference(Border.BackgroundProperty, "Transparent");
        _selectedRemoteRow = row;
        _selectedRemoteEntry = entry;
        row.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");
    }

    private async Task NavigateRemoteAsync(string path)
    {
        _remotePath = path;
        await ReloadRemoteAsync();
    }

    private async void OnRemoteUp(object sender, RoutedEventArgs e)
    {
        if (_client is null)
            return;
        await NavigateRemoteAsync(RemoteParent(_remotePath));
    }

    private async void OnRemoteRefresh(object sender, RoutedEventArgs e) => await ReloadRemoteAsync();

    private async void OnNewRemoteFolder(object sender, RoutedEventArgs e) => await NewRemoteFolderAsync();

    private async Task NewRemoteFolderAsync()
    {
        var client = _client;
        if (client is null)
        {
            SetStatus("先连一台主机");
            return;
        }

        var name = PromptDialog.Ask(Owner, "新建目录", $"在 {_remotePath} 下新建目录:", "", "创建");
        if (name is null)
            return;

        var target = RemoteJoin(_remotePath, name);
        try
        {
            // SFTP 是一次往返一条请求的同步 API,别在 UI 线程上调,网络一慢窗口就白。
            await Task.Run(() => client.CreateDirectory(target));
            SetStatus($"已创建目录 {target}");
            await ReloadRemoteAsync();
        }
        catch (Exception ex)
        {
            SetStatus($"新建目录失败: {ex.Message}");
        }
    }

    private async Task RenameRemoteAsync(SftpEntry entry)
    {
        var client = _client;
        if (client is null)
            return;

        var name = PromptDialog.Ask(Owner, "重命名", $"重命名「{entry.Name}」为:", entry.Name, "重命名");
        if (name is null || name == entry.Name)
            return;

        var target = RemoteJoin(RemoteParent(entry.FullPath), name);
        try
        {
            await Task.Run(() => client.Rename(entry.FullPath, target));
            SetStatus($"已重命名为 {target}");
            await ReloadRemoteAsync();
        }
        catch (Exception ex)
        {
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
        directory.EndsWith('/') ? directory + name : directory + "/" + name;

    // ---- 传输 ----

    private async void OnUpload(object sender, RoutedEventArgs e)
    {
        var client = _client;
        if (client is null)
        {
            SetStatus("先连一台主机");
            return;
        }

        var path = _selectedLocalFile;
        if (path is null || !File.Exists(path))
        {
            SetStatus("先在左边选一个文件");
            return;
        }

        var name = System.IO.Path.GetFileName(path);
        var target = RemoteJoin(_remotePath, name);
        var size = new FileInfo(path).Length;
        var view = AddTransfer($"↑ {name}  →  {target}");
        SetStatus($"正在上传 {name}");

        try
        {
            await Task.Run(() => client.Upload(path, target, done => Report(view, done, size), CancellationToken.None));
            FinishTransfer(view, "完成", ok: true);
            SetStatus($"已上传 {name}");
            await ReloadRemoteAsync();
        }
        catch (Exception ex)
        {
            FinishTransfer(view, $"失败: {ex.Message}", ok: false);
            SetStatus($"上传失败: {ex.Message}");
        }
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        var entry = _selectedRemoteEntry;
        if (entry is null || entry.IsDirectory)
        {
            SetStatus("先在右边选一个文件");
            return;
        }

        await DownloadEntryAsync(entry);
    }

    private async Task DownloadEntryAsync(SftpEntry entry)
    {
        var client = _client;
        if (client is null)
            return;

        var target = System.IO.Path.Combine(_localPath, entry.Name);
        var view = AddTransfer($"↓ {entry.FullPath}  →  {target}");
        SetStatus($"正在下载 {entry.Name}");

        try
        {
            await Task.Run(() => client.Download(entry.FullPath, target, done => Report(view, done, entry.Size),
                CancellationToken.None));
            FinishTransfer(view, "完成", ok: true);
            SetStatus($"已下载 {entry.Name}");
            LoadLocal();
        }
        catch (Exception ex)
        {
            FinishTransfer(view, $"失败: {ex.Message}", ok: false);
            SetStatus($"下载失败: {ex.Message}");
        }
    }

    private async Task DeleteEntryAsync(SftpEntry entry)
    {
        var client = _client;
        if (client is null)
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
                    client.DeleteDirectory(entry.FullPath);
                else
                    client.DeleteFile(entry.FullPath);
            });
            SetStatus($"已删除 {entry.Name}");
            await ReloadRemoteAsync();
        }
        catch (Exception ex)
        {
            SetStatus($"删除失败: {ex.Message}");
        }
    }

    // ---- 传输记录 ----

    private (Border Row, TextBlock State) AddTransfer(string title)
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

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(name);
        Grid.SetColumn(state, 1);
        grid.Children.Add(state);

        var row = new Border
        {
            Padding = new Thickness(0, 4, 0, 4),
            Child = grid,
        };
        TransferList.Children.Add(row);
        return (row, state);
    }

    private void Report((Border Row, TextBlock State) view, long done, long total)
    {
        Dispatcher.Invoke(() =>
        {
            view.State.Text = total > 0
                ? $"{done * 100 / total}%  {HumanSize(done)} / {HumanSize(total)}"
                : HumanSize(done);
        });
    }

    private void FinishTransfer((Border Row, TextBlock State) view, string text, bool ok)
    {
        Dispatcher.Invoke(() =>
        {
            view.State.Text = text;
            view.State.SetResourceReference(TextBlock.ForegroundProperty, ok ? "OkBrush" : "DangerBrush");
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
            CornerRadius = new CornerRadius(5),
            Child = grid,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
        };
        row.MouseEnter += (_, _) =>
        {
            if (!ReferenceEquals(row, _selectedLocalRow) && !ReferenceEquals(row, _selectedRemoteRow))
                row.SetResourceReference(Border.BackgroundProperty, "HoverFillBrush");
        };
        row.MouseLeave += (_, _) =>
        {
            if (!ReferenceEquals(row, _selectedLocalRow) && !ReferenceEquals(row, _selectedRemoteRow))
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
