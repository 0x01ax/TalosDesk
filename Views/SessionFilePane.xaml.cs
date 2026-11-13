using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TalosDesk.Hosts;
using TalosDesk.Sessions;
using TalosDesk.Ssh;

namespace TalosDesk.Views;

/// <summary>
/// 会话底部的文件面板。
///
/// 【它跟 <see cref="SftpView"/> 的分工】
/// SftpView 是工作区里的独立页面,自己管连接;这里是贴在会话下面的一条,
/// 连接由会话提供 —— 终端已经连上了,面板直接用同一套凭据再开一条 SFTP 连接。
///
/// 【为什么是两条连接而不是复用终端那条】
/// SSH 的传输循环在一条连接上只能串行跑。终端正忙着收发命令的时候,
/// 文件操作没法插进去排队 —— 用户会看到「传文件时终端卡住了」。
/// 所以另开一条,互不干扰。
///
/// 【网络设备没有 SFTP】
/// 交换机、路由器这类设备能开 SSH 终端,但没有 SFTP 子系统。
/// 这种情况下面板会自己安静地收起,不做任何打扰(见 <see cref="SftpCapability"/>)。
/// </summary>
public partial class SessionFilePane : UserControl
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

    /// <summary>拖拽里带的那份远端信息。</summary>
    private sealed record RemoteDragPayload(string FullPath, string Name, bool IsDirectory, long Size);

    private SftpClient? _client;
    private string _localPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private string _remotePath = "/";
    private string? _selectedLocalFile;
    private SftpEntry? _selectedRemoteEntry;

    public SessionFilePane()
    {
        InitializeComponent();
        LoadLocal();
    }

    /// <summary>
    /// 用这套参数把远端连上。
    ///
    /// 失败不弹窗 —— 调用方(主窗口)已经知道结果了,会自己决定要不要提示。
    /// 这里只是安静地把面板留在「未连接」状态。
    /// </summary>
    public async Task<bool> ConnectAsync(SshOptions options)
    {
        SetStatus("正在连接…");

        try
        {
            var client = await Task.Run(() =>
                SftpClient.Open(options.ToConnectOptions(), line => AppLog.Write($"[sftp] {line}")));

            _client = client;
            _remotePath = client.Home;
            RemoteTitle.Text = $"远端 · {options.User}@{options.Host}";
            SetStatus($"已连接 {options.Host}:{options.Port}");

            await ReloadRemoteAsync();
            return true;
        }
        catch (Exception ex)
        {
            // 记完整堆栈 —— 只记 Message 的话,WPF 那个「另一个线程拥有」
            // 的异常根本看不出是哪一行摸错了线程。
            AppLog.Write($"SFTP 连接失败 {options.Host}: {ex}");
            _client = null;
            SetStatus($"未连接:{ex.Message}");
            return false;
        }
    }

    /// <summary>断开,把远端那一栏清空。</summary>
    public void Disconnect()
    {
        var client = _client;
        _client = null;

        RemoteList.Children.Clear();
        RemoteTitle.Text = "远端";
        _remotePath = "/";
        RemotePathText.Text = "/";
        SetStatus("未连接");

        if (client is not null)
            _ = Task.Run(client.Dispose);
    }

    // ---- 本机 ----

    private void LoadLocal()
    {
        LocalPathText.Text = _localPath;
        LocalList.Children.Clear();

        if (_localPath.Length > 0)
        {
            var parent = Path.GetDirectoryName(_localPath);
            if (!string.IsNullOrEmpty(parent) && parent != _localPath)
                LocalList.Children.Add(BuildLocalRow("..", true, "", parent, isParent: true));
        }

        try
        {
            // 【目录和文件分开取】
            //
            // Directory.EnumerateFileSystemEntries 会把两种都吐出来,
            // 而 FileInfo 对着一个目录路径不会报错,只是 IsDirectory 永远是 false ——
            // 目录就会被当成文件,双击进去失败。
            // 所以这里分两次取,各自知道自己是啥。
            var entries = new List<(string Name, bool IsDirectory, string Path)>();

            foreach (var dir in Directory.EnumerateDirectories(_localPath))
                entries.Add((Path.GetFileName(dir), true, dir));

            foreach (var file in Directory.EnumerateFiles(_localPath))
                entries.Add((Path.GetFileName(file), false, file));

            foreach (var entry in entries.OrderByDescending(e => e.IsDirectory)
                         .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                LocalList.Children.Add(BuildLocalRow(entry.Name, entry.IsDirectory, "", entry.Path));
            }
        }
        catch (Exception ex)
        {
            AddEmptyRow($"列目录失败:{ex.Message}");
        }
    }

    private Border BuildLocalRow(string name, bool isDirectory, string detail, string fullPath, bool isParent = false)
    {
        var row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, isParent);

        // 【★ 为什么用 PreviewMouseLeftButtonDown 而不是 MouseLeftButtonUp】
        //
        // 之前这一行挂在 MouseLeftButtonUp 上,按双击毫无反应 ——
        // 原因有两个:
        //   1. MouseLeftButtonUp 是**冒泡**事件。行里套着 Path/TextBlock,
        //      按下时焦点会跳到最近的可聚焦祖先,鼠标捕获随之易主,
        //      抬起事件就不在原来的行上了,冒泡链也就断了。
        //   2. ClickCount 是**抬起**时才算出来的,中途任何一次焦点/捕获变化
        //      都会让它退回 1 —— 于是「双击」被当成两次单击。
        //
        // Preview 是**隧道**事件:从根往下传,必经这一行。
        // 就算孩子把事件标成 Handled,也拦不住它 —— 双击因此稳了。
        WireRow(row,
            onClick: () =>
            {
                _selectedLocalFile = isDirectory ? null : fullPath;
                UploadButton.IsEnabled = _selectedLocalFile is not null;
                SelectRow(row);
            },
            onDoubleClick: () =>
            {
                if (isDirectory)
                {
                    _localPath = fullPath;
                    LoadLocal();
                    SetStatus($"本机 · {_localPath}");
                }
                else
                {
                    _selectedLocalFile = fullPath;
                    UploadButton.IsEnabled = true;
                    SelectRow(row);
                }
            },
            dragFactory: () =>
            {
                // 本机文件 → 拖到远端那一栏 = 上传。
                var data = new DataObject(DataFormats.FileDrop, new[] { fullPath });
                return data;
            });

        return row;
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
        DownloadButton.IsEnabled = false;

        IReadOnlyList<SftpEntry> entries;
        try
        {
            var path = _remotePath;
            entries = await Task.Run(() => client.ListDirectory(path));
        }
        catch (Exception ex)
        {
            AddEmptyRow($"列目录失败:{ex.Message}");
            SetStatus($"列目录失败:{ex.Message}");
            return;
        }

        if (_remotePath != "/" && _remotePath.Length > 0)
            RemoteList.Children.Add(BuildRemoteRow("..", true, "", ParentOf(_remotePath), isParent: true));

        foreach (var entry in entries)
            RemoteList.Children.Add(BuildRemoteRow(entry.Name, entry.IsDirectory, entry.SizeText, entry.FullPath, entry));

        SetStatus($"{_remotePath} · {entries.Count} 项");
    }

    private Border BuildRemoteRow(string name, bool isDirectory, string detail, string fullPath,
        SftpEntry? entry = null, bool isParent = false)
    {
        var row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, isParent);

        WireRow(row,
            onClick: () =>
            {
                _selectedRemoteEntry = entry;
                DownloadButton.IsEnabled = entry is not null && !entry.IsDirectory;
                SelectRow(row);
            },
            onDoubleClick: () =>
            {
                if (isDirectory)
                {
                    _ = NavigateRemoteAsync(fullPath);
                }
                else if (entry is not null)
                {
                    _ = DownloadEntryAsync(entry);
                }
            },
            dragFactory: () =>
            {
                if (entry is null)
                    return null;

                // 远端文件 → 拖到本机那一栏 = 下载。
                var payload = new RemoteDragPayload(entry.FullPath, entry.Name, entry.IsDirectory, entry.Size);
                var data = new DataObject();
                data.SetData(RemoteDragFormat, payload);
                data.SetData("Text", entry.FullPath);
                return data;
            });

        return row;
    }

    private async Task NavigateRemoteAsync(string path)
    {
        _remotePath = path;
        await ReloadRemoteAsync();
    }

    // ---- 行的鼠标行为 ----

    /// <summary>
    /// 给一行装上「单击选中 / 双击打开 / 按住拖走」这三件事。
    ///
    /// 【★ 拖拽的启动条件】
    /// 按下之后移动超过系统的最小拖动距离才起拖 —— 否则双击时
    /// 手抖一下就变成拖拽,双击打开目录就废了。
    /// </summary>
    private void WireRow(Border row, Action onClick, Action onDoubleClick, Func<DataObject?>? dragFactory)
    {
        Point downPoint = default;
        var dragging = false;

        row.PreviewMouseLeftButtonDown += (_, e) =>
        {
            downPoint = e.GetPosition(this);
            dragging = false;

            // 【★ 双击的处理要往后放一拍】
            //
            // 双击目录 = 换掉整个列表。这一行的元素在事件还没走完的时候
            // 就被从可视树上摘掉了 —— WPF 里这会让后续的 MouseUp / CaptureMouse
            // 找不着对象,行为随版本变。稳妥做法:先记下要干什么,
            // 等这一轮鼠标事件走完再执行。
            if (e.ClickCount >= 2)
                Dispatcher.BeginInvoke(() => onDoubleClick(), DispatcherPriority.Input);
            else
                onClick();

            // 【★ 按下就抓住鼠标】
            //
            // 不抓的话,鼠标一旦移出这一行,Move 事件就不再送到这一行,
            // 拖拽根本起不来 —— 用户必须「按住不动地移出」才行,那不叫拖拽。
            if (dragFactory is not null && e.ClickCount == 1)
                row.CaptureMouse();
        };

        row.PreviewMouseLeftButtonUp += (_, _) =>
        {
            // 没起成拖的,这里把捕获松开;起成拖的已经自己放掉了。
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

    // ---- 拖放:落点 ----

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

    /// <summary>本机那一栏接收远端条目 → 下载。</summary>
    private async void OnLocalDrop(object sender, DragEventArgs e)
    {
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
        if (e.Data.GetDataPresent(RemoteDragFormat))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    // ---- 传输 ----

    /// <summary>把本机的一个文件(或整棵目录树)传到当前远端目录。</summary>
    private async Task UploadLocalAsync(string localPath)
    {
        var client = _client;
        if (client is null)
        {
            SetStatus("还没连上远端");
            return;
        }

        if (Directory.Exists(localPath))
        {
            var name = Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar));
            var remoteDir = RemoteJoin(_remotePath, name);
            await UploadDirectoryAsync(client, localPath, remoteDir);
            await ReloadRemoteAsync();
            return;
        }

        if (!File.Exists(localPath))
            return;

        var fileName = Path.GetFileName(localPath);
        await UploadFileAsync(client, localPath, RemoteJoin(_remotePath, fileName));
        await ReloadRemoteAsync();
    }

    private async Task UploadDirectoryAsync(SftpClient client, string localDir, string remoteDir)
    {
        SetStatus($"正在上传目录 {Path.GetFileName(localDir)}…");

        try
        {
            await Task.Run(() => client.CreateDirectory(remoteDir));
        }
        catch (Exception ex)
        {
            // 目录已存在不算失败 —— 继续往里传。
            AppLog.Write($"建远端目录失败(忽略): {remoteDir} {ex.Message}");
        }

        foreach (var dir in Directory.EnumerateDirectories(localDir))
            await UploadDirectoryAsync(client, dir, RemoteJoin(remoteDir, Path.GetFileName(dir)));

        foreach (var file in Directory.EnumerateFiles(localDir))
            await UploadFileAsync(client, file, RemoteJoin(remoteDir, Path.GetFileName(file)));
    }

    /// <summary>
    /// 报进度。进度回调是「锦上添花」,它出问题不能把传输本身带崩。
    ///
    /// 【★ 为什么这里要兜一层】
    /// 进度回调是在 <c>client.Download</c> 的后台线程里被调用的,
    /// 它一抛异常,整个下载就被当成「失败」——
    /// 用户看到的是「下载失败:某个跟下载毫无关系的异常」。
    /// 所以这里吞掉异常,只记日志:进度条少更新一次没人会怪它,
    /// 但传输被误杀用户会直接放弃用这个功能。
    /// </summary>
    private static void ReportProgress(TransferRecord journal, long done, long total)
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

    private async Task UploadFileAsync(SftpClient client, string localPath, string remotePath)
    {
        var name = Path.GetFileName(localPath);
        var size = new FileInfo(localPath).Length;
        SetStatus($"正在上传 {name}…");

        var journal = TransferJournal.Start($"↑ {name}", "上传", size);

        try
        {
            await Task.Run(() => client.Upload(localPath, remotePath,
                done => ReportProgress(journal, done, size), CancellationToken.None));
            TransferJournal.Finish(journal, ok: true);
            SetStatus($"已上传 {name}");
        }
        catch (Exception ex)
        {
            TransferJournal.Finish(journal, ok: false, ex.Message);
            SetStatus($"上传失败:{ex.Message}");
        }
    }

    private async void OnUpload(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            SetStatus("还没连上远端");
            return;
        }

        if (_selectedLocalFile is not { } local)
        {
            SetStatus("先在左边选一个文件");
            return;
        }

        await UploadLocalAsync(local);
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (_selectedRemoteEntry is not { } entry || entry.IsDirectory)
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

        var target = Path.Combine(_localPath, entry.Name);
        SetStatus($"正在下载 {entry.Name}…");

        var journal = TransferJournal.Start($"↓ {entry.FullPath}", "下载", entry.Size);

        try
        {
            await Task.Run(() => client.Download(entry.FullPath, target,
                done => ReportProgress(journal, done, entry.Size), CancellationToken.None));
            AppLog.Write($"下载完成 {entry.FullPath} -> {target}");
            TransferJournal.Finish(journal, ok: true);
            SetStatus($"已下载 {entry.Name}");
            LoadLocal();
        }
        catch (Exception ex)
        {
            AppLog.Write($"下载失败 {entry.FullPath} -> {target}: {ex}");
            TransferJournal.Finish(journal, ok: false, ex.Message);
            SetStatus($"下载失败:{ex.Message}");
        }
    }

    /// <summary>把拖过来的远端条目(文件或目录树)拉到本机当前目录。</summary>
    private async Task DownloadRemoteAsync(RemoteDragPayload payload)
    {
        var client = _client;
        if (client is null)
        {
            SetStatus("还没连上远端");
            return;
        }

        var target = Path.Combine(_localPath, payload.Name);

        if (payload.IsDirectory)
        {
            await DownloadDirectoryAsync(client, payload.FullPath, target);
        }
        else
        {
            await DownloadFileAsync(client, payload.FullPath, target, payload.Size);
        }

        LoadLocal();
    }

    private async Task DownloadDirectoryAsync(SftpClient client, string remoteDir, string localDir)
    {
        SetStatus($"正在下载目录 {Path.GetFileName(remoteDir)}…");

        try
        {
            Directory.CreateDirectory(localDir);
        }
        catch (Exception ex)
        {
            SetStatus($"建本机目录失败:{ex.Message}");
            return;
        }

        IReadOnlyList<SftpEntry> entries;
        try
        {
            entries = await Task.Run(() => client.ListDirectory(remoteDir));
        }
        catch (Exception ex)
        {
            SetStatus($"读远端目录失败:{ex.Message}");
            return;
        }

        foreach (var entry in entries)
        {
            var local = Path.Combine(localDir, entry.Name);
            if (entry.IsDirectory)
                await DownloadDirectoryAsync(client, entry.FullPath, local);
            else
                await DownloadFileAsync(client, entry.FullPath, local, entry.Size);
        }
    }

    private async Task DownloadFileAsync(SftpClient client, string remotePath, string localPath, long size)
    {
        var name = Path.GetFileName(localPath);
        SetStatus($"正在下载 {name}…");

        var journal = TransferJournal.Start($"↓ {remotePath}", "下载", size);

        try
        {
            await Task.Run(() => client.Download(remotePath, localPath,
                done => ReportProgress(journal, done, size), CancellationToken.None));
            TransferJournal.Finish(journal, ok: true);
            SetStatus($"已下载 {name}");
        }
        catch (Exception ex)
        {
            TransferJournal.Finish(journal, ok: false, ex.Message);
            SetStatus($"下载失败:{ex.Message}");
        }
    }

    private async void OnUp(object sender, RoutedEventArgs e)
    {
        if (_client is null)
            return;

        await NavigateRemoteAsync(ParentOf(_remotePath));
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await ReloadRemoteAsync();

    // ---- 行 ----

    private Border BuildRow(string iconKey, string name, string detail, bool isParent)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 13,
            Height = 13,
            // 【必须置空 Fill】Path 的 Fill 默认是黑色,封闭几何不置空会变成黑块。
            Fill = Brushes.Transparent,
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, iconKey);
        icon.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, "TextFaintBrush");
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);

        var text = new TextBlock
        {
            Text = name,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        if (!string.IsNullOrEmpty(detail))
        {
            var size = new TextBlock
            {
                Text = detail,
                FontSize = 10.5,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            size.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            Grid.SetColumn(size, 2);
            row.Children.Add(size);
        }

        var border = new Border
        {
            Padding = new Thickness(3, 2, 3, 2),
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent,
            Child = row,
            Cursor = System.Windows.Input.Cursors.Hand,
        };

        border.MouseEnter += (_, _) =>
        {
            border.SetResourceReference(Border.BackgroundProperty, "HoverFillBrush");
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        };
        border.MouseLeave += (_, _) =>
        {
            border.Background = Brushes.Transparent;
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        };

        return border;
    }

    /// <summary>把之前选中的那行的底色去掉,避免两行都像是选中的。</summary>
    private void SelectRow(Border row)
    {
        foreach (var child in LocalList.Children.OfType<Border>())
            child.Background = Brushes.Transparent;

        foreach (var child in RemoteList.Children.OfType<Border>())
            child.Background = Brushes.Transparent;

        row.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");
    }

    private void AddEmptyRow(string message)
    {
        var text = new TextBlock
        {
            Text = message,
            FontSize = 11,
            Margin = new Thickness(3, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var border = new Border { Child = text };
        RemoteList.Children.Add(border);
    }

    private void SetStatus(string message) => StatusText.Text = message;

    /// <summary>远端路径的上一级。</summary>
    private static string ParentOf(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/")
            return "/";

        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    /// <summary>把一个名字接到远端目录后面。</summary>
    private static string RemoteJoin(string directory, string name) =>
        directory.EndsWith('/') ? directory + name : directory + "/" + name;
}
